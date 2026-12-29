using ETL_SQL.App;
using ETL_SQL.App.Portability;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ETL_SQL.Tests.Portability;

public sealed class TenantPortabilityTargetsTests
{
    private const string Bootstrap = """
        EXECUTE portal BEGIN
          CREATE USER 'etl' WITH (EMAIL = 'etl@example.test', PASSWORD = '${PORTAL_USER_ETL_PASSWORD}', ROLE = Viewer);
        END;
        """;

    [Fact]
    public void SecretPlaceholderBindingProducesAParseableSecretReference()
    {
        var bound = EnginePortalConfigurationTarget.BindSecretPlaceholders(Bootstrap,
            new Dictionary<string, string>
            {
                ["SECRET:PORTAL_USER_ETL_PASSWORD"] = "SECRET:target-etl-password"
            });

        Assert.Contains("PASSWORD = 'SECRET:target-etl-password'", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("${", bound, StringComparison.Ordinal);
        var parsed = new ETL_SQL.Core.Parser.Parser(
            new ETL_SQL.Core.Parser.Lexer(bound).Tokenize(), bound).Parse();
        Assert.NotEmpty(parsed.Statements);
    }

    [Fact]
    public void SecretPlaceholderBindingRefusesRawValuesAndUnresolvedPlaceholders()
    {
        Assert.Throws<TenantBundleCompositionException>(() =>
            EnginePortalConfigurationTarget.BindSecretPlaceholders(Bootstrap,
                new Dictionary<string, string>
                {
                    ["SECRET:PORTAL_USER_ETL_PASSWORD"] = "raw-password"
                }));
        Assert.Throws<TenantBundleCompositionException>(() =>
            EnginePortalConfigurationTarget.BindSecretPlaceholders(Bootstrap,
                new Dictionary<string, string>()));
    }

    [Fact]
    public void SecretPlaceholderBindingIgnoresTheExportHeadersProseAboutPlaceholders()
    {
        // The real export's header: prose mentioning "${...}", then the placeholder list itself.
        const string exported = """
            -- exported; every credential below is a ${...} placeholder you must replace with one of:
            -- An unsubstituted ${...} placeholder is rejected at import before it reaches the portal.
            -- Placeholders:
            --   ${PORTAL_USER_ETL_PASSWORD}
            """ + "\n" + Bootstrap;
        var bindings = new Dictionary<string, string>
        {
            ["SECRET:PORTAL_USER_ETL_PASSWORD"] = "SECRET:target-etl-password"
        };

        var bound = EnginePortalConfigurationTarget.BindSecretPlaceholders(exported, bindings);

        Assert.Contains("PASSWORD = 'SECRET:target-etl-password'", bound, StringComparison.Ordinal);
        Assert.Throws<TenantBundleCompositionException>(() =>
            EnginePortalConfigurationTarget.BindSecretPlaceholders(exported, new Dictionary<string, string>()));
    }

    [Fact]
    public async Task PortalTargetPlansBeforeExecutingThroughTheEngine()
    {
        var services = DependencyInjectionSetup.BuildServiceProvider();
        var connection = new Mock<IPortalAdminConnection>();
        connection.Setup(value => value.PlanAdminStatementAsync(
                It.IsAny<Statement>(), It.IsAny<IExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Would create user etl.");
        connection.Setup(value => value.ExecuteAdminStatementAsync(
                It.IsAny<Statement>(), It.IsAny<IExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var target = new EnginePortalConfigurationTarget(services, () => connection.Object, Secrets());
        var bindings = new Dictionary<string, string>
        {
            ["SECRET:PORTAL_USER_ETL_PASSWORD"] = "SECRET:target-etl-password"
        };

        var plan = await target.PlanAsync(Bootstrap, bindings, CancellationToken.None);
        await target.ApplyAsync(Bootstrap, bindings, CancellationToken.None);

        var entry = Assert.Single(plan);
        Assert.Equal("Create", entry.Action);
        Assert.Contains("Would create", entry.Name, StringComparison.Ordinal);
        connection.Verify(value => value.PlanAdminStatementAsync(
            It.IsAny<Statement>(), It.IsAny<IExecutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
        connection.Verify(value => value.ExecuteAdminStatementAsync(
            It.IsAny<Statement>(), It.IsAny<IExecutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("PRINT 'outside';")]
    [InlineData("EXECUTE other BEGIN PRINT 'wrong target'; END;")]
    public async Task PortalTargetRefusesStatementsOutsideTheBoundPortalConnection(string script)
    {
        var target = new EnginePortalConfigurationTarget(
            DependencyInjectionSetup.BuildServiceProvider(),
            () => new Mock<IPortalAdminConnection>().Object);

        await Assert.ThrowsAsync<TenantBundleCompositionException>(() =>
            target.PlanAsync(script, new Dictionary<string, string>(), CancellationToken.None));
    }

    // #418: the broken statement was left out, and the others ran.
    [Trait("CompatBreak", "0.24")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAdminBlockWithASyntaxErrorRunsNothing(bool whatIf)
    {
        var connection = new Mock<IPortalAdminConnection>();
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.Connections["portal"] = connection.Object;
        var script = $"""
            {(whatIf ? "SET WHAT_IF ON;" : "")}
            EXECUTE portal BEGIN
              CREATE GROUP 'one';
              CREATE USER 'two' WITH (EMAIL = 'a@example.test', PASSWORD 'never-echo-this');
              CREATE GROUP 'three';
            END;
            """;

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            evaluator.Evaluate(new Parser(new Lexer(script).Tokenize(), script).Parse()));

        Assert.Contains("syntax error in line 2,", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("never-echo-this", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(connection.Invocations, call => call.Method.Name.EndsWith("AdminStatementAsync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAdminBlockThatCannotBeReadRunsNothing()
    {
        var connection = new Mock<IPortalAdminConnection>();
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.Connections["portal"] = connection.Object;
        var script = new Script();
        script.Statements.Add(new ExecutePushdownStatement(
            new IdentifierExpression("portal"), "CREATE GROUP 'one';\nCREATE USER 'never-echo-this"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => evaluator.Evaluate(script));

        Assert.Contains("could not be read", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("never-echo-this", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(connection.Invocations, call => call.Method.Name.EndsWith("AdminStatementAsync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePortalTargetReportsASyntaxErrorInTheBlock()
    {
        // The text can hold a resolved password, so the message must not quote it.
        const string script = "EXECUTE portal BEGIN CREATE GROUP 'one'; 'never-echo-this' CREATE GROUP 'two'; END;";
        var target = new EnginePortalConfigurationTarget(
            DependencyInjectionSetup.BuildServiceProvider(), () => new Mock<IPortalAdminConnection>().Object);

        var error = await Assert.ThrowsAsync<TenantBundleCompositionException>(() =>
            target.PlanAsync(script, new Dictionary<string, string>(), CancellationToken.None));

        Assert.Contains("syntax error", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("never-echo-this", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("WHAT IF: group 'etl' already exists — would skip.", "Match")]
    [InlineData("WHAT IF: would update alert 'etl'.", "Collision")]
    [InlineData("WHAT IF: would create group 'etl'.", "Create")]
    public async Task PortalTargetPreservesThePortalPlanVocabulary(string description, string action)
    {
        var connection = new Mock<IPortalAdminConnection>();
        connection.Setup(value => value.PlanAdminStatementAsync(
                It.IsAny<Statement>(), It.IsAny<IExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(description);
        var target = new EnginePortalConfigurationTarget(
            DependencyInjectionSetup.BuildServiceProvider(), () => connection.Object, Secrets());

        var plan = await target.PlanAsync(
            Bootstrap,
            new Dictionary<string, string>
            {
                ["SECRET:PORTAL_USER_ETL_PASSWORD"] = "SECRET:target-etl-password"
            }, CancellationToken.None);

        Assert.Equal(action, Assert.Single(plan).Action);
    }

    [Fact]
    public async Task QuotedPasswordPlaceholdersResolveToTheSecretValueAndTheHeaderKeepsTheReference()
    {
        const string script = """
            -- Placeholders:
            --   ${PORTAL_USER_ETL_PASSWORD}
            EXECUTE portal BEGIN
              CREATE USER 'etl' WITH (EMAIL = 'etl@example.test', PASSWORD = '${PORTAL_USER_ETL_PASSWORD}', ROLE = Viewer);
            END;
            """;
        var bindings = new Dictionary<string, string>
        {
            ["SECRET:PORTAL_USER_ETL_PASSWORD"] = "SECRET:target-etl-password"
        };

        var resolved = await EnginePortalConfigurationTarget.ResolveQuotedSecretsAsync(
            script, bindings, Secrets(), CancellationToken.None);
        var bound = EnginePortalConfigurationTarget.BindSecretPlaceholders(resolved, bindings);

        Assert.Contains("PASSWORD = 'It''s-target-etl-password-9'", bound, StringComparison.Ordinal);
        Assert.Contains("--   SECRET:target-etl-password", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("PASSWORD = 'SECRET:", bound, StringComparison.Ordinal);
        await Assert.ThrowsAsync<TenantBundleCompositionException>(() =>
            EnginePortalConfigurationTarget.ResolveQuotedSecretsAsync(script, bindings, null, CancellationToken.None));
    }

    /// <summary>Resolves every reference to a value containing a quote, to prove it is escaped.</summary>
    private static ISecretProvider Secrets()
    {
        var provider = new Mock<ISecretProvider>();
        provider.Setup(value => value.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) =>
                new SecretResolutionResult(name, $"It's-{name}-9", "test"));
        return provider.Object;
    }
}
