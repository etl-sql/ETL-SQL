using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ETL_SQL.Common;
using ETL_SQL.Connectors;
using ETL_SQL.Connectors.Avro;
using ETL_SQL.Connectors.Directory;
using ETL_SQL.Connectors.Email;
using ETL_SQL.Connectors.Excel;
using ETL_SQL.Connectors.FlatFile;
using ETL_SQL.Connectors.Json;
using ETL_SQL.Connectors.MockDb;
using ETL_SQL.Connectors.Oracle;
using ETL_SQL.Connectors.Parquet;
using ETL_SQL.Connectors.Postgres;
using ETL_SQL.Connectors.SqlServer;
using ETL_SQL.Connectors.Xml;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Engine.Services;
using ETL_SQL.Orchestrator.Channels;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Scheduling;
using ETL_SQL.Orchestrator.Service;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

#if WINDOWS
// Running as a Windows Service, the working directory defaults to System32, which sends relative
// paths (Serilog file logs, SQLite job store) there. Anchor it to the executable folder before the
// configured logger opens its file sink so all logs land in the install folder.
if (Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
{
    System.IO.Directory.SetCurrentDirectory(System.AppContext.BaseDirectory);
}
#endif

// Before configuration is available, emit sanitized startup diagnostics to the console.
using var bootstrapLogger = new LoggerService();
LoggerService? operationalLogger = null;

try
{
    bootstrapLogger.Info("ETL-SQL Orchestrator Service starting up.");

    ETL_SQL.Core.Governance.SecurityEventRuntime.ConfigureLocalOutboxFactory(
        new ETL_SQL.Core.Governance.SqliteSecurityEventOutboxFactory());
    await ETL_SQL.Core.Governance.EnterprisePolicyRuntime.InitializeFromMachineAsync();
    var restrictedInstalledService = false;
    if (OperatingSystem.IsWindows())
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        var serviceSid = new SecurityIdentifier(WellKnownSidType.ServiceSid, null);
        restrictedInstalledService = principal.IsInRole(serviceSid)
            && !identity.IsSystem
            && !principal.IsInRole(WindowsBuiltInRole.Administrator)
            && InstallerRegistry.MatchingInstallFolder(
                WindowsInstallerRegistry.Instance.ReadInstallValues(), AppContext.BaseDirectory) is not null;

        // The restricted host receives its own credentials. Bootstrap manages a shared file
        // that also contains Portal credentials and is writable only by SYSTEM and administrators.
        if (!restrictedInstalledService)
            InstalledConfigurationBootstrap.Ensure(AppContext.BaseDirectory);
    }
    var builder = WebApplication.CreateBuilder(args);

    // ── Windows Service / systemd integration ────────────────────────────
#if WINDOWS
    builder.Host.UseWindowsService(opts => opts.ServiceName = "ETL-SQL Orchestrator");
#else
    builder.Host.UseSystemd();
#endif

    // ── Configuration ────────────────────────────────────────────────────
    builder.Configuration
        .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
        .AddInstallerLayers(AppDomain.CurrentDomain.BaseDirectory)
        .AddInstalledSecrets(AppDomain.CurrentDomain.BaseDirectory)
        .AddEnvironmentVariables()
        .AddSecureConfiguration()
        .AddEnterprisePolicy();

    var cfg = builder.Configuration;
    if (restrictedInstalledService && OrchestratorStartup.IsKeyless(cfg))
        throw new InvalidOperationException("A restricted installed Orchestrator service requires a separately provisioned Orchestrator API key.");

    // ── Engine services (centralized in Orchestrator extension) ─────────
    // Query values never reach a log, whatever their classification or the configured level.
    RequestQueryCapture.Register(builder.Services);
    builder.Services.AddSingleton<LoggerService>(services =>
    {
        var logger = new LoggerService { RequestQuery = () => RequestQueryCapture.Current };
        logger.InitializeAppLogger(services.GetRequiredService<IConfiguration>(), "logs/orchestrator");
        operationalLogger = logger;
        return logger;
    });
    builder.Services.AddSingleton<ETL_SQL.Common.ILogger>(services => services.GetRequiredService<LoggerService>());
    builder.Services.AddSingleton<ETL_SQL.Common.ILoggerService>(services => services.GetRequiredService<LoggerService>());
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton<ILoggerProvider, ApplicationLoggerProvider>();
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddRequestQueryLogProtection(() => RequestQueryCapture.Current);

    var requireToolUseGrants = OrchestratorAuthorizationMode.RequiresFederatedIdentity(cfg);
    builder.Services.AddEtlSqlEngine(cfg, requireToolUseGrants);
    builder.Services.AddSingleton<ETL_SQL.Engine.Services.IPasswordPromptProvider>(
        ETL_SQL.Engine.Services.NonInteractivePasswordPromptProvider.Instance);
    if (requireToolUseGrants && !string.IsNullOrWhiteSpace(cfg[$"{ScheduledToolPrincipalRequest.ConfigurationSection}:PortalUrl"]))
    {
        builder.Services.AddHttpClient("scheduled-tool-principal", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => PolicyBoundHttp.CreateHandler());
        builder.Services.AddSingleton<IScheduledToolPrincipalLookup>(services =>
            new PortalScheduledToolPrincipalLookup(
                services.GetRequiredService<System.Net.Http.IHttpClientFactory>().CreateClient("scheduled-tool-principal"),
                cfg, services.GetRequiredService<ILogger<PortalScheduledToolPrincipalLookup>>()));
    }
    builder.Services.AddSandboxAdmissionHosting(cfg);
    builder.Services.AddHardenedSandboxExecution(cfg);
    builder.Services.AddSingleton<OrchestratorObjectAuthorizationService>();
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<IOrchestratorReadinessProbe, JobStoreReadinessProbe>();
    builder.Services.AddSingleton<IOrchestratorObjectAuthorizer>(sp =>
        sp.GetRequiredService<OrchestratorObjectAuthorizationService>());

    // Phase 7: choose execution strategy via config
    // "Jobs:UseProcessSpawning": true  → spawn ETL-SQL.exe run as child processes (production)
    // "Jobs:UseProcessSpawning": false → run in-process via ScriptExecutorAdapter (dev / fallback)
    builder.Services.Configure<ETL_SQL.Orchestrator.Execution.ProcessJobExecutorOptions>(
        cfg.GetSection("Jobs"));
    builder.Services.Configure<ETL_SQL.Orchestrator.Storage.Dispatch.ColdCutoverOptions>(
        cfg.GetSection(ETL_SQL.Orchestrator.Storage.Dispatch.ColdCutoverOptions.SectionPath));
    if (requireToolUseGrants)
    {
        builder.Services.PostConfigure<ETL_SQL.Orchestrator.Execution.ProcessJobExecutorOptions>(
            options => options.RequireToolUseGrants = true);
    }

    if (restrictedInstalledService)
    {
        var logDirectory = cfg["Logging:AppLog:Directory"] ?? "logs/orchestrator";
        builder.Services.AddSingleton(services => new ChildProcessTracker(
            services.GetRequiredService<ILogger<ChildProcessTracker>>(),
            Path.Combine(logDirectory, "child-pids.json")));
    }

    // Chosen when resolved, from the bound options, so every configuration source (including ones
    // applied after this point) decides it. In-process runs are further limited to a declared
    // trusted host by the adapter itself.
    builder.Services.AddTransient<ETL_SQL.Orchestrator.Execution.ProcessJobExecutor>();
    builder.Services.AddTransient<ScriptExecutorAdapter>();
    builder.Services.AddTransient<IScriptExecutor>(services =>
        services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ETL_SQL.Orchestrator.Execution.ProcessJobExecutorOptions>>().Value.UseProcessSpawning
            ? services.GetRequiredService<ETL_SQL.Orchestrator.Execution.ProcessJobExecutor>()
            : services.GetRequiredService<ScriptExecutorAdapter>());

    // Hosted service (starts/stops SchedulerService with the host)
    builder.Services.AddHostedService<OrchestratorHostedService>();

    // Cluster node heartbeat (P1.7): register this daemon in the shared node registry.
    builder.Services.AddNodeHeartbeat("Orchestrator");

    builder.WebHost.ConfigureKestrel(options =>
    {
        var kestrelSection = builder.Configuration.GetSection("Kestrel");
        if (kestrelSection.Exists())
        {
            options.Configure(kestrelSection);
        }
    });

    var app = builder.Build();
    var useProcessSpawning = app.Services
        .GetRequiredService<Microsoft.Extensions.Options.IOptions<ETL_SQL.Orchestrator.Execution.ProcessJobExecutorOptions>>().Value.UseProcessSpawning;
    app.Logger.LogInformation("Job execution mode: {Mode}", useProcessSpawning ? "process spawning" : "in-process");
    if (!useProcessSpawning)
    {
        var hostPartition = string.IsNullOrWhiteSpace(cfg["Orchestrator:TenantId"]) ? "_unscoped" : cfg["Orchestrator:TenantId"]!;
        var trustDomain = ETL_SQL.Orchestrator.Governance.CredentialAdmission.TrustDomain.Evaluate(cfg, hostPartition, DateTimeOffset.UtcNow);
        if (!trustDomain.IsSingleTrusted)
        {
            app.Logger.LogWarning(
                "Jobs run inside the service process, but this host is not a declared trusted domain ({Reason}); every job will be refused. " +
                "Set Jobs:UseProcessSpawning=true, or declare Execution:TrustDomain=SingleTrusted with a custodian, scope and expiry.",
                trustDomain.Reason);
        }
    }

    // ── Security guard: never serve the ad-hoc job API unauthenticated on a ──
    //    network-reachable address. Fails fast when no API key is configured
    //    and the service is bound to a non-loopback endpoint.
    OrchestratorStartup.ValidateApiKeyBinding(cfg);
    if (OrchestratorStartup.IsKeyless(cfg))
    {
        // Keyless means loopback-only and unauthenticated; refuse any other Host so a DNS-rebinding
        // page in a local browser cannot reach the job API.
        app.Use(async (context, next) =>
        {
            if (!OrchestratorStartup.IsLoopbackHost(context.Request.Host.Host))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await next();
        });
    }

    // ── Authorization mode, said out loud ────────────────────────────────
    //    Legacy mode is a supported Solo configuration and not a startup failure, but it is normally
    //    inferred from the bind address rather than chosen, so a shared deployment can land in it
    //    without anyone deciding to. Reported either way; warned about when the deployment does not
    //    look Solo.
    var authorizationMode = OrchestratorAuthorizationMode.Resolve(cfg);
    if (authorizationMode.RequiresOperatorAttention)
        app.Logger.LogWarning("{AuthorizationMode}", authorizationMode.Describe());
    else
        app.Logger.LogInformation("{AuthorizationMode}", authorizationMode.Describe());

    // ── Orphan PID cleanup on startup ────────────────────────────────────
    var tracker = app.Services.GetRequiredService<ETL_SQL.Orchestrator.Execution.ChildProcessTracker>();
    tracker.CleanupOrphans();

    app.Use(async (context, next) =>
    {
        var correlationId = context.TraceIdentifier;
        var traceId = Activity.Current?.TraceId.ToString();
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.TryAdd("X-Correlation-ID", correlationId);
            return Task.CompletedTask;
        });

        using (app.Logger.BeginScope(new Dictionary<string, object?>
        {
            [ETL_SQL.Core.Observability.ObservabilityConventions.Tags.CorrelationId] = correlationId,
            ["trace_id"] = traceId
        }))
        {
            await next();
        }
    });

    // ── Callers of another tenant ────────────────────────────────────────
    //    Refused here for every endpoint. An endpoint that only asks for the request's tenant would
    //    otherwise get none, and answer with the objects that have no tenant.
    app.Use(async (context, next) =>
    {
        if (JobApiEndpoints.IsCallerOfAnotherTenant(context, context.RequestServices.GetRequiredService<IConfiguration>()))
        {
            app.Logger.LogWarning("Refused a caller of another tenant. This Orchestrator belongs to the tenant in Orchestrator:TenantId.");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { Error = "This Orchestrator belongs to another tenant." });
            return;
        }
        await next();
    });

    // ── HTTP API endpoints ───────────────────────────────────────────────
    app.MapJobApi();
    app.MapDispatchCutoverApi();

    await app.RunAsync();
    return 0;
}
catch (Exception ex) when (ex is not OperationCanceledException && ex is not HostAbortedException)
{
    (operationalLogger ?? bootstrapLogger).Error("ETL-SQL Orchestrator Service terminated unexpectedly.", ex);
    return 1;
}
