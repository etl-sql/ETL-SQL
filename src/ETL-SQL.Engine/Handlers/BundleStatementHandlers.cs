using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Lineage;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using ETL_SQL.Services;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Engine.Handlers;

public sealed record BundlePreflightResult(
    string EntryPath,
    IReadOnlyList<BundlePublishFile> Files,
    IReadOnlyList<BundleDependencyInfo> Dependencies,
    IReadOnlyList<LineageEntry> LineageEntries,
    string ContentHash,
    int RemovedPasswordStatements,
    IReadOnlyList<string> FilesWithPlaintextCredentials);

public static partial class BundlePublishSupport
{
    [GeneratedRegex(@"(?im)^\s*USE\s+PASSWORD\s+(?:=\s*'([^']|'')*'|PROMPT|(?:=\s*)?@\w+)\s*;\s*\r?\n?")]
    private static partial Regex UsePasswordRegex();

    [GeneratedRegex(@"ENC:[A-Za-z0-9+/=]+")]
    private static partial Regex EncRegex();

    public static async Task<BundlePreflightResult> PreflightAsync(
        string bundleName,
        string sourcePath,
        string entryPath,
        string? publishPassword,
        string encryptionPassword,
        IExecutionContext context,
        bool rewriteSecrets = true)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        var resolvedSource = authorizer.Authorize(context, context.ResolvePath(sourcePath),
            FileSystemAccessKind.Enumerate, validateFileType: false).CanonicalPath;
        var root = Directory.Exists(resolvedSource)
            ? resolvedSource
            : Path.GetDirectoryName(resolvedSource) ?? Directory.GetCurrentDirectory();
        root = Path.GetFullPath(root);

        var normalizedEntry = BundleUri.NormalizePath(entryPath);
        var entryFullPath = Directory.Exists(resolvedSource)
            ? Path.GetFullPath(Path.Combine(root, normalizedEntry))
            : resolvedSource;

        if (!IsWithinRoot(root, entryFullPath))
            throw new ExecutionException($"Bundle publish failed: entry script escapes bundle root: {entryPath}");

        var isDirectoryPublish = Directory.Exists(resolvedSource);
        var visited = new Dictionary<string, PreparedFile>(StringComparer.OrdinalIgnoreCase);
        var dependencies = new List<BundleDependencyInfo>();
        var lineageEntries = new List<LineageEntry>();
        var removedPasswords = 0;
        await VisitAsync(bundleName, 0, root, entryFullPath, publishPassword, encryptionPassword, rewriteSecrets,
            visited, dependencies, lineageEntries, () => removedPasswords++, context, authorizer);
        if (isDirectoryPublish)
        {
            foreach (var scriptPath in EnumerateScriptFiles(root))
                await VisitAsync(bundleName, 0, root, scriptPath, publishPassword, encryptionPassword, rewriteSecrets,
                    visited, dependencies, lineageEntries, () => removedPasswords++, context, authorizer);
        }

        var ordered = visited.Values.OrderBy(f => f.File.VirtualPath, StringComparer.OrdinalIgnoreCase).ToList();
        // A remote server encrypts what it gets, so what counts is what is left after that.
        var withPlaintext = ordered
            .Where(f => SecurityService.HoldsPlaintextCredentials(
                rewriteSecrets ? f.File.Content : SecurityService.EncryptForPublishing(f.File.Content, encryptionPassword)))
            .Select(f => f.File.VirtualPath).ToList();
        return new BundlePreflightResult(GetVirtualPath(root, entryFullPath), ordered.Select(f => f.File).ToList(),
            dependencies, lineageEntries, HashFiles(ordered), removedPasswords, withPlaintext);
    }

    public static BundlePublishRequest ReEncryptRequest(
        BundlePublishRequest request,
        string? publishPassword,
        string encryptionPassword)
    {
        var removedPasswords = 0;
        var files = request.Files.Select(file =>
        {
            var filePassword = publishPassword ?? ExtractLiteralUsePassword(file.Content) ?? SecurityService.GetMachineKey();
            return Prepare(file.VirtualPath, file.Content, file.ContentType, filePassword, encryptionPassword, () => removedPasswords++);
        }).OrderBy(f => f.File.VirtualPath, StringComparer.OrdinalIgnoreCase).ToList();

        return request with { Files = files.Select(f => f.File).ToList(), ContentHash = HashFiles(files), EncryptionMode = request.EncryptionMode.ToUpperInvariant() };
    }

    private static async Task VisitAsync(
        string bundleName,
        int version,
        string root,
        string fullPath,
        string? publishPassword,
        string encryptionPassword,
        bool rewriteSecrets,
        Dictionary<string, PreparedFile> visited,
        List<BundleDependencyInfo> dependencies,
        List<LineageEntry> lineageEntries,
        Action passwordRemoved,
        IExecutionContext context,
        FileSystemPolicyAuthorizer authorizer)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var virtualPath = GetVirtualPath(root, fullPath);
        if (visited.ContainsKey(virtualPath)) return;

        var authorized = authorizer.Authorize(context, fullPath, FileSystemAccessKind.Read, validateFileType: false);
        if (!SafePath.IsWithinRoot(root, authorized.CanonicalPath))
            throw new ExecutionException($"Bundle publish failed: script escapes bundle root: {virtualPath}");
        if (!File.Exists(authorized.CanonicalPath))
            throw new ExecutionException($"Bundle publish failed: script not found: {virtualPath}");

        context.IncrementOperationCount(OperationType.FileSystem, authorized.CanonicalPath);
        string source;
        await using (var stream = authorizer.OpenValidatedRead(context, authorized))
        using (var reader = new StreamReader(stream))
        {
            source = await reader.ReadToEndAsync(context.CancellationToken);
        }
        var tokens = new Lexer(source).Tokenize();
        var script = new Parser(tokens, source).Parse();
        lineageEntries.AddRange(AnalyzeLineage(script, bundleName, virtualPath));

        var filePassword = publishPassword ?? ExtractLiteralUsePassword(script) ?? SecurityService.GetMachineKey();
        visited[virtualPath] = rewriteSecrets
            ? Prepare(virtualPath, source, GuessContentType(fullPath), filePassword, encryptionPassword, passwordRemoved)
            : Unchanged(virtualPath, source, GuessContentType(fullPath));

        foreach (var run in FindRunScripts(script))
        {
            if (run.PathExpression is not LiteralExpression lit || lit.Value is not string childRaw)
            {
                throw new ExecutionException(
                    "Bundle publish failed: dynamic RUN SCRIPT paths cannot be packaged.\n\n" +
                    $"Found:\n  {virtualPath}:{run.Line}  {run.ToSql()}\n\n" +
                    "Published bundles require literal script paths so dependencies can be versioned and stored safely.\n" +
                    "Use a literal live script target instead:\n  CREATE JOB JobName FOR SCRIPT 'C:\\ETL\\main.etlsql';");
            }

            if (BundleUri.TryParse(childRaw, out _))
                continue;

            var childFullPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fullPath) ?? root, childRaw));
            if (!IsWithinRoot(root, childFullPath))
                throw new ExecutionException($"Bundle publish failed: RUN SCRIPT dependency escapes bundle root: {childRaw}");
            var childVirtual = GetVirtualPath(root, childFullPath);
            dependencies.Add(new BundleDependencyInfo(bundleName, version, virtualPath, childVirtual));
            await VisitAsync(bundleName, version, root, childFullPath, publishPassword, encryptionPassword, rewriteSecrets,
                visited, dependencies, lineageEntries, passwordRemoved, context, authorizer);
        }
    }

    public static async Task<string> ExportFilesAsync(
        IExecutionContext context, string target, IEnumerable<BundleFileInfo> files)
    {
        var authorizer = new FileSystemPolicyAuthorizer(context.SecurityService);
        var targetDir = authorizer.Authorize(context, context.ResolvePath(target),
            FileSystemAccessKind.Write, validateFileType: false).CanonicalPath;
        var outputs = new List<(BundleFileInfo File, AuthorizedFileSystemPath Path)>();
        foreach (var file in files)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(Path.Combine(targetDir, file.VirtualPath.Replace('/', Path.DirectorySeparatorChar)));
            if (!SafePath.IsWithinRoot(targetDir, path))
                throw new ExecutionException($"EXPORT SCRIPT refused path outside target directory: {file.VirtualPath}");
            var authorized = authorizer.Authorize(context, path, FileSystemAccessKind.Write, validateFileType: false);
            if (!SafePath.IsWithinRoot(targetDir, authorized.CanonicalPath))
                throw new ExecutionException($"EXPORT SCRIPT refused path outside target directory: {file.VirtualPath}");
            context.IncrementOperationCount(OperationType.FileSystem, authorized.CanonicalPath);
            outputs.Add((file, authorized));
        }

        if (context.IsWhatIf) return targetDir;

        foreach (var (file, authorized) in outputs)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(authorized.CanonicalPath)!);
            await using var stream = authorizer.OpenValidatedWrite(context, authorized);
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(file.Content.AsMemory(), context.CancellationToken);
        }
        return targetDir;
    }

    private static IReadOnlyList<LineageEntry> AnalyzeLineage(Script script, string bundleName, string virtualPath)
    {
        var tracker = new LineageTracker(NullLogger.Instance);
        tracker.GlobalMetadata["bundle"] = bundleName;
        tracker.GlobalMetadata["bundle_path"] = virtualPath;
        new LineageAnalyzer(tracker).Analyze(script);

        return tracker.GetFullLineage()
            .Select(entry =>
            {
                entry.SourceFile = virtualPath;
                entry.Metadata["bundle"] = bundleName;
                entry.Metadata["bundle_path"] = virtualPath;
                return entry;
            })
            .ToList();
    }

    /// <param name="Identity">
    /// Changes only when the script or one of its credentials does. The hash of the stored text can't tell, because
    /// encrypting the same value gives another text every time.
    /// </param>
    private sealed record PreparedFile(BundlePublishFile File, string Identity);

    private static PreparedFile Unchanged(string virtualPath, string content, string contentType)
    {
        var hash = HashText(content);
        return new PreparedFile(new BundlePublishFile(virtualPath, content, hash, Encoding.UTF8.GetByteCount(content), contentType), hash);
    }

    private static PreparedFile Prepare(
        string virtualPath, string source, string contentType, string decryptPassword, string encryptPassword, Action passwordRemoved)
    {
        var stripped = SecurityService.RemoveLiteralScriptPasswords(UsePasswordRegex().Replace(source, _ =>
        {
            passwordRemoved();
            return "";
        }));
        var opened = EncRegex().Replace(stripped, m => TryDecrypt(m.Value, decryptPassword) ?? m.Value);
        var content = EncRegex().Replace(stripped, m =>
            TryDecrypt(m.Value, decryptPassword) is { } value ? CryptoUtils.Encrypt(value, encryptPassword) : m.Value);
        // A run opens values with the key of its host and never reads a key file.
        if (encryptPassword == SecurityService.GetMachineKey())
            content = SecurityService.EncryptForPublishing(content, encryptPassword);

        var file = Unchanged(virtualPath, content, contentType);
        if (content == stripped) return file;
        // Which values are encrypted counts too, or a stored copy with a plaintext password would never be replaced.
        var identity = EncRegex().Replace(content, "ENC:") + "\0" + opened;
        return file with { Identity = "hmac:" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(encryptPassword), Encoding.UTF8.GetBytes(identity))) };
    }

    /// <summary>Null when the password does not open the value. It then stays as the author wrote it.</summary>
    private static string? TryDecrypt(string value, string password)
    {
        try
        {
            return CryptoUtils.Decrypt(value, password);
        }
        catch (Exception ex) when (ex is ExecutionException or FormatException)
        {
            return null;
        }
    }

    private static string HashFiles(IEnumerable<PreparedFile> files) =>
        HashText(string.Join("\n", files.Select(f => $"{f.File.VirtualPath}:{f.Identity}")));

    public static void WarnAboutPlaintext(BundlePreflightResult preflight, IExecutionContext context)
    {
        if (preflight.FilesWithPlaintextCredentials.Count == 0) return;
        context.Log($"Warning: the published copy of {string.Join(", ", preflight.FilesWithPlaintextCredentials.Select(f => $"'{f}'"))} " +
            "still contains plaintext credentials. Use SECRET: references for them.", ConsoleColor.Yellow);
    }

    private static string? ExtractLiteralUsePassword(Script script)
        => Flatten(script.Statements).OfType<UsePasswordStatement>().FirstOrDefault(s => s.Password != null)?.Password;

    private static string? ExtractLiteralUsePassword(string source)
    {
        var script = new Parser(new Lexer(source).Tokenize(), source).Parse();
        return ExtractLiteralUsePassword(script);
    }

    private static IEnumerable<RunScriptStatement> FindRunScripts(Script script)
        => Flatten(script.Statements).OfType<RunScriptStatement>();

    private static IEnumerable<Statement> Flatten(IEnumerable<Statement> statements)
    {
        foreach (var stmt in statements)
        {
            yield return stmt;
            switch (stmt)
            {
                case BlockStatement b:
                    foreach (var s in Flatten(b.Statements)) yield return s;
                    break;
                case IfStatement i:
                    foreach (var s in Flatten(new[] { i.IfBody })) yield return s;
                    if (i.ElseBody != null)
                        foreach (var s in Flatten(new[] { i.ElseBody })) yield return s;
                    foreach (var e in i.ElseIfClauses ?? Enumerable.Empty<ElseIfClause>())
                        foreach (var s in Flatten(new[] { e.Body })) yield return s;
                    break;
                case TryCatchStatement tc:
                    foreach (var s in Flatten(new[] { tc.TryBody })) yield return s;
                    foreach (var s in Flatten(new[] { tc.CatchBody })) yield return s;
                    break;
                case WhileStatement w:
                    foreach (var s in Flatten(new[] { w.Body })) yield return s;
                    break;
                case ForStatement f:
                    foreach (var s in Flatten(new[] { f.Body })) yield return s;
                    break;
                case ForeachStatement fe:
                    foreach (var s in Flatten(new[] { fe.Body })) yield return s;
                    break;
                case ParallelStatement p:
                    foreach (var s in Flatten(p.Body.Statements)) yield return s;
                    break;
            }
        }
    }

    private static string GetVirtualPath(string root, string fullPath)
    {
        var rel = Path.GetRelativePath(root, fullPath);
        return BundleUri.NormalizePath(rel);
    }

    private static bool IsWithinRoot(string root, string fullPath)
        => SafePath.IsWithinRoot(root, fullPath);

    private static string GuessContentType(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".etlsql" => "application/etlsql",
            ".rptsql" => "application/rptsql",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".csv" => "text/csv",
            ".yaml" or ".yml" => "application/yaml",
            _ => "text/plain"
        };

    private static IEnumerable<string> EnumerateScriptFiles(string root)
        => Directory.EnumerateFiles(root, "*.*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        })
            .Where(path =>
            {
                var ext = Path.GetExtension(path);
                return ext.Equals(".etlsql", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".rptsql", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);

    private static string HashText(string text)
        => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

public class PublishBundleStatementHandler(IBundleStore store) : IStatementHandler
{
    public Type SupportedStatementType => typeof(PublishBundleStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (PublishBundleStatement)statement;
        var authority = await AuthorizeAsync(stmt, context);
        var source = (await context.EvaluateOperand(stmt.SourcePath, new Row()))?.ToString()
            ?? throw new ExecutionException("PUBLISH BUNDLE source path evaluated to null.");

        var publishPassword = stmt.PasswordMode == BundleSecretMode.Prompt
            ? PasswordPromptResolver.Get(context).ReadPassword($"Publish password for bundle '{stmt.BundleName}': ")
            : stmt.Password;

        var encryptionPassword = SecurityService.GetMachineKey();
        if (stmt.EncryptionMode.Equals("KEYFILE", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(stmt.KeyFile))
                throw new ExecutionException("PUBLISH BUNDLE ENCRYPT = KEYFILE requires KEYFILE = 'path'.");
            var keyPath = new FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, context.ResolvePath(stmt.KeyFile), FileSystemAccessKind.Read, validateFileType: false)
                .CanonicalPath;
            encryptionPassword = File.Exists(keyPath)
                ? await File.ReadAllTextAsync(keyPath)
                : throw new ExecutionException($"PUBLISH BUNDLE keyfile not found: {keyPath}");
        }
        else if (!stmt.EncryptionMode.Equals("MACHINE", StringComparison.OrdinalIgnoreCase))
        {
            throw new ExecutionException($"Unsupported PUBLISH BUNDLE encryption mode: {stmt.EncryptionMode}");
        }

        var preflight = await BundlePublishSupport.PreflightAsync(stmt.BundleName, source,
            stmt.EntryPath, publishPassword, encryptionPassword, context);
        var version = await BundleStoreAccessor.PublishBundleAsync(store, context, new BundlePublishRequest(
            stmt.BundleName,
            preflight.EntryPath,
            preflight.Files,
            preflight.Dependencies,
            preflight.ContentHash,
            stmt.EncryptionMode.ToUpperInvariant(),
            stmt.EncryptionMode.Equals("KEYFILE", StringComparison.OrdinalIgnoreCase) ? stmt.KeyFile : null,
            context.ExecutionIdentity?.RealUser ?? ETL_SQL.Core.Common.ProcessActor.Current,
            stmt.Description), authority);

        context.Log($"Published bundle '{stmt.BundleName}' version {version.Version} with {preflight.Files.Count} file(s).", ConsoleColor.Green);
        if (preflight.RemovedPasswordStatements > 0)
            context.Log($"Removed {preflight.RemovedPasswordStatements} USE PASSWORD statement(s) from the published copy. Source files were not modified.", ConsoleColor.Yellow);
        BundlePublishSupport.WarnAboutPlaintext(preflight, context);
        if (version.LineageSkipped is { Count: > 0 } skipped)
            context.Log($"Lineage was not recorded for {skipped.Count} file(s), which could not be analyzed: {string.Join(", ", skipped)}.", ConsoleColor.Yellow);
    }

    /// <summary>The same decision as the Orchestrator's API makes. A local installation has no users to check.</summary>
    private static async Task<BundlePublishAuthority> AuthorizeAsync(PublishBundleStatement stmt, IExecutionContext context)
    {
        CatalogStatementSupport.DemandCreate(context, stmt, "BUNDLE");
        var authorizer = context.ServiceProvider.GetService<IOrchestratorObjectAuthorizer>();
        if (authorizer is null || context.ExecutionIdentity is not { } identity)
        {
            if (!string.IsNullOrWhiteSpace(stmt.OwnerGroup))
                throw new ExecutionException(
                    "OWNER_GROUP needs a signed-in user. Publish through a connection to the Orchestrator instead.",
                    null, stmt.Line, stmt.Column);
            return BundlePublishAuthority.Unchecked;
        }

        var existing = await context.ServiceProvider.GetRequiredService<IOrchestratorAuthorizationStore>()
            .GetObjectOwnershipAsync(BundleStoreAccessor.ResolveTenant(context)?.Tenant.Value,
                OrchestratorObjectKind.Bundle, stmt.BundleName, context.CancellationToken);
        var user = identity.EffectiveUser;
        var decision = await BundlePublishRights.DecideAsync(
            stmt.BundleName, existing, user.Contains(':') ? user : $"user:{user}", identity.PrincipalGroups, stmt.OwnerGroup,
            bundle => authorizer.CanAsync(identity, OrchestratorObjectKind.Bundle, bundle.ObjectId, bundle.TenantId,
                OrchestratorObjectPermission.Manage, bundle.Owner, context.CancellationToken));
        return decision.Authority ?? throw new ExecutionException(decision.Message!, null, stmt.Line, stmt.Column);
    }
}

public class ValidateBundleStatementHandler : IStatementHandler
{
    public Type SupportedStatementType => typeof(ValidateBundleStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ValidateBundleStatement)statement;
        var publishPassword = stmt.PasswordMode == BundleSecretMode.Prompt
            ? PasswordPromptResolver.Get(context).ReadPassword($"Publish password for bundle '{stmt.BundleName}': ")
            : stmt.Password;
        var source = (await context.EvaluateOperand(stmt.SourcePath, new Row()))?.ToString()
            ?? throw new ExecutionException("VALIDATE BUNDLE source path evaluated to null.");
        var result = await BundlePublishSupport.PreflightAsync(stmt.BundleName, source,
            stmt.EntryPath, publishPassword, SecurityService.GetMachineKey(), context);
        context.Log($"Bundle '{stmt.BundleName}' validated: {result.Files.Count} file(s), {result.Dependencies.Count} dependency edge(s).", ConsoleColor.Green);
    }

}

internal static class PasswordPromptResolver
{
    public static IPasswordPromptProvider Get(IExecutionContext context)
        => context.ServiceProvider.GetService<IPasswordPromptProvider>() ?? ConsolePasswordPromptProvider.Instance;
}

public class ExportScriptStatementHandler(IBundleStore store) : IStatementHandler
{
    public Type SupportedStatementType => typeof(ExportScriptStatement);

    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (ExportScriptStatement)statement;
        var source = (await context.EvaluateOperand(stmt.SourcePath, new Row()))?.ToString()
            ?? throw new ExecutionException("EXPORT SCRIPT source evaluated to null.");
        var target = (await context.EvaluateOperand(stmt.TargetPath, new Row()))?.ToString()
            ?? throw new ExecutionException("EXPORT SCRIPT target evaluated to null.");

        if (!BundleUri.TryParse(source, out var uri) || uri == null)
            throw new ExecutionException("EXPORT SCRIPT source must be an orch://bundle@version/path.etlsql path.");
        var version = uri.Version ?? (await BundleStoreAccessor.GetLatestVersionAsync(store, context, uri.BundleName))?.Version
            ?? throw new ExecutionException($"Bundle '{uri.BundleName}' was not found.");

        var files = (await BundleStoreAccessor.GetFilesAsync(store, context, uri.BundleName, version)).ToList();
        if (files.Count == 0)
            throw new ExecutionException($"Bundle '{uri.BundleName}' version {version} has no files.");

        var targetDir = await BundlePublishSupport.ExportFilesAsync(context, target, files);

        context.Log($"Exported bundle '{uri.BundleName}' version {version} to {targetDir}. Re-enter any secrets before running recovered scripts.", ConsoleColor.Green);
    }
}
