using ETL_SQL.App;
using ETL_SQL.Data;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>#343: every connector says how it writes, and its data source says the same.</summary>
public class WriteContractTests
{
    private static readonly Dictionary<string, string> NoOptions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Text that each connector accepts without connecting. Any other connector gets a file name.</summary>
    private static readonly Dictionary<string, string> Targets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MSSQL"] = "Server=localhost;Database=x;Integrated Security=true",
        ["POSTGRES"] = "Host=localhost;Database=x;Username=u;Password=p",
        ["MYSQL"] = "Server=localhost;Database=x;Uid=u;Pwd=p",
        ["ORACLE"] = "Data Source=localhost/x;User Id=u;Password=p",
        ["ODBC"] = "Driver={x};Server=localhost",
        ["SQLITE"] = "Data Source=:memory:",
        ["MONGODB"] = "mongodb://localhost/x",
        ["NEO4J"] = "bolt://localhost:7687",
        ["API"] = "http://localhost/x",
        ["AZURE_BLOB"] = "UseDevelopmentStorage=true",
        ["WEBHOOK"] = "http://localhost/x",
        ["KAFKA"] = "localhost:9092",
        ["SNOWFLAKE"] = "account=x;user=u;password=p",
    };

    public static TheoryData<string> Names()
    {
        var services = DependencyInjectionSetup.BuildServiceProvider();
        return new TheoryData<string>(services.GetServices<IConnector>().Select(c => c.Name));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task ConnectorAndDataSourceDeclareTheSame(string name)
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var connector = services.GetRequiredService<IConnectorRegistry>().GetConnector(name)!;
        var contract = connector.DescribeWrites(NoOptions);

        Assert.NotEqual(ReplaceMethod.Undeclared, contract.Replace);
        Assert.NotEqual(ChangeMethod.Undeclared, contract.Change);
        Assert.All(contract.Notices, n => Assert.False(string.IsNullOrWhiteSpace(n.Code) || string.IsNullOrWhiteSpace(n.Text)));

        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (name == "BIGQUERY") options["PROJECT_ID"] = "x";
        if (name == "FTP_CONN") (options["USER"], options["ALLOW_PLAINTEXT_AUTH"]) = ("u", "ON");
        await using var source = connector.CreateDataSource(services.GetRequiredService<Evaluator>(), Targets.GetValueOrDefault(name, "x.dat"), options);
        Assert.Equivalent(contract, source.Writes, strict: true);
        Assert.Equal(contract.Change == ChangeMethod.ByRow, source is IRowChanges);
        Assert.Equal(contract.Change is ChangeMethod.CheckedRewrite or ChangeMethod.ByRow, source is ICheckedReplacement); // TRANSFORM still rewrites
    }

    /// <summary>
    /// Engine files that may name a connector. Do not add one for a write: extend <see cref="WriteContract"/> instead.
    /// </summary>
    private static readonly Dictionary<string, string> MayNameAConnector = new(StringComparer.Ordinal)
    {
        ["Evaluator.Expressions.cs"] = "SQL dialects",
        ["Services/QueryCompiler.cs"] = "SQL dialects",
        ["Services/PushdownEngine.cs"] = "SQL dialects: functions that SQLite lacks",
        ["Handlers/AlterTableStatementHandler.cs"] = "SQL dialects: ALTER TABLE syntax",
        ["Lineage/OpenLineageExporter.cs"] = "the names that OpenLineage gives to systems",
        ["Evaluator.cs"] = "which connections reach the network",
        ["Evaluator.Validation.cs"] = "schemas that belong to a database",
        ["Handlers/AlterConnectionStatementHandler.cs"] = "which connections have a path",
        ["Handlers/FileOperationStatementHandler.cs"] = "which connections have a path",
        ["Services/FileConnectorOptionValidator.cs"] = "the options of the file formats",
        ["Engines/StarSources.cs"] = "the DIRECTORY function, and the old column names of a directory listing",
        ["Functions/FileFunctions.cs"] = "a function that lists Excel sheets",
        ["Handlers/BulkInsertStatementHandler.cs"] = "the format that BULK INSERT reads",
        ["Handlers/CreateDatasetStatementHandler.cs"] = "the format that datasets are stored in",
        ["Handlers/RefreshDatasetStatementHandler.cs"] = "the format that datasets are stored in",
        ["Handlers/UseDatasetStatementHandler.cs"] = "the format that datasets are stored in",
        ["Handlers/CreateConnectionStatementHandler.cs"] = "the mock connection that WHAT_IF uses",
        ["Storage/EngineCatalogDataSources.cs"] = "where a catalog row comes from, not a connector",
        ["Handlers/NativeCapture.cs"] = "connections that return one result only",
    };

    [Fact]
    public async Task TheEngineNamesNoConnector_OutsideTheListedFiles()
    {
        await using var services = (ServiceProvider)DependencyInjectionSetup.BuildServiceProvider();
        var names = services.GetServices<IConnector>().Select(c => $"\"{c.Name}\"").ToList();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ETL-SQL.slnx"))) root = root.Parent!;
        var engine = Path.Combine(root.FullName, "src", "ETL-SQL.Engine");

        var found = Directory.EnumerateFiles(engine, "*.cs", SearchOption.AllDirectories)
            .Select(file => (Name: Path.GetRelativePath(engine, file).Replace('\\', '/'), Text: File.ReadAllText(file)))
            .Where(file => !file.Name.StartsWith("obj/") && !file.Name.StartsWith("bin/")
                && names.Any(name => file.Text.Contains(name, StringComparison.Ordinal)))
            .Select(file => file.Name);
        Assert.Equal(MayNameAConnector.Keys.Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
    }
}
