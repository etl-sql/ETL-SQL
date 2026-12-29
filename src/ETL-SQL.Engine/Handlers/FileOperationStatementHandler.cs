using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles various file operations including DELETE, COPY, MOVE, RENAME, COMPRESS, DECOMPRESS, ENCRYPT, and DECRYPT.
/// </summary>
public class FileOperationStatementHandler(
    ILogger logger,
    IConnectorRegistry? connectorRegistry = null,
    IConfiguration? configuration = null) : IStatementHandler
{
    private readonly ILogger _logger = logger;
    private readonly IConnectorRegistry? _connectorRegistry = connectorRegistry;
    private readonly IConfiguration? _configuration = configuration;
    public Type SupportedStatementType => typeof(FileOperationStatement);

    private static readonly HashSet<string> KnownFileConnectorTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "FLATFILE", "CSV", "JSON", "XML", "EXCEL", "PARQUET", "AVRO", "DIRECTORY", "SQLITE", "FILE", "SFTP", "FTP", "AZUREBLOB", "S3", "SHAREPOINT"
    };

    private readonly record struct ResolvedFileOperand(
        string RawValue,
        string? ConnectionName,
        IDataSource? DataSource,
        bool IsConnection,
        bool IsRemote,
        IRemoteFileSystem? RemoteFs,
        bool IsDirectory,
        string ResolvedPath);

    public FileOperationStatementHandler(ILogger logger) : this(logger, null, null) { }

    /// <summary>Executes the file operation, resolving paths and performing the requested action.</summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (FileOperationStatement)statement;

        if (!string.IsNullOrEmpty(stmt.ConnectionName))
        {
            // Remote execution context via explicit AT clause
            if (!context.Connections.TryGetValue(stmt.ConnectionName, out var ds) || ds is not IRemoteFileSystem remoteFs)
            {
                throw new ExecutionException($"Connection '{stmt.ConnectionName}' not found or does not support remote file operations.");
            }

            string remoteSource = (await context.EvaluateOperand(stmt.Source, new Row()))?.ToString() ?? "";
            string? remoteDest = stmt.Destination != null ? (await context.EvaluateOperand(stmt.Destination, new Row()))?.ToString() : null;
            remoteDest = await ApplyDestinationNamingOptionsAsync(stmt, context, remoteSource, remoteDest, remote: true);
            // Security Hardening: Count this as a file operation for runaway protection
            context.IncrementOperationCount(OperationType.FileSystem, remoteSource, 1);

            if (context.IsWhatIf)
            {
                context.Log($"WHAT IF: Would perform {stmt.Type}_FILE on connection '{stmt.ConnectionName}': {remoteSource}{(remoteDest != null ? " -> " + remoteDest : "")}", ConsoleColor.Yellow);
                return;
            }

            bool remoteOverwrite = true; // OVERWRITE defaults to ON, as it does for local files.
            if (stmt.Overwrite != null)
            {
                var ovrVal = await context.EvaluateOperand(stmt.Overwrite, new Row());
                if (ovrVal != null)
                {
                    if (ovrVal is bool b) remoteOverwrite = b;
                    else if (string.Equals(ovrVal.ToString(), "ON", StringComparison.OrdinalIgnoreCase)) remoteOverwrite = true;
                    else if (string.Equals(ovrVal.ToString(), "OFF", StringComparison.OrdinalIgnoreCase)) remoteOverwrite = false;
                    else if (string.Equals(ovrVal.ToString(), "TRUE", StringComparison.OrdinalIgnoreCase)) remoteOverwrite = true;
                    else if (string.Equals(ovrVal.ToString(), "FALSE", StringComparison.OrdinalIgnoreCase)) remoteOverwrite = false;
                }
            }

            _logger.Debug("Remote File Operation: {OperationType} on {Connection}:{Source}{Dest}", stmt.Type, stmt.ConnectionName, remoteSource, remoteDest != null ? $" -> {remoteDest}" : "");

            try
            {
                switch (stmt.Type)
                {
                    case FileOpType.Delete:
                        await MutationGuard.DeleteFileAsync(remoteFs, remoteSource);
                        context.Log($"Remote file deleted: {stmt.ConnectionName}:{remoteSource}", ConsoleColor.Green);
                        break;
                    case FileOpType.Move:
                    case FileOpType.Rename:
                        if (remoteDest == null)
                            throw new ExecutionException($"{stmt.Type}_FILE requires a destination name.");

                        string finalDest = remoteDest;
                        if (stmt.Type == FileOpType.Rename && !remoteDest.Contains("/") && !remoteDest.Contains("\\"))
                        {
                            // It's just a file name, keep it in the same directory as source
                            var lastSlash = remoteSource.LastIndexOfAny(new[] { '/', '\\' });
                            if (lastSlash >= 0)
                            {
                                finalDest = remoteSource.Substring(0, lastSlash + 1) + remoteDest;
                            }
                        }

                        await MutationGuard.RenameFileAsync(remoteFs, remoteSource, finalDest, remoteOverwrite);
                        context.Log($"Remote file {(stmt.Type == FileOpType.Move ? "moved" : "renamed")}: {stmt.ConnectionName}:{remoteSource} -> {finalDest}", ConsoleColor.Green);
                        break;
                    case FileOpType.Copy:
                        if (string.IsNullOrWhiteSpace(remoteDest))
                            throw new ExecutionException("COPY_FILE requires a destination path.");

                        await CopyRemoteFileAsync(remoteFs, remoteSource, remoteFs, remoteDest, remoteOverwrite, DefaultRemoteTempRoot, context.CancellationToken);
                        context.Log($"Remote file copied: {stmt.ConnectionName}:{remoteSource} -> {remoteDest}", ConsoleColor.Green);
                        break;
                    default:
                        throw new ExecutionException($"File operation '{stmt.Type}' is not supported on remote systems.");
                }
            }
            catch (ExecutionException) { throw; }
            catch (Exception ex)
            {
                throw new ExecutionException($"Remote file operation '{stmt.Type}' failed: {ex.Message}", ex, null, stmt.Line, stmt.Column);
            }
            return;
        }

        var sourceOperand = await ResolveOperandAsync(stmt.Source, context);
        var destOperand = stmt.Destination != null ? await ResolveOperandAsync(stmt.Destination, context) : default;

        bool overwrite = true;
        if (stmt.Overwrite != null)
        {
            var ovrVal = await context.EvaluateOperand(stmt.Overwrite, new Row());
            if (ovrVal != null)
            {
                if (ovrVal is bool b) overwrite = b;
                else if (string.Equals(ovrVal.ToString(), "ON", StringComparison.OrdinalIgnoreCase)) overwrite = true;
                else if (string.Equals(ovrVal.ToString(), "OFF", StringComparison.OrdinalIgnoreCase)) overwrite = false;
                else if (string.Equals(ovrVal.ToString(), "TRUE", StringComparison.OrdinalIgnoreCase)) overwrite = true;
                else if (string.Equals(ovrVal.ToString(), "FALSE", StringComparison.OrdinalIgnoreCase)) overwrite = false;
            }
        }
        bool deleteSourceAfter = stmt.DeleteSource != null && await EvaluateOnOffAsync(stmt.DeleteSource, "DELETE_SOURCE", context);

        // Bridge Remote <-> Local / Remote <-> Remote connections
        if (sourceOperand.IsRemote || destOperand.IsRemote)
        {
            await ExecuteRemoteBridgedFileOperationAsync(stmt, context, sourceOperand, destOperand, overwrite);
            return;
        }

        string? formatOpt = stmt.Format != null ? (await context.EvaluateOperand(stmt.Format, new Row()))?.ToString() : null;
        string? patternOpt = stmt.Pattern != null ? (await context.EvaluateOperand(stmt.Pattern, new Row()))?.ToString() : null;
        ArchiveFormat? archiveFormat = null;
        bool decompressGzipToFile = false;

        string sourceVal = sourceOperand.RawValue;
        string source = sourceOperand.ResolvedPath;
        bool destIsDirectory = stmt.DestinationIsDirectory || destOperand.IsDirectory;
        string? destVal = destOperand.RawValue != null ? destOperand.ResolvedPath : null;
        destVal = await ApplyDestinationNamingOptionsAsync(stmt, context, source, destVal, remote: false, isDestinationDirectory: destOperand.IsDirectory);
        string? dest = destVal != null ? context.ResolvePath(destVal) : null;
        var pathAuthorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        var sourceAccess = stmt.Type is FileOpType.Delete or FileOpType.Move or FileOpType.Rename
            ? FileSystemAccessKind.Move
            : FileSystemAccessKind.Read;
        source = pathAuthorizer.Authorize(context, source, sourceAccess,
            validateFileType: stmt.Type != FileOpType.Compress || !Directory.Exists(source)).CanonicalPath;
        if (stmt.Type is FileOpType.Encrypt or FileOpType.Decrypt)
        {
            if (dest == null && stmt.Destination == null)
            {
                dest = DeriveDefaultCryptoDestination(stmt, source, sourceVal, viaToDirectory: false);
            }
            else if (dest != null && destIsDirectory)
            {
                var defaultFileName = Path.GetFileName(DeriveDefaultCryptoDestination(stmt, source, sourceVal, viaToDirectory: true));
                dest = Path.Combine(dest, defaultFileName);
            }
        }
        else if (stmt.Type == FileOpType.Compress)
        {
            archiveFormat = SafeArchiveService.ResolveFormat(formatOpt, destIsDirectory ? null : dest, defaultToZipIfUnknown: true);
            if (dest == null && stmt.Destination == null)
            {
                dest = SafeArchiveService.DeriveDefaultCompressDestination(source, archiveFormat.Value, Directory.Exists(source));
            }
            else if (dest != null && destIsDirectory)
            {
                var defaultFileName = Path.GetFileName(SafeArchiveService.DeriveDefaultCompressDestination(source, archiveFormat.Value, Directory.Exists(source)));
                dest = Path.Combine(dest, defaultFileName);
            }
        }
        else if (stmt.Type == FileOpType.Decompress)
        {
            archiveFormat = SafeArchiveService.ResolveFormat(formatOpt, source, defaultToZipIfUnknown: false);
            if (dest == null && stmt.Destination == null)
            {
                dest = SafeArchiveService.DeriveDefaultDecompressDestination(source, sourceVal);
            }
            if (archiveFormat == ArchiveFormat.Gzip && dest != null)
            {
                bool looksLikeDir = destIsDirectory
                    || (destVal != null && (destVal.EndsWith('/') || destVal.EndsWith('\\')))
                    || Directory.Exists(dest);
                decompressGzipToFile = !looksLikeDir;
            }
        }
        else if (stmt.Type == FileOpType.Sign)
        {
            if (dest == null && stmt.Destination == null)
            {
                dest = source + ".sig";
            }
            else if (dest != null && destIsDirectory)
            {
                dest = Path.Combine(dest, Path.GetFileName(source) + ".sig");
            }
        }
        else if (stmt.Type == FileOpType.VerifySignature)
        {
            if (dest == null && stmt.Destination == null)
            {
                dest = source + ".sig";
            }
        }
        if (dest != null && stmt.Type != FileOpType.Rename)
        {
            var destinationAccess = stmt.Type switch
            {
                FileOpType.VerifySignature => FileSystemAccessKind.Read,
                FileOpType.Decompress when !decompressGzipToFile => FileSystemAccessKind.Extract,
                _ => FileSystemAccessKind.Write
            };
            dest = pathAuthorizer.Authorize(context, dest, destinationAccess,
                validateFileType: destinationAccess != FileSystemAccessKind.Extract).CanonicalPath;
        }

        // Before the preview, so WHAT_IF fails where the run would.
        if (stmt.Type == FileOpType.Compress && archiveFormat == ArchiveFormat.Zip && overwrite && dest != null
            && (stmt.Destination == null || destIsDirectory))
        {
            SafeArchiveService.RequireSameContent(context, pathAuthorizer, dest, source);
        }

        if (deleteSourceAfter)
        {
            // Refuse before anything runs: deleting a source that is also the output would destroy
            // the result, and a directory source is DELETE DIRECTORY's job, not a side effect.
            if (Directory.Exists(source))
                throw new ExecutionException($"DELETE_SOURCE deletes a file, and '{sourceVal}' is a directory. Remove it with DELETE DIRECTORY after this statement.", null, stmt.Line, stmt.Column);
            if (dest != null && string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                throw new ExecutionException($"DELETE_SOURCE would delete the output: the destination is the source file '{sourceVal}'. Write to another path.", null, stmt.Line, stmt.Column);
        }

        // Security Hardening: Count this as a file operation for runaway protection
        context.IncrementOperationCount(OperationType.FileSystem, source, 1);
        if (context.IsWhatIf)
        {
            var target = dest != null ? $" -> {dest}" : "";
            var cleanup = deleteSourceAfter && dest != null ? $" and then delete the source {source}" : "";
            context.Log($"WHAT IF: Would perform {stmt.Type}_FILE: {source}{target}{cleanup}", ConsoleColor.Yellow);
            return;
        }

        _logger.Debug("File Operation: {OperationType} on {Source}{Dest}", stmt.Type, source, dest != null ? $" -> {dest}" : "");

        // Performance / Stability: If the file was JUST written by a preceding INSERT/SELECT INTO, 
        if (stmt.Type != FileOpType.Delete && !File.Exists(source))
        {
            for (int i = 0; i < 3; i++)
            {
                await Task.Delay(100);
                if (File.Exists(source)) break;
            }
        }

        // What a register entry names: the statement, never a path.
        var operation = $"{stmt.Type.ToString().ToUpperInvariant()} FILE";
        try
        {
            switch (stmt.Type)
            {
                case FileOpType.Delete:
                    var deleteSource = pathAuthorizer.Authorize(context, source, FileSystemAccessKind.Delete);
                    // Security Hardening: Block deleting script files and dangerous file types
                    context.SecurityService.ValidateWriteAccess(deleteSource.CanonicalPath);
                    context.SecurityService.ValidateFileType(deleteSource.CanonicalPath);

                    if (MutationGuard.LocalFile(operation, () => pathAuthorizer.DeleteValidatedFile(context, deleteSource, stmt.IfExists)))
                    {
                        source = deleteSource.CanonicalPath;
                        context.Log($"File deleted: {source}", ConsoleColor.Green);
                    }
                    else if (stmt.IfExists)
                    {
                        context.Log($"DELETE FILE IF EXISTS: {sourceVal} not found. Skipping.", ConsoleColor.Gray);
                    }
                    else
                    {
                        _logger.Warning("File not found for deletion: {Source}", source);
                    }
                    break;
                case FileOpType.Copy:
                    if (dest != null)
                    {
                        var copySource = pathAuthorizer.Authorize(context, source, FileSystemAccessKind.Read);
                        var copyDest = pathAuthorizer.Authorize(context, dest, FileSystemAccessKind.Write);
                        // Security Hardening: Block writing to script files and dangerous types
                        context.SecurityService.ValidateWriteAccess(copyDest.CanonicalPath);
                        context.SecurityService.ValidateFileType(copyDest.CanonicalPath);

                        if (!overwrite && File.Exists(copyDest.CanonicalPath))
                            throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {copyDest.CanonicalPath}");

                        await MutationGuard.LocalFileAsync(operation, async () =>
                        {
                            await using var sourceStream = pathAuthorizer.OpenValidatedRead(context, copySource);
                            await using var destStream = pathAuthorizer.OpenValidatedWrite(context, copyDest,
                                truncate: true, failIfExists: !overwrite);
                            await sourceStream.CopyToAsync(destStream);
                        });
                        dest = copyDest.CanonicalPath;
                    }
                    break;
                case FileOpType.Move:
                    if (dest != null)
                    {
                        var moveSource = pathAuthorizer.Authorize(context, source, FileSystemAccessKind.Move);
                        var moveDest = pathAuthorizer.Authorize(context, dest, FileSystemAccessKind.Move);
                        // Security Hardening: Block writing to script files and dangerous types
                        context.SecurityService.ValidateWriteAccess(moveDest.CanonicalPath);
                        context.SecurityService.ValidateFileType(moveDest.CanonicalPath);

                        MutationGuard.LocalFile(operation, () => pathAuthorizer.MoveValidatedFile(context, moveSource, moveDest, overwrite));
                        source = moveSource.CanonicalPath;
                        dest = moveDest.CanonicalPath;

                        if (sourceOperand.IsConnection && sourceOperand.ConnectionName != null && sourceOperand.DataSource != null)
                        {
                            await UpdateConnectionPathInPlaceAsync(context, sourceOperand.ConnectionName, sourceOperand.DataSource, dest);
                        }
                    }
                    break;
                case FileOpType.Rename:
                    if (destVal != null)
                    {
                        var dir = Path.GetDirectoryName(source) ?? "";
                        var newPath = destVal.Contains('/') || destVal.Contains('\\')
                            ? context.ResolvePath(destVal)
                            : Path.Combine(dir, destVal);
                        var renameSource = pathAuthorizer.Authorize(context, source, FileSystemAccessKind.Move);
                        var renameDest = pathAuthorizer.Authorize(context, newPath, FileSystemAccessKind.Move);

                        // Security Hardening: Validate the constructed rename path
                        context.SecurityService.ValidatePath(renameDest.CanonicalPath);
                        context.SecurityService.ValidateWriteAccess(renameDest.CanonicalPath);
                        context.SecurityService.ValidateFileType(renameDest.CanonicalPath);

                        MutationGuard.LocalFile(operation, () => pathAuthorizer.MoveValidatedFile(context, renameSource, renameDest, overwrite));
                        dest = renameDest.CanonicalPath;

                        if (sourceOperand.IsConnection && sourceOperand.ConnectionName != null && sourceOperand.DataSource != null)
                        {
                            await UpdateConnectionPathInPlaceAsync(context, sourceOperand.ConnectionName, sourceOperand.DataSource, dest);
                        }
                    }
                    else
                    {
                        throw new ExecutionException("RENAME FILE requires a destination name.");
                    }
                    break;
                case FileOpType.Compress:
                    if (dest != null)
                    {
                        var compressFormat = archiveFormat ?? SafeArchiveService.ResolveFormat(formatOpt, dest, defaultToZipIfUnknown: true);
                        var compressDest = pathAuthorizer.Authorize(context, dest, FileSystemAccessKind.Write);
                        // Security Hardening: Block writing to script files and dangerous types
                        context.SecurityService.ValidateWriteAccess(compressDest.CanonicalPath);
                        context.SecurityService.ValidateFileType(compressDest.CanonicalPath);

                        // Before the old archive goes.
                        if (!Directory.Exists(source) && !File.Exists(source))
                        {
                            throw new ExecutionException($"Source for COMPRESS FILE does not exist: {source}");
                        }
                        if (Directory.Exists(source))
                            SafeArchiveService.AuthorizeDirectory(context, pathAuthorizer, source, compressFormat);

                        if (File.Exists(compressDest.CanonicalPath))
                        {
                            if (!overwrite)
                                throw new ExecutionException($"Destination file already exists and OVERWRITE is OFF: {compressDest.CanonicalPath}");

                            var deleteDest = pathAuthorizer.Authorize(context, compressDest.CanonicalPath, FileSystemAccessKind.Delete);
                            context.SecurityService.ValidateWriteAccess(deleteDest.CanonicalPath);
                            context.SecurityService.ValidateFileType(deleteDest.CanonicalPath);
                            MutationGuard.LocalFile(operation, () => pathAuthorizer.DeleteValidatedFile(context, deleteDest));
                        }

                        await MutationGuard.LocalFileAsync(operation, async () =>
                        {
                            var compressParent = Path.GetDirectoryName(compressDest.CanonicalPath);
                            if (!string.IsNullOrEmpty(compressParent))
                                Directory.CreateDirectory(compressParent);

                            await using var destStream = pathAuthorizer.OpenValidatedWrite(context, compressDest,
                                truncate: true, failIfExists: true);
                            if (Directory.Exists(source))
                            {
                                await SafeArchiveService.CompressDirectoryAsync(source, destStream, compressFormat, context.CancellationToken);
                            }
                            else
                            {
                                await SafeArchiveService.CompressFileAsync(source, destStream, compressFormat, context.CancellationToken);
                            }
                        });
                    }
                    break;
                case FileOpType.Decompress:
                    if (dest != null)
                    {
                        var decompressFormat = archiveFormat ?? SafeArchiveService.ResolveFormat(formatOpt, source, defaultToZipIfUnknown: false);
                        // Security Hardening: Block writing to script files and dangerous types
                        context.SecurityService.ValidateWriteAccess(dest);
                        context.SecurityService.ValidateFileType(dest);

                        if (File.Exists(source))
                        {
                            MutationGuard.LocalFile(operation, () => SafeArchiveService.ExtractArchive(
                                source,
                                dest,
                                decompressFormat,
                                overwrite,
                                context,
                                pathAuthorizer,
                                patternOpt,
                                decompressGzipToFile));
                            context.Log($"File decompressed: {source} -> {dest}", ConsoleColor.Green);
                        }
                        else
                        {
                            throw new ExecutionException($"Source for DECOMPRESS FILE does not exist: {source}");
                        }
                    }
                    break;
                case FileOpType.Encrypt:
                    if (dest != null)
                    {
                        // Security Hardening: Block writing to script files and dangerous types
                        context.SecurityService.ValidateWriteAccess(dest);
                        context.SecurityService.ValidateFileType(dest);
                        var encryptParent = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(encryptParent))
                            MutationGuard.LocalFile(operation, () => Directory.CreateDirectory(encryptParent));

                        if (stmt.PgpKey != null)
                        {
                            string pgpKeyPath = context.ResolvePath((await context.EvaluateOperand(stmt.PgpKey, new Row()))?.ToString() ?? "");
                            pgpKeyPath = pathAuthorizer.Authorize(context, pgpKeyPath, FileSystemAccessKind.Read).CanonicalPath;
                            string? signingKeyPath = null, signingPassword = null;
                            if (stmt.SigningKey != null)
                            {
                                signingKeyPath = context.ResolvePath((await context.EvaluateOperand(stmt.SigningKey, new Row()))?.ToString() ?? "");
                                signingKeyPath = pathAuthorizer.Authorize(context, signingKeyPath, FileSystemAccessKind.Read).CanonicalPath;
                                signingPassword = stmt.SigningPassword != null ? (await context.EvaluateValue(stmt.SigningPassword, new Row(), decryptSensitive: true))?.ToString() : null;
                            }
                            var pgpProfile = await ResolvePgpProfileAsync(stmt, context, "ENCRYPT FILE");
                            await MutationGuard.LocalFileAsync(operation, () => CryptoUtils.EncryptFileWithPgp(source, dest, pgpKeyPath, overwrite, signingKeyPath, signingPassword, pgpProfile));
                        }
                        else if (stmt.KeyFile != null)
                        {
                            // The parser refuses this too; a statement can also be built without it.
                            throw new ExecutionException(EncryptionOptions.KeyFileRetired, null, stmt.Line, stmt.Column);
                        }
                        else
                        {
                            var pwd = stmt.Password != null ? (await context.EvaluateValue(stmt.Password, new Row(), decryptSensitive: true))?.ToString() : null;
                            if (string.IsNullOrEmpty(pwd))
                                throw new ExecutionException("ENCRYPT FILE requires a PASSWORD or PGP_KEY clause. The script's master password is not used for files.", null, stmt.Line, stmt.Column);
                            // COMPAT_BREAK: 0.24. PASSWORD wrote a format that only ETL-SQL reads (#539).
                            var pgpProfile = await ResolvePgpProfileAsync(stmt, context, "ENCRYPT FILE");
                            MutationGuard.LocalFile(operation, () => CryptoUtils.EncryptFileWithPgpPassword(source, dest, pwd, overwrite, pgpProfile, cancellationToken: context.CancellationToken));
                        }
                    }
                    break;
                case FileOpType.Decrypt:
                    if (dest != null)
                    {
                        // Security Hardening: Block writing to script files and dangerous types
                        context.SecurityService.ValidateWriteAccess(dest);
                        context.SecurityService.ValidateFileType(dest);
                        var decryptParent = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(decryptParent))
                            MutationGuard.LocalFile(operation, () => Directory.CreateDirectory(decryptParent));

                        if (stmt.PgpKey != null)
                        {
                            string pgpKeyPath = context.ResolvePath((await context.EvaluateOperand(stmt.PgpKey, new Row()))?.ToString() ?? "");
                            pgpKeyPath = pathAuthorizer.Authorize(context, pgpKeyPath, FileSystemAccessKind.Read).CanonicalPath;
                            var pwd = stmt.Password != null ? (await context.EvaluateValue(stmt.Password, new Row(), decryptSensitive: true))?.ToString() : null;
                            string? verifyKeyPath = null;
                            if (stmt.VerifyKey != null)
                            {
                                verifyKeyPath = context.ResolvePath((await context.EvaluateOperand(stmt.VerifyKey, new Row()))?.ToString() ?? "");
                                verifyKeyPath = pathAuthorizer.Authorize(context, verifyKeyPath, FileSystemAccessKind.Read).CanonicalPath;
                            }
                            var requireIntegrity = await RequiresIntegrityAsync(stmt, context);
                            var decrypted = await MutationGuard.LocalFileAsync(operation, () => CryptoUtils.DecryptFileWithPgp(source, dest, pgpKeyPath, pwd, overwrite, verifyKeyPath, requireIntegrity));
                            WarnWithoutIntegrity(decrypted, source);
                        }
                        else if (stmt.KeyFile != null)
                        {
                            string keyFilePath = context.ResolvePath((await context.EvaluateOperand(stmt.KeyFile, new Row()))?.ToString() ?? "");
                            keyFilePath = pathAuthorizer.Authorize(context, keyFilePath, FileSystemAccessKind.Read).CanonicalPath;
                            var pwd = stmt.Password != null ? (await context.EvaluateValue(stmt.Password, new Row(), decryptSensitive: true))?.ToString() : null;
                            await MutationGuard.LocalFileAsync(operation, () => CryptoUtils.DecryptFileWithSshAsync(source, dest, keyFilePath, overwrite, pwd, onWarning: _logger.Warning));
                        }
                        else
                        {
                            var pwd = stmt.Password != null ? (await context.EvaluateValue(stmt.Password, new Row(), decryptSensitive: true))?.ToString() : null;
                            if (string.IsNullOrEmpty(pwd))
                                throw new ExecutionException("DECRYPT FILE requires a PASSWORD, KEYFILE or PGP_KEY clause. The script's master password is not used for files.", null, stmt.Line, stmt.Column);
                            var requireIntegrity = await RequiresIntegrityAsync(stmt, context);
                            var decrypted = MutationGuard.LocalFile(operation, () => CryptoUtils.DecryptFileWithPassword(source, dest, pwd, overwrite, requireIntegrity, cancellationToken: context.CancellationToken));
                            WarnWithoutIntegrity(decrypted, source);
                        }
                    }
                    break;
                case FileOpType.Sign:
                    if (dest != null)
                    {
                        context.SecurityService.ValidateWriteAccess(dest);
                        context.SecurityService.ValidateFileType(dest);
                        var signParent = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(signParent))
                            MutationGuard.LocalFile(operation, () => Directory.CreateDirectory(signParent));

                        if (stmt.PgpKey == null)
                            throw new ExecutionException("SIGN FILE requires a PGP_KEY clause.", null, stmt.Line, stmt.Column);

                        string signKeyPath = context.ResolvePath((await context.EvaluateOperand(stmt.PgpKey, new Row()))?.ToString() ?? "");
                        signKeyPath = pathAuthorizer.Authorize(context, signKeyPath, FileSystemAccessKind.Read).CanonicalPath;
                        var signPwd = stmt.Password != null ? (await context.EvaluateValue(stmt.Password, new Row(), decryptSensitive: true))?.ToString() : null;
                        var signProfile = await ResolvePgpProfileAsync(stmt, context, "SIGN FILE");
                        await MutationGuard.LocalFileAsync(operation, () => CryptoUtils.SignFileWithPgpAsync(source, dest, signKeyPath, signPwd, overwrite, signProfile));
                        context.Log($"File signed: {source} -> {dest}", ConsoleColor.Green);
                    }
                    break;
                case FileOpType.VerifySignature:
                    if (dest != null)
                    {
                        if (stmt.PgpKey == null)
                            throw new ExecutionException("VERIFY FILE SIGNATURE requires a PGP_KEY clause.", null, stmt.Line, stmt.Column);

                        string verifyKeyPath = context.ResolvePath((await context.EvaluateOperand(stmt.PgpKey, new Row()))?.ToString() ?? "");
                        verifyKeyPath = pathAuthorizer.Authorize(context, verifyKeyPath, FileSystemAccessKind.Read).CanonicalPath;
                        await CryptoUtils.VerifyFileSignatureWithPgpAsync(source, dest, verifyKeyPath);
                        context.Log($"Signature verified: {source} ({dest})", ConsoleColor.Green);
                    }
                    break;
            }

            // Only after the operation returned and its output exists: a failure above throws past this.
            if (deleteSourceAfter && dest != null && (File.Exists(dest) || Directory.Exists(dest)))
            {
                var deleteTarget = pathAuthorizer.Authorize(context, source, FileSystemAccessKind.Delete);
                context.SecurityService.ValidateWriteAccess(deleteTarget.CanonicalPath);
                context.SecurityService.ValidateFileType(deleteTarget.CanonicalPath);
                MutationGuard.LocalFile(operation, () => pathAuthorizer.DeleteValidatedFile(context, deleteTarget));
                context.Log($"Source deleted after {stmt.Type.ToString().ToUpperInvariant()} FILE: {deleteTarget.CanonicalPath}", ConsoleColor.Green);
            }
        }
        catch (ExecutionException) { throw; }
        catch (ETL_SQL.Services.SecurityException) { throw; }
        catch (Exception ex)
        {
            throw new ExecutionException($"File operation '{stmt.Type}' failed: {ex.Message}", ex, null, stmt.Line, stmt.Column);
        }
        await Task.CompletedTask;
    }

    internal static readonly string[] DecryptSuffixes = [".pgp", ".gpg", ".enc"];

    private async Task<bool> RequiresIntegrityAsync(FileOperationStatement stmt, IExecutionContext context)
    {
        // COMPAT_BREAK: 0.24. A PGP_KEY file without an integrity check opened (#539).
        var statementRequires = stmt.PgpOptions?.TryGetValue("PGP_REQUIRE_INTEGRITY", out var require) == true
            ? await EvaluateOnOffAsync(require!, "PGP_REQUIRE_INTEGRITY", context, whenNull: true)
            : true;
        return PgpCryptoPolicy.RequireIntegrity(OperationPolicyBoundary.Refresh(context, "DECRYPT FILE"), _configuration, statementRequires);
    }

    private void WarnWithoutIntegrity(PgpDecryptResult decrypted, string source)
    {
        if (!decrypted.IntegrityProtected)
            _logger.Warning($"DECRYPT FILE: '{Path.GetFileName(source)}' has no integrity check (an old PGP format), so a change to it would not be detected. " +
                "Ask the sender for a current PGP format.");
    }

    private static string DeriveDefaultCryptoDestination(
        FileOperationStatement stmt,
        string source,
        string sourceDisplay,
        bool viaToDirectory)
    {
        if (stmt.Type == FileOpType.Encrypt)
        {
            // COMPAT_BREAK: 0.24. PASSWORD and KEYFILE files ended in .enc (#539).
            return source + ".pgp";
        }

        // .enc is what versions before 0.24 wrote; .gpg is the other common name for PGP.
        var suffix = DecryptSuffixes.FirstOrDefault(end => source.EndsWith(end, StringComparison.OrdinalIgnoreCase));
        var derived = suffix == null ? null : source[..^suffix.Length];

        if (string.IsNullOrEmpty(derived) || string.IsNullOrEmpty(Path.GetFileName(derived)))
        {
            var form = viaToDirectory ? "with TO DIRECTORY" : "without TO";
            throw new ExecutionException(
                $"DECRYPT FILE {form} requires a '.pgp', '.gpg' or '.enc' file extension on '{sourceDisplay}', or specify TO '<destination>'.",
                null, stmt.Line, stmt.Column);
        }

        return derived;
    }

    /// <summary>
    /// Builds the PGP output profile from the statement's PGP_* options (TODO CR01). Legacy output needs
    /// PGP_ALLOW_LEGACY, passes the organization floor, and is logged and recorded as a security event.
    /// </summary>
    private async Task<PgpProfile> ResolvePgpProfileAsync(FileOperationStatement stmt, IExecutionContext context, string operation)
    {
        var options = stmt.PgpOptions;
        if (options == null || options.Count == 0) return PgpProfile.Default;

        async Task<string?> Text(string key) =>
            options.TryGetValue(key, out var expr) ? (await context.EvaluateOperand(expr, new Row()))?.ToString() : null;
        async Task<bool?> OnOff(string key) =>
            options.TryGetValue(key, out var expr) ? await EvaluateOnOffAsync(expr, key, context) : null;

        var profile = PgpProfile.FromOptions(
            await Text("PGP_CIPHER"), await Text("PGP_HASH"), await Text("PGP_COMPRESSION"),
            await OnOff("PGP_ARMOR"), await OnOff("PGP_ALLOW_LEGACY") ?? false);
        PgpCryptoPolicy.AuthorizeOutput(profile, context, _configuration, _logger, operation);
        return profile;
    }

    private static async Task<bool> EvaluateOnOffAsync(Expression expression, string option, IExecutionContext context, bool whenNull = false)
    {
        var value = await context.EvaluateOperand(expression, new Row());
        return value switch
        {
            bool b => b,
            null => whenNull,
            _ when string.Equals(value.ToString(), "ON", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value.ToString(), "TRUE", StringComparison.OrdinalIgnoreCase) => true,
            _ when string.Equals(value.ToString(), "OFF", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value.ToString(), "FALSE", StringComparison.OrdinalIgnoreCase) => false,
            _ => throw new ExecutionException($"{option} must be ON or OFF, not '{value}'."),
        };
    }

    internal static string DefaultRemoteTempRoot =>
        Path.Combine(Path.GetTempPath(), "ETL-SQL-RemoteCopy");

    /// <summary>
    /// Copies a file between remote filesystems (same-connection or cross-connection).
    /// When <paramref name="overwrite"/> is false, checks destination existence before any byte moves.
    /// Uses server-side <see cref="IRemoteFileSystem.CopyFileAsync"/> on same-connection copies when
    /// supported, otherwise downloads to a temp file under <paramref name="tempRoot"/> and uploads,
    /// always deleting the temp file on success or failure.
    /// </summary>
    internal static async Task CopyRemoteFileAsync(
        IRemoteFileSystem sourceFs,
        string sourcePath,
        IRemoteFileSystem destFs,
        string destPath,
        bool overwrite,
        string tempRoot,
        CancellationToken cancellationToken)
    {
        if (!overwrite && await destFs.FileExistsAsync(destPath))
        {
            throw new ExecutionException($"Remote destination file already exists (OVERWRITE=OFF): {destPath}");
        }

        if (ReferenceEquals(sourceFs, destFs))
        {
            try
            {
                await MutationGuard.CopyFileAsync(sourceFs, sourcePath, destPath, overwrite, cancellationToken);
                return;
            }
            catch (NotSupportedException)
            {
                // Protocol has no server-side copy (e.g. SFTP, FTP); fall through to temp-file copy.
            }
        }

        Directory.CreateDirectory(tempRoot);
        string tempFile = Path.Combine(tempRoot, $"copy_{Guid.NewGuid():N}.tmp");
        try
        {
            await MutationGuard.DownloadFileAsync(sourceFs, sourcePath, tempFile, overwrite: true);
            await MutationGuard.UploadFileAsync(destFs, tempFile, destPath, overwrite, cancellationToken);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                    File.Delete(tempFile);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    private async Task ExecuteRemoteBridgedFileOperationAsync(
        FileOperationStatement stmt,
        IExecutionContext context,
        ResolvedFileOperand sourceOperand,
        ResolvedFileOperand destOperand,
        bool overwrite)
    {
        // The bridge only transfers bytes. ENCRYPT/DECRYPT/COMPRESS/DECOMPRESS used to fall through
        // to a plain upload or download, so ENCRYPT FILE ... TO <remote> sent the plaintext.
        if (stmt.Type is not (FileOpType.Copy or FileOpType.Move or FileOpType.Rename or FileOpType.Delete))
        {
            var opName = $"{stmt.Type.ToString().ToUpperInvariant()} FILE";
            throw new ExecutionException(
                $"{opName} cannot read from or write to a remote connection. Run {opName} on a local path, then COPY FILE the result to or from the connection.",
                null, stmt.Line, stmt.Column);
        }

        var pathAuthorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        context.IncrementOperationCount(OperationType.FileSystem, sourceOperand.ResolvedPath, 1);

        if (context.IsWhatIf)
        {
            context.Log($"WHAT IF: Would perform {stmt.Type}_FILE {sourceOperand.ResolvedPath} -> {destOperand.ResolvedPath}", ConsoleColor.Yellow);
            return;
        }

        try
        {
            // Case 1: Both source and destination are remote
            if (sourceOperand.IsRemote && destOperand.IsRemote)
            {
                if (sourceOperand.RemoteFs == destOperand.RemoteFs || string.Equals(sourceOperand.ConnectionName, destOperand.ConnectionName, StringComparison.OrdinalIgnoreCase))
                {
                    var remoteFs = sourceOperand.RemoteFs ?? destOperand.RemoteFs!;
                    string destPath = destOperand.ResolvedPath;
                    if (destOperand.IsDirectory)
                        destPath = CombineRemotePath(destPath, GetRemoteFileName(sourceOperand.ResolvedPath));

                    switch (stmt.Type)
                    {
                        case FileOpType.Delete:
                            await MutationGuard.DeleteFileAsync(remoteFs, sourceOperand.ResolvedPath);
                            context.Log($"Remote file deleted: {sourceOperand.ConnectionName}:{sourceOperand.ResolvedPath}", ConsoleColor.Green);
                            break;
                        case FileOpType.Move:
                        case FileOpType.Rename:
                            await MutationGuard.RenameFileAsync(remoteFs, sourceOperand.ResolvedPath, destPath, overwrite);
                            context.Log($"Remote file moved: {sourceOperand.ConnectionName}:{sourceOperand.ResolvedPath} -> {destPath}", ConsoleColor.Green);
                            if (sourceOperand.IsConnection && sourceOperand.ConnectionName != null && sourceOperand.DataSource != null)
                            {
                                await UpdateConnectionPathInPlaceAsync(context, sourceOperand.ConnectionName, sourceOperand.DataSource, destPath);
                            }
                            break;
                        case FileOpType.Copy:
                            await CopyRemoteFileAsync(remoteFs, sourceOperand.ResolvedPath, remoteFs, destPath, overwrite, DefaultRemoteTempRoot, context.CancellationToken);
                            context.Log($"Remote file copied: {sourceOperand.ConnectionName}:{sourceOperand.ResolvedPath} -> {destPath}", ConsoleColor.Green);
                            break;
                        default:
                            throw new ExecutionException($"File operation '{stmt.Type}' is not supported on remote connection '{sourceOperand.ConnectionName}'.");
                    }
                }
                else
                {
                    // Different remote filesystems: Download to temp file under engine temp root, upload to target
                    string destPath = destOperand.ResolvedPath;
                    if (destOperand.IsDirectory)
                        destPath = CombineRemotePath(destPath, GetRemoteFileName(sourceOperand.ResolvedPath));

                    await CopyRemoteFileAsync(sourceOperand.RemoteFs!, sourceOperand.ResolvedPath, destOperand.RemoteFs!, destPath, overwrite, DefaultRemoteTempRoot, context.CancellationToken);

                    if (stmt.Type == FileOpType.Move)
                    {
                        await MutationGuard.DeleteFileAsync(sourceOperand.RemoteFs!, sourceOperand.ResolvedPath);
                        if (sourceOperand.IsConnection && sourceOperand.ConnectionName != null && sourceOperand.DataSource != null)
                        {
                            await UpdateConnectionPathInPlaceAsync(context, sourceOperand.ConnectionName, sourceOperand.DataSource, destPath);
                        }
                    }
                    context.Log($"Remote file {(stmt.Type == FileOpType.Move ? "moved" : "copied")}: {sourceOperand.ConnectionName}:{sourceOperand.ResolvedPath} -> {destOperand.ConnectionName}:{destPath}", ConsoleColor.Green);
                }
                return;
            }

            // Case 2: Remote source -> Local destination (Download)
            if (sourceOperand.IsRemote && !destOperand.IsRemote)
            {
                if (stmt.Type == FileOpType.Delete)
                {
                    await MutationGuard.DeleteFileAsync(sourceOperand.RemoteFs!, sourceOperand.ResolvedPath);
                    context.Log($"Remote file deleted: {sourceOperand.ConnectionName}:{sourceOperand.ResolvedPath}", ConsoleColor.Green);
                    return;
                }

                if (string.IsNullOrWhiteSpace(destOperand.ResolvedPath))
                    throw new ExecutionException($"{stmt.Type}_FILE requires a destination name.");

                string localDest = destOperand.ResolvedPath;
                localDest = await ApplyDestinationNamingOptionsAsync(stmt, context, sourceOperand.ResolvedPath, localDest, remote: false, isDestinationDirectory: destOperand.IsDirectory) ?? localDest;
                var copyDest = pathAuthorizer.Authorize(context, localDest, FileSystemAccessKind.Write);
                context.SecurityService.ValidateWriteAccess(copyDest.CanonicalPath);
                context.SecurityService.ValidateFileType(copyDest.CanonicalPath);

                await MutationGuard.DownloadFileAsync(sourceOperand.RemoteFs!, sourceOperand.ResolvedPath, copyDest.CanonicalPath, overwrite);

                if (stmt.Type == FileOpType.Move)
                {
                    await MutationGuard.DeleteFileAsync(sourceOperand.RemoteFs!, sourceOperand.ResolvedPath);
                    if (sourceOperand.IsConnection && sourceOperand.ConnectionName != null && sourceOperand.DataSource != null)
                    {
                        await UpdateConnectionPathInPlaceAsync(context, sourceOperand.ConnectionName, sourceOperand.DataSource, copyDest.CanonicalPath);
                    }
                }
                context.Log($"Remote file {(stmt.Type == FileOpType.Move ? "moved" : "copied")}: {sourceOperand.ConnectionName}:{sourceOperand.ResolvedPath} -> {copyDest.CanonicalPath}", ConsoleColor.Green);
                return;
            }

            // Case 3: Local source -> Remote destination (Upload)
            if (!sourceOperand.IsRemote && destOperand.IsRemote)
            {
                if (string.IsNullOrWhiteSpace(destOperand.ResolvedPath))
                    throw new ExecutionException($"{stmt.Type}_FILE requires a destination name.");

                string localSource = sourceOperand.ResolvedPath;
                var copySource = pathAuthorizer.Authorize(context, localSource, FileSystemAccessKind.Read);

                string remoteDest = destOperand.ResolvedPath;
                if (destOperand.IsDirectory)
                    remoteDest = CombineRemotePath(remoteDest, Path.GetFileName(copySource.CanonicalPath));

                await MutationGuard.UploadFileAsync(destOperand.RemoteFs!, copySource.CanonicalPath, remoteDest, overwrite, context.CancellationToken);

                if (stmt.Type == FileOpType.Move)
                {
                    var deleteMoved = pathAuthorizer.Authorize(context, copySource.CanonicalPath, FileSystemAccessKind.Delete);
                    MutationGuard.LocalFile("MOVE FILE", () => pathAuthorizer.DeleteValidatedFile(context, deleteMoved));
                    if (sourceOperand.IsConnection && sourceOperand.ConnectionName != null && sourceOperand.DataSource != null)
                    {
                        await UpdateConnectionPathInPlaceAsync(context, sourceOperand.ConnectionName, sourceOperand.DataSource, remoteDest);
                    }
                }
                context.Log($"File {(stmt.Type == FileOpType.Move ? "moved" : "copied")}: {copySource.CanonicalPath} -> {destOperand.ConnectionName}:{remoteDest}", ConsoleColor.Green);
            }
        }
        catch (ExecutionException) { throw; }
        catch (Exception ex)
        {
            throw new ExecutionException($"Bridged remote file operation '{stmt.Type}' failed: {ex.Message}", ex, null, stmt.Line, stmt.Column);
        }
    }

    private async Task<ResolvedFileOperand> ResolveOperandAsync(
        Expression? expr,
        IExecutionContext context)
    {
        if (expr == null)
            return default;

        string? connName = null;
        IDataSource? ds = null;

        if (expr is IdentifierExpression id && context.Connections.TryGetValue(id.Name, out var foundDs))
        {
            connName = id.Name;
            ds = foundDs;
        }
        else
        {
            var val = (await context.EvaluateOperand(expr, new Row()))?.ToString() ?? "";
            if (!string.IsNullOrEmpty(val) && context.Connections.TryGetValue(val, out var foundDs2))
            {
                connName = val;
                ds = foundDs2;
            }
            else
            {
                bool isLocalDir = !string.IsNullOrEmpty(val) && Directory.Exists(context.ResolvePath(val));
                return new ResolvedFileOperand(
                    RawValue: val,
                    ConnectionName: null,
                    DataSource: null,
                    IsConnection: false,
                    IsRemote: false,
                    RemoteFs: null,
                    IsDirectory: isLocalDir,
                    ResolvedPath: context.ResolvePath(val));
            }
        }

        if (ds == null)
        {
            var rawVal = (await context.EvaluateOperand(expr, new Row()))?.ToString() ?? "";
            bool isLocalDir = !string.IsNullOrEmpty(rawVal) && Directory.Exists(context.ResolvePath(rawVal));
            return new ResolvedFileOperand(
                RawValue: rawVal,
                ConnectionName: null,
                DataSource: null,
                IsConnection: false,
                IsRemote: false,
                RemoteFs: null,
                IsDirectory: isLocalDir,
                ResolvedPath: context.ResolvePath(rawVal));
        }

        if (!IsFileOrRemoteConnector(ds))
        {
            throw new ExecutionException($"Connection '{connName}' of type '{ds.ConnectorType}' does not support file operations.");
        }

        var path = ds.Path ?? "";
        if (path.Contains('*') || path.Contains('?'))
        {
            throw new ExecutionException($"Wildcard patterns in connection '{connName}' are not supported for single-file operations. Use a FOREACH loop to process multiple files.");
        }

        bool isRemote = ds is IRemoteFileSystem;
        var remoteFs = ds as IRemoteFileSystem;
        bool isDirectory = ds.ConnectorType.Equals("DIRECTORY", StringComparison.OrdinalIgnoreCase);

        string resolvedPath = isRemote ? path : context.ResolvePath(path);

        return new ResolvedFileOperand(
            RawValue: connName ?? path,
            ConnectionName: connName,
            DataSource: ds,
            IsConnection: true,
            IsRemote: isRemote,
            RemoteFs: remoteFs,
            IsDirectory: isDirectory,
            ResolvedPath: resolvedPath);
    }

    private bool IsFileOrRemoteConnector(IDataSource ds)
    {
        if (ds is IRemoteFileSystem) return true;
        if (KnownFileConnectorTypes.Contains(ds.ConnectorType)) return true;
        var connector = _connectorRegistry?.GetConnector(ds.ConnectorType) ?? ConnectorRegistry.Instance?.GetConnector(ds.ConnectorType);
        return connector?.IsFileBased == true;
    }

    private async Task UpdateConnectionPathInPlaceAsync(
        IExecutionContext context,
        string connectionName,
        IDataSource existingDs,
        string newPath)
    {
        var connectionType = existingDs.ConnectorType;
        var options = new Dictionary<string, string>(
            existingDs.Options ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);

        var connector = _connectorRegistry?.GetConnector(connectionType)
            ?? ConnectorRegistry.Instance?.GetConnector(connectionType);

        if (connector != null)
        {
            var newDs = connector.CreateDataSource(context, newPath, options);
            ConnectionDeclarations.KeepLineageName(newDs, ConnectionDeclarations.LineageNameOf(existingDs));
            await existingDs.DisposeAsync();
            context.Connections[connectionName] = newDs;
            _logger.Debug("Updated connection '{ConnectionName}' path to '{NewPath}'", connectionName, newPath);
        }
    }

    private static async Task<string?> ApplyDestinationNamingOptionsAsync(
        FileOperationStatement stmt,
        IExecutionContext context,
        string source,
        string? destination,
        bool remote,
        bool isDestinationDirectory = false)
    {
        bool destIsDir = stmt.DestinationIsDirectory || isDestinationDirectory;
        if (stmt.DateSuffix == null && !destIsDir)
            return destination;

        var opName = $"{stmt.Type.ToString().ToUpperInvariant()} FILE";
        if (stmt.DateSuffix != null && stmt.Type is not (FileOpType.Copy or FileOpType.Move or FileOpType.Rename))
            throw new ExecutionException($"DATE_SUFFIX is not supported for {opName}. It is only supported for COPY FILE, MOVE FILE, and RENAME FILE.", null, stmt.Line, stmt.Column);

        if (destIsDir && stmt.Type is not (FileOpType.Copy or FileOpType.Move or FileOpType.Rename
            or FileOpType.Encrypt or FileOpType.Decrypt or FileOpType.Compress or FileOpType.Decompress or FileOpType.Sign))
        {
            throw new ExecutionException($"TO DIRECTORY is not supported for {opName}.", null, stmt.Line, stmt.Column);
        }

        if (string.IsNullOrWhiteSpace(destination))
            throw new ExecutionException($"{opName} requires a destination when using DATE_SUFFIX or TO DIRECTORY.", null, stmt.Line, stmt.Column);

        // Encrypt, Decrypt, Compress, Decompress, and Sign resolve TO DIRECTORY using each operation's
        // default filename/extraction semantics in Execute().
        if (stmt.Type is FileOpType.Encrypt or FileOpType.Decrypt or FileOpType.Compress or FileOpType.Decompress or FileOpType.Sign)
            return destination;

        var finalDestination = destination;
        if (destIsDir)
        {
            var sourceFileName = remote
                ? GetRemoteFileName(source)
                : Path.GetFileName(source);
            if (string.IsNullOrWhiteSpace(sourceFileName))
                throw new ExecutionException($"{stmt.Type}_FILE could not derive a file name from source path '{source}'.", null, stmt.Line, stmt.Column);

            finalDestination = remote
                ? CombineRemotePath(destination, sourceFileName)
                : Path.Combine(destination, sourceFileName);
        }

        if (stmt.DateSuffix == null)
            return finalDestination;

        var format = (await context.EvaluateOperand(stmt.DateSuffix, new Row()))?.ToString();
        if (string.IsNullOrWhiteSpace(format))
            throw new ExecutionException("DATE_SUFFIX requires a non-empty date format.", null, stmt.Line, stmt.Column);

        var separator = stmt.SuffixSeparator != null
            ? (await context.EvaluateOperand(stmt.SuffixSeparator, new Row()))?.ToString() ?? string.Empty
            : "_";

        var suffix = DateTime.Now.ToString(format, CultureInfo.InvariantCulture);
        return remote
            ? ApplySuffixToRemoteFileName(finalDestination, separator + suffix)
            : ApplySuffixToLocalFileName(finalDestination, separator + suffix);
    }

    private static string ApplySuffixToLocalFileName(string path, string suffix)
    {
        var directory = Path.GetDirectoryName(path);
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var fileName = name + suffix + extension;
        return string.IsNullOrEmpty(directory) ? fileName : Path.Combine(directory, fileName);
    }

    private static string ApplySuffixToRemoteFileName(string path, string suffix)
    {
        var slash = path.LastIndexOfAny(new[] { '/', '\\' });
        var directory = slash >= 0 ? path[..(slash + 1)] : string.Empty;
        var fileName = slash >= 0 ? path[(slash + 1)..] : path;
        var dot = fileName.LastIndexOf('.');
        return dot > 0
            ? directory + fileName[..dot] + suffix + fileName[dot..]
            : directory + fileName + suffix;
    }

    private static string GetRemoteFileName(string path)
    {
        var slash = path.LastIndexOfAny(new[] { '/', '\\' });
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static string CombineRemotePath(string directory, string fileName)
    {
        if (string.IsNullOrEmpty(directory)) return fileName;
        var separator = directory.Contains('\\') && !directory.Contains('/') ? "\\" : "/";
        return directory.EndsWith("/") || directory.EndsWith("\\")
            ? directory + fileName
            : directory + separator + fileName;
    }
}
