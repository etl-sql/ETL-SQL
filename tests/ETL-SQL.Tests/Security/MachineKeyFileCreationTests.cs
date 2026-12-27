using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// A program that is killed while it creates the machine key must not stop every later start (#540).
/// </summary>
public sealed class MachineKeyFileCreationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("etlsql-machine-key-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ProgramsThatStartTogetherShareOneKeyAndNeverSeeAnIncompleteFile()
    {
        for (var round = 0; round < 40; round++)
        {
            var directory = Path.Combine(_root, $"round-{round}");
            var keyPath = Path.Combine(directory, "machine.key");
            using var start = new ManualResetEventSlim();
            var done = false;
            var incomplete = false;
            var watcher = Task.Factory.StartNew(() =>
            {
                while (!Volatile.Read(ref done))
                {
                    var file = new FileInfo(keyPath);
                    if (file.Exists && file.Length < 32) incomplete = true;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var programs = Enumerable.Range(0, 6).Select(_ => Task.Factory.StartNew(() =>
            {
                start.Wait();
                return Convert.ToHexString(CryptoUtils.LoadOrCreateMachineKeyFile(directory));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            start.Set();
            string[] keys;
            try { keys = await Task.WhenAll(programs); }
            finally { Volatile.Write(ref done, true); await watcher; }

            Assert.Equal(Convert.ToHexString(File.ReadAllBytes(keyPath)), Assert.Single(keys.Distinct()));
            Assert.False(incomplete, "machine.key was visible before it was complete.");
        }
    }

    [Fact]
    public void FilesLeftByAKilledProgramDoNotStopTheNextStart()
    {
        File.WriteAllBytes(Path.Combine(_root, "machine.key.new"), []);
        File.WriteAllBytes(Path.Combine(_root, "machine.key.lock"), []);

        var key = CryptoUtils.LoadOrCreateMachineKeyFile(_root);

        Assert.Equal(32, key.Length);
        Assert.Equal(key, CryptoUtils.LoadOrCreateMachineKeyFile(_root));
        Assert.False(File.Exists(Path.Combine(_root, "machine.key.new")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, "machine.key")));
    }

    [Fact]
    public void AnIncompleteKeyIsRefusedByNameAndNotReplaced()
    {
        var keyPath = Path.Combine(_root, "machine.key");
        File.WriteAllBytes(keyPath, [1, 2, 3]);

        var error = Assert.Throws<ExecutionException>(() => CryptoUtils.LoadOrCreateMachineKeyFile(_root));

        Assert.Contains(keyPath, error.Message, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(keyPath));
    }
}
