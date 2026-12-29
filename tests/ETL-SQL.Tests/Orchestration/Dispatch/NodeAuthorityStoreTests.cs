using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch
{
    /// <summary>External activation record and node high-water mark.</summary>
    public sealed class NodeAuthorityStoreTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "etlsql-dd-nodefile-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
            }
            catch (IOException ex)
            {
                // Temp directory cleanup is not part of the result; say which one so it can be removed.
                System.Diagnostics.Trace.TraceWarning($"durable dispatch node-file test directory not deleted: {_directory}: {ex.Message}");
            }
        }

        private static readonly NodeActivationRecord Record = new("act-1", 3, "identity-hash", 123);

        [Fact]
        public void ActivationRecordRoundTripsAndMissingIsReported()
        {
            var store = new NodeAuthorityStore(_directory);
            Assert.Equal(NodeFileState.Missing, store.ReadActivation().State);
            store.WriteActivation(Record);
            var read = store.ReadActivation();
            Assert.Equal(NodeFileState.Valid, read.State);
            Assert.Equal(Record, read.Value);
            store.DeleteActivation();
            Assert.Equal(NodeFileState.Missing, store.ReadActivation().State);
        }

        [Fact]
        public void TamperedActivationRecordReadsAsCorrupt()
        {
            var store = new NodeAuthorityStore(_directory);
            store.WriteActivation(Record);
            var path = Path.Combine(_directory, NodeAuthorityStore.ActivationFileName);
            var text = File.ReadAllText(path);
            var payload = text.Split('"')[3];
            var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload)).Replace("\"generation\":3", "\"generation\":9", StringComparison.Ordinal);
            File.WriteAllText(path, text.Replace(payload, Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(decoded)), StringComparison.Ordinal));
            Assert.Equal(NodeFileState.Corrupt, store.ReadActivation().State);
        }

        [Fact]
        public void MarkNeverDecreases()
        {
            var store = new NodeAuthorityStore(_directory);
            store.ResetMark("act-1", 3, 10);
            Assert.Equal(15, store.AdvanceMark("act-1", 3, 15));
            Assert.Equal(15, store.AdvanceMark("act-1", 3, 12));
            Assert.Equal(15, store.ReadMark("act-1", 3).Value);
        }

        [Fact]
        public async Task ConcurrentOutOfOrderAdvancesMergeToTheMaximum()
        {
            var store = new NodeAuthorityStore(_directory);
            store.ResetMark("act-1", 3, 0);
            var values = Enumerable.Range(1, 200).OrderBy(i => (i * 7919) % 200).ToArray();
            await Task.WhenAll(values.Select(v => Task.Run(() => new NodeAuthorityStore(_directory).AdvanceMark("act-1", 3, v))));
            Assert.Equal(200, store.ReadMark("act-1", 3).Value);
        }

        [Fact]
        public void MissingCorruptAndOtherGenerationMarksAreRefusedForAdvance()
        {
            var store = new NodeAuthorityStore(_directory);
            Assert.Throws<IOException>(() => store.AdvanceMark("act-1", 3, 1));
            store.ResetMark("act-1", 2, 5);
            Assert.Equal(NodeFileState.OtherGeneration, store.ReadMark("act-1", 3).State);
            Assert.Throws<IOException>(() => store.AdvanceMark("act-1", 3, 6));
            File.WriteAllText(Path.Combine(_directory, NodeAuthorityStore.MarkFileName), "{\"payload\":");
            Assert.Equal(NodeFileState.Corrupt, store.ReadMark("act-1", 3).State);
            Assert.Throws<IOException>(() => store.AdvanceMark("act-1", 3, 6));
        }

        [Fact]
        public void InterruptedWriteLeavesThePreviousMarkReadable()
        {
            var store = new NodeAuthorityStore(_directory);
            store.ResetMark("act-1", 3, 7);
            // A crash between writing the temporary file and replacing the mark leaves a stray temp file.
            File.WriteAllText(Path.Combine(_directory, NodeAuthorityStore.MarkFileName + ".deadbeef.tmp"), "{\"partial");
            Assert.Equal(7, store.ReadMark("act-1", 3).Value);
            Assert.Equal(8, store.AdvanceMark("act-1", 3, 8));
        }

        /// <summary>
        /// Record 44 (node mark concurrency): readers and writers on the same node, each through its own store
        /// instance, run together. Every read is valid and never goes backwards; none fails with a sharing
        /// violation while a writer replaces the file.
        /// </summary>
        [Fact]
        public async Task ConcurrentReadersAndWritersAlwaysSeeAValidNonDecreasingMark()
        {
            new NodeAuthorityStore(_directory).ResetMark("act-1", 3, 0);
            using var done = new System.Threading.CancellationTokenSource();
            var writers = Enumerable.Range(1, 300).Select(v => Task.Run(() => new NodeAuthorityStore(_directory).AdvanceMark("act-1", 3, v))).ToArray();
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                var reader = new NodeAuthorityStore(_directory);
                long last = 0;
                var reads = 0;
                while (!done.IsCancellationRequested || reads == 0)
                {
                    var mark = reader.ReadMark("act-1", 3);
                    Assert.Equal(NodeFileState.Valid, mark.State);
                    Assert.True(mark.Value >= last, $"mark went back from {last} to {mark.Value}");
                    last = mark.Value;
                    reads++;
                }

                return reads;
            })).ToArray();

            await Task.WhenAll(writers);
            done.Cancel();
            Assert.All(await Task.WhenAll(readers), reads => Assert.True(reads > 0));
            Assert.Equal(300, new NodeAuthorityStore(_directory).ReadMark("act-1", 3).Value);
        }

        /// <summary>
        /// RG09: a write that overlaps a reader's open handle completes. Windows denies replacing an open file even
        /// with delete sharing, so the writer retries the replace under its lock until the read ends.
        /// </summary>
        [Fact]
        public async Task TheMarkIsReplacedWhenAReadOverlapsTheWrite()
        {
            var store = new NodeAuthorityStore(_directory);
            store.ResetMark("act-1", 3, 1);
            var reading = NodeAuthorityStore.OpenForRead(Path.Combine(_directory, NodeAuthorityStore.MarkFileName));
            var denied = 0;
            NodeAuthorityStore.ReplaceDenied = () => { denied++; reading.Dispose(); };
            try
            {
                store.AdvanceMark("act-1", 3, 2);
            }
            finally
            {
                NodeAuthorityStore.ReplaceDenied = null;
                await reading.DisposeAsync();
            }
            Assert.Equal(1, denied);
            Assert.Equal(2, store.ReadMark("act-1", 3).Value);
        }

        /// <summary>RG09: a handle that denies the replace for a moment (another process) delays the write, never fails it.</summary>
        [Fact]
        public async Task AReplaceDeniedForAMomentIsRetried()
        {
            var store = new NodeAuthorityStore(_directory);
            store.ResetMark("act-1", 3, 1);
            var blocker = new FileStream(Path.Combine(_directory, NodeAuthorityStore.MarkFileName), FileMode.Open, FileAccess.Read, FileShare.Read);
            var denied = 0;
            NodeAuthorityStore.ReplaceDenied = () => { if (++denied == 3) blocker.Dispose(); };
            try
            {
                store.AdvanceMark("act-1", 3, 2);
            }
            finally
            {
                NodeAuthorityStore.ReplaceDenied = null;
                await blocker.DisposeAsync();
            }
            Assert.Equal(3, denied);
            Assert.Equal(2, store.ReadMark("act-1", 3).Value);
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        }

        /// <summary>Record 44 (node mark persistence): a new instance reads the mark back, and no temporary file is left.</summary>
        [Fact]
        public void AdvancedMarkIsReadBackByAFreshInstanceWithoutTemporaryFiles()
        {
            new NodeAuthorityStore(_directory).ResetMark("act-1", 3, 4);
            new NodeAuthorityStore(_directory).AdvanceMark("act-1", 3, 9);
            Assert.Equal(9, new NodeAuthorityStore(_directory).ReadMark("act-1", 3).Value);
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        }

        /// <summary>Record 44 (activation serialization): provisioning never replaces a newer activation on a node.</summary>
        [Fact]
        public void ProvisioningNeverReplacesANewerActivation()
        {
            var store = new NodeAuthorityStore(_directory);
            Assert.True(store.ProvisionIfNewer(Record with { Generation = 5 }, 50));
            Assert.False(store.ProvisionIfNewer(Record with { ActivationId = "act-older", Generation = 4 }, 40));
            Assert.Equal(5, store.ReadActivation().Value!.Generation);
            Assert.Equal(50, store.ReadMark("act-1", 5).Value);
            Assert.True(store.ProvisionIfNewer(Record with { ActivationId = "act-newer", Generation = 6 }, 60));
            Assert.Equal("act-newer", store.ReadActivation().Value!.ActivationId);
        }

        [Fact]
        public void MarkLockIsExclusiveAcrossProcesses()
        {
            var store = new NodeAuthorityStore(_directory, TimeSpan.FromMilliseconds(200));
            store.ResetMark("act-1", 3, 1);
            // Another process holding the lock file is modelled by an exclusive handle on it.
            using (new FileStream(Path.Combine(_directory, "dispatch-mark.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => store.AdvanceMark("act-1", 3, 2));
            }

            Assert.Equal(2, store.AdvanceMark("act-1", 3, 2));
        }
    }
}
