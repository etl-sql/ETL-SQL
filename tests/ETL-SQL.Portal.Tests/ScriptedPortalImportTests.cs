using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Portal;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Portal.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// P1.9 deterministic import: replaying the bootstrap admin statements through the PORTAL
/// connector is idempotent (create-or-skip — safe to rerun), fails closed on a missing reference
/// or unsubstituted secret placeholder before any mutation, and offers a read-only validating
/// dry-run under <c>SET WHAT_IF ON</c>. Driven against the in-memory portal via the connector's
/// injectable-HttpClient constructor.
/// </summary>
[Trait("Category", "Portal")]
public sealed class ScriptedPortalImportTests
{
    /// <summary>Resolves string-literal secret expressions so the connector can read placeholders.</summary>
    private sealed class LiteralEvalContext : SystemExecutionContext
    {
        public override ValueTask<object?> EvaluateValue(Expression? expr, Row context, bool decryptSensitive = false) =>
            new(expr is LiteralExpression lit ? lit.Value : null);
    }

    private static LiteralExpression Secret(string value) =>
        new(value, ETL_SQL.Core.Parser.TokenType.STRING);

    /// <summary>Changes the seeded admin password, then builds a connector authenticated as admin
    /// over the factory's in-memory server.</summary>
    private static async Task<PortalDataSource> ConnectAsAdminAsync(PortalWebFactory factory)
    {
        using var setup = factory.CreateClient();
        var login = await setup.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = "Admin@12345!" });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonObject>())!["token"]!.GetValue<string>();
        var change = new HttpRequestMessage(HttpMethod.Post, "/api/auth/change-password")
        {
            Content = JsonContent.Create(new { currentPassword = "Admin@12345!", newPassword = "Admin@Tests99!" })
        };
        change.Headers.Authorization = new("Bearer", token);
        (await setup.SendAsync(change)).EnsureSuccessStatusCode();

        var http = factory.CreateClient();
        return new PortalDataSource(http, "admin", "Admin@Tests99!",
            SystemExecutionContext.Instance.Logger);
    }

    /// <summary>Answers as the engine does for a protected variable: a mask unless a credential is asked for.</summary>
    private sealed class ProtectedEvalContext : SystemExecutionContext
    {
        public override ValueTask<object?> EvaluateValue(Expression? expr, Row context, bool decryptSensitive = false) =>
            new(expr is not LiteralExpression lit ? null
                : decryptSensitive ? lit.Value : ETL_SQL.Core.Data.ProtectedValue.Protect(lit.Value));
    }

    [Fact]
    public async Task AProtectedPassword_IsStoredOnlyAsAHash_AndSignsIn()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var context = new ProtectedEvalContext();
        var user = $"user_{Guid.NewGuid().ToString("N")[..8]}";
        const string first = "Synthetic@12345!", second = "Synthetic@67890!";

        await connector.ExecuteAdminStatementAsync(
            new CreatePortalUserStatement(user, $"{user}@test.local", Secret(first), "Viewer", null, null, null), context);
        await AssertPassword(first);
        await connector.ExecuteAdminStatementAsync(new AlterPortalUserStatement(user, null, null, null, Secret(second)), context);
        await AssertPassword(second);

        async Task AssertPassword(string password)
        {
            using var http = factory.CreateClient();
            (await http.PostAsJsonAsync("/api/auth/login", new { username = user, password })).EnsureSuccessStatusCode();
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
            var stored = await db.Users.AsNoTracking().SingleAsync(u => u.UserName == user);
            Assert.False(string.IsNullOrEmpty(stored.PasswordHash));
            Assert.DoesNotContain(password, System.Text.Json.JsonSerializer.Serialize(stored));
            Assert.DoesNotContain(password, System.Text.Json.JsonSerializer.Serialize(await db.AuditLogs.AsNoTracking().ToListAsync()));
        }
    }

    [Fact]
    public async Task Replay_IsIdempotent_CreateOrSkip()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var ctx = new LiteralEvalContext();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var statements = new Statement[]
        {
            new CreatePortalGroupStatement($"grp_{suffix}", "Import group", null, null),
            new CreatePortalUserStatement($"user_{suffix}", $"user_{suffix}@test.local",
                Secret("Imported@12345!"), "Publisher", null, null, null),
            new AddUserToPortalGroupStatement($"user_{suffix}", $"grp_{suffix}"),
            new CreatePortalFolderStatement($"/folder_{suffix}"),
            new GrantPortalPermissionStatement($"/folder_{suffix}", $"grp_{suffix}",
                PortalFolderPermission.Read),
        };

        // Two full passes: the second must skip every existing object without error.
        foreach (var _ in Enumerable.Range(0, 2))
            foreach (var stmt in statements)
                await connector.ExecuteAdminStatementAsync(stmt, ctx);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        Assert.Equal(1, await db.Groups.CountAsync(g => g.Name == $"grp_{suffix}"));
        Assert.Equal(1, await db.Users.CountAsync(u => u.UserName == $"user_{suffix}"));
        Assert.Equal(1, await db.Folders.CountAsync(f => f.Path == $"/folder_{suffix}"));
        var group = await db.Groups.SingleAsync(g => g.Name == $"grp_{suffix}");
        var user = await db.Users.SingleAsync(u => u.UserName == $"user_{suffix}");
        Assert.Equal(1, await db.UserGroups.CountAsync(ug => ug.GroupId == group.Id && ug.UserId == user.Id));
        var folder = await db.Folders.SingleAsync(f => f.Path == $"/folder_{suffix}");
        Assert.Equal(1, await db.FolderAcls.CountAsync(a => a.FolderId == folder.Id && a.GroupId == group.Id));
    }

    [Fact]
    public async Task DryRun_ReportsPlan_WithoutMutating()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var ctx = new LiteralEvalContext { IsWhatIf = true };
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var create = new CreatePortalGroupStatement($"plan_{suffix}", null, null, null);

        var plan = await connector.PlanAdminStatementAsync(create, ctx);
        Assert.Contains("would create group", plan);

        // Dry-run must not have created anything.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
            Assert.False(await db.Groups.AnyAsync(g => g.Name == $"plan_{suffix}"));
        }

        // After a real create, the plan reports a skip.
        await connector.ExecuteAdminStatementAsync(create, new LiteralEvalContext());
        var plan2 = await connector.PlanAdminStatementAsync(create, ctx);
        Assert.Contains("already exists", plan2);
    }

    [Fact]
    public async Task MissingSecret_FailsClosed_BeforeMutation()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var ctx = new LiteralEvalContext();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var stmt = new CreatePortalUserStatement($"nosecret_{suffix}", $"nosecret_{suffix}@test.local",
            Secret("${PORTAL_USER_NOSECRET_PASSWORD}"), "Viewer", null, null, null);

        var ex = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(
            () => connector.ExecuteAdminStatementAsync(stmt, ctx));
        Assert.Contains("Required secret", ex.Message);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        Assert.False(await db.Users.AnyAsync(u => u.UserName == $"nosecret_{suffix}"));
    }

    [Fact]
    public async Task UnresolvedSecretReferencePassword_FailsClosed_AndIsNeverStoredAsThePassword()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // Policy-compliant on purpose: the Portal would accept it, and the account's password would
        // be the reference text anyone reading the script can see.
        var stmt = new CreatePortalUserStatement($"ref_{suffix}", $"ref_{suffix}@test.local",
            Secret("SECRET:Imported-Password-1"), "Viewer", null, null, null);

        var ex = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(
            () => connector.ExecuteAdminStatementAsync(stmt, new LiteralEvalContext()));
        Assert.Contains("was not resolved", ex.Message);
        await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(
            () => connector.PlanAdminStatementAsync(stmt, new LiteralEvalContext { IsWhatIf = true }));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
        Assert.False(await db.Users.AnyAsync(u => u.UserName == $"ref_{suffix}"));
    }

    [Fact]
    public async Task DryRun_OfAWholeScript_SeesObjectsItsEarlierStatementsWouldCreate()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var ctx = new LiteralEvalContext { IsWhatIf = true };
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var statements = new Statement[]
        {
            new CreatePortalGroupStatement($"grp_{suffix}", null, null, null),
            new CreatePortalUserStatement($"user_{suffix}", $"user_{suffix}@test.local",
                Secret("Imported@12345!"), "Viewer", null, null, null),
            new AddUserToPortalGroupStatement($"user_{suffix}", $"grp_{suffix}"),
            new CreatePortalFolderStatement($"/folder_{suffix}"),
            new GrantPortalPermissionStatement($"/folder_{suffix}", $"grp_{suffix}", PortalFolderPermission.Read),
        };

        var plan = new List<string?>();
        foreach (var stmt in statements)
            plan.Add(await connector.PlanAdminStatementAsync(stmt, ctx));

        Assert.All(plan, line => Assert.Contains("would", line));
        Assert.Contains($"would add 'user_{suffix}' to group 'grp_{suffix}'", plan[2]);
        Assert.Contains("would grant", plan[4]);

        // Still a dry run: nothing exists, and a reference to something no statement creates still fails.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
            Assert.False(await db.Groups.AnyAsync(g => g.Name == $"grp_{suffix}"));
            Assert.False(await db.Folders.AnyAsync(f => f.Path == $"/folder_{suffix}"));
        }
        await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() =>
            connector.PlanAdminStatementAsync(
                new GrantPortalPermissionStatement($"/folder_{suffix}", $"absent_{suffix}", PortalFolderPermission.Read), ctx));
    }

    [Fact]
    public async Task MissingReference_FailsClosed_WithClearError()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var ctx = new LiteralEvalContext();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // Add an existing admin to a group that does not exist.
        var stmt = new AddUserToPortalGroupStatement("admin", $"ghost_grp_{suffix}");
        var ex = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(
            () => connector.ExecuteAdminStatementAsync(stmt, ctx));
        Assert.Contains("group", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubscriptionAndAlert_ReplayIsIdempotent_AndUpdatesByNaturalKey()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var context = new LiteralEvalContext();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var reportName = $"Import Report {suffix}";
        var reportPath = $"/import_{suffix}/{reportName}";
        var subscriptionName = $"Import Subscription {suffix}";
        var alertName = $"ImportAlert_{suffix}";

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PortalDbContext>();
            var config = scope.ServiceProvider.GetRequiredService<PortalConfig>();
            var adminId = await db.Users
                .Where(user => user.UserName == "admin")
                .Select(user => user.Id)
                .SingleAsync();
            var folder = new Folder
            {
                Name = $"import_{suffix}",
                Path = $"/import_{suffix}",
                OwnerId = adminId
            };
            db.Folders.Add(folder);
            await db.SaveChangesAsync();
            db.Reports.Add(new Report
            {
                FolderId = folder.Id,
                Name = reportName,
                ScriptPath = Path.Combine(config.ScriptRootPath, $"import_{suffix}.rptsql"),
                CreatedBy = adminId
            });
            SmtpCatalogSeed.Add(db, $"smtp_{suffix}", defaultFrom: "reports@test.local");
            await db.SaveChangesAsync();
        }

        var subscription = new CreatePortalSubscriptionStatement(
            reportPath,
            "recipient@test.local",
            false,
            "Daily",
            false,
            PortalSubscriptionFormat.Pdf,
            $"smtp_{suffix}",
            subscriptionName,
            [new SubscriptionParameter("@region", "North")],
            IsActive: false);
        var alert = new CreatePortalAlertStatement(
            alertName,
            reportPath,
            "Revenue",
            ">=",
            1000m,
            new CatalogObjectOptions());
        var disableAlert = new SetPortalAlertEnabledStatement(alertName, false);

        foreach (var _ in Enumerable.Range(0, 2))
        {
            await connector.ExecuteAdminStatementAsync(subscription, context);
            await connector.ExecuteAdminStatementAsync(alert, context);
            await connector.ExecuteAdminStatementAsync(disableAlert, context);
        }

        var subscriptionUpdate = subscription with
        {
            Recipient = "updated-recipient@test.local",
            Schedule = "Weekly",
            Parameters = [new SubscriptionParameter("@region", "South")],
            IsActive = true
        };
        var alertUpdate = alert with { Threshold = 2000m };
        var enableAlert = new SetPortalAlertEnabledStatement(alertName, true);
        Assert.Contains("would update", await connector.PlanAdminStatementAsync(subscriptionUpdate, context));
        Assert.Contains("would update", await connector.PlanAdminStatementAsync(alertUpdate, context));
        Assert.Contains("would enable", await connector.PlanAdminStatementAsync(enableAlert, context));
        await connector.ExecuteAdminStatementAsync(subscriptionUpdate, context);
        await connector.ExecuteAdminStatementAsync(alertUpdate, context);
        await connector.ExecuteAdminStatementAsync(enableAlert, context);
        Assert.Contains("would skip", await connector.PlanAdminStatementAsync(subscriptionUpdate, context));
        Assert.Contains("would skip", await connector.PlanAdminStatementAsync(alertUpdate, context));

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<PortalDbContext>();
        var storedSubscription = await verifyDb.Subscriptions.SingleAsync(value => value.Name == subscriptionName);
        var storedAlert = await verifyDb.ReportAlerts.SingleAsync(value => value.Name == alertName);
        Assert.Equal("Weekly", storedSubscription.Schedule);
        Assert.Equal("updated-recipient@test.local", storedSubscription.Recipients);
        Assert.True(storedSubscription.IsActive);
        Assert.Contains("South", storedSubscription.ParametersJson);
        Assert.Equal(2000m, storedAlert.Threshold);
        Assert.True(storedAlert.IsActive);
    }

    [Fact]
    public async Task QueryPortalVirtualTables_ReturnsData()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var context = new LiteralEvalContext();
        var suffix = Guid.NewGuid().ToString("N")[..8];

        // Ensure a user exists
        var createStmt = new CreatePortalUserStatement($"user_{suffix}", $"user_{suffix}@test.local",
            Secret("Imported@12345!"), "Publisher", null, null, null);
        await connector.ExecuteAdminStatementAsync(createStmt, context);

        // 1. Query eng.users
        var usersSource = connector.WithTable("eng.users");
        var userBatches = new List<DataTable>();
        await foreach (var batch in usersSource.ReadBatches())
        {
            userBatches.Add(batch);
        }
        Assert.Single(userBatches);
        var usersTable = userBatches[0];
        Assert.Contains("username", usersTable.ColumnNames);
        Assert.Contains("email", usersTable.ColumnNames);
        var userRow = usersTable.Rows.FirstOrDefault(r => r["username"]?.ToString() == $"user_{suffix}");
        Assert.NotNull(userRow);
        Assert.Equal($"user_{suffix}@test.local", userRow["email"]);

        // 2. Query eng.sessions / eng.active_sessions
        var sessionsSource = connector.WithTable("eng.active_sessions");
        var sessionBatches = new List<DataTable>();
        await foreach (var batch in sessionsSource.ReadBatches())
        {
            sessionBatches.Add(batch);
        }
        Assert.Single(sessionBatches);
        var sessionsTable = sessionBatches[0];
        Assert.Contains("username", sessionsTable.ColumnNames);
    }

    /// <summary>
    /// <c>eng.data_quality_rules(job)</c> over a PORTAL connection answers "which rules protect this
    /// column" from the Portal's own rule inventory, so a steward can join it against
    /// <c>eng.data_quality_failures</c> without shell access to the machine that runs the job.
    /// The projected columns match the engine-local <c>eng.data_quality_rules</c> table, so the same
    /// SELECT reads the same shape whether it runs beside the engine or against the Portal.
    /// </summary>
    [Fact]
    public async Task QueryPortalDataQualityRules_ProjectsTheEngineTableShape()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var jobName = $"portal_rules_{suffix}";
        var scriptPath = Path.Combine(factory.TempDir, "scripts", $"portal_rules_{suffix}.etlsql");
        await File.WriteAllTextAsync(scriptPath, """
            SELECT Id EXPECT NOT NULL AND >= 0 ON FAILURE QUARANTINE
            INTO #clean FROM #source
            ON FAILURE QUARANTINE TO #quarantine;
            """);
        await factory.Services.GetRequiredService<ETL_SQL.Core.Data.IJobHistoryStore>()
            .SaveJobAsync(new ETL_SQL.Core.Data.JobDefinition(jobName, scriptPath, 1, "DAY", null, null, null));

        var batches = new List<DataTable>();
        await foreach (var batch in connector.WithTable($"eng.data_quality_rules('{jobName}')").ReadBatches())
        {
            batches.Add(batch);
        }

        var table = Assert.Single(batches);
        foreach (var column in new[] { "targetTable", "targetColumn", "ruleClause", "rule", "action", "sourceFile", "line" })
        {
            Assert.Contains(column, table.ColumnNames);
        }
        Assert.Equal(2, table.Rows.Count);
        Assert.All(table.Rows, row =>
        {
            Assert.Equal("#clean", row["targetTable"]);
            Assert.Equal("Id", row["targetColumn"]);
            Assert.Equal("EXPECT", row["ruleClause"]);
            Assert.Equal("QUARANTINE", row["action"]);
        });
    }

    /// <summary>
    /// Rules are enforcement directives bound to the statement that declares them, so there is no
    /// catalog-wide answer. Omitting the job must say so rather than quietly return nothing.
    /// </summary>
    [Fact]
    public async Task QueryPortalDataQualityRules_WithoutAJobName_Fails()
    {
        using var factory = new PortalWebFactory();
        var connector = await ConnectAsAdminAsync(factory);

        var error = await Assert.ThrowsAsync<ETL_SQL.Core.Common.Exceptions.ExecutionException>(async () =>
        {
            await foreach (var _ in connector.WithTable("eng.data_quality_rules").ReadBatches()) { }
        });

        Assert.Contains("job name", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
