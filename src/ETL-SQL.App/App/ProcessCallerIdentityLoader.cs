using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Multitenancy;
using ETL_SQL.Core.Spill;

namespace ETL_SQL.App;

/// <summary>
/// Child-side bootstrap for signed caller identity envelopes written by <c>ProcessJobExecutor</c>.
/// Reads once, deletes the temp file before execution, and rejects missing, expired, altered,
/// mismatched, or replayed envelopes. The envelope is verified with the per-run key the parent
/// minted for this run only; the child never holds the Orchestrator's identity-signing secret.
/// </summary>
internal static class ProcessCallerIdentityLoader
{
    /// <summary>
    /// Reads the one-shot per-run envelope key from the environment and removes it from this
    /// process, so script text that runs afterwards cannot read it through <c>ENV()</c>.
    /// </summary>
    public static string? TakeKeyFromEnvironment()
    {
        var key = Environment.GetEnvironmentVariable(ProcessCallerIdentityEnvelope.EnvKey);
        if (key is not null)
            Environment.SetEnvironmentVariable(ProcessCallerIdentityEnvelope.EnvKey, null);
        return key;
    }

    public static async Task<ExecutionIdentity?> ReadAndConsumeAsync(
        string scriptPath,
        string? envelopeFileOverride,
        string? expectedJobId,
        string? identityKey,
        CancellationToken cancellationToken = default,
        byte[]? scriptBytes = null,
        Action<TenantStorageCapability>? acceptStorage = null,
        bool resume = false)
    {
        var required = Environment.GetEnvironmentVariable(ProcessCallerIdentityEnvelope.EnvRequired);
        var envFile = Environment.GetEnvironmentVariable(ProcessCallerIdentityEnvelope.EnvFile);
        var targetFile = !string.IsNullOrWhiteSpace(envelopeFileOverride)
            ? envelopeFileOverride.Trim()
            : envFile;

        if (string.IsNullOrWhiteSpace(required) && string.IsNullOrWhiteSpace(targetFile))
            return null;

        if (required is not null && required != "1")
            throw new UnauthorizedAccessException("Invalid caller identity protocol requirement.");

        if (string.IsNullOrWhiteSpace(targetFile))
            throw new UnauthorizedAccessException("Required caller identity envelope path is missing.");

        var file = new FileInfo(targetFile);
        if (!file.Exists
            || file.Length == 0
            || file.Length > ProcessCallerIdentityEnvelope.MaximumBytes
            || (file.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException("Required caller identity envelope is missing or invalid.");
        }

        string signedEnvelope;
        try
        {
            signedEnvelope = (await File.ReadAllTextAsync(file.FullName, cancellationToken).ConfigureAwait(false)).Trim();
        }
        finally
        {
            try
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) == 0 && File.Exists(file.FullName))
                    File.Delete(file.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UnauthorizedAccessException("Unable to retire the caller identity envelope.");
            }
        }

        scriptBytes ??= await File.ReadAllBytesAsync(scriptPath, cancellationToken).ConfigureAwait(false);
        var scriptHash = ProcessCallerIdentityEnvelope.ComputeScriptHash(scriptBytes);
        var directory = Path.GetDirectoryName(Path.GetFullPath(scriptPath))!;
        var parent = ETL_SQL.Services.SecurityService.ResolvePathSymlinks(directory);
        string? storageId = null;
        var identity = ProcessCallerIdentityEnvelope.ValidateAndConsume(
            signedEnvelope,
            identityKey ?? string.Empty,
            scriptHash,
            expectedJobId,
            stagedDirectory: parent,
            acceptStorageRun: id => storageId = id);
        if (storageId is not null)
        {
            if (resume || acceptStorage is null || !string.Equals(file.DirectoryName, directory, StringComparison.Ordinal)
                || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Invalid worker storage directory.");

            var root = Path.Combine(parent, storageId);
            // The private parent is outside both writable grants. Claim the run
            // once across processes, including two children racing the same token.
            try
            {
                await using var claim = new FileStream(root + ".claimed", FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                throw new UnauthorizedAccessException("Worker storage claim refused.");
            }
            if (Path.Exists(root))
                throw new UnauthorizedAccessException("Worker storage has already been allocated.");
            Directory.CreateDirectory(root);
            // Names this process, so that a cleanup leaves the folder alone while it works, even when the
            // Orchestrator that started it is gone. Not held open: a warm runner outlives its runs.
            SpillRootOwnership.Claim(root).Dispose();
            var authority = TenantStorageHostAuthority.FromServerContext(
                TenantContext.FromVerifiedCredential(identity.TenantId!),
                Path.Combine(root, "checkpoints"), Path.Combine(root, "scratch"), []);
            var capability = authority.CreateRunCapability(storageId);
            foreach (var grant in capability.Grants)
                if (!grant.CanonicalRoot.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("Invalid worker storage root.");
            acceptStorage(capability);
        }
        return identity;
    }
}
