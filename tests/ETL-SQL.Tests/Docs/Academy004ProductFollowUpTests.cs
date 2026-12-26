using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Analysis.Services;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Directory;
using ETL_SQL.Core;
using ETL_SQL.Core.Metadata;
using ETL_SQL.Core.Parser;
using ETL_SQL.Engine;
using ETL_SQL.Engine.Functions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Docs;

public sealed class Academy004ProductFollowUpTests
{
    private sealed class EngMetadataProvider : IMetadataProvider
    {
        private readonly Dictionary<string, List<string>> _tables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["eng"] = ["lineage", "jobs", "connections", "profile"]
        };

        public IEnumerable<string> GetConnections() => _tables.Keys;
        public string? GetConnectionType(string connectionName) =>
            connectionName.Equals("eng", StringComparison.OrdinalIgnoreCase) ? "ENG" : null;
        public Task<IEnumerable<string>> GetTablesAsync(string connectionName) =>
            Task.FromResult<IEnumerable<string>>(_tables.TryGetValue(connectionName, out var t) ? t : []);
        public Task<IEnumerable<string>> GetColumnsAsync(string connectionName, string tableName) =>
            Task.FromResult<IEnumerable<string>>([]);
    }

    private static Script Parse(string sql) =>
        new Parser(new Lexer(sql).Tokenize(), sql).Parse();

    private static Evaluator CreateEvaluator(string workingDir)
    {
        var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        evaluator.WorkingDirectory = workingDir;
        evaluator.SecurityService.IsTestMode = true;
        return evaluator;
    }

    private static string Esc(string path) => path.Replace("'", "''");

    // ── 1. False filesystem query diagnostic in SchemaValidationRule ────────

    [Fact]
    public async Task SchemaValidationRule_FilesystemTableFunctions_ProduceNoFalseWarnings()
    {
        var linter = new Linter();
        linter.AddRule(new SchemaValidationRule());
        var context = new DefaultLintContext { Metadata = new EngMetadataProvider() };

        const string academy004Sql = """
            CREATE CONNECTION feeds AS FLATFILE(PATH = 'clinic_feeds.csv', HEADER = ON);

            SELECT NAME, SIZE, EXTENSION, LASTMODIFIED
            FROM DIRECTORY('inbound')
            WHERE EXTENSION = '.csv';

            SELECT NAME, PATH
            FROM FILE_LIST('inbound', FALSE) AS fl;

            SELECT f.clinic_code,
                   d.SIZE AS file_bytes,
                   FILE_LINE_COUNT(d.PATH, 1) AS appointments
            FROM feeds.FILE AS f
            LEFT JOIN DIRECTORY('inbound') AS d ON d.NAME = f.feed_file
            ORDER BY f.clinic_code;

            SELECT *
            FROM REMOTE_FILE_LIST('rem', '/in') AS r;
            """;

        var results = (await linter.AnalyzeAsync(Parse(academy004Sql), context)).ToList();

        Assert.DoesNotContain(results, r => r.Message.Contains("not found in connection", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(results, r => r.Message.Contains("not found in any table", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SchemaValidationRule_LegitimateMissingTable_StillReportsWarning()
    {
        var linter = new Linter();
        linter.AddRule(new SchemaValidationRule());
        var context = new DefaultLintContext { Metadata = new EngMetadataProvider() };

        const string invalidSql = """
            SELECT * FROM eng.does_not_exist;
            SELECT * FROM missing_unqualified_table;
            """;

        var results = (await linter.AnalyzeAsync(Parse(invalidSql), context)).ToList();

        Assert.Contains(results, r => r.Message.Contains("Table 'does_not_exist' not found in connection 'eng'.", StringComparison.Ordinal));
        Assert.Contains(results, r => r.Message.Contains("Table 'missing_unqualified_table' not found in connection 'eng'.", StringComparison.Ordinal));
    }

    // ── 2. Shared local directory listing schema ─

    [Fact]
    public async Task DirectorySubfoldersCountsFilesAcrossBatches()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var nested = root.CreateSubdirectory("nested");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "first.csv"), "");
            await File.WriteAllTextAsync(Path.Combine(nested.FullName, "second.csv"), "");
            await File.WriteAllTextAsync(Path.Combine(nested.FullName, "third.csv"), "");
            await using var eval = CreateEvaluator(root.FullName);
            eval.SecurityService.MaxFileOperations = 2;
            await using var source = new DirectoryDataSource(eval, root.FullName, new() { ["SUBFOLDERS"] = "ON" });
            await using var reader = source.ReadBatches(1).GetAsyncEnumerator();
            for (int i = 0; i < 2; i++)
            {
                Assert.True(await reader.MoveNextAsync());
                var row = Assert.Single(reader.Current.Rows);
                Assert.NotNull(row["Name"]);
                Assert.Equal(row["FileName"], row["Name"]);
            }
            await Assert.ThrowsAsync<ETL_SQL.Services.SecurityException>(async () => { await reader.MoveNextAsync(); });
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task DirectorySubfoldersEnforcesDepthAndRejectsInvalidOption()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            root.CreateSubdirectory("a/b/c/d/e/f");
            await using var eval = CreateEvaluator(root.FullName);
            Assert.Throws<ETL_SQL.Core.Common.Exceptions.ExecutionException>(() =>
                new DirectoryDataSource(eval, root.FullName, new() { ["SUBFOLDERS"] = "maybe" }));
            await using var source = new DirectoryDataSource(eval, root.FullName, new() { ["SUBFOLDERS"] = "ON" });
            await Assert.ThrowsAsync<ETL_SQL.Services.SecurityException>(async () =>
            {
                await foreach (var batch in source.ReadBatches()) Assert.Empty(batch.Rows);
            });
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData(", SUBFOLDERS = OFF", 1)]
    [InlineData(", SUBFOLDERS = ON", 2)]
    public async Task DirectoryListingAliasesAndDepth(string option, int count)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var nested = root.CreateSubdirectory("one/two");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "top.csv"), "");
            await File.WriteAllTextAsync(Path.Combine(nested.FullName, "leaf.csv"), "");
            await using var eval = CreateEvaluator(root.FullName);
            await eval.Evaluate(Parse($"""
                CREATE CONNECTION listing AS DIRECTORY(PATH = '{Esc(root.FullName)}', CREATE = OFF{option});
                SELECT Name, FileName FROM listing;
                """));
            Assert.Equal(count, eval.LastResult!.Rows.Count);
            Assert.All(eval.LastResult.Rows, row =>
            {
                Assert.NotNull(row["FileName"]);
                Assert.Equal(row["FileName"], row["Name"]);
            });
            await eval.Evaluate(Parse("SELECT d.Name AS item, d.Size FROM listing AS d WHERE d.Name = 'top.csv';"));
            Assert.Equal("top.csv", Assert.Single(eval.LastResult!.Rows)["item"]);
            await eval.Evaluate(Parse("SELECT * FROM listing;"));
            Assert.Equal(9, eval.LastResult!.ColumnNames.Count());
            foreach (var function in new[] { "DIRECTORY", "FILE_LIST" })
            {
                await eval.Evaluate(Parse($"SELECT FileName FROM {function}('{Esc(root.FullName)}') WHERE FileName = 'top.csv';"));
                Assert.Equal("top.csv", Assert.Single(eval.LastResult!.Rows)["FileName"]);
                await eval.Evaluate(Parse($"SELECT d.FileName AS item, d.Size FROM {function}('{Esc(root.FullName)}') AS d;"));
                Assert.Equal("top.csv", Assert.Single(eval.LastResult!.Rows)["item"]);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task LocalListingsReturnIdenticalColumnsAndValues()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"a04-schema-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "sample.csv"), "a,b\n1,2\n");

            string[] expectedCols = ["file_name", "path", "extension", "size", "last_modified",
                "is_read_only", "creation_time", "relative_path", "is_hidden"];
            var nested = Directory.CreateDirectory(Path.Combine(tempRoot, "nested"));
            var hidden = Path.Combine(nested.FullName, ".hidden.csv");
            await File.WriteAllTextAsync(hidden, "x");
            if (OperatingSystem.IsWindows())
                File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

            await using var eval = CreateEvaluator(tempRoot);
            await eval.Evaluate(Parse($"CREATE CONNECTION listing AS DIRECTORY(PATH = '{Esc(tempRoot)}', SUBFOLDERS = ON);"));
            await using var ds = new DirectoryDataSource(eval, tempRoot);
            Assert.Equal(expectedCols, await ds.GetColumnsAsync());
            await eval.Evaluate(Parse($"CREATE CONNECTION flat_dir AS DIRECTORY('{Esc(tempRoot)}'); SELECT * FROM flat_dir;"));
            Assert.Equal(expectedCols, eval.LastResult!.ColumnNames);
            Assert.Equal("sample.csv", Assert.Single(eval.LastResult.Rows)["file_name"]);
            object?[]? baseline = null;
            foreach (var source in new[] { "listing", $"DIRECTORY('{Esc(tempRoot)}', TRUE)", $"FILE_LIST('{Esc(tempRoot)}', TRUE)" })
            {
                await eval.Evaluate(Parse($"SELECT * FROM {source};"));
                var table = eval.LastResult!;
                Assert.Equal(expectedCols, table.ColumnNames);
                Assert.Equal(2, table.Rows.Count);
                var top = Assert.Single(table.Rows, row => Equals(row["file_name"], "sample.csv"));
                Assert.Equal("sample.csv", top["relative_path"]);
                Assert.Equal(false, top["is_hidden"]);
                var nestedRow = Assert.Single(table.Rows, row => Equals(row["file_name"], ".hidden.csv"));
                Assert.Equal(Path.Combine("nested", ".hidden.csv"), nestedRow["relative_path"]);
                Assert.Equal(true, nestedRow["is_hidden"]);
                Assert.Equal(hidden, nestedRow["path"]);
                Assert.Equal(".csv", nestedRow["extension"]);
                Assert.Equal(1m, nestedRow["size"]);
                var values = expectedCols.Select(name => nestedRow[name]).ToArray();
                baseline ??= values;
                Assert.Equal(baseline, values);

                await eval.Evaluate(Parse($"SELECT Name, FileName, LastModified, IsReadOnly, CreationTime FROM {source} WHERE is_hidden = TRUE;"));
                var legacy = Assert.Single(eval.LastResult!.Rows);
                Assert.Equal(nestedRow["file_name"], legacy["Name"]);
                Assert.Equal(nestedRow["file_name"], legacy["FileName"]);
                Assert.Equal(nestedRow["last_modified"], legacy["LastModified"]);
                Assert.Equal(nestedRow["is_read_only"], legacy["IsReadOnly"]);
                Assert.Equal(nestedRow["creation_time"], legacy["CreationTime"]);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ── 3. DIRECTORY connector relative path resolution ─────────────────────

    [Fact]
    public async Task DirectoryConnector_ResolvesAbsoluteScriptRelativeWorkingDirAndNestedPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), $"a04-dirpaths-{Guid.NewGuid():N}");
        var workDir = Path.Combine(root, "workdir");
        var parentDir = Path.Combine(root, "parent");
        var childDir = Path.Combine(parentDir, "child");

        Directory.CreateDirectory(Path.Combine(workDir, "inbound"));
        Directory.CreateDirectory(Path.Combine(parentDir, "inbound"));
        Directory.CreateDirectory(Path.Combine(childDir, "inbound"));

        await File.WriteAllTextAsync(Path.Combine(workDir, "inbound", "from_workdir.csv"), "k\n1\n");
        await File.WriteAllTextAsync(Path.Combine(parentDir, "inbound", "from_parent.csv"), "k\n1\n");
        await File.WriteAllTextAsync(Path.Combine(childDir, "inbound", "from_child.csv"), "k\n1\n");

        var childScriptPath = Path.Combine(childDir, "child.etlsql");
        await File.WriteAllTextAsync(childScriptPath, """
            CREATE CONNECTION child_in AS DIRECTORY(PATH = 'inbound', CREATE = OFF);
            SELECT FileName INTO #child_files FROM child_in;
            """);

        var parentScriptPath = Path.Combine(parentDir, "parent.etlsql");
        await File.WriteAllTextAsync(parentScriptPath, """
            CREATE CONNECTION parent_before AS DIRECTORY(PATH = 'inbound', CREATE = OFF);
            SELECT FileName INTO #parent_before FROM parent_before;
            RUN SCRIPT 'child/child.etlsql';
            CREATE CONNECTION parent_after AS DIRECTORY(PATH = 'inbound', CREATE = OFF);
            SELECT FileName INTO #parent_after FROM parent_after;
            """);

        try
        {
            // (a) Working-directory-relative when CurrentScriptPath is null (inline/REPL)
            await using (var inlineEval = CreateEvaluator(workDir))
            {
                await inlineEval.Evaluate(Parse("""
                    CREATE CONNECTION w_in AS DIRECTORY(PATH = 'inbound', CREATE = OFF);
                    SELECT FileName FROM w_in;
                    """));
                Assert.Equal("from_workdir.csv", inlineEval.LastResult!.Rows[0]["FileName"]?.ToString());

                // (b) Explicit absolute path ignores WorkingDirectory
                await inlineEval.Evaluate(Parse($"""
                    CREATE CONNECTION abs_in AS DIRECTORY(PATH = '{Esc(Path.Combine(parentDir, "inbound"))}', CREATE = OFF);
                    SELECT FileName FROM abs_in;
                    """));
                Assert.Equal("from_parent.csv", inlineEval.LastResult!.Rows[0]["FileName"]?.ToString());
            }

            // (c) Script-relative + nested RUN SCRIPT resolution and restoration
            await using (var scriptEval = CreateEvaluator(workDir))
            {
                scriptEval.CurrentScriptPath = parentScriptPath;
                await scriptEval.Evaluate(Parse(await File.ReadAllTextAsync(parentScriptPath)));

                await scriptEval.Evaluate(Parse("SELECT FileName FROM #parent_before;"));
                Assert.Equal("from_parent.csv", scriptEval.LastResult!.Rows[0]["FileName"]?.ToString());
                await scriptEval.Evaluate(Parse("SELECT FileName FROM #child_files;"));
                Assert.Equal("from_child.csv", scriptEval.LastResult!.Rows[0]["FileName"]?.ToString());
                await scriptEval.Evaluate(Parse("SELECT FileName FROM #parent_after;"));
                Assert.Equal("from_parent.csv", scriptEval.LastResult!.Rows[0]["FileName"]?.ToString());
                Assert.Equal(parentScriptPath, scriptEval.CurrentScriptPath);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    // ── 4. Academy 004 discoverability regression ───────────────────────────

    [Fact]
    public void HelpFunctionDirectory_DescribesSharedSchema()
    {
        var help = new LanguageHelpRegistry();
        var functions = new FunctionRegistry();
        FileFunctions.Register(functions);

        var resolved = AuthoritativeHelpResolver.ResolveFunction("DIRECTORY", help, functions);
        Assert.NotNull(resolved);
        Assert.True(resolved!.FromMarkdown);
        Assert.Contains("# DIRECTORY", resolved.Content, StringComparison.Ordinal);
        Assert.Contains("FILE_LIST", resolved.Content, StringComparison.Ordinal);
        Assert.Contains("last_modified", resolved.Content, StringComparison.Ordinal);
        Assert.Contains("is_read_only", resolved.Content, StringComparison.Ordinal);

        var fileList = AuthoritativeHelpResolver.ResolveFunction("FILE_LIST", help, functions);
        Assert.NotNull(fileList);
        Assert.Contains("`relative_path`, `is_hidden`", fileList!.Content, StringComparison.Ordinal);
    }
}
