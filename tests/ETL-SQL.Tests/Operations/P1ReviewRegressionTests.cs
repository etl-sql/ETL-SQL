using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Orchestrator;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Parser;
using ETL_SQL.Core.Quality;
using ETL_SQL.Core.Security;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Handlers;
using ETL_SQL.Orchestrator.Storage;
using ETL_SQL.Reporting;
using ETL_SQL.Reporting.Renderers;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace ETL_SQL.Tests.Operations;

public sealed class P1ReviewRegressionTests
{
    [Fact]
    public async Task SqliteJobHistoryStore_TenantDataQualityQueries_IsolateCollidingJobNames()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"etlsql_p1_4_{Guid.NewGuid():N}.db");
        try
        {
            var store = new SQLiteJobHistoryStore(dbPath);
            await store.InitializeAsync();

            var tenantB = TenantContext.FromVerifiedCredential("tenant-b");

            var jobA = new JobDefinition("shared_job", "SELECT 1;", 1, "HOUR", null, null, null, true, TenantId: "tenant-a");
            var jobB = new JobDefinition("shared_job", "SELECT 2;", 1, "HOUR", null, null, null, true, TenantId: "tenant-b");
            await store.SaveJobAsync(jobA);
            await store.SaveJobAsync(jobB);
            var savedA = await store.GetJobAsync("tenant-a", "shared_job");
            var savedB = await store.GetJobAsync("tenant-b", "shared_job");
            Assert.NotNull(savedA);
            Assert.NotNull(savedB);

            var runA = await store.LogJobStartAsync(savedA!.Id);
            await store.SaveJobDataQualityFailuresAsync(runA, new[]
            {
                new DataQualityRuleFailureMetric("secret_a_table", "ssn", "NOT_NULL", "FAIL", 5, "owner-a")
            });
            await store.LogJobEndAsync(runA, "Failed", "tenant-a secret error", 10);

            var runB = await store.LogJobStartAsync(savedB!.Id);
            await store.SaveJobDataQualityFailuresAsync(runB, new[]
            {
                new DataQualityRuleFailureMetric("public_b_table", "code", "NOT_NULL", "WARN", 2, "owner-b")
            });
            await store.LogJobEndAsync(runB, "Completed", null, 20);

            var failuresB = await store.GetDataQualityFailuresAsync(tenantB, 100);
            Assert.Single(failuresB);
            Assert.Equal("public_b_table", failuresB[0].TargetTable);
            Assert.Equal("tenant-b", failuresB[0].TenantId);
            Assert.Equal(savedB.Id, failuresB[0].JobId);

            var statusesB = await store.GetDataQualityStatusesAsync(tenantB, 100);
            Assert.Single(statusesB);
            Assert.Equal(runB.ToString(), statusesB[0].RunId);
            Assert.Equal("tenant-b", statusesB[0].TenantId);
            Assert.Equal(savedB.Id, statusesB[0].JobId);
        }
        finally
        {
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public async Task OrchestratorConnector_PortalHost_EnforcesEgressPolicy()
    {
        var sp = DependencyInjectionSetup.BuildServiceProvider();
        await using var eval = sp.GetRequiredService<Evaluator>();
        var connector = new OrchestratorConnector(NullLogger.Instance);

        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HOST"] = "https://orchestrator.example.com",
            ["PORTAL_HOST"] = "http://169.254.169.254/latest/meta-data",
            ["USER"] = "alice",
            ["PASSWORD"] = "secret"
        };

        Assert.ThrowsAny<Exception>(() =>
            connector.CreateDataSource(eval, "https://orchestrator.example.com", options));
    }

    [Fact]
    public async Task OrchestratorDataSource_ExportScript_RejectsSiblingPrefixTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"etlsql_p1_5_{Guid.NewGuid():N}");
        var exportDir = Path.Combine(tempRoot, "export");
        var siblingDir = Path.Combine(tempRoot, "export_evil");
        Directory.CreateDirectory(exportDir);
        try
        {
            var sp = DependencyInjectionSetup.BuildServiceProvider();
            await using var eval = sp.GetRequiredService<Evaluator>();
            eval.WorkingDirectory = tempRoot;

            var bundleFiles = new[]
            {
                new BundleFileInfo("demo", 1, "../export_evil/pwned.etlsql", "SELECT 1;", "sha256:abc", 9, "etlsql")
            };
            var json = JsonSerializer.Serialize(bundleFiles);

            using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
            using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5055/") };
            await using var ds = new OrchestratorDataSource(http, "test-key", NullLogger.Instance);

            var stmt = new ExportScriptStatement(
                new LiteralExpression("orch://demo@1/main.etlsql", TokenType.STRING_LITERAL),
                new LiteralExpression(exportDir, TokenType.STRING_LITERAL));

            await Assert.ThrowsAsync<ExecutionException>(() => ds.ExecuteAdminStatementAsync(stmt, eval));
            Assert.False(File.Exists(Path.Combine(siblingDir, "pwned.etlsql")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SpecializedNativeSvgRenderer_BlocksAttributeAndScriptInjectionInColors()
    {
        const string payload = "#111' onload='alert(1)'/><script>alert(1)</script><rect fill='#000";

        var renderer = new SpecializedNativeSvgRenderer();
        var treemap = new VisualManifest
        {
            Name = "tm",
            VisualType = "TREEMAP",
            Columns = ["label", "value", "color"],
            Rows = [["A", "10", payload]]
        };
        AssertSafeSvg(renderer.Render(treemap, null, embedInCard: false));

        var sunburst = new VisualManifest
        {
            Name = "sb",
            VisualType = "SUNBURST",
            Columns = ["path", "value", "color"],
            Rows = [["Root/Leaf", "10", payload]]
        };
        AssertSafeSvg(renderer.Render(sunburst, null, embedInCard: false));

        var sankey = new VisualManifest
        {
            Name = "sk",
            VisualType = "SANKEY",
            Columns = ["source", "target", "value", "node_color"],
            Rows = [["A", "B", "10", "red' onload='alert(1)"]]
        };
        AssertSafeSvg(renderer.Render(sankey, null, embedInCard: false));

        var matrix = new VisualManifest
        {
            Name = "mx",
            VisualType = "MATRIX",
            Columns = ["metric", "val"],
            Rows = [["Sales", "42"]],
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DATA_BAR"] = "ON",
                ["DATA_BAR_COLOR"] = payload
            }
        };
        AssertSafeSvg(renderer.Render(matrix, null, embedInCard: false));
    }

    [Fact]
    public async Task ReceiveFile_WithVerifyOn_PreservesExistingLocalFileOnChecksumMismatchAndCountsOperations()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"etlsql_p1_7_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var localFile = Path.Combine(tempDir, "existing.csv");
        await File.WriteAllTextAsync(localFile, "good-original-data");
        try
        {
            var sp = DependencyInjectionSetup.BuildServiceProvider();
            await using var eval = sp.GetRequiredService<Evaluator>();
            eval.WorkingDirectory = tempDir;

            var dsMock = new Mock<IDataSource>();
            var fsMock = dsMock.As<IRemoteFileSystem>();
            fsMock
                .Setup(r => r.DownloadFileAsync(It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
                .Returns((string _, string dest, bool _, CancellationToken ct) => File.WriteAllTextAsync(dest, "corrupted-short", ct));
            fsMock
                .Setup(r => r.GetFileVerificationInfoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RemoteFileVerificationInfo(9999, "deadbeef"));
            eval.Connections["rem"] = dsMock.Object;

            var escapedLocal = localFile.Replace("'", "''");
            var sql = $"RECEIVE FILE FROM '/remote/data.csv' TO '{escapedLocal}' AT rem WITH (OVERWRITE = ON, VERIFY = ON);";
            var tokens = new Lexer(sql).Tokenize();
            var script = new Parser(tokens, sql).Parse();
            var stmt = Assert.IsType<FileTransferStatement>(script.Statements.Single());

            var handler = new FileTransferStatementHandler(NullLogger.Instance);
            await Assert.ThrowsAsync<ExecutionException>(() => handler.Execute(stmt, eval));

            // Original local file must remain intact and no .part file left behind.
            Assert.Equal("good-original-data", await File.ReadAllTextAsync(localFile));
            Assert.Empty(Directory.GetFiles(tempDir, "*.part"));

            // Operation counter must have been incremented; setting limit to 1 blocks a 2nd transfer.
            eval.MaxFileOperations = 1;
            await Assert.ThrowsAsync<ETL_SQL.Services.SecurityException>(() => handler.Execute(stmt, eval));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void AssertSafeSvg(string? svg)
    {
        Assert.NotNull(svg);
        Assert.DoesNotContain("<script", svg!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onload=", svg!, StringComparison.OrdinalIgnoreCase);
        var doc = XDocument.Parse(svg!);
        Assert.NotNull(doc.Root);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
