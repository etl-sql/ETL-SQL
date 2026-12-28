using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// The state of a run that is not an Orchestrator job: a <c>.etlstate</c> file next to the script that was started
/// (<see cref="IExecutionContext.JobStateScriptPath"/>). A script that it calls reads and saves the same state (#605).
/// </summary>
internal static class LocalJobState
{
    /// <summary>
    /// The saved value, or null. A key that the started script does not have is read from the file of the script that
    /// runs now: before 0.24 a called script read only that file, so an existing mark must still count.
    /// </summary>
    /// <exception cref="FileSystemPolicyDeniedException">
    /// The file access rules refuse a state file. The run must not go on as if nothing was saved.
    /// </exception>
    public static string? Read(IExecutionContext context, string key)
    {
        try
        {
            return ReadFile(context, context.JobStateScriptPath, key) ?? ReadFile(context, context.CurrentScriptPath, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            context.Logger.Warning("Failed to read local job state: " + ex.Message);
            return null;
        }
    }

    private static string? ReadFile(IExecutionContext context, string? scriptPath, string key)
    {
        if (string.IsNullOrEmpty(scriptPath)) return null;
        return ReadAll(context, Path.ChangeExtension(scriptPath, ".etlstate"))?.GetValueOrDefault(key);
    }

    /// <summary>Everything a state file holds, or null without one. The script's own path does not allow this file.</summary>
    public static Dictionary<string, string>? ReadAll(IExecutionContext context, string stateFile)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        var allowed = authorizer.Authorize(context, stateFile, FileSystemAccessKind.Read, validateFileType: false);
        if (!File.Exists(allowed.CanonicalPath)) return null;
        using var stream = authorizer.OpenValidatedRead(context, allowed);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
    }
}
