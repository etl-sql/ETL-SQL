using System;
using System.IO;
using ETL_SQL.App;
using ETL_SQL.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace ETL_SQL.Tests.Core
{
    /// <summary>
    /// The suite must not touch the developer's own ETL-SQL data. <c>CLEAR SESSION ALL</c> and
    /// <c>CLEAR SESSION STALE</c> delete every inactive session under the session root, and the
    /// default root is the user's <c>%LocalAppData%\ETL-SQL\Sessions</c>.
    /// </summary>
    public class TestIsolationTests
    {
        [Fact]
        public void DefaultServiceProvider_KeepsSessionsOutOfTheUsersStore()
        {
            var sessions = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ISessionStateManager>();
            var userStore = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ETL-SQL", "Sessions");

            Assert.False(
                Path.GetFullPath(sessions.SessionRoot).StartsWith(Path.GetFullPath(userStore), StringComparison.OrdinalIgnoreCase),
                $"Test sessions are written to the user's session store: {sessions.SessionRoot}");
        }

        /// <summary>
        /// Each provider watches appsettings.json for changes, and the suite builds hundreds of
        /// providers it never disposes. On Linux each watcher holds an inotify instance, so the
        /// Docker integration lane hit the 128-instance limit. Polling watchers hold none.
        /// </summary>
        [Fact]
        public void TestProcess_WatchesFilesByPolling()
        {
            // UsePollingFileWatcher reads false once a provider has started watching, whatever its
            // mode, so check a provider that has not: it reads the same switch the settings use.
            using var provider = new PhysicalFileProvider(AppContext.BaseDirectory);

            Assert.True(provider.UsePollingFileWatcher,
                "DOTNET_USE_POLLING_FILE_WATCHER=" +
                (Environment.GetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER") ?? "unset"));
        }
    }
}
