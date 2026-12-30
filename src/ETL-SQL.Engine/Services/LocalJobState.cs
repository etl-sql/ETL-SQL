using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Engine.Services;

/// <summary>
/// The state of a run that is not an Orchestrator job: a <c>.etlstate.json</c> file next to the script that was started
/// (<see cref="IExecutionContext.JobStateScriptPath"/>). A script that it calls reads and saves the same state (#605).
/// </summary>
internal static class LocalJobState
{
    internal static StringComparer KeyComparer(IExecutionContext context) =>
        context.CaseSensitiveComparison ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    /// <summary>
    /// The saved value, or null. A key that the started script does not have is read from the file of the script that
    /// runs now: before 0.24 a called script read only that file, so an existing mark must still count.
    /// </summary>
    /// <exception cref="FileSystemPolicyDeniedException">The file access rules refuse a state file.</exception>
    /// <exception cref="ExecutionException">
    /// A state file is there but can't be read. The run must not go on as if nothing was saved: it would load every row again.
    /// </exception>
    public static string? Read(IExecutionContext context, string key)
    {
        return ReadFile(context, context.JobStateScriptPath, key) ?? ReadFile(context, context.CurrentScriptPath, key);
    }

    // COMPAT_BREAK: 0.25
    private static bool StateFileExists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                throw new IOException("Expected a state file, found a directory.");
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private static void CheckLegacyState(IExecutionContext context, string scriptPath, string path)
    {
        // The legacy name drops the extension, so ownership cannot be inferred.
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        bool Exists(string file) => StateFileExists(authorizer.Authorize(context, file,
            FileSystemAccessKind.Read, validateFileType: false).CanonicalPath);

        var legacy = Path.ChangeExtension(scriptPath, ".etlstate");
        if (!Exists(path) && Exists(legacy))
            throw new ExecutionException(
                $"The legacy state file '{legacy}' may belong to another script. Verify ownership and rename it to " +
                $"'{path}' for this script, or archive it to start fresh and reload rows.");
    }

    private static string? ReadFile(IExecutionContext context, string? scriptPath, string key)
    {
        if (string.IsNullOrEmpty(scriptPath)) return null;
        var stateFile = scriptPath + ".etlstate.json"; // COMPAT_BREAK: 0.25
        try
        {
            CheckLegacyState(context, scriptPath, stateFile);
            return ReadAll(context, stateFile)?.GetValueOrDefault(key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new ExecutionException(
                $"The saved state in '{stateFile}' could not be read: {ex.Message} Without it, the run would load all rows "
                + "again. Correct the file, or delete it to start from the beginning.", ex);
        }
    }

    /// <summary>
    /// Adds the changes of a run that ended without an error to the state file next to its script.
    /// </summary>
    /// <exception cref="ExecutionException">
    /// The state was not saved. The run fails, because the next one starts from the old state and loads the same rows again.
    /// </exception>
    public static void Save(IExecutionContext context, IReadOnlyDictionary<string, string> changes)
    {
        if (string.IsNullOrEmpty(context.CurrentScriptPath)) return;
        if (HostedExecution.IsChildProcess)
        {
            // Not a run of a job, or a sandbox that can't reach the job's state (#613).
            context.Logger.Warning("The saved state of this run is not kept (WATERMARK, SET_JOB_STATE): the next run starts without it.");
            return;
        }

        var stateFile = context.CurrentScriptPath + ".etlstate.json";
        try
        {
            var scriptDir = Path.GetDirectoryName(Path.GetFullPath(context.CurrentScriptPath));
            if (string.IsNullOrEmpty(scriptDir) || !SafePath.IsWithinRoot(scriptDir, stateFile))
                throw new ExecutionException("Refusing to write local job state outside the current script directory.");
            context.SecurityService.ValidateWriteAccess(stateFile);
            CheckLegacyState(context, context.CurrentScriptPath, stateFile);

            var state = new Dictionary<string, string>(KeyComparer(context));
            foreach (var (key, value) in ReadAll(context, stateFile) ?? []) state[key] = value;
            foreach (var (key, value) in changes) state[key] = value;
            var policy = new FileSystemPolicyAuthorizer(context.SecurityService);
            var destination = policy.Authorize(context, stateFile, FileSystemAccessKind.Write, validateFileType: false);
            var directory = Path.GetDirectoryName(destination.CanonicalPath)!;
            var temporary = policy.Authorize(context, Path.Combine(directory, $".{Guid.NewGuid():N}.etlstate.json"),
                FileSystemAccessKind.Write, validateFileType: false);
            var pending = false;
            try
            {
                using (var stream = policy.OpenValidatedWrite(context, temporary, failIfExists: true))
                {
                    pending = true;
                    JsonSerializer.Serialize(stream, state, s_indented);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary.CanonicalPath, destination.CanonicalPath, overwrite: true);
                pending = false;
            }
            finally
            {
                if (pending) policy.DeleteValidatedFile(context, temporary);
            }
        }
        catch (Exception ex)
        {
            throw new ExecutionException(
                $"The state of this run could not be saved in '{stateFile}': {ex.Message} Rows that the run has already "
                + "written stay there. Correct this before the next run, or that run can load the same rows again.", ex);
        }
    }

    /// <summary>Everything a state file holds, or null without one. The script's own path does not allow this file.</summary>
    public static Dictionary<string, string>? ReadAll(IExecutionContext context, string stateFile)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        var allowed = authorizer.Authorize(context, stateFile, FileSystemAccessKind.Read, validateFileType: false);
        if (!StateFileExists(allowed.CanonicalPath)) return null;
        using var stream = authorizer.OpenValidatedRead(context, allowed);
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a state object.");
        var state = new Dictionary<string, string>(KeyComparer(context));
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.String) throw new JsonException("Expected a state string.");
            var value = entry.Value.GetString()!;
            if (!state.TryAdd(entry.Name, value) && state[entry.Name] != value)
                throw new JsonException("Conflicting values for the same job state key. Reconcile the saved keys before retrying.");
        }
        return state;
    }
}
