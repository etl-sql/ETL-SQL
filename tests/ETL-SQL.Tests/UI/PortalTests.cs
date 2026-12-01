using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.TUI.UI;
using Xunit;

namespace ETL_SQL.Tests.UI
{
    /// <summary>Portal connection storage and folder-tree flattening for Publish.</summary>
    public class PortalTests
    {
        private static string TempPath() =>
            Path.Combine(Path.GetTempPath(), "etlsql_portal_" + Path.GetRandomFileName() + ".json");

        [Fact]
        public void Config_SaveLoad_RoundTrips()
        {
            var original = PortalConfig.ConfigPath;
            PortalConfig.ConfigPath = TempPath();
            try
            {
                new PortalConfig { Url = "http://localhost:5001", Token = "abc", Expiry = DateTime.UtcNow.AddMinutes(30) }.Save();
                var loaded = PortalConfig.Load();
                Assert.Equal("http://localhost:5001", loaded.Url);
                Assert.Equal("abc", loaded.Token);
                Assert.True(loaded.HasValidToken);
            }
            finally { PortalConfig.Clear(); PortalConfig.ConfigPath = original; }
        }

        [Fact]
        public void Config_Clear_RemovesStoredConnection()
        {
            var original = PortalConfig.ConfigPath;
            PortalConfig.ConfigPath = TempPath();
            try
            {
                new PortalConfig { Url = "http://x", Token = "t" }.Save();
                PortalConfig.Clear();
                var loaded = PortalConfig.Load();
                Assert.Null(loaded.Url);
                Assert.Null(loaded.Token);
            }
            finally { PortalConfig.Clear(); PortalConfig.ConfigPath = original; }
        }

        [Fact]
        public void Config_Save_ReportsAFileThatCannotBeWritten()
        {
            var original = PortalConfig.ConfigPath;
            var blocker = TempPath();
            File.WriteAllText(blocker, "a file where the config directory should be");
            PortalConfig.ConfigPath = Path.Combine(blocker, "portal.json");
            try
            {
                Assert.False(new PortalConfig { Url = "http://x", Token = "t" }.Save());
            }
            finally { PortalConfig.ConfigPath = original; File.Delete(blocker); }
        }

        [Fact]
        public void Config_Load_CorruptFile_StartsFirstTimeSetup()
        {
            var original = PortalConfig.ConfigPath;
            PortalConfig.ConfigPath = TempPath();
            try
            {
                File.WriteAllText(PortalConfig.ConfigPath, "{ not json");
                var loaded = PortalConfig.Load();
                Assert.Null(loaded.Url);
                Assert.Null(loaded.Token);
            }
            finally { PortalConfig.Clear(); PortalConfig.ConfigPath = original; }
        }

        [Fact]
        public void Config_Clear_ReportsAStoredLoginItCouldNotDelete()
        {
            var original = PortalConfig.ConfigPath;
            PortalConfig.ConfigPath = TempPath();
            try
            {
                Assert.True(new PortalConfig { Url = "http://x", Token = "t" }.Save());
                bool cleared;
                using (new FileStream(PortalConfig.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    cleared = PortalConfig.Clear();
                // Windows refuses to delete a file another handle holds; Unix unlinks it.
                Assert.Equal(!OperatingSystem.IsWindows(), cleared);
                Assert.Equal(OperatingSystem.IsWindows(), File.Exists(PortalConfig.ConfigPath));
            }
            finally { PortalConfig.Clear(); PortalConfig.ConfigPath = original; }
        }

        [Fact]
        public async Task GetFolders_UnreachablePortal_IsAnErrorNotAnEmptyList()
        {
            // Port 9 (discard) is closed on test hosts: the connection is refused immediately.
            var (folders, error) = await new PortalClient().GetFoldersAsync("http://127.0.0.1:9", "token");
            Assert.Empty(folders);
            Assert.NotNull(error);
            Assert.StartsWith("could not reach the portal", error, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(30, true)]   // token, future expiry
        [InlineData(-1, false)]  // token, past expiry
        public void Config_HasValidToken_RespectsExpiry(int minutesFromNow, bool expected)
        {
            var cfg = new PortalConfig { Token = "t", Expiry = DateTime.UtcNow.AddMinutes(minutesFromNow) };
            Assert.Equal(expected, cfg.HasValidToken);
        }

        [Fact]
        public void Config_NoToken_IsNotValid()
        {
            Assert.False(new PortalConfig { Token = null, Expiry = DateTime.UtcNow.AddHours(1) }.HasValidToken);
        }

        [Fact]
        public void FlattenFolders_ProducesFullPaths()
        {
            using var doc = JsonDocument.Parse(
                "[{\"id\":1,\"name\":\"Sales\",\"children\":[{\"id\":2,\"name\":\"Q4\"}]},{\"id\":3,\"name\":\"HR\"}]");
            var list = new List<(int id, string path)>();
            PortalClient.FlattenFolders(doc.RootElement, "", list);

            Assert.Contains((1, "/Sales"), list);
            Assert.Contains((2, "/Sales/Q4"), list);
            Assert.Contains((3, "/HR"), list);
        }
    }
}
