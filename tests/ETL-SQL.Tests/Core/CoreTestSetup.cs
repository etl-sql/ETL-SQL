using System;
using System.IO;
using System.Runtime.CompilerServices;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Data;
using ETL_SQL.Services;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ETL_SQL.Tests.Core
{
    public static class TestSetup
    {
        [ModuleInitializer]
        public static void InitializeTests()
        {
            try
            {
                // First, so that everything below uses the temp folder of this run.
                ETL_SQL.TestSupport.TestTempRoot.Initialize();

                Environment.SetEnvironmentVariable(
                    "ETLSQL_TEST_ISOLATE_DEFAULT_ORCHESTRATOR_DB",
                    Environment.GetEnvironmentVariable("ETLSQL_TEST_ISOLATE_DEFAULT_ORCHESTRATOR_DB") ?? "1");

                // Each service setup lists the log folder and adds a file. In one shared folder that grew to 122,000 files
                // and cost 1.6 seconds for each setup.
                Environment.SetEnvironmentVariable(
                    "Logging__AppLog__Directory",
                    Environment.GetEnvironmentVariable("Logging__AppLog__Directory")
                    ?? System.IO.Path.Combine(AppContext.BaseDirectory, "logs", "app-runs", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}"));

                // Every service provider watches appsettings.json, and the suite builds hundreds it
                // never disposes. On Linux each watcher holds an inotify instance, and the Docker
                // integration lane ran out (limit 128). Polling watchers hold none.
                Environment.SetEnvironmentVariable(
                    "DOTNET_USE_POLLING_FILE_WATCHER",
                    Environment.GetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER") ?? "1");

                // Sessions default to the user's %LocalAppData%\ETL-SQL\Sessions, where CLEAR SESSION
                // ALL/STALE would delete a developer's real sessions. A test that sets Session:Root
                // itself still wins: in-memory overrides are applied after environment variables.
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("Session__Root")))
                {
                    var sessionRoot = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "ETL-SQL.Tests", "sessions", $"run-{Environment.ProcessId}");
                    Environment.SetEnvironmentVariable("Session__Root", sessionRoot);
                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    {
                        try { System.IO.Directory.Delete(sessionRoot, recursive: true); }
                        catch (System.IO.IOException) { } // A file still open at exit; the next run uses a new folder.
                        catch (UnauthorizedAccessException) { }
                    };
                }

                // ── Test file logger ─────────────────────────────────────────────
                // Use the centralized Logger for test output to ensure all engine 
                // messages are captured in the logs/tests folder.
                var sp = DependencyInjectionSetup.BuildServiceProvider();
                var loggerService = sp.GetRequiredService<ILoggerService>();
                loggerService.InitializeTestLogger("logs/tests");

                // ── DI container shared across tests ─────────────────────────────
                ETL_SQL.Program.ServiceProvider = sp;
                // TUI types (ConsoleEditor, ReplUi) resolve Program → ETL_SQL.TUI.Program
                ETL_SQL.TUI.Program.ServiceProvider = sp;

                // Force initialization of ConnectorRegistry.Instance
                sp.GetService<IConnectorRegistry>();

                // ── Security Hardening for Tests ──────────────────────────────
                // Explicitly enable TestMode to allow access to the bin/debug folder
                var securityService = sp.GetRequiredService<SecurityService>();
                securityService.IsTestMode = true;

                // Suppress console noise (ETL-SQL.Common.Logger)
                if (loggerService is LoggerService ls) ls.SuppressConsole = true;
            }
            catch (Exception ex)
            {
                // Critical failure during test initialization. 
                // Write to Error console so it appears in the test runner output.
                Console.Error.WriteLine($"FATAL: Test initialization failed: {ex.Message}");
                Console.Error.WriteLine(ex.StackTrace);
                throw; // rethrow to fail the test run immediately and visibly
            }
        }
    }

    public static class TestExtensions
    {
        public static Script TokenizeToScript(this Lexer lexer)
        {
            // Pass the source through: constructs that quote themselves back (data-quality rules)
            // report the text as written when it is available.
            return new Parser(lexer.Tokenize(), lexer.Source).Parse();
        }
    }
}
