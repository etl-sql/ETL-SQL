using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using ETL_SQL.Common;
using ETL_SQL.Core.Common;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// Ensures file connectors and dataset features use <see cref="FileConnectorPathHelper.CreatePrivateWorkPath"/>
/// and <see cref="TempFileHelper.SafeDelete"/> instead of creating temporary files or folders directly (#340).
/// </summary>
public class PrivateTempFolderHelperSweepTests
{
    private static readonly Regex DirectTempCreation = new(
        @"\b(?:Directory\s*\.\s*CreateTempSubdirectory|Path\s*\.\s*GetTempFileName|Path\s*\.\s*GetTempPath)\s*\(",
        RegexOptions.Compiled);

    [Fact]
    public void EveryFileConnectorAndDatasetFeatureUsesSharedPrivateTempHelper()
    {
        var sourceRoot = Path.Combine(FindRepoRoot(), "src");
        var findings = ScanForDirectTempCreation(sourceRoot);
        Assert.True(findings.Count == 0, string.Join(Environment.NewLine, findings));
    }

    [Fact]
    public void DirectTempCreationIsDetected_NegativeControl()
    {
        var temp = Path.Combine(Path.GetTempPath(), "etlsql-private-temp-sweep-" + Guid.NewGuid().ToString("N"));
        try
        {
            var connector = Path.Combine(temp, "ETL-SQL.Connectors.Files", "SyntheticConnector.cs");
            var handler = Path.Combine(temp, "ETL-SQL.Engine", "Handlers", "SyntheticDatasetHandler.cs");
            var service = Path.Combine(temp, "ETL-SQL.Portal", "Services", "SyntheticDatasetService.cs");

            Directory.CreateDirectory(Path.GetDirectoryName(connector)!);
            Directory.CreateDirectory(Path.GetDirectoryName(handler)!);
            Directory.CreateDirectory(Path.GetDirectoryName(service)!);

            File.WriteAllText(connector, """
                class SyntheticConnector
                {
                    string M()
                    {
                        var ok = FileConnectorPathHelper.CreatePrivateWorkPath();
                        // Path.GetTempPath()
                        var s = "Directory.CreateTempSubdirectory(\"x\")";
                        var dir = Directory.CreateTempSubdirectory("x");
                        return ok + dir.FullName + s;
                    }
                }
                """);

            File.WriteAllText(handler, """
                class SyntheticDatasetHandler
                {
                    string M() => Path.GetTempFileName();
                }
                """);

            File.WriteAllText(service, """
                class SyntheticDatasetService
                {
                    string M() => Path.GetTempPath();
                }
                """);

            var findings = ScanForDirectTempCreation(temp);
            Assert.Equal(3, findings.Count);
            Assert.Contains(findings, f => f.Contains("ETL-SQL.Connectors.Files/SyntheticConnector.cs:8", StringComparison.Ordinal)
                && f.Contains("Directory.CreateTempSubdirectory(", StringComparison.Ordinal));
            Assert.Contains(findings, f => f.Contains("ETL-SQL.Engine/Handlers/SyntheticDatasetHandler.cs:3", StringComparison.Ordinal)
                && f.Contains("Path.GetTempFileName(", StringComparison.Ordinal));
            Assert.Contains(findings, f => f.Contains("ETL-SQL.Portal/Services/SyntheticDatasetService.cs:3", StringComparison.Ordinal)
                && f.Contains("Path.GetTempPath(", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(temp))
                Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void CreatePrivateWorkPath_And_SafeDelete_CreatesAndRemovesPrivateFolder()
    {
        var path = FileConnectorPathHelper.CreatePrivateWorkPath();
        var folder = Path.GetDirectoryName(path);
        Assert.NotNull(folder);
        Assert.True(Directory.Exists(folder));
        Assert.StartsWith("etlsql-work-", Path.GetFileName(folder), StringComparison.Ordinal);

        File.WriteAllText(path, "transient plaintext");
        Assert.True(File.Exists(path));

        TempFileHelper.SafeDelete(path);
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(folder));

        var unusedPath = FileConnectorPathHelper.CreatePrivateWorkPath();
        var unusedFolder = Path.GetDirectoryName(unusedPath);
        Assert.NotNull(unusedFolder);
        Assert.True(Directory.Exists(unusedFolder));
        Assert.False(File.Exists(unusedPath));

        TempFileHelper.SafeDelete(unusedPath);
        Assert.False(Directory.Exists(unusedFolder));
    }

    private static List<string> ScanForDirectTempCreation(string sourceRoot)
    {
        var findings = new List<string>();
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            if (relative.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || relative.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || relative.Contains("/Migrations/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isFileConnector = relative.StartsWith("ETL-SQL.Connectors.Files/", StringComparison.OrdinalIgnoreCase);
            var isDatasetFeature = Path.GetFileName(relative).Contains("Dataset", StringComparison.OrdinalIgnoreCase);
            if (!isFileConnector && !isDatasetFeature)
                continue;

            var code = BlankLiteralsAndComments(File.ReadAllText(file));
            foreach (Match match in DirectTempCreation.Matches(code))
            {
                var line = code.AsSpan(0, match.Index).Count('\n') + 1;
                var call = Regex.Replace(match.Value, @"\s+", "");
                findings.Add($"{relative}:{line} {call} creates a temporary file or folder directly instead of using FileConnectorPathHelper.CreatePrivateWorkPath");
            }
        }

        return findings;
    }

    private static string BlankLiteralsAndComments(string text)
    {
        var chars = text.ToCharArray();
        var i = 0;
        while (i < text.Length)
        {
            int end;
            if (text.AsSpan(i).StartsWith("//"))
            {
                end = text.IndexOf('\n', i);
                end = end < 0 ? text.Length : end;
            }
            else if (text.AsSpan(i).StartsWith("/*"))
            {
                end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
            }
            else if (text.AsSpan(i).StartsWith("\"\"\""))
            {
                end = text.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 3;
            }
            else if (text[i] is '"' or '\'')
            {
                var quote = text[i];
                var verbatim = i > 0 && text[i - 1] == '@' || i > 1 && text[i - 2] == '@';
                end = i + 1;
                while (end < text.Length && text[end] != quote)
                    end += !verbatim && text[end] == '\\' ? 2 : 1;
                if (verbatim && end + 1 < text.Length && text[end + 1] == quote)
                {
                    while (end + 1 < text.Length && text[end + 1] == quote)
                    {
                        end += 2;
                        while (end < text.Length && text[end] != quote) end++;
                    }
                }
                end = Math.Min(end + 1, text.Length);
            }
            else
            {
                i++;
                continue;
            }

            for (var k = i; k < end; k++)
            {
                if (chars[k] != '\n' && chars[k] != '\r') chars[k] = ' ';
            }
            i = end;
        }
        return new string(chars);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
