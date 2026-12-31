using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Governance.WorkerProtocol;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Jobs;
using ETL_SQL.Orchestrator.Storage.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.Dispatch;

/// <summary>
/// Bundles read by a hosted worker: the worker's own services, the real channel, and the real parent operations and store.
/// </summary>
public class BundleServiceOperationTests
{
    private const string Mine = "tenant-one";
    private const string Theirs = "tenant-two";

    private static ExecutionIdentity Identity(string? tenant) =>
        new() { EffectiveUser = "user:alice", RealUser = "user:alice", TenantId = tenant, IsAdmin = false };

    private static Task<ServiceOperationSessionTests.Rig> StartAsync(ExecutionIdentity? identity, string? tenant = Mine) =>
        ServiceOperationSessionTests.Rig.StartAsync(null, tenant, env => BundleServiceOperations.For(env.Legacy, env.Legacy, identity));

    private static Task PublishAsync(ServiceOperationSessionTests.Rig rig, string? tenant, string name, params (string Path, string Text)[] files)
    {
        var request = new BundlePublishRequest(name, files[0].Path,
            files.Select(f => new BundlePublishFile(f.Path, f.Text, "sha256:" + f.Text.GetHashCode(), f.Text.Length, "application/etlsql")).ToList(),
            [new BundleDependencyInfo(name, 0, files[0].Path, "lib/a.etlsql")], "sha256:" + string.Concat(files.Select(f => f.Text.GetHashCode())), "MACHINE", null, "alice", null);
        return tenant is null ? rig.Env.Legacy.PublishBundleAsync(request, BundlePublishAuthority.Unchecked)
            : rig.Env.Legacy.PublishBundleAsync(TenantContext.FromVerifiedCredential(tenant), request, BundlePublishAuthority.Unchecked);
    }

    private static IServiceProvider Worker(ServiceOperationSessionTests.Rig rig)
    {
        var projection = WorkerConfigurationProjector.Project([], new WorkerAssignmentInput
        {
            Kind = WorkerAssignmentKind.HostJob,
            ParentValues = new Dictionary<string, string?> { ["Governance:Tools:RequireUseGrants"] = "false" },
            Restrictions = new Dictionary<string, WorkerSettingRestriction>(),
        }).GetProjectionOrThrow();
        var services = DependencyInjectionSetup.BuildWorkerServiceProvider(WorkerContractConfiguration.Build(projection));
        services.GetRequiredService<WorkerParentChannel>().Client = rig.Client;
        return services;
    }

    private static WorkerBundleStore Store(ServiceOperationSessionTests.Rig rig) => new(new WorkerParentChannel { Client = rig.Client });

    [Fact]
    public async Task RunScript_ReadsABundleThroughTheParent()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await PublishAsync(rig, Mine, "load", ("main.etlsql", "PRINT 'from main'; RUN SCRIPT 'lib/a.etlsql';"), ("lib/a.etlsql", "PRINT 'from lib';"));
        await PublishAsync(rig, Theirs, "load", ("main.etlsql", "PRINT 'not mine';"));

        var worker = Worker(rig).GetRequiredService<Evaluator>();
        // The worker's own idea of its tenant has no effect on what the parent reads.
        worker.ExecutionIdentity = Identity(Theirs);
        const string sql = "RUN SCRIPT 'orch://load/main.etlsql';";
        await worker.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse());

        var output = string.Join("\n", worker.Messages.Select(m => m.Message));
        Assert.Contains("from main", output);
        Assert.Contains("from lib", output);
        Assert.DoesNotContain("not mine", output);
    }

    [Fact]
    public async Task AnotherTenantsBundles_AreNotThere()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await PublishAsync(rig, Theirs, "secret", ("main.etlsql", "PRINT 1;"));
        await PublishAsync(rig, null, "unscoped", ("main.etlsql", "PRINT 1;"));
        var store = Store(rig);
        foreach (var name in new[] { "secret", "unscoped" })
        {
            Assert.Null(await store.GetLatestVersionAsync(name));
            Assert.Null(await store.GetVersionAsync(name, 1));
            Assert.Null(await store.GetFileAsync(name, 1, "main.etlsql"));
            Assert.Empty(await store.GetVersionsAsync(name));
            Assert.Empty(await store.GetFilesAsync(name, 1));
            Assert.Empty(await store.GetDependenciesAsync(name, 1));
        }
        Assert.Empty(await store.GetBundlesAsync());
    }

    /// <summary>A version published while the run is going does not change what the run reads.</summary>
    [Fact]
    public async Task TheLatestVersion_StaysTheSameForTheWholeRun()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await PublishAsync(rig, Mine, "load", ("main.etlsql", "PRINT 1;"));
        var store = Store(rig);
        Assert.Equal(1, (await store.GetLatestVersionAsync("load"))!.Version);
        await PublishAsync(rig, Mine, "load", ("main.etlsql", "PRINT 2;"));
        Assert.Equal(1, (await store.GetLatestVersionAsync("LOAD"))!.Version);
        Assert.Equal(2, (await store.GetVersionsAsync("load")).Count());
    }

    [Fact]
    public async Task EveryAnswer_IsWhatTheStoreHolds()
    {
        await using var rig = await StartAsync(Identity(null), tenant: null);
        // Larger than one piece, with characters that take several bytes across the cut.
        var large = string.Concat(Enumerable.Repeat("a\u20ac\U0001F600", BundleServiceContract.PieceBytes / 4));
        await PublishAsync(rig, null, "load", ("main.etlsql", "PRINT 1;"), ("empty.sql", ""), ("large.sql", large));
        var store = Store(rig);
        var held = rig.Env.Legacy;

        Assert.Equal(await held.GetVersionAsync("load", 1), await store.GetVersionAsync("load", 1));
        Assert.Equal(await held.GetBundlesAsync(), await store.GetBundlesAsync());
        Assert.Equal(await held.GetDependenciesAsync("load", 1), await store.GetDependenciesAsync("load", 1));
        Assert.Equal(await held.GetFilesAsync("load", 1), await store.GetFilesAsync("load", 1));
        foreach (var path in new[] { "main.etlsql", "empty.sql", "large.sql" })
            Assert.Equal(await held.GetFileAsync("load", 1, path), await store.GetFileAsync("load", 1, path));
        Assert.Null(await store.GetFileAsync("load", 1, "absent.sql"));
    }

    [Fact]
    public async Task ManyRows_ArriveInSeveralAnswers()
    {
        await using var rig = await StartAsync(Identity(Mine));
        var files = Enumerable.Range(0, BundleServiceContract.PageRows + 3).Select(i => ($"f{i:D4}.sql", $"-- {i}")).ToArray();
        await PublishAsync(rig, Mine, "many", files);
        Assert.Equal(files.Select(f => f.Item2), (await Store(rig).GetFilesAsync("many", 1)).OrderBy(f => f.VirtualPath).Select(f => f.Content));
    }

    [Fact]
    public async Task AFileOverTheLimit_IsRefusedWithTheReason()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await PublishAsync(rig, Mine, "big", ("main.sql", new string('a', BundleServiceContract.MaximumFileBytes + 1)));
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Store(rig).GetFileAsync("big", 1, "main.sql"));
        Assert.Contains("16 MB", error.Message);
    }

    [Theory]
    [InlineData(false, "SERVICE_IDENTITY_REQUIRED")]
    [InlineData(true, "SERVICE_IDENTITY_MISMATCH")]
    public async Task ARunWithoutAnIdentityOfItsOwnTenant_ReadsNothing(bool hasIdentity, string code)
    {
        await using var rig = await StartAsync(hasIdentity ? Identity(Theirs) : null);
        await PublishAsync(rig, Theirs, "load", ("main.etlsql", "PRINT 1;"));
        Assert.Contains(code, (await Assert.ThrowsAnyAsync<ExecutionException>(() => Store(rig).GetLatestVersionAsync("load"))).Message);
        Assert.Contains(code, (await Assert.ThrowsAnyAsync<ExecutionException>(() => Store(rig).GetBundlesAsync())).Message);
        Assert.Contains(code, (await Assert.ThrowsAnyAsync<ExecutionException>(() => Store(rig).GetFileAsync("load", 1, "main.etlsql"))).Message);
    }

    [Theory]
    [InlineData(BundleServiceContract.Latest, """{"bundle":"load","tenant":"tenant-two"}""")]
    [InlineData(BundleServiceContract.Latest, """{"bundle":null}""")]
    [InlineData(BundleServiceContract.File, """{"bundle":"load","version":1,"path":"main.etlsql","offset":-1}""")]
    [InlineData(BundleServiceContract.File, """{"bundle":"load","version":1,"path":"main.etlsql","offset":99}""")]
    [InlineData(BundleServiceContract.Files, """{"bundle":"load","version":1,"skip":-1}""")]
    [InlineData(BundleServiceContract.Files, """{"bundle":"load","version":null,"skip":0}""")]
    [InlineData(BundleServiceContract.Versions, """{"bundle":null,"version":null,"skip":0}""")]
    public async Task ARequestThatIsNotExactlyOne_IsRefused(string operation, string arguments)
    {
        await using var rig = await StartAsync(Identity(Mine));
        await PublishAsync(rig, Mine, "load", ("main.etlsql", "PRINT 1;"));
        var reply = await rig.CallAsync(operation, arguments);
        Assert.Equal((WorkerServiceStatus.Failed, BundleServiceContract.RequestInvalid), (reply.Status, reply.Code));
    }

    [Fact]
    public async Task ScriptText_IsNotKeptInTheOperationRecord()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await PublishAsync(rig, Mine, "load", ("main.etlsql", "PRINT 'SYNTH_SEC_MARKER_001';"));
        Assert.Contains("SYNTH_SEC_MARKER_001", (await Store(rig).GetFileAsync("load", 1, "main.etlsql"))!.Content);
        Assert.Equal(1, await rig.RowsAsync());
        Assert.Null(await rig.Env.ScalarAsync("SELECT result FROM dispatch_service_operations;"));
    }

    /// <summary>A file that changed between two pieces, or lost one, is not run in part.</summary>
    [Theory]
    [InlineData("PRINT 2;", 8)]
    [InlineData("PRINT", 5)]
    [InlineData("PRINT", 8)]
    public async Task AFileThatArrivesDifferently_IsNotUsed(string sent, int length)
    {
        var piece = new BundleFilePiece(new BundleFileInfo("load", 1, "main.etlsql", "", "h", 8, "t"), length,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("PRINT 1;"))), Encoding.UTF8.GetBytes(sent));
        var end = piece with { Piece = [] };
        var calls = 0;
        var answers = new ServiceOperationSessionTests.Operation(BundleServiceContract.File, (_, _, _) => Task.FromResult(
            ServiceOperationAnswer.Succeeded(WorkerServiceJson.Write(new BundleFileAnswer(calls++ == 0 ? piece : end)).GetRawText())), keepsResult: false);
        await using var rig = await ServiceOperationSessionTests.Rig.StartAsync(null, answers);
        var error = await Assert.ThrowsAnyAsync<ExecutionException>(() => Store(rig).GetFileAsync("load", 1, "main.etlsql"));
        Assert.Contains("did not arrive completely", error.Message);
    }

    [Fact]
    public async Task AWorker_CannotPublish()
    {
        await using var rig = await StartAsync(Identity(Mine));
        await Assert.ThrowsAsync<WorkerStoreUnavailableException>(async () => await Store(rig).PublishBundleAsync(
            new BundlePublishRequest("b", "m", [], [], "h", "MACHINE", null, null, null), BundlePublishAuthority.Unchecked));
    }
}
