using System;
using System.IO;
using System.Linq;
using Xunit;

namespace ETL_SQL.Tests.Architecture;

/// <summary>
/// The engine defines each type once, in <c>TypeCatalog</c> (docs/architecture/decisions/type-catalog.md).
/// These files still keep a list of type names of their own. A new list fails this test: ask the catalog
/// instead. Remove a file from the list when it uses the catalog.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class TypeListTests
{
    private static readonly string[] OwnLists =
    [
        "src/ETL-SQL.Analysis/Linting/Rules/BookmarkValidationRule.cs",
        "src/ETL-SQL.App/App/SpecExtractor.cs",
        "src/ETL-SQL.Connectors.Files/FlatFile/FlatFileDataSource.cs",
        "src/ETL-SQL.Core/Common/LanguageMetadata.cs",
        "src/ETL-SQL.Core/Data/ColumnBatchAdapter.cs",
        "src/ETL-SQL.Core/Data/DataSources.cs",
        "src/ETL-SQL.Core/Data/TypeConverter.cs",
        "src/ETL-SQL.Core/Services/TransformSchemaProjection.cs",
        "src/ETL-SQL.Engine/Handlers/ExpectSchemaStatementHandler.cs",
        "src/ETL-SQL.Engine/Handlers/TransformStatementHandler.cs",
        "src/ETL-SQL.Reporting/BookmarkApplicationService.cs"
    ];

    [Fact]
    public void No_new_file_keeps_its_own_list_of_types()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var separator = Path.DirectorySeparatorChar;
        var found = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{separator}obj{separator}") && !path.Contains($"{separator}bin{separator}")
                           && !path.Contains($"{separator}node_modules{separator}"))
            .Where(path => Path.GetFileName(path) != "TypeCatalog.cs")
            .Where(path => File.ReadAllText(path) is var text && text.Contains("\"BIGINT\"") && text.Contains("\"SMALLINT\"")
                && !text.Contains("TypeAnswers.Of(")) // what a connector does with each type: the catalog checks that it is complete
            .Select(path => Path.GetRelativePath(root, path).Replace(separator, '/'))
            .Order(StringComparer.Ordinal);

        Assert.Equal(OwnLists, found);
    }
}
