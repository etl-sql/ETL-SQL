using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Core;
using ETL_SQL.Engine;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Docs;

/// <summary>The engine has every function that has a reference page (#403). Sixteen pages described functions that did not exist.</summary>
public sealed class DocumentedFunctionsExistTests
{
    [Fact]
    public async Task Every_function_in_the_reference_exists()
    {
        var functions = DocumentedFunctions();
        Assert.True(functions.Count > 200, $"Only {functions.Count} functions were found, so the search is wrong.");

        await using var evaluator = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<Evaluator>();
        var missing = new List<string>();
        foreach (var (name, page) in functions)
        {
            // The call may fail for another reason, such as the number of arguments. OVER finds the window functions.
            var plain = await ErrorOfAsync(evaluator, $"SELECT {name}(v) AS r FROM (SELECT 1 AS v) t;");
            if (!plain.Contains("Unknown function", StringComparison.Ordinal)) continue;
            var window = await ErrorOfAsync(evaluator, $"SELECT {name}(v) OVER (ORDER BY v) AS r FROM (SELECT 1 AS v) t;");
            // An empty message or a wrong argument means that OVER found it. Anything else is another way to refuse the call.
            if (window.Length > 0 && !window.Contains("argument", StringComparison.OrdinalIgnoreCase)) missing.Add($"{name} ({page})");
        }

        Assert.True(missing.Count == 0, "These functions have a page, but the engine does not have them: " + string.Join(", ", missing));
    }

    private static SortedDictionary<string, string> DocumentedFunctions()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "ETL-SQL.slnx"))) root = root.Parent;
        var folder = Path.Combine(root!.FullName, "docs", "reference", "functions");

        var functions = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories))
        {
            var syntax = Regex.Match(File.ReadAllText(file), @"^## Syntax\s*?\n(.*?)(?=^## |\z)", RegexOptions.Singleline | RegexOptions.Multiline);
            foreach (Match call in Regex.Matches(syntax.Groups[1].Value, @"^[ \t]*(?:SELECT[ \t]+)?([A-Z_][A-Z0-9_]+)\(", RegexOptions.Multiline))
                functions.TryAdd(call.Groups[1].Value, Path.GetRelativePath(folder, file));
        }
        return functions;
    }

    private static async Task<string> ErrorOfAsync(Evaluator evaluator, string sql)
    {
        try
        {
            await evaluator.Evaluate(new Lexer(sql).TokenizeToScript());
            return "";
        }
        catch (Exception error)
        {
            return error.ToString();
        }
    }
}
