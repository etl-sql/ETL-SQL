using System;
using System.CommandLine;
using System.CommandLine.Invocation;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Orchestrator.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace ETL_SQL
{
    /// <summary>
    /// Entry point for the ETL-SQL Console Application.
    /// Handles dependency injection setup, background scheduling, and CLI command orchestration.
    /// </summary>
    public class Program
    {
        /// <summary>Gets or sets the singleton service provider for the application.</summary>
        public static IServiceProvider ServiceProvider { get; set; } = null!;

        internal enum WorkerModeSelection
        {
            Ordinary,
            Worker,
            Refused,
        }

        /// <summary>
        /// <c>worker</c> alone selects the protocol worker. <c>worker</c> with anything after it, or the
        /// v2 protocol marker with any command line other than exactly <c>worker</c>, refuses (Q-A3).
        /// The legacy worker marker is not consulted: it still governs the v1 modes (policy).
        /// </summary>
        internal static WorkerModeSelection SelectWorkerMode(string[] args, string? protocolMarker)
        {
            var isWorkerCommand = args.Length > 0 && string.Equals(args[0],
                ETL_SQL.Core.Governance.WorkerProtocol.WorkerProtocolConstants.WorkerCommand, StringComparison.Ordinal);
            if (isWorkerCommand)
                return args.Length == 1 ? WorkerModeSelection.Worker : WorkerModeSelection.Refused;
            return protocolMarker is null ? WorkerModeSelection.Ordinary : WorkerModeSelection.Refused;
        }

        /// <summary>The main entry point for the application.</summary>
        /// <param name="args">The command-line arguments.</param>
        /// <returns>Exit code (0 for success, non-zero for failure).</returns>
        static async Task<int> Main(string[] args)
        {
            // Protocol worker (this subsystem): selected before encoding, outbox, policy, logging or DI,
            // and never returns to ordinary startup. A v2-marked launch with any other command line
            // refuses, so it cannot fall back to loading this host's configuration.
            var workerSelection = SelectWorkerMode(args, Environment.GetEnvironmentVariable(
                ETL_SQL.Core.Governance.WorkerProtocol.WorkerProtocolConstants.ProtocolMarkerEnvironmentName));
            if (workerSelection == WorkerModeSelection.Worker)
                return await WorkerEntryPoint.RunAsync();
            if (workerSelection == WorkerModeSelection.Refused)
            {
                await Console.Error.WriteLineAsync(
                    ETL_SQL.Core.Governance.WorkerProtocol.WorkerProtocolConstants.DowngradeRefusedMessage);
                return WorkerEntryPoint.ExitRejected;
            }

            // Ensure consistent encoding for IDE communication
            Console.InputEncoding = System.Text.Encoding.UTF8;
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            try
            {
                // Before anything creates a file: a sandbox worker's session state must stay
                // removable by the orchestrator that mounted it.
                SandboxProcessUmask.ApplyToProcess();
                ETL_SQL.Core.Governance.SecurityEventRuntime.ConfigureLocalOutboxFactory(
                    new ETL_SQL.Core.Governance.SqliteSecurityEventOutboxFactory());
                if (args.Length == 0 || !string.Equals(args[0], "enterprise", StringComparison.OrdinalIgnoreCase))
                    await ETL_SQL.Core.Governance.EnterprisePolicyRuntime.InitializeFromMachineAsync();

                var isHelpOnly = args.Any(a => a is "--help" or "-h" or "-?");
                if (isHelpOnly && args.Length > 1)
                {
                    var helpCommand = CliOrchestrator.BuildRootCommand(_ => Task.FromResult(0));
                    var parseResult = helpCommand.Parse(args, CliOrchestrator.CreateParserConfiguration());
                    return await parseResult.InvokeAsync(new InvocationConfiguration(), default);
                }

                // Startup steps for an IDE or someone tracing a slow start; noise to everyone else.
                var isVerbose = args.Any(a => a is "--verbose" or "-v");
                if (isVerbose)
                    await Console.Error.WriteLineAsync("[PROC_START] ETL-SQL Engine process identified.");

                ServiceProvider = await Task.Run(() => DependencyInjectionSetup.BuildServiceProvider());
                if (isVerbose)
                    await Console.Error.WriteLineAsync("[DI_READY] Dependency injection logic completed.");

                // Internal measurement surface for scripts/Measure-LeanWorkerProfile.ps1. It runs
                // after the real composition root so loaded-assembly and working-set evidence is
                // representative, but it is intentionally absent from the public command tree.
                if (args.Length == 1 && string.Equals(args[0], "profile-probe", StringComparison.Ordinal))
                {
                    _ = ServiceProvider.GetRequiredService<ETL_SQL.Engine.Evaluator>();
                    var process = Process.GetCurrentProcess();
                    process.Refresh();
                    var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                        .Select(assembly => assembly.GetName().Name)
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .Order(StringComparer.Ordinal)
                        .ToArray();
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        profile = "unified-cli",
                        workingSetBytes = process.WorkingSet64,
                        peakWorkingSetBytes = process.PeakWorkingSet64,
                        loadedAssemblyCount = assemblies.Length,
                        loadedAssemblies = assemblies
                    }));
                    return 0;
                }

                if (args.Length > 0 && string.Equals(args[0], "runner", StringComparison.OrdinalIgnoreCase))
                {
                    if (ETL_SQL.Core.Governance.LegacyWorkerRetirementGate.IsRetired())
                    {
                        await Console.Error.WriteLineAsync(ETL_SQL.Core.Governance.LegacyWorkerRetirementGate.RefusalCode);
                        return ETL_SQL.Core.Governance.LegacyWorkerRetirementGate.RefusalExitCode;
                    }
                    return await WarmJobRunner.RunAsync(ServiceProvider);
                }

                // Start scheduler only for interactive/daemon modes, not for one-shot script execution
                bool isOneShot = args.Length > 0 && (args[0] == "run" || args[0] == "--run" || args[0] == "runner" || args[0] == "doctor" || args[0] == "purge" || args[0] == "admin" || args[0] == "init" || args[0] == "skill" || args[0] == "enterprise" || args[0] is "--version" or "--help" or "-h" or "-?");
                if (!isOneShot)
                {
                    // Starting it loads the security settings, which say so on standard output.
                    var console = ServiceProvider.GetRequiredService<ILogger>() as LoggerService;
                    if (console is not null) console.ProblemsToStandardError = !isVerbose;
                    try
                    {
                        var scheduler = ServiceProvider.GetRequiredService<SchedulerService>();
                        scheduler.Start();
                        if (isVerbose)
                            await Console.Error.WriteLineAsync("[SCHEDULER_START] Background scheduler is active.");
                        AppDomain.CurrentDomain.ProcessExit += (s, e) => scheduler.Stop();
                    }
                    catch (Exception schedEx)
                    {
                        var safeMessage = ETL_SQL.Core.Common.SecretRedactor.Redact(schedEx.Message);
                        await Console.Error.WriteLineAsync($"[SCHEDULER_WARN] Background scheduler failed to start. Scheduled jobs will not run in this session. Error: {safeMessage}");
                    }
                    finally
                    {
                        if (console is not null) console.ProblemsToStandardError = false;
                    }
                }

                if (args.Length == 0 || (args.Length == 1 && (args[0] == "--help" || args[0] == "-h" || args[0] == "-?")))
                {
                    CliOrchestrator.ShowAdvancedHelp();
                    return 0;
                }

                var rootCommand = CliOrchestrator.BuildRootCommand(async (ctx) =>
                {
                    return await EngineRunner.Run(ctx);
                });

                var rootParseResult = rootCommand.Parse(args, CliOrchestrator.CreateParserConfiguration());
                return await rootParseResult.InvokeAsync(new InvocationConfiguration(), default);
            }
            catch (Exception ex)
            {
                // Ensure any fatal startup error is visible to the IDE even before JSON protocol starts
                var safeException = ETL_SQL.Core.Common.SecretRedactor.RedactException(ex);
                await Console.Error.WriteLineAsync($"[FATAL_STARTUP_ERROR] {safeException?.Message}");
                await Console.Error.WriteLineAsync(safeException?.ToString());
                return 1;
            }
        }
    }
}
