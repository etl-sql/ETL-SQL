using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Avro;
using ETL_SQL.Connectors.Directory;
using ETL_SQL.Connectors.Email;
using ETL_SQL.Connectors.Excel;
using ETL_SQL.Connectors.FlatFile;
using ETL_SQL.Connectors.Json;
using ETL_SQL.Connectors.MockDb;
using ETL_SQL.Connectors.Odbc;
using ETL_SQL.Connectors.Oracle;
using ETL_SQL.Connectors.Parquet;
using ETL_SQL.Connectors.Postgres;
using ETL_SQL.Connectors.Rest;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Connectors.SqlServer;
using ETL_SQL.Connectors.Xml;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;



namespace ETL_SQL.App
{
    public static class DependencyInjectionSetup
    {
        public static IServiceProvider BuildServiceProvider(Dictionary<string, string?>? configOverrides = null)
        {
            var effectiveOverrides = configOverrides == null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?>(configOverrides);

            if (IsTruthy(Environment.GetEnvironmentVariable("ETLSQL_TEST_ISOLATE_DEFAULT_ORCHESTRATOR_DB"))
                && !effectiveOverrides.ContainsKey("Orchestrator:DatabasePath")
                && !effectiveOverrides.ContainsKey("Orchestrator__DatabasePath")
                && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("Orchestrator:DatabasePath"))
                && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("Orchestrator__DatabasePath")))
            {
                var testDbRoot = Path.Combine(Path.GetTempPath(), "ETL-SQL.Tests", "orchestrator");
                Directory.CreateDirectory(testDbRoot);
                effectiveOverrides["Orchestrator:DatabasePath"] = Path.Combine(
                    testDbRoot,
                    $"etlsql-{Guid.NewGuid():N}.db");
            }

            var configuration = BuildConfiguration(
                AppDomain.CurrentDomain.BaseDirectory,
                effectiveOverrides,
                WorkerConfigurationBoundary.IsOrchestratorWorker());

            ETL_SQL.Core.Metadata.SnippetLibrary.Initialize(
                configuration["Snippets:UserSnippetsPath"]);

            var services = new ServiceCollection();

            services.AddSingleton<IConfiguration>(configuration);

            // ── Logging via LoggerService ──────────────────────────────────────
            var loggerService = new LoggerService();
            loggerService.InitializeAppLogger(configuration);

            services.AddSingleton<LoggerService>(loggerService);
            services.AddSingleton<ETL_SQL.Common.ILogger>(loggerService);
            services.AddSingleton<ETL_SQL.Common.ILoggerService>(loggerService);

            services.AddLogging(lb =>
            {
                lb.ClearProviders();
                lb.AddSerilog(dispose: false);
                lb.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Debug);
            });

            // ── Core Engine via Extension Method ───────────────────────────────
            services.AddEtlSqlEngine(configuration);

            if (Environment.GetEnvironmentVariable(ETL_SQL.Core.Governance.WorkerProtocol.SandboxWorkerState.RequiredVariable) == "1" &&
                Environment.GetEnvironmentVariable("ETLSQL_SANDBOX_IDENTITY_REQUIRED") == "1")
            {
                services.AddSingleton<SandboxStateSession>();
                services.AddSingleton<ETL_SQL.Core.Data.IAssignedJobState>(sp => sp.GetRequiredService<SandboxStateSession>().View);
            }

            // ── Overrides / Post-Initialization ───────────────────────────────
            // (If we need to force TestMode or other runtime flags on already registered services)

            return services.BuildServiceProvider();
        }

        /// <summary>
        /// The composition root of a protocol worker (this subsystem): the same services as
        /// <see cref="BuildServiceProvider"/>, built from the worker's one validated contract
        /// configuration and nothing else (no settings files, installer layers, installed secrets,
        /// environment variables or policy provider). The application file logger is <b>not</b>
        /// initialized here: it creates and purges log files, which is an effect, so the worker starts
        /// it only after it has reported <c>accepted</c> (<see cref="InitializeWorkerAppLogger"/>).
        /// </summary>
        internal static IServiceProvider BuildWorkerServiceProvider(IConfigurationRoot contractConfiguration,
            ETL_SQL.Core.Governance.WorkerProtocol.WorkerJobState? jobState = null)
        {
            ArgumentNullException.ThrowIfNull(contractConfiguration);
            if (!ETL_SQL.Common.WorkerConfiguration.WorkerContractConfiguration.IsContractRoot(contractConfiguration))
                throw new ArgumentException("A protocol worker is built only from a contract configuration.", nameof(contractConfiguration));

            ETL_SQL.Core.Metadata.SnippetLibrary.Initialize(
                contractConfiguration["Snippets:UserSnippetsPath"]);

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(contractConfiguration);

            var loggerService = new LoggerService();
            services.AddSingleton<LoggerService>(loggerService);
            services.AddSingleton<ETL_SQL.Common.ILogger>(loggerService);
            services.AddSingleton<ETL_SQL.Common.ILoggerService>(loggerService);
            services.AddLogging(lb =>
            {
                lb.ClearProviders();
                lb.AddSerilog(dispose: false);
                lb.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Debug);
            });

            services.AddEtlSqlEngine(contractConfiguration);
            // No orchestration store: refusals in its place, and the assignment's job state.
            WorkerStorelessServices.Apply(services, jobState);
            return services.BuildServiceProvider();
        }

        /// <summary>Starts a protocol worker's application file logger, after acceptance.</summary>
        internal static void InitializeWorkerAppLogger(IServiceProvider provider)
        {
            var configuration = provider.GetRequiredService<IConfiguration>();
            provider.GetRequiredService<LoggerService>().InitializeAppLogger(configuration);
        }

        /// <summary>
        /// The process configuration. An Orchestrator worker hides the service's privileged settings
        /// from every source (<see cref="WorkerConfigurationBoundary"/>); every other host is unchanged.
        /// </summary>
        internal static IConfigurationRoot BuildConfiguration(
            string baseDirectory,
            IReadOnlyDictionary<string, string?> overrides,
            bool orchestratorWorker)
        {
            var builder = new ConfigurationBuilder()
                .SetBasePath(baseDirectory)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
                .AddInstallerLayers(baseDirectory)
                .AddInstalledSecrets(baseDirectory)
                .AddEnvironmentVariables();
            if (overrides.Count > 0)
                builder.AddInMemoryCollection(overrides);
            builder.AddEnterprisePolicy();
            if (orchestratorWorker)
                builder.ExcludePrivilegedServiceSettings();
            return builder.Build();
        }

        private static bool IsTruthy(string? value) =>
            !string.IsNullOrWhiteSpace(value)
            && !string.Equals(value, "0", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
