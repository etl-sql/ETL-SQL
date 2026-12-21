using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Architecture;

/// <summary>
/// Pins the source files that can open a protected value. A new one needs a reason here and a
/// security review: everything else in the engine handles the carrier, which shows only a mask.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class ProtectedValueRevealTests
{
    private static readonly string Source =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src"));

    // Files that open the carrier themselves: to compute (the result is protected again, or is a comparison,
    // a size or a branch), to authenticate, or to seal.
    private static readonly string[] OpensTheCarrier =
    [
        "ETL-SQL.Core/Data/CompoundKey.cs",
        "ETL-SQL.Core/Data/DataModel.cs",
        "ETL-SQL.Core/Data/EvaluationUtils.cs",
        "ETL-SQL.Core/Data/SubqueryResult.cs",
        "ETL-SQL.Engine/Engines/RowPacker.cs",
        "ETL-SQL.Engine/Evaluator.Expressions.cs",
        "ETL-SQL.Engine/ExpressionEvaluator.cs",
        "ETL-SQL.Engine/Handlers/DeclareStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/UsePasswordStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/WaitForStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/WhileStatementHandler.cs",
        "ETL-SQL.Engine/ProtectionScope.cs",
        "ETL-SQL.Engine/Services/RowExpressionCompiler.cs",
        "ETL-SQL.Engine/Services/VariableScopeManager.cs",
    ];

    // Files that ask the evaluator for a credential: a key or password parameter, or a connection credential.
    private static readonly string[] AsksForACredential =
    [
        "ETL-SQL.Core/Data/ProtectionBoundary.cs",
        "ETL-SQL.Engine/Evaluator.Expressions.cs",
        "ETL-SQL.Engine/Handlers/CreatePgpKeyPairStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/CreateSshKeyPairStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/DirectoryOperationStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/ExecuteToolStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/FileOperationStatementHandler.cs",
        "ETL-SQL.Engine/Handlers/TransformStatementHandler.cs",
    ];

    [Fact]
    public void OnlyTheListedFiles_OpenAProtectedValue() =>
        Assert.Equal(OpensTheCarrier, FilesWith(@"RevealCapability\.[A-Z]"));

    [Fact]
    public void OnlyTheListedFiles_AskForACredential() =>
        Assert.Equal(AsksForACredential, FilesWith(@"decryptSensitive:\s*true"));

    private static string[] FilesWith(string pattern) => Directory
        .EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories)
        .Where(file => !Regex.IsMatch(file, @"[\\/](bin|obj)[\\/]"))
        .Where(file => Regex.IsMatch(File.ReadAllText(file), pattern))
        .Select(file => Path.GetRelativePath(Source, file).Replace('\\', '/'))
        .OrderBy(file => file, StringComparer.Ordinal)
        .ToArray();
}
