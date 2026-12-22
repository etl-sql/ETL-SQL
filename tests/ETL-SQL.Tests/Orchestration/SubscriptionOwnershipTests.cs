using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Orchestrator.Execution;
using ETL_SQL.Orchestrator.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration;

/// <summary>A subscription is a job: it has an owner and a tenant, and only someone who may manage it can change it or its script.</summary>
[Trait("CompatBreak", "0.24")]
public sealed class SubscriptionOwnershipTests : IDisposable
{
    private const string Owner = "user:alice";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "etlsql-sub-" + Guid.NewGuid().ToString("N"));
    private readonly SQLiteJobHistoryStore _store;

    public SubscriptionOwnershipTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new SQLiteJobHistoryStore(Path.Combine(_dir, "jobs.db"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException ex) { Console.Error.WriteLine($"Temp cleanup skipped for {_dir}: {ex.Message}"); }
    }

    private static ExecutionIdentity Identity(string user, string? tenant, string[] roles, params string[] scopes) =>
        new() { EffectiveUser = user, RealUser = user, TenantId = tenant, IsAdmin = false, Roles = roles, Scopes = scopes };

    private static ExecutionIdentity Manager(string user, string? tenant = "tenant-one") => Identity(user, tenant, ["OrchestratorManager"]);

    /// <summary>May create jobs, but has no right to any job that exists.</summary>
    private static ExecutionIdentity Reader(string user) => Identity(user, "tenant-one", ["OrchestratorManager"], OrchestratorObjectAuthorizer.ScopeRead);

    private async Task RunAsync(ExecutionIdentity? identity, string sql, IJobHistoryStore? store = null, bool whatIf = false)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.SecurityService.ApprovedSafeZones.Add(_dir);
        evaluator.SessionRoot = _dir;
        evaluator.ExecutionIdentity = identity;
        evaluator.IsWhatIf = whatIf;
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);
        foreach (var statement in script.Statements)
        {
            IStatementHandler handler = statement is CreatePortalSubscriptionStatement
                ? new CreatePortalSubscriptionHandler(store ?? _store, NullLogger.Instance)
                : new AlterPortalSubscriptionHandler(store ?? _store, NullLogger.Instance);
            await handler.Execute(statement, evaluator);
        }
    }

    private static string Create(string name, string recipient = "ops@example.test") =>
        $"CREATE SUBSCRIPTION '{name}' FOR REPORT 'r/sales.rptsql' DELIVER TO '{recipient}' SCHEDULE 'DAILY' FORMAT PDF AT smtp_one;";

    private string[] Scripts() =>
        Directory.Exists(Path.Combine(_dir, "subscriptions")) ? Directory.GetFiles(Path.Combine(_dir, "subscriptions")) : [];

    private Task SeedAsync(string? tenant, string? owner) =>
        _store.SaveJobAsync(new JobDefinition("SUB-7:Sales", Path.Combine(_dir, "seed.etlsql"), 1, "DAY", null, null, null,
            DisplayName: "Sales", TenantId: tenant, CreatedBy: owner));

    private const string Alter = "ALTER SUBSCRIPTION 7 SET SCHEDULE = 'HOURLY';";

    [Fact]
    public async Task ANewSubscription_BelongsToItsAuthorAndTenant()
    {
        await RunAsync(Manager(Owner), Create("Sales"));
        var job = Assert.Single(await _store.GetAllJobsAsync());
        Assert.Equal((Owner, "tenant-one"), (job.CreatedBy, job.TenantId));
    }

    [Fact]
    public async Task APreview_SavesNoJobAndWritesNoScript()
    {
        await RunAsync(Manager(Owner), Create("Sales"), whatIf: true);
        Assert.Empty(await _store.GetAllJobsAsync());
        Assert.Empty(Scripts());

        await SeedAsync("tenant-one", Owner);
        var before = Assert.Single(await _store.GetAllJobsAsync());
        await RunAsync(Manager(Owner), Alter, whatIf: true);
        Assert.Equal(before, Assert.Single(await _store.GetAllJobsAsync()));

        // A preview still refuses what the real run would refuse.
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Reader("user:bob"), Alter, whatIf: true));
    }

    [Fact]
    public async Task WithoutPermission_NoJobAndNoFileAreWritten()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Identity(Owner, "tenant-one", []), Create("Sales")));
        Assert.Empty(await _store.GetAllJobsAsync());
        Assert.Empty(Scripts());
    }

    [Fact]
    public async Task SomeoneElsesSubscription_IsNotReplaced_AndNeitherIsItsScript()
    {
        await RunAsync(Manager(Owner), Create("Sales"));
        var before = Assert.Single(await _store.GetAllJobsAsync());
        var text = await File.ReadAllTextAsync(before.Script);

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Reader("user:bob"), Create("Sales", "bob@example.test")));
        Assert.Equal(before, Assert.Single(await _store.GetAllJobsAsync()));
        Assert.Equal(text, await File.ReadAllTextAsync(before.Script));
    }

    /// <summary>"a.b" and "a_b" used to share one script file, so the second author wrote what the first one's job ran.</summary>
    [Theory]
    [InlineData("a_b", "a.b", "tenant-one")]
    [InlineData("Sales", "Sales", "tenant-two")]
    public async Task TwoSubscriptions_NeverShareAScript(string first, string second, string secondTenant)
    {
        await RunAsync(Manager(Owner), Create(first));
        var mine = Assert.Single(await _store.GetAllJobsAsync());
        await RunAsync(Manager("user:bob", secondTenant), Create(second, "bob@example.test"));
        Assert.Equal(2, (await _store.GetAllJobsAsync()).Select(j => j.Script).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain("bob@example.test", await File.ReadAllTextAsync(mine.Script));
    }

    [Fact]
    public async Task TheOwner_CanCreateTheSameSubscriptionAgain()
    {
        await RunAsync(Manager(Owner), Create("Sales") + Create("Sales", "new@example.test"));
        var job = Assert.Single(await _store.GetAllJobsAsync());
        Assert.Contains("new@example.test", await File.ReadAllTextAsync(job.Script));
    }

    [Fact]
    public async Task AHostWithoutAJobStore_RefusesBeforeWritingAFile()
    {
        var store = (IJobHistoryStore)WorkerStoreRefusal.Create(typeof(IJobHistoryStore));
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(() => RunAsync(Manager(Owner), Create("Sales"), store));
        Assert.Empty(Scripts());
    }

    [Fact]
    public async Task Altering_KeepsOwnerTenantAndTheRestOfTheJob()
    {
        await SeedAsync("tenant-one", Owner);
        var before = Assert.Single(await _store.GetAllJobsAsync());
        await RunAsync(Manager(Owner), Alter);
        var after = Assert.Single(await _store.GetAllJobsAsync());
        Assert.Equal("HOUR", after.Unit);
        Assert.Equal(before with { Unit = "HOUR", ModifiedBy = Owner, Version = after.Version }, after);
    }

    [Theory]
    [InlineData("tenant-two", "user:bob")]
    [InlineData(null, null)]
    public async Task AnotherTenantsSubscription_IsNotFound(string? tenant, string? owner)
    {
        await SeedAsync(tenant, owner);
        var before = Assert.Single(await _store.GetAllJobsAsync());
        await RunAsync(Manager(Owner), Alter);
        Assert.Equal(before, Assert.Single(await _store.GetAllJobsAsync()));
    }

    [Fact]
    public async Task SomeoneElsesSubscription_IsNotAltered()
    {
        await SeedAsync("tenant-one", Owner);
        var before = Assert.Single(await _store.GetAllJobsAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Reader("user:bob"), Alter));
        Assert.Equal(before, Assert.Single(await _store.GetAllJobsAsync()));
    }

    /// <summary>A local run has no identity and keeps working as before.</summary>
    [Fact]
    public async Task ALocalRun_CanCreateAndAlter()
    {
        await RunAsync(null, Create("Sales"));
        Assert.Null(Assert.Single(await _store.GetAllJobsAsync()).CreatedBy);
        await SeedAsync(null, null);
        await RunAsync(null, Alter);
        Assert.Contains(await _store.GetAllJobsAsync(), j => j.Unit == "HOUR");
    }
}
