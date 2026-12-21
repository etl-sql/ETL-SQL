using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>
    /// File output and file operations through the mutation guard: remote file changes are
    /// begun before the call and recorded by kind and connector type, a download is a local file
    /// effect, a connector without server-side copy records nothing for the refused copy, and each
    /// local file operation is one entry named by its statement, never by a path.
    /// </summary>
    public sealed class MutationGuardFileTests
    {
        /// <summary>A remote file system with no server-side copy; it records the register size at each send.</summary>
        private class RemoteFiles : IRemoteFileSystem
        {
            public Exception? Failure { get; init; }
            public List<(string Call, int EntriesAtSend)> Calls { get; } = [];

            protected Task Send(string call)
            {
                Calls.Add((call, MutationGuard.Current?.Entries().Count ?? 0));
                return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
            }

            public IAsyncEnumerable<FileMetaData> ListFilesAsync(string path) => AsyncEnumerable.Empty<FileMetaData>();
            public Task UploadFileAsync(string localPath, string remotePath, bool overwrite = true) => Send("upload");
            public Task DownloadFileAsync(string remotePath, string localPath, bool overwrite = true) => Send("download");
            public Task DeleteFileAsync(string remotePath) => Send("delete");
            public Task<bool> FileExistsAsync(string remotePath) => Task.FromResult(false);
            public Task<bool> DirectoryExistsAsync(string remotePath) => Task.FromResult(false);
            public Task RenameFileAsync(string remoteSource, string remoteDest, bool overwrite = true) => Send("rename");
            public Task CreateDirectoryAsync(string remotePath) => Send("mkdir");
            public Task DeleteDirectoryAsync(string remotePath) => Send("rmdir");
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class CopyingRemoteFiles : RemoteFiles, IRemoteFileSystem
        {
            public Task CopyFileAsync(string remoteSource, string remoteDest, bool overwrite = true, CancellationToken cancellationToken = default) =>
                Send("copy");
        }

        private sealed class DeclaredRemoteFiles : RemoteFiles, IEffectKindDeclaring
        {
            public EffectKind WriteEffectKind => EffectKind.CloudWrite;
        }

        [Fact]
        public async Task WithNoRegisterAttachedARemoteChangeRunsUnchanged()
        {
            var files = new RemoteFiles();
            await MutationGuard.UploadFileAsync(files, "/local/a.csv", "/remote/a.csv", true, CancellationToken.None);
            Assert.Equal([("upload", 0)], files.Calls);
        }

        [Fact]
        public async Task EachRemoteChangeIsBegunBeforeTheCallAndNamedByConnectorType()
        {
            var register = new EffectRegister();
            var files = new RemoteFiles();
            using (MutationGuard.Attach(register))
            {
                await MutationGuard.UploadFileAsync(files, "/local/secret-name.csv", "/remote/secret-name.csv");
                await MutationGuard.DeleteFileAsync(files, "/remote/old.csv");
                await MutationGuard.RenameFileAsync(files, "/remote/a", "/remote/b");
                await MutationGuard.CreateDirectoryAsync(files, "/remote/dir");
                await MutationGuard.DeleteDirectoryAsync(files, "/remote/dir");
            }

            // Each call saw its own entry already begun.
            Assert.Equal([1, 2, 3, 4, 5], files.Calls.Select(c => c.EntriesAtSend));
            Assert.All(register.Entries(), entry =>
            {
                Assert.Equal(EffectKind.RemoteFileTransfer, entry.Kind);
                Assert.Equal(EffectOutcome.Completed, entry.Outcome);
                Assert.Equal(nameof(RemoteFiles), entry.Target);
                Assert.Equal(RemoteContinuation.Unknown, entry.RemoteContinuation);
            });
        }

        [Fact]
        public async Task ADownloadIsALocalFileEffect()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
                await MutationGuard.DownloadFileAsync(new RemoteFiles(), "/remote/a.csv", "/local/a.csv", true, CancellationToken.None);

            var entry = Assert.Single(register.Entries());
            Assert.Equal(EffectKind.LocalFile, entry.Kind);
            Assert.Equal(RemoteContinuation.No, entry.RemoteContinuation);
        }

        [Fact]
        public async Task AConnectorThatDeclaresItsKindIsRecordedAsThatKind()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
                await MutationGuard.UploadFileAsync(new DeclaredRemoteFiles(), "a", "b");
            Assert.Equal(EffectKind.CloudWrite, Assert.Single(register.Entries()).Kind);
        }

        [Fact]
        public async Task AFailedRemoteChangeIsUncertain()
        {
            var register = new EffectRegister();
            var files = new RemoteFiles { Failure = new IOException("connection reset") };
            using (MutationGuard.Attach(register))
                await Assert.ThrowsAsync<IOException>(() => MutationGuard.DeleteFileAsync(files, "/remote/a.csv"));

            Assert.Equal(EffectOutcome.Uncertain, Assert.Single(register.Entries()).Outcome);
            Assert.Equal(EffectAmbiguity.Uncertain, EffectRegisterSummary.Assess(register.Seal()) & EffectAmbiguity.Uncertain);
        }

        [Fact]
        public async Task ACopyRefusedByTheInterfaceDefaultRecordsNothingAndAServerSideCopyIsRecorded()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                await Assert.ThrowsAsync<NotSupportedException>(() => MutationGuard.CopyFileAsync(new RemoteFiles(), "/a", "/b"));
                Assert.Empty(register.Entries());

                var copying = new CopyingRemoteFiles();
                await MutationGuard.CopyFileAsync(copying, "/a", "/b");
                Assert.Equal([("copy", 1)], copying.Calls);
            }

            Assert.Equal(EffectOutcome.Completed, Assert.Single(register.Entries()).Outcome);
        }

        [Fact]
        public async Task ALocalFileOperationIsOneEntryAndHidesNothingOutsideIt()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                MutationGuard.LocalFile("DELETE FILE", () => { });
                Assert.True(MutationGuard.LocalFile("DELETE DIRECTORY", () => true));
                await MutationGuard.LocalFileAsync("COPY FILE", () => Task.CompletedTask);
                Assert.Equal(7, await MutationGuard.LocalFileAsync("DECRYPT FILE", () => Task.FromResult(7)));
            }

            var entries = register.Entries();
            Assert.Equal(["DELETE FILE", "DELETE DIRECTORY", "COPY FILE", "DECRYPT FILE"], entries.Select(e => e.Target));
            Assert.All(entries, entry =>
            {
                Assert.Equal(EffectKind.LocalFile, entry.Kind);
                Assert.Equal(EffectOutcome.Completed, entry.Outcome);
            });
        }

        [Fact]
        public async Task AFailedLocalFileOperationIsUncertain()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                Assert.Throws<IOException>(() => MutationGuard.LocalFile("MOVE FILE", () => throw new IOException("locked")));
                await Assert.ThrowsAsync<IOException>(() => MutationGuard.LocalFileAsync("COPY FILE", () => throw new IOException("disk full")));
            }

            Assert.All(register.Entries(), entry => Assert.Equal(EffectOutcome.Uncertain, entry.Outcome));
            Assert.Equal(2, register.Entries().Count);
        }

        [Fact]
        public void AnAsynchronousOperationIsRefusedByTheSynchronousGuard()
        {
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
            {
                var refused = Record.Exception(() => { MutationGuard.LocalFile("COPY FILE", () => Task.CompletedTask); });
                Assert.IsType<ArgumentException>(refused);
            }
            Assert.Empty(register.Entries());
        }

        // ── Through the engine ─────────────────────────────────────────────

        private static async Task<EffectRegister> RunAsync(string directory, string script)
        {
            var provider = DependencyInjectionSetup.BuildServiceProvider();
            await using var lifetime = provider as IAsyncDisposable;
            var evaluator = provider.GetRequiredService<Evaluator>();
            var sql = script.Replace("{dir}", directory.Replace('\\', '/'), StringComparison.Ordinal);
            var register = new EffectRegister();
            using (MutationGuard.Attach(register))
                await evaluator.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());
            return register;
        }

        [Fact]
        public async Task ScriptFileOperationsAreRecordedByStatementAndAReadIsNot()
        {
            var directory = Path.Combine(Path.GetTempPath(), "etl-guard-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "in.csv"), "id\n1\n");
                var register = await RunAsync(directory, """
                    CREATE DIRECTORY '{dir}/out';
                    COPY FILE '{dir}/in.csv' TO '{dir}/out/copy.csv';
                    COMPRESS FILE '{dir}/out/copy.csv' TO '{dir}/out/copy.zip';
                    DELETE FILE '{dir}/out/copy.csv';
                    PRINT FILE_EXISTS('{dir}/in.csv');
                    """);

                var entries = register.Entries();
                Assert.Equal(["CREATE DIRECTORY", "COPY FILE", "COMPRESS FILE", "DELETE FILE"], entries.Select(e => e.Target));
                Assert.All(entries, entry =>
                {
                    Assert.Equal(EffectKind.LocalFile, entry.Kind);
                    Assert.Equal(EffectOutcome.Completed, entry.Outcome);
                });
                Assert.True(File.Exists(Path.Combine(directory, "out", "copy.zip")));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task AWriteToAFileConnectionIsOneLocalFileEntry()
        {
            var directory = Path.Combine(Path.GetTempPath(), "etl-guard-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var register = await RunAsync(directory, """
                    CREATE CONNECTION out AS FLATFILE(PATH='{dir}/out.csv', HEADER=TRUE);
                    SELECT 1 AS id, 'a' AS name INTO #rows;
                    INSERT INTO out SELECT id, name FROM #rows;
                    """);

                var entry = Assert.Single(register.Entries());
                Assert.Equal(EffectKind.LocalFile, entry.Kind);
                Assert.Equal(EffectOutcome.Completed, entry.Outcome);
                Assert.DoesNotContain("out.csv", entry.Target, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(Path.Combine(directory, "out.csv")));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task AnOperationRefusedBeforeItsSendRecordsNothing()
        {
            var directory = Path.Combine(Path.GetTempPath(), "etl-guard-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "in.csv"), "id\n1\n");
                await File.WriteAllTextAsync(Path.Combine(directory, "taken.csv"), "id\n2\n");
                var register = await RunAsync(directory, """
                    BEGIN TRY
                        COPY FILE '{dir}/in.csv' TO '{dir}/taken.csv' WITH (OVERWRITE = OFF);
                    END TRY
                    BEGIN CATCH
                        PRINT 'refused';
                    END CATCH
                    """);

                Assert.Empty(register.Entries());
                Assert.Equal("id\n2\n", await File.ReadAllTextAsync(Path.Combine(directory, "taken.csv")));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
