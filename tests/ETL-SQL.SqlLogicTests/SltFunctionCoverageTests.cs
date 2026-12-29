using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.SqlLogicTests;

/// <summary>Runs in the default lane: each function is in an SLT file, or is listed here with a reason (#348).</summary>
public class SltFunctionCoverageTests
{
    private static readonly Dictionary<string, string[]> WithoutSlt = new()
    {
        ["It needs a file or a folder."] =
        [
            "ARCHIVE_LIST", "DIRECTORY", "DIRECTORY_EXISTS", "EXCEL_SHEET_LIST", "FILE_CREATED", "FILE_EXISTS", "FILE_HASH",
            "FILE_LINE_COUNT", "FILE_LIST", "FILE_MODIFIED", "FILE_SIZE"
        ],
        ["It needs a remote server or a connection."] =
        [
            "CONNECTION_PROPERTY", "REMOTE_DIRECTORY_EXISTS", "REMOTE_FILE_EXISTS", "REMOTE_FILE_LIST", "REMOTE_FILE_MODIFIED",
            "REMOTE_FILE_SIZE"
        ],
        ["The result depends on the host, the tenant, the user or the job."] =
        [
            "CURRENT_TENANT", "ENV", "GET_JOB_STATE", "HAS_GROUP", "HAS_ROLE", "IS_SANDBOX", "SET_JOB_STATE", "TENANT_ID",
            "USER_GROUPS", "USER_ROLES"
        ]
    };

    [Fact]
    public void Every_function_is_in_an_slt_file_or_has_a_reason()
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = SltTests.FindRoot()!;
        foreach (var file in Directory.EnumerateFiles(root, "*.test", SearchOption.AllDirectories))
        {
            if (Path.GetRelativePath(root, file).StartsWith("index", StringComparison.Ordinal)) continue;
            foreach (var line in File.ReadLines(file))
                if (!line.StartsWith('#'))
                    foreach (Match call in Regex.Matches(line, @"[A-Za-z_][A-Za-z0-9_.]*(?=\s*\()|\b(CURRENT_\w+|SYSDATE)\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                        words.Add(call.Value);
        }

        var functions = SltRunner.Functions().GetRegisteredNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = functions.Where(name => !words.Contains(name)).Select(name => name.ToUpperInvariant());
        Assert.Equal(WithoutSlt.Values.SelectMany(names => names).Order(StringComparer.Ordinal), left.Order(StringComparer.Ordinal));
    }
}
