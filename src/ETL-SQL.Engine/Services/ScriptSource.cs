using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Core.Governance;
using ETL_SQL.Core.Parser;
using ETL_SQL.Data;
using ETL_SQL.Engine.Handlers;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Engine.Services;

/// <summary>The text of a child script, from a file or a bundle, read under the run's file policy.</summary>
internal sealed record ScriptSource(string Path, string Text, string CacheKey, string CacheStamp)
{
    private static readonly ConcurrentDictionary<string, (string Stamp, Script Script)> s_cache = new(StringComparer.Ordinal);

    /// <summary>True for the name <c>EXECUTE</c> runs as a script file rather than as a procedure.</summary>
    public static bool IsScriptFile(string name) =>
        name.EndsWith(".etlsql", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    /// <summary>The parsed script, kept between runs until its content changes.</summary>
    public Script Parse()
    {
        // A bound run keys the cache on the text it verified, so the statements that run come from that text.
        var stamp = ArtifactBinding.Current is not null ? "sha256:" + ArtifactBinding.DigestOf(Text) : CacheStamp;
        if (s_cache.TryGetValue(CacheKey, out var cached) && cached.Stamp == stamp) return cached.Script;
        var script = new Parser(new Lexer(Text).Tokenize(), Text).Parse();
        s_cache[CacheKey] = (stamp, script);
        return script;
    }

    /// <summary>
    /// Opens an <c>ENC:</c> argument with the caller's password, because the child does not have it. One that
    /// password does not open goes on sealed, for a child that brings its own.
    /// </summary>
    public static object? OpenArgument(IExecutionContext context, string name, object? value)
    {
        try { return DeclareStatementHandler.RevealSealedValue(context, name, value); }
        catch (ExecutionException ex)
        {
            context.Log($"{name} is passed on sealed: {ex.GetType().Name}.", ConsoleColor.DarkGray);
            return value;
        }
    }

    /// <summary>Reads the file <c>EXECUTE 'file.etlsql'</c> names.</summary>
    public static async Task<ScriptSource> LoadFileAsync(IExecutionContext context, string name)
    {
        var path = new FileSystemPolicyAuthorizer(context.SecurityService)
            .Authorize(context, context.ResolvePath(name), FileSystemAccessKind.Read, validateFileType: false)
            .CanonicalPath;
        if (!File.Exists(path))
            throw new ExecutionException($"Script file not found: {path}");
        var info = new FileInfo(path);
        return new ScriptSource(path, await File.ReadAllTextAsync(path), path, $"{info.LastWriteTimeUtc.Ticks}:{info.Length}");
    }

    /// <summary>Reads what <c>RUN SCRIPT</c> names: a file, an <c>orch://</c> script, or a path inside the caller's bundle.</summary>
    public static async Task<ScriptSource> LoadAsync(IExecutionContext context, string scriptPath)
    {
        if (context.CurrentScriptPath != null &&
            BundleUri.TryParse(context.CurrentScriptPath, out var currentUri) &&
            currentUri != null &&
            !BundleUri.TryParse(scriptPath, out _))
        {
            scriptPath = BundleUri.CombineRelative(currentUri, scriptPath);
        }

        string source;
        string currentPathForContext;
        string cacheKey;
        string cacheStamp;
        if (BundleUri.TryParse(scriptPath, out var uri) && uri != null)
        {
            var store = context.ServiceProvider.GetService<IBundleStore>();
            var tenantStore = context.ServiceProvider.GetService<ITenantBundleStore>();
            if (store == null && tenantStore == null)
                throw new ExecutionException("RUN SCRIPT orch:// failed: no bundle store is registered.");
            var version = uri.Version ?? (await BundleStoreAccessor.GetLatestVersionAsync(store, context, uri.BundleName))?.Version
                ?? throw new ExecutionException($"RUN SCRIPT orch:// failed: bundle '{uri.BundleName}' was not found.");
            currentPathForContext = uri.ToPinnedString(version);
            var tenant = BundleStoreAccessor.ResolveTenant(context);
            cacheKey = tenant is not null
                ? tenant.ScopeKey(currentPathForContext)
                : currentPathForContext;
            if (ArtifactBinding.AdmittedText(currentPathForContext) is { } admitted)
            {
                // An execution snapshot: the text admission captured, not whatever the store holds now.
                source = admitted;
                cacheStamp = string.Empty;
            }
            else
            {
                var file = await BundleStoreAccessor.GetFileAsync(store, context, uri.BundleName, version, uri.Path)
                    ?? throw new ExecutionException($"RUN SCRIPT orch:// failed: script '{uri.Path}' was not found in bundle '{uri.BundleName}' version {version}.");
                source = file.Content;
                cacheStamp = $"{file.ContentHash}:{file.Content.Length}";
            }
        }
        else
        {
            scriptPath = new FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, context.ResolvePath(scriptPath), FileSystemAccessKind.Read, validateFileType: false)
                .CanonicalPath;

            currentPathForContext = System.IO.Path.GetFullPath(scriptPath);
            var fileTenant = BundleStoreAccessor.ResolveTenant(context);
            cacheKey = fileTenant is not null
                ? fileTenant.ScopeKey(currentPathForContext)
                : currentPathForContext;
            if (ArtifactBinding.AdmittedText(currentPathForContext) is { } admitted)
            {
                // An execution snapshot: the path was authorized above, but the run executes the text admission
                // captured and never reopens the file, so a change after admission affects only the next run.
                source = admitted;
                cacheStamp = string.Empty;
            }
            else
            {
                if (!File.Exists(scriptPath))
                    throw new ExecutionException($"Script file not found: {scriptPath}");

                var fileInfo = new FileInfo(scriptPath);
                source = await File.ReadAllTextAsync(scriptPath);
                cacheStamp = $"{fileInfo.LastWriteTimeUtc.Ticks}:{fileInfo.Length}";
            }
        }
        return new ScriptSource(currentPathForContext, source, cacheKey, cacheStamp);
    }
}
