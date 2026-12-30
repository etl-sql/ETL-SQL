using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Engine.Services;
/// <summary>
/// Centralized service for secure file and directory operations.
/// Integrates security guardrails, operation counting, and recursion depth checks.
/// </summary>
public class FileSystemService
{
    /// <summary>
    /// Runs every access and nesting check of <see cref="CopyDirectory"/> without a change. Call it first, so
    /// a refusal deep in the folder does not leave half a copy.
    /// </summary>
    public void CheckCopyDirectory(string sourceDir, string destinationDir, IExecutionContext context) =>
        CheckDirectory(sourceDir, destinationDir, context, name => name);

    internal static string? DecryptedName(string name) =>
        Handlers.FileOperationStatementHandler.DecryptSuffixes.Any(end => name.EndsWith(end, StringComparison.OrdinalIgnoreCase))
            ? Path.GetFileNameWithoutExtension(name) : null;

    internal static void CheckDirectory(string sourceDir, string destinationDir, IExecutionContext context,
        Func<string, string?> outputName)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        sourceDir = authorizer.Authorize(context, sourceDir, FileSystemAccessKind.Enumerate,
            validateFileType: false).CanonicalPath;
        destinationDir = authorizer.Authorize(context, destinationDir, FileSystemAccessKind.Write,
            validateFileType: false).CanonicalPath;
        var dir = new DirectoryInfo(sourceDir);
        if (!dir.Exists) return; // The copy reports it.

        foreach (var file in dir.EnumerateFiles())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (outputName(file.Name) is not { } target) continue;
            authorizer.Authorize(context, file.FullName, FileSystemAccessKind.Read);
            authorizer.Authorize(context, Path.Combine(destinationDir, target), FileSystemAccessKind.Write);
        }

        foreach (var subDir in dir.EnumerateDirectories())
            using (context.EnterRecursiveScope())
                CheckDirectory(subDir.FullName, Path.Combine(destinationDir, subDir.Name), context, outputName);
    }

    /// <summary>The checks of <see cref="DeleteDirectoryContents"/> without a change, to call first.</summary>
    public void CheckDeleteDirectoryContents(string path, bool recursive, IExecutionContext context)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        path = authorizer.Authorize(context, path, FileSystemAccessKind.Enumerate,
            validateFileType: false).CanonicalPath;
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return;

        foreach (var file in dir.EnumerateFiles())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            authorizer.Authorize(context, file.FullName, FileSystemAccessKind.Delete);
        }

        if (!recursive) return;

        foreach (var subDir in dir.EnumerateDirectories())
        {
            authorizer.Authorize(context, subDir.FullName, FileSystemAccessKind.Delete, validateFileType: false);
            using (context.EnterRecursiveScope())
                CheckDeleteDirectoryContents(subDir.FullName, true, context);
        }
    }

    public async Task CopyDirectory(string sourceDir, string destinationDir, bool overwrite, IExecutionContext context)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        sourceDir = authorizer.Authorize(context, sourceDir, FileSystemAccessKind.Enumerate,
            validateFileType: false).CanonicalPath;
        destinationDir = authorizer.Authorize(context, destinationDir, FileSystemAccessKind.Write,
            validateFileType: false).CanonicalPath;
        context.IncrementOperationCount(OperationType.FileSystem, sourceDir);
        var dir = new DirectoryInfo(sourceDir);
        if (!dir.Exists) throw new DirectoryNotFoundException($"Source directory not found: {sourceDir}");

        Directory.CreateDirectory(destinationDir);

        foreach (FileInfo file in dir.GetFiles())
        {
            context.IncrementOperationCount(OperationType.FileSystem, file.FullName);
            var sourceFile = authorizer.Authorize(context, file.FullName,
                FileSystemAccessKind.Read);
            var targetFile = authorizer.Authorize(context,
                Path.Combine(destinationDir, file.Name), FileSystemAccessKind.Write);
            await using (var sourceStream = authorizer.OpenValidatedRead(context, sourceFile))
            await using (var destStream = authorizer.OpenValidatedWrite(context, targetFile,
                truncate: true, failIfExists: !overwrite))
            {
                await sourceStream.CopyToAsync(destStream);
            }
        }

        foreach (DirectoryInfo subDir in dir.GetDirectories())
        {
            using (context.EnterRecursiveScope())
            {
                string newDestinationDir = Path.Combine(destinationDir, subDir.Name);
                await CopyDirectory(subDir.FullName, newDestinationDir, overwrite, context);
            }
        }
    }

    public async Task DeleteDirectoryContents(string path, bool recursive, IExecutionContext context)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        path = authorizer.Authorize(context, path, FileSystemAccessKind.Enumerate,
            validateFileType: false).CanonicalPath;
        context.IncrementOperationCount(OperationType.FileSystem, path);
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) return;

        foreach (FileInfo file in dir.GetFiles())
        {
            context.IncrementOperationCount(OperationType.FileSystem, file.FullName);
            var authorized = authorizer.Authorize(context, file.FullName,
                FileSystemAccessKind.Delete).CanonicalPath;
            await Task.Run(() => File.Delete(authorized));
        }

        if (!recursive) return;

        foreach (DirectoryInfo subDir in dir.GetDirectories())
        {
            using (context.EnterRecursiveScope())
            {
                await DeleteDirectoryContents(subDir.FullName, true, context);
            }
            context.IncrementOperationCount(OperationType.FileSystem, subDir.FullName);
            var authorized = authorizer.Authorize(context, subDir.FullName,
                FileSystemAccessKind.Delete, validateFileType: false).CanonicalPath;
            await Task.Run(() => Directory.Delete(authorized, true));
        }
    }

    public async Task EncryptDirectory(string sourceDir, string destDir, string password, bool overwrite, IExecutionContext context)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        sourceDir = authorizer.Authorize(context, sourceDir, FileSystemAccessKind.Enumerate,
            validateFileType: false).CanonicalPath;
        destDir = authorizer.Authorize(context, destDir, FileSystemAccessKind.Write,
            validateFileType: false).CanonicalPath;
        context.IncrementOperationCount(OperationType.FileSystem, sourceDir);
        if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            context.IncrementOperationCount(OperationType.FileSystem, file);
            var sourceFile = authorizer.Authorize(context, file, FileSystemAccessKind.Read).CanonicalPath;
            string destFile = authorizer.Authorize(context,
                Path.Combine(destDir, Path.GetFileName(file) + ".pgp"),
                FileSystemAccessKind.Write).CanonicalPath;
            await Task.Run(() => CryptoUtils.EncryptFileWithPgpPassword(sourceFile, destFile, password, overwrite, cancellationToken: context.CancellationToken));
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            using (context.EnterRecursiveScope())
            {
                await EncryptDirectory(subDir, Path.Combine(destDir, Path.GetFileName(subDir)), password, overwrite, context);
            }
        }
    }

    public async Task DecryptDirectory(string sourceDir, string destDir, string password, bool overwrite, IExecutionContext context)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        sourceDir = authorizer.Authorize(context, sourceDir, FileSystemAccessKind.Enumerate,
            validateFileType: false).CanonicalPath;
        destDir = authorizer.Authorize(context, destDir, FileSystemAccessKind.Write,
            validateFileType: false).CanonicalPath;
        context.IncrementOperationCount(OperationType.FileSystem, sourceDir);
        if (!Directory.Exists(destDir)) Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            if (DecryptedName(Path.GetFileName(file)) is not { } target) continue;
            context.IncrementOperationCount(OperationType.FileSystem, file);
            var sourceFile = authorizer.Authorize(context, file, FileSystemAccessKind.Read).CanonicalPath;
            string destFile = authorizer.Authorize(context,
                Path.Combine(destDir, target),
                FileSystemAccessKind.Write).CanonicalPath;
            await Task.Run(() => CryptoUtils.DecryptFileWithPassword(sourceFile, destFile, password, overwrite, requireIntegrity: true, cancellationToken: context.CancellationToken));
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            using (context.EnterRecursiveScope())
            {
                await DecryptDirectory(subDir, Path.Combine(destDir, Path.GetFileName(subDir)), password, overwrite, context);
            }
        }
    }
}
