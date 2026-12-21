using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Sqlite;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using ETL_SQL.Orchestrator;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Security;

public sealed class CredentialLifecycleRegressionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "etlsql-cred-reg-" + Guid.NewGuid().ToString("N"));

    public CredentialLifecycleRegressionTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static Evaluator CreateEvaluator()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ILogger>(NullLogger.Instance);
        services.AddLogging();
        services.AddEtlSqlEngine(config);
        return services.BuildServiceProvider().GetRequiredService<Evaluator>();
    }

    private string SeedSqliteDatabase()
    {
        var dbPath = Path.Combine(_tempDir, "customers.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE customers (customer_id INTEGER PRIMARY KEY, region TEXT NOT NULL);
            INSERT INTO customers VALUES (1, 'North'), (2, 'South'), (3, 'West');
            """;
        cmd.ExecuteNonQuery();
        return dbPath;
    }

    [Theory]
    [InlineData("DECLARE @tok ENCRYPTED INPUT;\nSELECT 1 AS ok;")]
    [InlineData("DECLARE @tok SECRET INPUT;\nSELECT 1 AS ok;")]
    [InlineData("DECLARE @tok SENSITIVE INPUT;\nSELECT 1 AS ok;")]
    [InlineData("DECLARE @tok STRING PASSWORD INPUT;\nSELECT 1 AS ok;")]
    [InlineData("IF 1 = 1 BEGIN\nDECLARE @tok ENCRYPTED INPUT;\nEND;\nSELECT 1 AS ok;")]
    public void InputVariableProjection_MasksProtectedInputsBeforeEvaluation(string sql)
    {
        const string syntheticSecret = "SYNTH_PROTECTED_INPUT_001";
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);

        var eval = CreateEvaluator();
        eval.DeclareVariable("@tok", syntheticSecret, new VariableMetadata { IsInput = true, IsDeclared = false });
        eval.ApplyScriptInputMetadata(script);

        var beforeEval = EngineRunner.BuildVariablesPayload(eval.VarContext.GetVariablesWithMetadata());
        var item = Assert.Single(beforeEval, v => v.Name.Equals("@tok", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(SecretRedactor.Mask, item.Value);
        Assert.DoesNotContain(syntheticSecret, item.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void InputVariableProjection_PreservesNonSensitiveInputValues()
    {
        const string sql = """
            DECLARE @map_path STRING INPUT;
            DECLARE @tok ENCRYPTED INPUT;
            SELECT 1 AS ok;
            """;
        var script = new Parser(new Lexer(sql).Tokenize(), sql).Parse();
        Assert.Empty(script.Diagnostics);

        var eval = CreateEvaluator();
        eval.DeclareVariable("@map_path", "mapping.csv", new VariableMetadata { IsInput = true, IsDeclared = false });
        eval.DeclareVariable("@tok", "SYNTH_PROTECTED_INPUT_002", new VariableMetadata { IsInput = true, IsDeclared = false });
        eval.ApplyScriptInputMetadata(script);

        var payload = EngineRunner.BuildVariablesPayload(eval.VarContext.GetVariablesWithMetadata());
        var pathVar = Assert.Single(payload, v => v.Name.Equals("@map_path", StringComparison.OrdinalIgnoreCase));
        var tokVar = Assert.Single(payload, v => v.Name.Equals("@tok", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("mapping.csv", pathVar.Value);
        Assert.Equal(SecretRedactor.Mask, tokVar.Value);
    }

    [Fact]
    public async Task UnclassifiedRuntimeInput_FailsClosedAcrossDisplayAndComposedChildScripts()
    {
        const string syntheticSecret = "SYNTH_CHILD_INPUT_003";
        var childPath = Path.Combine(_tempDir, "child_protected.etlsql");
        File.WriteAllText(childPath, """
            DECLARE @c_tok ENCRYPTED INPUT;
            SELECT 1 AS child_ok;
            """);

        var parentSql = $"""
            DECLARE @pub STRING INPUT;
            RUN SCRIPT '{childPath.Replace("'", "''")}';
            SELECT 1 AS parent_ok;
            """;
        var parentScript = new Parser(new Lexer(parentSql).Tokenize(), parentSql).Parse();
        Assert.Empty(parentScript.Diagnostics);

        var eval = CreateEvaluator();
        eval.SecurityService.ApprovedSafeZones.Add(_tempDir);
        eval.DeclareVariable("@pub", "PUBLIC_CONTROL_OK", new VariableMetadata { IsInput = true, IsDeclared = false });
        eval.DeclareVariable("@c_tok", syntheticSecret, new VariableMetadata { IsInput = true, IsDeclared = false });
        eval.ApplyScriptInputMetadata(parentScript);

        // Before execution: unclassified runtime input fails closed; explicit non-sensitive input remains inspectable.
        var beforeEval = EngineRunner.BuildVariablesPayload(eval.VarContext.GetVariablesWithMetadata())
            .ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("PUBLIC_CONTROL_OK", beforeEval["@pub"].Value);
        Assert.Equal(SecretRedactor.Mask, beforeEval["@c_tok"].Value);

        await eval.Evaluate(parentScript);

        // After execution: protection propagated from child back to parent scope; still masked everywhere.
        var afterEval = EngineRunner.BuildVariablesPayload(eval.VarContext.GetVariablesWithMetadata())
            .ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("PUBLIC_CONTROL_OK", afterEval["@pub"].Value);
        Assert.Equal(SecretRedactor.Mask, afterEval["@c_tok"].Value);
        Assert.True(eval.VarContext.TryGetVariableMetadata("@c_tok", out var parentMeta));
        Assert.True(parentMeta!.IsProtected);
    }

    [Fact]
    public async Task DynamicChildScriptInput_FailsClosedBeforeAndAfterEvaluation()
    {
        const string syntheticSecret = "SYNTH_DYNAMIC_CHILD_004";
        var childPath = Path.Combine(_tempDir, "child_dynamic.etlsql");
        File.WriteAllText(childPath, """
            DECLARE @c_tok SECRET INPUT;
            SELECT 1 AS ok;
            """);

        var parentSql = $"""
            DECLARE @sub STRING = '{childPath.Replace("'", "''")}';
            RUN SCRIPT @sub;
            """;
        var parentScript = new Parser(new Lexer(parentSql).Tokenize(), parentSql).Parse();
        Assert.Empty(parentScript.Diagnostics);

        var eval = CreateEvaluator();
        eval.SecurityService.ApprovedSafeZones.Add(_tempDir);
        eval.DeclareVariable("@c_tok", syntheticSecret, new VariableMetadata { IsInput = true, IsDeclared = false });
        eval.ApplyScriptInputMetadata(parentScript);

        var beforeEval = EngineRunner.BuildVariablesPayload(eval.VarContext.GetVariablesWithMetadata())
            .ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(SecretRedactor.Mask, beforeEval["@c_tok"].Value);

        await eval.Evaluate(parentScript);

        var afterEval = EngineRunner.BuildVariablesPayload(eval.VarContext.GetVariablesWithMetadata())
            .ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(SecretRedactor.Mask, afterEval["@c_tok"].Value);
        Assert.True(eval.VarContext.TryGetVariableMetadata("@c_tok", out var parentMeta));
        Assert.True(parentMeta!.IsProtected);
    }

    [Fact]
    public async Task SqlitePositionalReadOnly_RunsUnattendedAndRejectsWrites()
    {
        var dbPath = SeedSqliteDatabase();
        var scriptPath = Path.Combine(_tempDir, "read_only.etlsql");
        var readSql = $"""
            CREATE CONNECTION c_ro AS SQLITE('Data Source={dbPath};Mode=ReadOnly;');
            SELECT customer_id, region FROM c_ro.customers ORDER BY customer_id;
            """;
        File.WriteAllText(scriptPath, readSql);

        var eval = CreateEvaluator();
        eval.CurrentScriptPath = scriptPath;
        eval.AllowInteractivePasswordPrompt = false;
        eval.SecurityService.ApprovedSafeZones.Add(_tempDir);

        await eval.Evaluate(TestHelpers.Parse(readSql));
        Assert.NotNull(eval.LastResult);
        Assert.Equal(3, eval.LastResult!.Rows.Count);

        var writeSql = $"""
            CREATE CONNECTION c_ro AS SQLITE('Data Source={dbPath};Mode=ReadOnly;');
            EXECUTE c_ro BEGIN
                INSERT INTO customers VALUES (4, 'East');
            END;
            """;
        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse(writeSql)));

        await using var verifyConn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        await verifyConn.OpenAsync();
        await using var countCmd = verifyConn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM customers;";
        Assert.Equal(3L, (long)(await countCmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task SqliteStructuredModeReadOnly_ReadsAndRejectsWrites()
    {
        var dbPath = SeedSqliteDatabase();
        var eval = CreateEvaluator();
        eval.SecurityService.ApprovedSafeZones.Add(_tempDir);

        var readSql = $"""
            CREATE CONNECTION c_ro AS SQLITE(DATABASE = '{dbPath}', MODE = 'ReadOnly');
            SELECT customer_id, region FROM c_ro.customers ORDER BY customer_id;
            """;
        await eval.Evaluate(TestHelpers.Parse(readSql));
        Assert.Equal(3, eval.LastResult!.Rows.Count);

        var writeSql = $"""
            CREATE CONNECTION c_ro AS SQLITE(DATABASE = '{dbPath}', MODE = 'ReadOnly');
            EXECUTE c_ro BEGIN
                DELETE FROM customers WHERE customer_id = 1;
            END;
            """;
        await Assert.ThrowsAsync<ExecutionException>(() => eval.Evaluate(TestHelpers.Parse(writeSql)));
    }

    [Fact]
    public void SqliteConnector_InvalidMode_ThrowsExecutionException()
    {
        var connector = new SqliteConnector();
        var ex = Assert.Throws<ExecutionException>(() =>
            connector.BuildConnectionString(new Dictionary<string, string>
            {
                ["DATABASE"] = "app.db",
                ["MODE"] = "BogusMode"
            }));
        Assert.Contains("ReadOnly", ex.Message);
        Assert.Contains("MODE", connector.GetHelp());
        Assert.Contains("Mode=ReadOnly", connector.GetHelp());
    }

    [Fact]
    public async Task Linter_CredentialLeak_DoesNotFlagPathOrAuthorVariables_ButFlagsPatAndProtected()
    {
        var linter = new Linter();
        linter.AddRule(new CredentialLeakRule());
        var context = new DefaultLintContext();

        const string safeSql = """
            DECLARE @map_path STRING INPUT = 'test.csv';
            DECLARE @pattern STRING = '*.csv';
            DECLARE @author STRING = 'ops';
            PRINT 'Mapping: ' + @map_path + ' ' + @pattern + ' ' + @author;
            """;
        var safeFindings = (await linter.AnalyzeAsync(TestHelpers.Parse(safeSql), context)).ToList();
        Assert.Empty(safeFindings);

        const string leakySql = """
            DECLARE @github_pat STRING = 'synthetic-token';
            DECLARE @myPat STRING = 'synthetic-token-2';
            DECLARE @pw ENCRYPTED = 'synthetic-secret';
            PRINT @github_pat;
            PRINT @myPat;
            PRINT @pw;
            """;
        var leakFindings = (await linter.AnalyzeAsync(TestHelpers.Parse(leakySql), context)).ToList();
        Assert.Equal(3, leakFindings.Count);
    }

    [Fact]
    public async Task Linter_ConnectionEncryption_AllowsSecretAndSharedReferences_FlagsPlaintext()
    {
        var linter = new Linter();
        linter.AddRule(new ConnectionEncryptionRule());
        var context = new DefaultLintContext();

        const string safeSql = """
            CREATE CONNECTION pg1 AS POSTGRES(HOST = 'localhost', DATABASE = 'app', USER = 'u', PASSWORD = 'SECRET:pg_pass');
            CREATE CONNECTION pg2 AS POSTGRES(HOST = 'localhost', DATABASE = 'app', USER = 'u', PASSWORD = 'SHARED:pg_pass');
            CREATE CONNECTION pg3 AS POSTGRES('Host=localhost;Database=app;Password=SECRET:pg_pass;');
            """;
        var safeFindings = (await linter.AnalyzeAsync(TestHelpers.Parse(safeSql), context)).ToList();
        Assert.Empty(safeFindings);

        const string unsafeSql = """
            CREATE CONNECTION pg_bad1 AS POSTGRES(HOST = 'localhost', DATABASE = 'app', USER = 'u', PASSWORD = 'synthetic-plaintext');
            CREATE CONNECTION pg_bad2 AS POSTGRES('Host=localhost;Database=app;Password=synthetic-plaintext;');
            """;
        var unsafeFindings = (await linter.AnalyzeAsync(TestHelpers.Parse(unsafeSql), context)).ToList();
        Assert.Equal(2, unsafeFindings.Count);
        Assert.All(unsafeFindings, f => Assert.Equal("SEC-PLAIN-CONN", f.Code));
    }

    [Fact]
    public void SecretRedactor_StillRedactsEncTokensInRuntimeLogs()
    {
        var encrypted = CryptoUtils.Encrypt("SYNTH_VALUE_160", "SYNTH_MASTER_160");
        Assert.StartsWith("ENC:", encrypted, StringComparison.Ordinal);
        Assert.Equal("SYNTH_VALUE_160", CryptoUtils.Decrypt(encrypted, "SYNTH_MASTER_160"));

        var redacted = SecretRedactor.Redact($"Encrypted: {encrypted}");
        Assert.Equal("Encrypted: ENC:********", redacted);
    }
}
