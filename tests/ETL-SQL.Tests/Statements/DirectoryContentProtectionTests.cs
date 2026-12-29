using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using ETL_SQL.Services;
using ETL_SQL.Tests.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Statements;

/// <summary>
/// A statement that takes a whole folder obeys the same rule as one that names each file in it: a script
/// cannot read, move, replace or delete ETL-SQL's own files.
/// </summary>
[Trait("CompatBreak", "0.25")]
public sealed class DirectoryContentProtectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-dircontent-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("SYNC", " WITH (RECURSIVE = ON, OVERWRITE = ON)")]
    [InlineData("ENCRYPT", " PASSWORD 'fixture'")]
    [InlineData("DECRYPT", " PASSWORD 'fixture'")]
    public async Task RefusedDirectoryPlanLeavesDestinationUntouched(string operation, string options)
    {
        static void Configure(Evaluator evaluator) =>
            ((IExecutionContext)evaluator).SecurityService.AdditionalBlockedExtensions.Add(".payroll");
        Write("data/a.csv", "new content");
        Write(operation == "DECRYPT" ? "data/sub/b.payroll.pgp" : "data/sub/b.payroll", "fixture");
        Write("target/a.csv", "old");
        var sql = $"{operation} DIRECTORY '{P("data")}' TO '{P("target")}'{options};";
        await Refused(sql, ".payroll", Configure);
        Assert.Equal("old", File.ReadAllText(P("target/a.csv")));
        Assert.Single(Directory.GetFileSystemEntries(P("target")));
        await Refused("SET WHAT_IF ON; " + sql, ".payroll", Configure);
    }

    public DirectoryContentProtectionTests()
    {
        Write("home/etl-sql/plain.csv", "a\n1\n");
        Write("data/sub/orders.csv", "id\n1\n");
    }

    public void Dispose()
    {
        // Windows refuses to delete a folder together with a junction in it.
        foreach (var link in new[] { P("data/link"), P("moved/link") })
            if (Directory.Exists(link)) Directory.Delete(link);
        Directory.Delete(_dir, recursive: true);
    }

    private string P(string name) => Path.Combine(_dir, name);

    private void Write(string name, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(P(name))!);
        File.WriteAllText(P(name), content);
    }

    private static async Task<Evaluator> RunAsync(string sql, Action<Evaluator>? configure = null)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        configure?.Invoke(evaluator);
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.True(script.Diagnostics.Count == 0, string.Join("\n", script.Diagnostics.Select(d => d.Message)));
        await evaluator.Evaluate(script);
        return evaluator;
    }

    private static async Task Refused(string sql, string expected, Action<Evaluator>? configure = null)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(sql, configure));
        Assert.True(error.ToString().Contains(expected), $"{sql}\n{error}");
    }

    [Theory]
    [InlineData("home/etl-sql/machine.key")]
    [InlineData("home/etl-sql/machine.key.new")]
    [InlineData("home/etl-sql/machine.key.lock")]
    [InlineData("home/.portal-keys/key-1.xml")]
    [InlineData("home/deep/appsettings.secrets.json")]
    public async Task AFolderWithAnApplicationFile_IsRefused_AndLeftAsItWas(string name)
    {
        Write(name, "SYNTHETIC");
        Write("keep.zip", "old archive");
        const string refusal = "Unauthorized access to an ETL-SQL application file";

        await Refused($"COMPRESS DIRECTORY '{P("home")}' TO '{P("out.zip")}';", refusal);
        await Refused($"COMPRESS DIRECTORY '{P("home")}' TO '{P("out.tar")}';", refusal);
        await Refused($"COMPRESS FILE '{P("home")}' TO '{P("out2.zip")}';", refusal);
        await Refused($"COMPRESS DIRECTORY '{P("home")}' TO '{P("keep.zip")}' WITH (OVERWRITE = ON);", refusal);
        await Refused($"MOVE DIRECTORY '{P("home")}' TO '{P("moved")}';", refusal);
        await Refused($"RENAME DIRECTORY '{P("home")}' TO 'renamed';", refusal);
        await Refused($"DELETE DIRECTORY '{P("home")}' WITH (RECURSIVE = ON);", refusal);
        // The destination is deleted before the move.
        await Refused($"MOVE DIRECTORY '{P("data")}' TO '{P("home")}' WITH (OVERWRITE = ON);", refusal);

        Assert.Equal("SYNTHETIC", File.ReadAllText(P(name)));
        Assert.Equal("old archive", File.ReadAllText(P("keep.zip")));
        Assert.True(File.Exists(P("data/sub/orders.csv")));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName), n => n!.StartsWith("out") || n is "moved" or "renamed");
    }

    /// <summary>COPY DIRECTORY and the statements for one file always refused these.</summary>
    [Theory]
    [InlineData("home/.ssh/id_test.txt", "Protected directory inside a safe zone", true)]
    [InlineData("home/deep/.aws/credentials.txt", "Protected directory inside a safe zone", true)]
    [InlineData("home/deep/job.etlsql", "Script Immutability Guardrail", false)]
    [InlineData("home/tool.sh", "Script Immutability Guardrail", false)]
    [Trait("CompatBreak", "0.24")]
    public async Task AFolderFollowsTheRulesForItsFiles_AndIsLeftAsItWas(string name, string refusal, bool alsoReads)
    {
        Write(name, "SYNTHETIC");
        // In test mode the temporary folder is open, except with approved folders only.
        void OnlyThisFolder(Evaluator evaluator)
        {
            var security = ((IExecutionContext)evaluator).SecurityService;
            security.ProtectionMode = PathProtectionMode.Defined;
            security.ApprovedSafeZones.Add(_dir);
        }

        string[] reads =
        [
            $"COMPRESS DIRECTORY '{P("home")}' TO '{P("out.zip")}';",
            $"COMPRESS DIRECTORY '{P("home")}' TO '{P("out.tar")}';",
            $"COMPRESS FILE '{P("home")}' TO '{P("out2.zip")}';",
        ];
        string[] changes =
        [
            $"MOVE DIRECTORY '{P("home")}' TO '{P("moved")}';",
            $"RENAME DIRECTORY '{P("home")}' TO '{P("renamed")}';",
            $"DELETE DIRECTORY '{P("home")}' WITH (RECURSIVE = ON);",
            $"MOVE DIRECTORY '{P("data")}' TO '{P("home")}' WITH (OVERWRITE = ON);",
        ];
        foreach (var sql in alsoReads ? reads.Concat(changes) : changes) await Refused(sql, refusal, OnlyThisFolder);
        Assert.Equal("SYNTHETIC", File.ReadAllText(P(name)));
        Assert.True(File.Exists(P("data/sub/orders.csv")));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName), n => n!.StartsWith("out") || n is "moved" or "renamed");

        // Reading a script is allowed, so an archive can hold it.
        if (!alsoReads) await RunAsync(reads[0], OnlyThisFolder);
    }

    /// <summary>An approved folder opens these to a script, for a single file and so for a whole folder.</summary>
    [Theory]
    [InlineData(".git")]
    [InlineData("bin")]
    public async Task InAnApprovedFolder_WorkFoldersAreAllowed(string folder)
    {
        Write($"home/{folder}/a.txt", "SYNTHETIC");
        Write($"home/{folder}/b.txt", "SYNTHETIC");
        await RunAsync(
            $"DELETE FILE '{P($"home/{folder}/a.txt")}'; COMPRESS DIRECTORY '{P("home")}' TO '{P("out.zip")}'; MOVE DIRECTORY '{P("home")}' TO '{P("moved")}';",
            evaluator =>
            {
                var security = ((IExecutionContext)evaluator).SecurityService;
                security.ProtectionMode = PathProtectionMode.Defined;
                security.ApprovedSafeZones.Add(_dir);
            });
        Assert.False(File.Exists(P($"moved/{folder}/a.txt")));
        Assert.True(File.Exists(P($"moved/{folder}/b.txt")) && File.Exists(P("out.zip")));
    }

    /// <summary>
    /// Only the administrator's own list applies to a folder's content. The built-in list does not, so a clean-up can
    /// still delete a folder with an unknown or dangerous type in it.
    /// </summary>
    [Fact]
    [Trait("CompatBreak", "0.24")]
    public async Task AFileTypeThatAnAdministratorBlocked_IsRefusedInAFolderToo()
    {
        static void Block(Evaluator evaluator) => ((IExecutionContext)evaluator).SecurityService.AdditionalBlockedExtensions.Add(".payroll");
        Write("data/deep/a.PAYROLL", "SYNTHETIC");
        Write("other/b.csv", "1");

        foreach (var sql in new[]
        {
            $"COMPRESS DIRECTORY '{P("data")}' TO '{P("out.zip")}';",
            $"COMPRESS DIRECTORY '{P("data")}' TO '{P("out.tar")}';",
            $"COMPRESS FILE '{P("data")}' TO '{P("out2.zip")}';",
            $"MOVE DIRECTORY '{P("data")}' TO '{P("moved")}';",
            $"RENAME DIRECTORY '{P("data")}' TO '{P("renamed")}';",
            $"MOVE DIRECTORY '{P("other")}' TO '{P("data")}' WITH (OVERWRITE = ON);",
            $"DELETE DIRECTORY '{P("data")}' WITH (RECURSIVE = ON);",
        })
            await Refused(sql, "blocked by an administrator", Block);
        Assert.Equal("SYNTHETIC", File.ReadAllText(P("data/deep/a.PAYROLL")));
        Assert.True(File.Exists(P("other/b.csv")));
        Assert.DoesNotContain(Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName), n => n!.StartsWith("out") || n is "moved" or "renamed");

        Write("old/c.exe", "SYNTHETIC");
        await RunAsync($"DELETE DIRECTORY '{P("old")}' WITH (RECURSIVE = ON);", Block);
        Assert.False(Directory.Exists(P("old")));
    }

    /// <summary>A copy, and a delete of the contents, go file by file. The refusal still comes before the first change.</summary>
    [Theory]
    [InlineData("data/sub/deep/z.PAYROLL", "dangerous file type: .payroll")]
    [InlineData("data/sub/.ssh/id_test.txt", "Protected directory inside a safe zone")]
    [InlineData("data/sub/z.exe", ".exe")]
    [InlineData("data/1/2/3/4/5/6/7/z.csv", "nest")]
    public async Task ACopyOrClearThatIsRefused_ChangesNothing(string name, string refusal)
    {
        void Configure(Evaluator evaluator)
        {
            var security = ((IExecutionContext)evaluator).SecurityService;
            security.AdditionalBlockedExtensions.Add(".payroll");
            security.ProtectionMode = PathProtectionMode.Defined;
            security.ApprovedSafeZones.Add(_dir);
        }
        Write("data/a.csv", "new");
        Write(name, "SYNTHETIC");
        Write("target/a.csv", "old");

        await Refused($"COPY DIRECTORY '{P("data")}' TO '{P("fresh")}';", refusal, Configure);
        await Refused($"COPY DIRECTORY '{P("data")}' TO '{P("target")}' WITH (OVERWRITE = ON);", refusal, Configure);
        await Refused($"DELETE DIRECTORY_CONTENTS '{P("data")}' WITH (RECURSIVE = ON);", refusal, Configure);

        Assert.False(Directory.Exists(P("fresh")));
        Assert.Equal("old", File.ReadAllText(P("target/a.csv")));
        Assert.Equal("a.csv", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(P("target")))));
        Assert.True(File.Exists(P("data/a.csv")) && File.Exists(P("data/sub/orders.csv")) && File.Exists(P(name)));
    }

    [Fact]
    public async Task AMoveCannotPutAFileInThePlaceOfAKey()
    {
        Write("planted/machine.key", "PLANTED");
        Directory.CreateDirectory(P("new"));

        await Refused($"MOVE DIRECTORY '{P("planted")}' TO '{P("new/etl-sql")}';", "Unauthorized access to an ETL-SQL application file");
        Assert.True(File.Exists(P("planted/machine.key")));

        // Outside the etl-sql folder the name is an ordinary one.
        await RunAsync($"MOVE DIRECTORY '{P("planted")}' TO '{P("elsewhere")}';");
        Assert.True(File.Exists(P("elsewhere/machine.key")));
    }

    [Fact]
    public async Task APathThatTheAdministratorBlocked_IsRefusedInsideAFolder()
    {
        Write("data/payroll/salaries.csv", "SYNTHETIC");
        void Block(Evaluator evaluator) => ((IExecutionContext)evaluator).SecurityService.AdditionalBlockedPaths.Add("payroll");

        await Refused($"COMPRESS DIRECTORY '{P("data")}' TO '{P("out.zip")}';", "administrator-blocked path", Block);
        await Refused($"MOVE DIRECTORY '{P("data")}' TO '{P("moved")}';", "administrator-blocked path", Block);
        await Refused($"DELETE DIRECTORY '{P("data")}' WITH (RECURSIVE = ON);", "administrator-blocked path", Block);
        Assert.True(File.Exists(P("data/payroll/salaries.csv")));
    }

    [Fact]
    public async Task AnArchiveDoesNotFollowALinkToAProtectedFolder()
    {
        Write("home/etl-sql/machine.key", "SYNTHETIC");
        FileSystemPolicyAuthorizerTests.CreateDirectoryLink(P("data/link"), P("home/etl-sql"));

        await Refused($"COMPRESS DIRECTORY '{P("data")}' TO '{P("out.zip")}';", "Unauthorized access to an ETL-SQL application file");
        Assert.False(File.Exists(P("out.zip")));

        // A move takes the link, not what it points to.
        await RunAsync($"MOVE DIRECTORY '{P("data")}' TO '{P("moved")}';");
        Assert.True(File.Exists(P("moved/sub/orders.csv")));
        Assert.True(File.Exists(P("home/etl-sql/machine.key")));
    }

    [Fact]
    public async Task OrdinaryFolders_StillWork()
    {
        await RunAsync($"COMPRESS DIRECTORY '{P("data")}' TO '{P("data.zip")}';");
        using (var archive = ZipFile.OpenRead(P("data.zip")))
            Assert.Equal("sub/orders.csv", Assert.Single(archive.Entries).FullName);
        await RunAsync($"RENAME DIRECTORY '{P("data")}' TO 'renamed'; MOVE DIRECTORY '{P("renamed")}' TO '{P("moved")}';");
        Assert.True(File.Exists(P("moved/sub/orders.csv")));
        await RunAsync($"DELETE DIRECTORY '{P("moved")}' WITH (RECURSIVE = ON);");
        Assert.False(Directory.Exists(P("moved")));
    }
}
