using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ETL_SQL.Core;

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
    public static string? Read(IExecutionContext context, string key)
    {
        try
        {
            return ReadFile(context.JobStateScriptPath, key) ?? ReadFile(context.CurrentScriptPath, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            context.Logger.Warning("Failed to read local job state: " + ex.Message);
            return null;
        }
    }

    private static string? ReadFile(string? scriptPath, string key)
    {
        if (string.IsNullOrEmpty(scriptPath)) return null;
        var stateFile = Path.ChangeExtension(scriptPath, ".etlstate");
        if (!File.Exists(stateFile)) return null;
        var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(stateFile));
        return saved is not null && saved.TryGetValue(key, out var value) ? value : null;
    }
}
