using System.Collections;
using System.Reflection;
using ETL_SQL.Core;
using ETL_SQL.Core.Parser;
using Xunit;

namespace ETL_SQL.SqlLogicTests;

/// <summary>Runs in the default lane: each kind of statement is in an SLT file, or is listed here with a reason (#348).</summary>
public class SltStatementCoverageTests
{
    private const string Suffix = "Statement";

    private static readonly Dictionary<string, string[]> WithoutSlt = new()
    {
        ["It needs a file or a folder."] =
        [
            "BulkInsert", "ConvertFileEncoding", "CreatePgpKeyPair", "CreateSshKeyPair", "DirectoryOperation",
            "ExportDataset", "ExportPortalConfiguration", "ExportReport", "ExportScript", "Export",
            "FileOperation", "Lint", "MergeFiles", "ReplayQuarantine", "RunScript", "SplitFile",
            "SyncDirectory", "VerifyFileIntegrity", "WaitForFile"
        ],
        ["It needs a job or a bundle, and the orchestrator runs those."] =
        [
            "AlterCatalogObject", "AlterJobAttachment", "AlterJob", "AssertJob", "CreateJob",
            "CreateNotification", "CreatePortalRefreshJob", "CreateSchedule", "DisableJob", "DropCatalogObject",
            "DropJob", "DropPortalRefreshJob", "EnableJob", "KillJob", "PublishBundle",
            "SetCatalogObjectEnabled", "ShowBundleDependencies", "ShowBundleFiles", "ShowBundleVersions",
            "ShowJobHistory", "ShowJobState", "ShowJobs", "ShowLineageHistoryForJob", "ShowLocks",
            "ShowPublishedBundles", "TriggerJob", "ValidateBundle"
        ],
        ["It belongs to the Portal or to a report."] =
        [
            "AddUserToPortalGroup", "AlterPortalAlertNotification", "AlterPortalAlert", "AlterPortalDataset",
            "AlterPortalFolder", "AlterPortalReport", "AlterPortalSubscription", "AlterPortalUser",
            "AlterReportObject", "CreateBinding", "CreateBookmark", "CreateButton", "CreateContainer",
            "CreateDataset", "CreateNavigation", "CreatePage", "CreatePortalAlert", "CreatePortalEmbedToken",
            "CreatePortalFolder", "CreatePortalGroup", "CreatePortalSavedView", "CreatePortalShareLink",
            "CreatePortalSubscription", "CreatePortalTool", "CreatePortalUser", "CreateStyle", "CreateTemplate",
            "CreateTheme", "CreateVisual", "DisconnectPortalUser", "DropPortalAlert", "DropPortalDataset",
            "DropPortalFolder", "DropPortalGroup", "DropPortalReport", "DropPortalSavedView",
            "DropPortalSnapshot", "DropPortalSubscription", "DropPortalTool", "DropPortalUser",
            "DropReportObject", "FavoritePortalReport", "GenerateJwtSecret", "GrantBinding",
            "GrantPortalDatasetPermission", "GrantPortalPermission", "PublishDataset", "PublishPortalReport",
            "RebuildPortalSnapshot", "RefreshDataset", "RefreshPortalDataset", "RefreshPortalReport",
            "RestartPortal", "RevokeBinding", "RevokePortalDatasetPermission", "RevokePortalEmbedToken",
            "RevokePortalPermission", "RevokePortalShareLink", "RevokePortalTokens", "SearchPortalCatalog",
            "SetPortalAlertEnabled", "SetReportMetadata", "SetTemplatePath", "ShowActivePortalSessions",
            "ShowDatasets", "ShowEffectivePortalPermissions", "ShowPortalAlerts", "ShowPortalAudit",
            "ShowPortalEmbedTokens", "ShowPortalFavorites", "ShowPortalOperationalMetrics",
            "ShowPortalRecentReports", "ShowPortalReportDependencies", "ShowPortalReportHistory",
            "ShowPortalReport", "ShowPortalReports", "ShowPortalSavedViews", "ShowPortalShareLinks",
            "ShowPortalUsageMetrics", "ShowPortalUsers", "ShutdownPortal", "UnfavoritePortalReport",
            "UseDataset", "ValidatePortalReport"
        ],
        ["It needs a remote server or a connection."] =
        [
            "AlterConnection", "CreateConnection", "DockerAction", "Docker", "DropConnection", "Email", "Exec",
            "ExecutePushdown", "ExecuteRemoteBlock", "ExecuteTool", "FileTransfer", "SetConnectionEncryption",
            "SetNoSaveConnection", "ShowConnectionConfig", "ShowConnections", "TestConnection"
        ],
        ["It returns no data of a table: it reads or changes the session, the settings or the metadata."] =
        [
            "ClearSession", "CreateLineage", "CreateTag", "DeleteLineage", "DeleteTag", "Explain", "Help",
            "Lineage", "RequireVersion", "SetAllowPlaintextSecrets", "SetNoSaveSensitive", "SetPersist",
            "SetProfiling", "SetScriptHashPolicy", "SetSecurityOverride", "SetShowPassword", "SetSpillOption",
            "ShowDataQualityRules", "ShowHostMetrics", "ShowLineageHistoryForMissingTags",
            "ShowLineageHistoryForTable", "ShowLineageHistoryForTag", "ShowProfile", "ShowProtectedData",
            "ShowSafeZones", "ShowSessions", "ShowTables", "ShowVariables", "ShowVersion", "ShowViews",
            "UsePassword"
        ]
    };

    [Fact]
    public void Every_statement_is_in_an_slt_file_or_has_a_reason()
    {
        var seen = new HashSet<Type>();
        var root = SltTests.FindRoot()!;
        foreach (var file in Directory.EnumerateFiles(root, "*.test", SearchOption.TopDirectoryOnly))
            foreach (var record in SltParser.ParseFile(file))
                if (record is { ExpectSuccess: true, Sql: { Length: > 0 } sql })
                    Collect(new Parser(new Lexer(sql).Tokenize(), sql).Parse(), seen);

        var all = typeof(Statement).Assembly.GetTypes().Where(type => type.IsSubclassOf(typeof(Statement)) && !type.IsAbstract);
        var left = all.Where(type => !seen.Contains(type)).Select(type => type.Name.Replace(Suffix, "", StringComparison.Ordinal));
        Assert.Equal(WithoutSlt.Values.SelectMany(names => names).Order(StringComparer.Ordinal), left.Order(StringComparer.Ordinal));
    }

    private static void Collect(object? value, HashSet<Type> seen)
    {
        if (value is IEnumerable items and not string)
        {
            foreach (var item in items) Collect(item, seen);
        }
        else if (value is AstNode)
        {
            seen.Add(value.GetType());
            foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                if (property.GetIndexParameters().Length == 0 && !property.PropertyType.IsValueType && property.PropertyType != typeof(string))
                    Collect(property.GetValue(value), seen);
        }
    }
}
