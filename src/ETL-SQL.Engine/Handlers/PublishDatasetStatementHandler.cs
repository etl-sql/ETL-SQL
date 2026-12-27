using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles PUBLISH DATASET &amp;name FROM '&lt;file&gt;' [INTO '&lt;folder&gt;'] [ACCESS PUBLIC|PRIVATE]
/// ENCRYPT = PASSWORD|KEYFILE — imports a portable EXPORTed file into the portal: decrypts once with
/// the supplied transport credential, re-encrypts with the portal at-rest key, and registers it.
/// The published copy is at-rest-encrypted (not movable); the author keeps the original export file.
/// Portal mode only.
/// </summary>
public class PublishDatasetStatementHandler(ILogger logger) : IStatementHandler
{
    private readonly ILogger _logger = logger;
    public Type SupportedStatementType => typeof(PublishDatasetStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (PublishDatasetStatement)statement;

        var registry = context is Evaluator e ? e.DatasetRegistry : null;
        if (registry == null)
            throw new ExecutionException(
                $"PUBLISH DATASET '{stmt.DatasetName}' requires portal mode.",
                null, stmt.Line, stmt.Column);

        // Validate the transport credential needed to decrypt the source file.
        if (stmt.EncryptionMode == DatasetEncryptionMode.Password && string.IsNullOrWhiteSpace(stmt.EncryptionPassword))
            throw new ExecutionException(
                $"PUBLISH DATASET '{stmt.DatasetName}': ENCRYPT = PASSWORD requires PASSWORD = '...'.",
                null, stmt.Line, stmt.Column);
        if (stmt.EncryptionMode == DatasetEncryptionMode.KeyFile && string.IsNullOrWhiteSpace(stmt.KeyFile))
            throw new ExecutionException(
                $"PUBLISH DATASET '{stmt.DatasetName}': ENCRYPT = KEYFILE requires KEYFILE = '...'.",
                null, stmt.Line, stmt.Column);
        if (stmt.EncryptionMode is not (DatasetEncryptionMode.Password or DatasetEncryptionMode.KeyFile))
            throw new ExecutionException(
                $"PUBLISH DATASET '{stmt.DatasetName}' requires the transport credential the file was exported with: ENCRYPT = PASSWORD or KEYFILE.",
                null, stmt.Line, stmt.Column);

        // KEYFILE is a script-selected path: authorize it like any other read before use.
        var keyFile = stmt.EncryptionMode == DatasetEncryptionMode.KeyFile
            ? DatasetTransport.AuthorizeKeyFile(context, stmt.KeyFile!)
            : null;

        TagGovernanceRuntimePolicy.EnforceDatasetPublish(
            stmt.DatasetName,
            stmt.AccessLevel,
            TagGovernanceRuntimePolicy.CollectGlobalTags(context),
            stmt.Line,
            stmt.Column);

        if (await registry.Exists(stmt.DatasetName))
            throw new ExecutionException(
                $"PUBLISH DATASET '{stmt.DatasetName}': a dataset with that global name already exists.",
                null, stmt.Line, stmt.Column);

        var sourcePath = context.ResolvePath(stmt.SourcePath);
        if (!sourcePath.EndsWith(".etlds", StringComparison.OrdinalIgnoreCase))
        {
            if (sourcePath.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase))
                sourcePath = sourcePath.Substring(0, sourcePath.Length - 8);
            else if (sourcePath.EndsWith(".parquet.enc", StringComparison.OrdinalIgnoreCase))
                sourcePath = sourcePath.Substring(0, sourcePath.Length - 12);
            else if (sourcePath.EndsWith(".enc", StringComparison.OrdinalIgnoreCase))
                sourcePath = sourcePath.Substring(0, sourcePath.Length - 4);

            if (!sourcePath.EndsWith(".etlds", StringComparison.OrdinalIgnoreCase))
                sourcePath += ".etlds";
        }
        sourcePath = new FileSystemPolicyAuthorizer(context.SecurityService)
            .Authorize(context, sourcePath, FileSystemAccessKind.Read, validateFileType: false)
            .CanonicalPath;
        if (!File.Exists(sourcePath))
            throw new ExecutionException(
                $"PUBLISH DATASET '{stmt.DatasetName}': source file not found: '{sourcePath}'.",
                null, stmt.Line, stmt.Column);

        var callerCtx = (context as Evaluator)?.DatasetCallerContext ?? "";
        var callerUserId = ParseUserId(callerCtx);
        var targetFolder = stmt.TargetFolder ?? "";

        var publishTarget = await registry.AuthorizePublishAsync(targetFolder, callerCtx);
        if (publishTarget == null)
        {
            await registry.AuditPublishAsync(
                callerUserId,
                stmt.DatasetName,
                targetFolder,
                succeeded: false,
                "target folder was not found or caller lacks Manage permission");
            throw new ExecutionException(
                $"PUBLISH DATASET '{stmt.DatasetName}': target folder was not found or the caller lacks Manage permission.",
                null, stmt.Line, stmt.Column);
        }

        if (context.IsWhatIf)
        {
            context.Log($"WHAT IF: Would publish dataset '{stmt.DatasetName}' to '{publishTarget.FolderPath}'.", ConsoleColor.Yellow);
            return;
        }

        int? allocatedId = null;
        try
        {
            // Register first to allocate the stable Id the at-rest filename is keyed on.
            var metadata = new DatasetMetadata
            {
                Name = stmt.DatasetName,
                FolderPath = publishTarget.FolderPath,
                FolderId = publishTarget.FolderId,
                ParquetFilePath = "",
                SourceQuery = "",                        // published snapshots have no source to re-run
                AccessLevel = stmt.AccessLevel,
                CreatedBy = publishTarget.OwnerUserId,
                LastRefresh = DateTime.UtcNow,
                RowCount = 0                          // unknown for an imported snapshot
            };
            var id = await MutationGuard.RegisterDatasetAsync(registry, metadata);
            allocatedId = id;
            var atRestPath = registry.NewDatasetFilePath(id, stmt.DatasetName);
            using var fileTransaction = DatasetFileTransaction.Create(atRestPath, "PUBLISH DATASET");

            var transport = EncryptionOptions.ForDatasetFile(BuildTransportOptions(stmt, keyFile));
            using var datasetKey = await DatasetKeyResolution.ResolveAsync(context);
            var atRest = EncryptionOptions.ForDatasetFile(BuildAtRestOptions(datasetKey.Password));

            var tempPlain = FileConnectorPathHelper.CreatePrivateWorkPath();
            try
            {
                // Decrypt the portable file once with the transport credential, then re-encrypt at rest.
                await transport.DecryptFileAsync(sourcePath, tempPlain, context.CancellationToken);
                await atRest.EncryptFileAsync(tempPlain, fileTransaction.StagingPath, context.CancellationToken);
                fileTransaction.Commit();
            }
            finally
            {
                TempFileHelper.SafeDelete(tempPlain, _logger);
            }

            metadata.Id = id;
            metadata.ParquetFilePath = atRestPath;
            metadata.AtRestKeyVersion = datasetKey.Version;
            await MutationGuard.RegisterDatasetAsync(registry, metadata);
            fileTransaction.Complete();
        }
        catch
        {
            if (allocatedId is int unfinished)
            {
                try
                {
                    await MutationGuard.DeleteUnfinishedDatasetAsync(registry, unfinished, stmt.DatasetName);
                }
                catch
                {
                    // Preserve the original publish failure. Startup reconciliation removes
                    // any empty-path row or managed file left by an interrupted rollback.
                }
            }
            await registry.AuditPublishAsync(
                callerUserId,
                stmt.DatasetName,
                publishTarget.FolderPath,
                succeeded: false,
                "publish processing failed");
            throw;
        }

        await registry.AuditPublishAsync(
            callerUserId,
            stmt.DatasetName,
            publishTarget.FolderPath,
            succeeded: true);

        _logger.Debug("PUBLISH DATASET '{Name}': imported from {Path} and re-encrypted at rest.", stmt.DatasetName, sourcePath);
        context.Log(
            $"Dataset '{stmt.DatasetName}' published. The portal copy is encrypted with the portal at-rest key " +
            "and is not movable — keep your original export file if you need to move it again.",
            ConsoleColor.Yellow);
    }

    // Parses "UserId=<n>" from the caller context; admin/system or unparseable → no personal owner.
    private static int? ParseUserId(string callerPermissions)
    {
        foreach (var part in callerPermissions.Split(new[] { ';', ',', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length == 2 && kv[0].Equals("UserId", StringComparison.OrdinalIgnoreCase) && int.TryParse(kv[1], out var id))
                return id;
        }
        return null;
    }

    private static Dictionary<string, string> BuildAtRestOptions(string? atRestKey) =>
        string.IsNullOrWhiteSpace(atRestKey)
            ? new Dictionary<string, string> { ["ENCRYPT"] = "MACHINE" }
            : new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = atRestKey };

    private static Dictionary<string, string> BuildTransportOptions(PublishDatasetStatement stmt, string? keyFile) =>
        stmt.EncryptionMode == DatasetEncryptionMode.KeyFile
            ? new Dictionary<string, string> { ["ENCRYPT"] = "KEYFILE", ["KEYFILE"] = keyFile ?? "" }
            : new Dictionary<string, string> { ["ENCRYPT"] = "PASSWORD", ["PASSWORD"] = stmt.EncryptionPassword ?? "" };
}
