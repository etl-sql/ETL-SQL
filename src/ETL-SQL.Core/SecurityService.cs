using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ETL_SQL.Common;
using ETL_SQL.Common.WorkerConfiguration;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Services;

public enum PathProtectionMode
{
    Unrestricted, // Block nothing
    Restricted,   // Block system folders (DEFAULT)
    Defined       // Only allow ApprovedSafeZones
}

public partial class SecurityService
{
    /// <summary>
    /// Returns the server-mounted machine/session key when <c>ETLSQL_MACHINE_KEY_FILE</c> is set;
    /// otherwise a key derived from random material this installation generated on first use and
    /// keeps in its local application data. The file indirection keeps key material out of process
    /// arguments and environment values while allowing disposable workers to rehydrate encrypted
    /// checkpoints.
    /// </summary>
    public static string GetMachineKey()
    {
        var keyFile = Environment.GetEnvironmentVariable("ETLSQL_MACHINE_KEY_FILE");
        if (!string.IsNullOrWhiteSpace(keyFile))
        {
            if (!Path.IsPathFullyQualified(keyFile))
                throw new InvalidOperationException("ETLSQL_MACHINE_KEY_FILE must be an absolute server-mounted path.");
            var key = File.ReadAllText(keyFile).Trim();
            if (key.Length < 32)
                throw new InvalidOperationException("The mounted ETL-SQL machine key must contain at least 32 characters.");
            return key;
        }

        return PersistedMachineKey.Value;
    }

    private static readonly Lazy<string> PersistedMachineKey = new(() => Convert.ToBase64String(
        System.Security.Cryptography.HKDF.DeriveKey(
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            ETL_SQL.Common.CryptoUtils.GetMachineKey(entropy: null),
            32,
            info: "etl-sql-machine-password"u8.ToArray())));

    private readonly ILogger _logger;
    // Named groups number after the unnamed ones, so groups 1-3 stay prefix, content and ')'.
    // The content is read as the lexer does and ends at the closing parenthesis of the statement, not at one in a value, a
    // comment or a list. A statement without an end stops at ';', at the next connection or at a quote that
    // nothing closes, so it counts as well.
    [GeneratedRegex(@"(CREATE\s+(?:OR\s+ALTER\s+)?CONNECTION\s+\w+\s+AS\s+(?<type>\w+)\s*\()((?>'(?:[^']|'')*'|""[^""]*""|\[[^\]'"",]*\]|--[^\r\n]*|/\*.*?\*/|(?<open>\()|(?<-open>\))|(?!\bCREATE\s+(?:OR\s+ALTER\s+)?CONNECTION\b)[^'""();])*)(\)|(?=[;'""]|\bCREATE\s+(?:OR\s+ALTER\s+)?CONNECTION\b)|\z)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ConnRegex();
    [GeneratedRegex(@"\bENCRYPT\s*=\s*OFF\b", RegexOptions.IgnoreCase)]
    private static partial Regex EncryptOffOptionRegex();
    [GeneratedRegex(@"^[a-z][a-z0-9+.\-]*://[^/@\s]+:[^/@\s]*@", RegexOptions.IgnoreCase)]
    private static partial Regex UrlWithPasswordRegex();

    /// <summary>
    /// Connectors whose positional value is a file-system path (as in
    /// <c>ConnectionStringBuilder</c>). A path is not a credential, so sealing leaves it readable
    /// unless it carries one. MOCKDB is left out on purpose: its value is an opaque token.
    /// </summary>
    private static readonly HashSet<string> FilePathConnectorTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "FLATFILE", "CSV", "EXCEL", "JSON", "XML", "PARQUET", "AVRO", "DIRECTORY"
    };
    [GeneratedRegex(@"(['""])ENC:[A-Za-z0-9+/=]*\1")]
    private static partial Regex EncRegex();
    [GeneratedRegex(@"\bUSE\s+PASSWORD\s*(?:=\s*)?(['""])(?:(?!\1).|\1\1)*\1(?!\1)\s*;?", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LiteralUsePasswordRegex();
    [GeneratedRegex(@"\bSET\s+([A-Z_]+)\s*(?:=\s*)?(ON|OFF)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SettingOnOffRegex();
    /// <summary>
    /// A DECLARE whose whole initial value is one string literal. <c>words</c> holds the type and
    /// modifiers between the name and <c>=</c> (e.g. <c>ENCRYPTED REQUIRED</c>, <c>VARCHAR(50) PASSWORD</c>);
    /// the lookahead rejects expressions such as <c>'a' + @b</c>.
    /// </summary>
    [GeneratedRegex(@"\bDECLARE\s+(?<name>@\w+)(?<words>(?:\s+\w+(?:\s*\([^)]*\))?)*?)\s*=\s*(?<lit>'(?:[^']|'')*'|""(?:[^""]|"""")*"")(?=\s*(?:;|$|--|/\*|[A-Za-z_]))", RegexOptions.IgnoreCase | RegexOptions.Multiline, 1000)]
    private static partial Regex DeclareLiteralRegex();
    private static readonly string[] ProtectedDeclareWords = ["ENCRYPTED", "SECRET", "SENSITIVE", "PASSWORD"];
    [GeneratedRegex(@"(\b(?<key>[A-Z_][A-Z0-9_]*)\s*=\s*)(['""])((?:(?!\2).|\2\2)*)\2(?!\2)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StringOptionRegex();
    // On case-sensitive filesystems (Linux), path prefix checks must be case-sensitive.
    private static readonly StringComparison PathComparison = RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    public SecurityService(ILogger logger)
    {
        _logger = logger;
        ApprovedSafeZones = new HashSet<string>(PathComparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        AllowedEnvVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "*" };

        if (IsTestRunner())
        {
            IsTestMode = true;
            _logger.Debug("[SECURITY] Test runner detected. Test mode enabled.");
        }
    }

    // Detects only the .NET SDK test host processes — never matches "dotnet run" or
    // any production service process. Call sites may also set IsTestMode explicitly.
    private static bool IsTestRunner()
    {
        try
        {
            var procName = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
            if (string.Equals(procName, "testhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(procName, "vstest.console", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Fallback for Linux/macOS/Docker where the process name is often "dotnet"
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            return assemblies.Any(a =>
                a.FullName != null && (
                    a.FullName.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
                    a.FullName.StartsWith("Microsoft.TestPlatform", StringComparison.OrdinalIgnoreCase) ||
                    a.FullName.StartsWith("Microsoft.VisualStudio.TestPlatform", StringComparison.OrdinalIgnoreCase)
                ));
        }
        catch { return false; }
    }

    /// <summary>
    /// Centralized method to update security settings from the 'Security' section of the application configuration.
    /// </summary>
    public void UpdateFromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("Security");
        if (section.Exists())
        {
            // Validate the whole group before changing any process-wide fence settings.
            var settings = section.GetChildren().ToDictionary(child => child.Key, StringComparer.OrdinalIgnoreCase);
            // COMPAT_BREAK: 0.24 — an invalid entry used to be ignored.
            static InvalidOperationException Invalid(string path) =>
                new($"Invalid local configuration setting '{path}'.");

            string[]? ReadList(string key)
            {
                if (!settings.TryGetValue(key, out var list)) return null;
                var contract = WorkerSettingCatalog.Entries[list.Path];
                var values = new SortedDictionary<int, string>();
                void Add(string child, string? value, bool nested, bool installer = false)
                {
                    if (!int.TryParse(child, System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out var index) ||
                        index.ToString(System.Globalization.CultureInfo.InvariantCulture) != child ||
                        nested || value is null)
                        throw Invalid(list.Path);
                    var droppedWildcard = key == "EgressFenceExemptions" && value == "*";
                    if (key != "ApprovedSafeZones" && !droppedWildcard &&
                        !WorkerConfigurationProjector.IsValidValue(contract, value))
                        throw Invalid(list.Path);
                    values[index] = key == "ApprovedSafeZones" ? CanonicalZone(value, installer) : value;
                }

                // Match worker projection. An explicit empty list clears lower indices.
                // Validate each layer even when a later provider replaces its value.
                if (configuration is IConfigurationRoot root)
                {
                    foreach (var provider in root.Providers)
                    {
                        var children = provider.GetChildKeys([], list.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        if (provider.TryGet(list.Path, out var scalar))
                        {
                            if (!string.IsNullOrEmpty(scalar) || children.Length != 0) throw Invalid(list.Path);
                            values.Clear();
                        }
                        foreach (var child in children)
                        {
                            var path = ConfigurationPath.Combine(list.Path, child);
                            if (!provider.TryGet(path, out var value)) throw Invalid(list.Path);
                            Add(child, value, provider.GetChildKeys([], path).Any(),
                                InstallerRegistryConfigurationSource.IsInstallFolder(provider, path));
                        }
                    }
                }
                else
                {
                    if (!string.IsNullOrEmpty(list.Value)) throw Invalid(list.Path);
                    foreach (var item in list.GetChildren())
                        Add(item.Key, item.Value, item.GetChildren().Any());
                }
                return values.Values.ToArray();
            }

            var zones = ReadList("ApprovedSafeZones");
            var hosts = ReadList("AllowedHosts");
            var exemptions = ReadList("EgressFenceExemptions");
            var ranges = ReadList("DeniedEgressRanges");
            if (settings.TryGetValue("PathProtectionMode", out var mode))
            {
                if (configuration is IConfigurationRoot sources)
                {
                    foreach (var provider in sources.Providers)
                    {
                        if (provider.TryGet(mode.Path, out var raw) &&
                            !WorkerConfigurationProjector.IsValidValue(WorkerSettingCatalog.Entries[mode.Path], raw))
                            throw Invalid(mode.Path);
                    }
                }
                if (mode.GetChildren().Any() || mode.Value is not string name ||
                    !WorkerConfigurationProjector.IsValidValue(WorkerSettingCatalog.Entries[mode.Path], name))
                    throw Invalid(mode.Path);
                var requested = Enum.Parse<PathProtectionMode>(name, ignoreCase: true);
                if (requested == PathProtectionMode.Unrestricted && EnterprisePolicyRuntime.Current.IsEnrolled)
                    throw Invalid(mode.Path);
                ProtectionMode = requested;
            }

            // COMPAT_BREAK: 0.24 — an empty list used to be ignored, which left every host allowed.
            if (hosts is not null)
            {
                AllowedHosts.Clear();
                AllowedHosts.UnionWith(hosts);
                _logger.Info("Security: Loaded {Count} allowed hosts.", hosts.Length);
            }

            InfrastructureEgressFence.SetLocalExemptions(exemptions);
            InfrastructureEgressFence.SetLocalDeniedRanges(ranges);

            if (zones is not null)
            {
                ApprovedSafeZones.Clear();
                ApprovedSafeZones.UnionWith(zones);
                _logger.Info("Security: Loaded {Count} approved safe zones.", zones.Length);
            }

            foreach (var root in section.GetSection("EnterpriseApprovedRoots").GetChildren())
            {
                if (root.Value is string path && Path.IsPathFullyQualified(path) &&
                    !ApprovedSafeZones.Contains(Path.TrimEndingDirectorySeparator(path)))
                    _logger.Warning("Enterprise filesystem root at {Setting} grants no local safe zone.", root.Path);
            }

            // Allowed environment variables
            var envVars = section.GetSection("AllowedEnvVars").Get<string[]>();
            if (envVars != null && envVars.Length > 0)
            {
                AllowedEnvVars.Clear();
                AllowedEnvVars.UnionWith(envVars);
                _logger.Info("Security: Loaded {Count} authorized environment variables.", envVars.Length);
            }

            // 4. Administrator deny-lists. These only add restrictions; they never replace
            // the built-in non-bypassable system guardrails.
            var customBlockedExtensions = section.GetSection("AdditionalBlockedExtensions").Get<string[]>();
            if (customBlockedExtensions != null)
            {
                AdditionalBlockedExtensions.Clear();
                foreach (var ext in customBlockedExtensions.Select(NormalizeExtension).Where(e => e.Length > 0))
                {
                    AdditionalBlockedExtensions.Add(ext);
                }
                _logger.Info("Security: Loaded {Count} additional blocked file extensions.", AdditionalBlockedExtensions.Count);
            }

            var customBlockedPaths = section.GetSection("AdditionalBlockedPaths").Get<string[]>();
            if (customBlockedPaths != null)
            {
                AdditionalBlockedPaths.Clear();
                foreach (var path in customBlockedPaths.Where(p => !string.IsNullOrWhiteSpace(p)))
                {
                    AdditionalBlockedPaths.Add(NormalizeConfiguredBlockedPath(path));
                }
                _logger.Info("Security: Loaded {Count} additional blocked paths.", AdditionalBlockedPaths.Count);
            }

            // 5. Runaway Protection Limits
            MaxFileOperations = int.TryParse(section["MaxFileOperationsPerScript"], out var mfo) ? mfo : DefaultMaxFileOperations;
            MaxRecursiveDepth = int.TryParse(section["MaxRecursiveNestingDepth"], out var mrd) ? mrd : DefaultMaxRecursiveDepth;
            MaxParallelDegree = int.TryParse(section["MaxParallelDegree"], out var mpd) ? mpd : DefaultMaxParallelDegree;
            MaxStringResultSize = long.TryParse(section["MaxStringResultSize"], out var msr) ? msr : DefaultMaxStringResultSize;
            RegexMatchTimeout = int.TryParse(section["RegexMatchTimeoutMs"], out var rmt) ? TimeSpan.FromMilliseconds(rmt) : DefaultRegexMatchTimeout;
            MaxSmtpEmailsPerScript = int.TryParse(section["MaxSmtpEmailsPerScript"], out var mse) && mse >= 0 ? mse : DefaultMaxSmtpEmailsPerScript;
            MaxInternalOperations = int.TryParse(section["MaxInternalOperations"], out var mio) && mio > 0 ? mio : 100000;
        }

        var engine = configuration.GetSection("Engine");
        DefaultAllowPlaintextSecrets = engine.GetValue<bool?>("AllowPlaintextSecrets") ?? DefaultAllowPlaintextSecrets;
        DefaultNoSaveSensitive = engine.GetValue<bool?>("NoSaveSensitive") ?? DefaultNoSaveSensitive;
        DefaultNoSaveConnection = engine.GetValue<bool?>("NoSaveConnection") ?? DefaultNoSaveConnection;
        DefaultConnectionEncryption = engine.GetValue<bool?>("ConnectionEncryption") ?? DefaultConnectionEncryption;
    }

    // Data formats a script is expected to read or write. Any other extension is denied by default.
    private static readonly string[] AllowedExtensions = { ".csv", ".json", ".parquet", ".avro", ".db", ".enc", ".pgp", ".asc", ".gpg", ".sig", ".key", ".pub", ".pem", ".gz", ".tar", ".tgz", ".7z", ".txt", ".sql", ".log", ".xlsx", ".xml", ".yaml", ".yml", ".ini", ".md", ".zip", ".dat", ".tsv", ".psv", ".fixed", ".etlds", ".etlenc", ".etlsnap" };
    // Executables and code-signing certificates: a compromised script must not be able to drop or
    // overwrite binaries, installers, or trust-store certs (.pfx/.cer) that could escalate privilege.
    private static readonly string[] BlockedExtensions = { ".dll", ".exe", ".bat", ".cmd", ".sh", ".msi", ".sys", ".com", ".pfx", ".cer" };
    // Prevent scripts from mutating the source files that define them — authoring must remain a human act.
    private static readonly string[] BlockedWriteExtensions = { ".etlsql", ".rptsql", ".sql", ".etls", ".py", ".js", ".sh", ".bat", ".cmd" };

    // Build artifacts (bin/obj), VCS state (.git via SensitiveDirectories), and IDE config are blocked
    // because they contain compiled binaries, lock files, or secrets that a script has no legitimate
    // reason to read or write.  "packages" is not listed because NuGet restore is a dev-time operation
    // that scripts do not exercise; add it here if a connector ever needs to traverse it.
    private static readonly string[] RestrictedDirectories = {
        // VCS & IDE
        ".vscode", ".idea", "node_modules", "bin", "obj",
        // Windows System
        "Program Files", "Program Files (x86)",
        "ProgramData", "AppData", "Documents and Settings", "Config.msi", "System Volume Information",
        // Linux System
        "/boot", "/dev", "/lib", "/lib32", "/lib64", "/libx32", "/lost+found",
        "/run", "/srv", "/sys"
    };

    // Kernel and OS directories whose modification would be catastrophic or where secrets live.
    // "etc" covers /etc (Linux) and C:\Windows\System32\drivers\etc (Windows hosts file).
    // "/proc" covers Linux procfs (/proc/self/environ, /proc/*/mem, etc.) to prevent environment/secret extraction.
    private static readonly string[] CriticalSystemDirectories = {
         "Windows", "System32", "SysWOW64", "etc", "/bin", "/sbin", "/root", "/usr", "/var", "/proc"
    };

    private static readonly string[] SensitiveDirectories = {
        ".git", ".ssh", ".aws", ".azure", ".kube", ".gnupg", ".config", "Users/Public"
    };

    public const int DefaultMaxFileOperations = 100;
    public const int DefaultMaxRecursiveDepth = 5;
    public const int DefaultMaxParallelDegree = 32;
    public const long DefaultMaxStringResultSize = 100 * 1024 * 1024; // 100 MiB
    public const int DefaultMaxSmtpEmailsPerScript = 100;
    public static readonly TimeSpan DefaultRegexMatchTimeout = TimeSpan.FromSeconds(1);

    public int MaxFileOperations { get; set; } = DefaultMaxFileOperations;
    public int MaxInternalOperations { get; set; } = 100000;
    /// <summary>
    /// Nesting depth for <c>RUN SCRIPT</c>, procedures, <c>EXEC</c> and directory recursion
    /// (<c>Security:MaxRecursiveNestingDepth</c>). Not the CTE iteration limit.
    /// </summary>
    public int MaxRecursiveDepth { get; set; } = DefaultMaxRecursiveDepth;

    /// <summary>
    /// The configured CTE iteration ceiling (<c>Engine:MaxRecursiveDepth</c>). A script's
    /// <c>SET MAX_RECURSIVE_DEPTH</c> above it needs an approved safe zone.
    /// </summary>
    public int MaxCteRecursionDepth { get; set; } = 10000;
    public int MaxParallelDegree { get; set; } = DefaultMaxParallelDegree;
    public long MaxStringResultSize { get; set; } = DefaultMaxStringResultSize;
    public int MaxSmtpEmailsPerScript { get; set; } = DefaultMaxSmtpEmailsPerScript;
    public TimeSpan RegexMatchTimeout { get; set; } = DefaultRegexMatchTimeout;
    public bool DefaultAllowPlaintextSecrets { get; set; }
    public bool DefaultNoSaveSensitive { get; set; }
    public bool DefaultNoSaveConnection { get; set; }
    public bool DefaultConnectionEncryption { get; set; }
    public static readonly int DefaultMaxGenerateRows = 10000;

    public PathProtectionMode ProtectionMode { get; set; } = PathProtectionMode.Restricted;

    public string? MasterPassword { get; set; }

    /// <summary>
    /// Explicit list of filesystem directories where filesystem operations and security overrides (like SET ALLOW_FILE_OPERATIONS = n) are permitted.
    /// </summary>
    public HashSet<string> ApprovedSafeZones { get; private set; }

    // A tenant grant replaces this session's zones without changing another run's authority.
    public SecurityService WithSessionZones()
    {
        var session = (SecurityService)MemberwiseClone();
        session.ApprovedSafeZones = new HashSet<string>(ApprovedSafeZones, ApprovedSafeZones.Comparer);
        return session;
    }

    public bool IsTestMode { get; set; }

    /// <summary>
    /// Explicit list of environment variable names that scripts are authorized to read via ENV().
    /// Empty by default. Use '*' to allow all (not recommended for multi-tenant envs).
    /// </summary>
    public HashSet<string> AllowedEnvVars { get; }

    /// <summary>
    /// Explicit list of network hosts that scripts are authorized to connect to.
    /// Supports '*' wildcards at the start (e.g. *.google.com).
    /// Default is '*' (unrestricted). Remove '*' to enable strict egress control.
    /// </summary>
    public HashSet<string> AllowedHosts { get; }

    /// <summary>
    /// Administrator-supplied deny-list of additional file extensions. These are checked before
    /// allowUnknown/session overrides and cannot be used to weaken built-in restrictions.
    /// </summary>
    public HashSet<string> AdditionalBlockedExtensions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Administrator-supplied deny-list of additional paths or path segment names.
    /// Rooted entries are matched by canonical path prefix; relative entries are matched as path segments.
    /// </summary>
    public HashSet<string> AdditionalBlockedPaths { get; } = new(PathComparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Validates that an environment variable is safe to read.
    /// </summary>
    public void ValidateEnvVar(string name)
    {
        // Reserved names are denied before the wildcard and the explicit list: no allow-list entry
        // can authorize a script to read them.
        ReservedEnvironmentNames.EnsureNotReserved(name, "ENV");
        if (AllowedEnvVars.Contains("*")) return;
        if (!AllowedEnvVars.Contains(name))
        {
            throw new SecurityException($"Access to environment variable '{name}' is denied. It must be added to the authorized list in SecurityService.AllowedEnvVars.");
        }
    }

    /// <summary>
    /// Validates that a network host is safe to connect to.
    /// </summary>
    public void ValidateHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return;
        // Egress filtering for cloud metadata IP (169.254.169.254, fd00:ec2::254 IPv6)
        // and hosting infrastructure. Non-bypassable even when AllowedHosts contains "*".
        InfrastructureEgressFence.EnforceHost(host);

        if (IsTestMode) return;

        // Loopback gets no exemption: on a shared host it reaches the host's own services,
        // so an administrator who narrows AllowedHosts must list "localhost" to allow it.
        if (AllowedHosts.Contains("*")) return;

        foreach (var allowed in AllowedHosts)
        {
            if (allowed.StartsWith("*.", StringComparison.Ordinal))
            {
                // "*.example.com" matches example.com and its subdomains, but not "evil-example.com":
                // the suffix must start at a label boundary.
                var suffix = allowed.Substring(1);
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(host, allowed.Substring(2), StringComparison.OrdinalIgnoreCase)) return;
            }

            if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase)) return;
        }

        throw new SecurityException($"Connection to host '{host}' is denied. This host must be added to the authorized list in SecurityService.AllowedHosts.");
    }

    /// <summary>
    /// Validates that a path is safe to access. Checks for root access, protected directories, and system paths.
    /// </summary>
    public void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        // Pre-validation: Block explicit ".." traversal attempts before resolution
        if (path.Contains(".."))
        {
            throw new SecurityException($"Unauthorized path traversal attempt detected via '..': {path}");
        }

        FileSystemPolicyAuthorizer.RejectNonCanonicalWindowsForms(path);
        var fullPath = Path.GetFullPath(path);

        // Security Hardening: Canonicalize symlinks (including in parent components) to prevent sandbox escapes.
        fullPath = ResolvePathSymlinks(fullPath, strict: true);

        ValidateNeverAllowed(fullPath);

        // 0.1 Unrestricted Mode Bypass
        if (ProtectionMode == PathProtectionMode.Unrestricted) return;

        // 1. Authorization Bypass Checklist (Safe Zones, Test Mode)
        bool isSafeZone = false;
        string? matchedZone = null;
        if (IsTestMode && ProtectionMode != PathProtectionMode.Defined)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var tempPath = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var currentDir = Directory.GetCurrentDirectory().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            var testFullPath = fullPath.EndsWith(Path.DirectorySeparatorChar) ? fullPath : fullPath + Path.DirectorySeparatorChar;

            if (testFullPath.StartsWith(baseDir, PathComparison) ||
                testFullPath.StartsWith(tempPath, PathComparison) ||
                testFullPath.StartsWith(currentDir, PathComparison))
            {
                isSafeZone = true;
            }
        }

        if (!isSafeZone)
        {
            matchedZone = MatchingZone(fullPath);
            if (matchedZone != null) isSafeZone = true;
        }

        // 2. Trust the User (Audit Logging)
        // If the path is authorized via explicit Safe Zone, check if it's sensitive and log a warning.
        if (isSafeZone)
        {
            if (IsSensitivePath(fullPath) && !IsTestMode)
            {
                _logger.Warning("[SECURITY] Authorized access to sensitive path '{Path}' via safe zone '{Zone}'.", fullPath, matchedZone ?? "TestMode");
            }
            return;
        }

        // 3. Mode Selection (Defined vs Restricted)
        if (ProtectionMode == PathProtectionMode.Defined)
        {
            throw new SecurityException($"[DEFINED MODE] Unauthorized path access: '{fullPath}'. Access is only permitted within an Approved Safe Zone.");
        }

        // 4. Restricted Mode (Default) Guardrails
        var root = Path.GetPathRoot(fullPath);
        var normalizedPath = SystemFolderForm(fullPath, OperatingSystem.IsMacOS());
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // A. Block root directory access (e.g., C:\ or /)
        if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase) || normalizedPath == "/")
        {
            throw new SecurityException($"Unauthorized access to root directory: {fullPath}");
        }

        // B. Block Critical and Sensitive directories
        foreach (var blocked in CriticalSystemDirectories)
        {
            if (IsBlockedDirectoryMatch(normalizedPath, segments, blocked))
            {
                throw new SecurityException($"Unauthorized access to protected system/environment directory: {blocked} in path {fullPath}");
            }
        }
        foreach (var blocked in SensitiveDirectories)
        {
            if (ContainsSegmentSequence(segments, blocked))
            {
                throw new SecurityException($"Unauthorized access to protected system/environment directory: {blocked} in path {fullPath}");
            }
        }

        // C. Block Standard restricted directories (VCS, AppData, etc.)
        foreach (var blocked in RestrictedDirectories)
        {
            if (IsBlockedDirectoryMatch(normalizedPath, segments, blocked))
            {
                throw new SecurityException($"Unauthorized access to restricted application/build directory: {blocked} in path {fullPath}");
            }
        }

        // D. Session Isolation (protect internal metadata)
        var fileName = Path.GetFileName(fullPath).ToLowerInvariant();
        if (fileName.EndsWith(".etlsession") || fileName.EndsWith(".recovery.json"))
        {
            throw new SecurityException($"Unauthorized access to internal session metadata: {fileName}");
        }

        if (fullPath.Contains("_temp") && segments.Any(s => s.EndsWith("_temp")))
        {
            throw new SecurityException("Direct access to session temporary storage is prohibited.");
        }
    }

    /// <summary>
    /// True when a path (after symlink resolution) is a drive root, lies in a critical system or
    /// credential directory, or is one of the application's own files — places no configuration
    /// makes safe to read on a script author's behalf. For callers with no execution context, such
    /// as static analysis, that must not read such files while inspecting a script. Fails closed.
    /// </summary>
    public static bool IsProtectedLocation(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        try
        {
            var fullPath = ResolvePathSymlinks(Path.GetFullPath(path));
            if (string.Equals(fullPath, Path.GetPathRoot(fullPath), StringComparison.OrdinalIgnoreCase)) return true;
            var normalizedPath = SystemFolderForm(fullPath, OperatingSystem.IsMacOS());
            if (normalizedPath == "/") return true;
            var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (CriticalSystemDirectories.Any(blocked => IsBlockedDirectoryMatch(normalizedPath, segments, blocked))) return true;
            if (SensitiveDirectories.Any(blocked => ContainsSegmentSequence(segments, blocked))) return true;
            RejectMacFileIdPath(fullPath);
            EnforceApplicationFileProtection(fullPath);
            return false;
        }
        catch (Exception ex) when (ex is SecurityException or ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Refuses what no safe zone or protection mode opens to a script: ETL-SQL's own files and the paths
    /// that an administrator blocked. <paramref name="canonicalPath"/> has its links resolved.
    /// </summary>
    internal void ValidateNeverAllowed(string canonicalPath)
    {
        RejectMacFileIdPath(canonicalPath);
        EnforceApplicationFileProtection(canonicalPath);
        EnforceAdditionalBlockedPaths(canonicalPath);
    }

    private bool IsSensitivePath(string fullPath)
    {
        var normalizedPath = SystemFolderForm(fullPath, OperatingSystem.IsMacOS());
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var blocked in CriticalSystemDirectories)
        {
            if (IsBlockedDirectoryMatch(normalizedPath, segments, blocked)) return true;
        }
        foreach (var blocked in SensitiveDirectories)
        {
            if (ContainsSegmentSequence(segments, blocked)) return true;
        }
        return false;
    }

    /// <summary>
    /// Refuses a script access to the application's own files, whatever the safe zones or protection
    /// mode say. The installers approve the install folder as a safe zone so the services can keep
    /// their data under it, and the services run user-authored scripts in-process, so without this a
    /// script could read the Portal database, the Data Protection key ring or the installed secrets
    /// file (the JWT signing key), or rewrite the service's configuration.
    /// </summary>
    private static void EnforceApplicationFileProtection(string fullPath)
    {
        var fileName = Path.GetFileName(fullPath);
        var segments = fullPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var protectedFile =
            string.Equals(fileName, ETL_SQL.Common.ConfigurationExtensions.InstalledSecretsFileName, StringComparison.OrdinalIgnoreCase)
            || segments.Any(segment => string.Equals(segment, ".portal-keys", StringComparison.OrdinalIgnoreCase))
            || IsMachineKeyFile(fullPath, fileName)
            || (IsApplicationFileName(fileName) && IsDirectlyInApplicationDirectory(fullPath));
        if (protectedFile)
        {
            throw new SecurityException(
                $"Unauthorized access to an ETL-SQL application file: {fileName}. Scripts cannot read or write the application's configuration, keys, databases or binaries.");
        }
    }

    // The engine's machine key: <LocalApplicationData>/etl-sql/machine.key with the files that create it
    // (machine.key.new, machine.key.lock), or a mounted key file. Outside a folder named etl-sql these are
    // ordinary names, and such a file belongs to the user.
    private static bool IsMachineKeyFile(string fullPath, string fileName)
    {
        if ((string.Equals(fileName, "machine.key", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("machine.key.", StringComparison.OrdinalIgnoreCase))
            && string.Equals(Path.GetFileName(Path.GetDirectoryName(fullPath)), "etl-sql", StringComparison.OrdinalIgnoreCase))
            return true;
        var mounted = Environment.GetEnvironmentVariable("ETLSQL_MACHINE_KEY_FILE");
        return !string.IsNullOrWhiteSpace(mounted)
            && Path.IsPathFullyQualified(mounted)
            && IsSamePath(fullPath, mounted);
    }

    private static bool IsDirectlyInApplicationDirectory(string fullPath)
    {
        var parent = Path.GetDirectoryName(fullPath);
        return !string.IsNullOrEmpty(parent) && IsSamePath(parent, AppDomain.CurrentDomain.BaseDirectory);
    }

    /// <summary>
    /// True when a path from the system or a setting names the same place as <paramref name="canonicalPath"/>,
    /// which has its links resolved. The other path can still contain a link, so both of its forms count.
    /// </summary>
    internal static bool IsSamePath(string canonicalPath, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var full = Path.GetFullPath(path);
        var expected = Path.TrimEndingDirectorySeparator(ComparisonForm(canonicalPath));
        return new[] { full, ResolvePathSymlinks(full) }.Any(form =>
            string.Equals(Path.TrimEndingDirectorySeparator(ComparisonForm(form)), expected, PathComparison));
    }

    // Linux and macOS programs have no extension. .NET puts createdump beside them.
    private static readonly HashSet<string> ProgramNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ETL-SQL", "ETL-SQL-TUI", "ETL-SQL-LSP", "ETL-SQL-Report", "ETL-SQL-Player", "ETL-SQL-Editor",
        "ETL-SQL-Portal", "ETL-SQL-Service", "ETL-SQL.Gateway", "etl-sql-tenant-validator", "createdump"
    };

    private static bool IsApplicationFileName(string fileName)
    {
        var name = fileName.ToLowerInvariant();
        return (name.StartsWith("appsettings", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
            || name.StartsWith("portal.db", StringComparison.Ordinal)
            || name.StartsWith("etlsql.db", StringComparison.Ordinal)
            || name.StartsWith("first-run-password", StringComparison.Ordinal)
            || name.EndsWith(".deps.json", StringComparison.Ordinal)
            || name.EndsWith(".runtimeconfig.json", StringComparison.Ordinal)
            || name.EndsWith(".runtimeconfig.dev.json", StringComparison.Ordinal)
            || name.EndsWith(".dll", StringComparison.Ordinal)
            || name.EndsWith(".exe", StringComparison.Ordinal)
            || name.EndsWith(".so", StringComparison.Ordinal)
            || name.EndsWith(".dylib", StringComparison.Ordinal)
            || name.EndsWith(".pdb", StringComparison.Ordinal)
            || ProgramNames.Contains(name);
    }

    private void EnforceAdditionalBlockedPaths(string fullPath)
    {
        if (AdditionalBlockedPaths.Count == 0) return;

        var normalizedPath = ComparisonForm(fullPath).Replace('\\', '/');
        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var blocked in AdditionalBlockedPaths)
        {
            if (IsRootedConfiguredPath(blocked))
            {
                // The path to check has its links resolved, so the blocked path needs that form too.
                var blockedPaths = new[] { blocked, ResolvePathSymlinks(blocked) }
                    .Select(path => ComparisonForm(path).Replace('\\', '/').TrimEnd('/'));
                if (blockedPaths.Any(blockedPath => string.Equals(normalizedPath.TrimEnd('/'), blockedPath, PathComparison)
                    || normalizedPath.StartsWith(blockedPath + "/", PathComparison)))
                {
                    throw new SecurityException($"Unauthorized access to administrator-blocked path: {blocked} in path {fullPath}");
                }
            }
            else
            {
                var blockedClean = blocked.Trim('/').Replace('\\', '/');
                if (segments.Any(s => string.Equals(s, blockedClean, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new SecurityException($"Unauthorized access to administrator-blocked path segment: {blocked} in path {fullPath}");
                }
            }
        }
    }

    /// <summary>
    /// True when <paramref name="blocked"/> — one segment (".ssh") or several ("Users/Public") —
    /// appears as consecutive whole segments of the path.
    /// </summary>
    private static bool ContainsSegmentSequence(string[] segments, string blocked)
    {
        var parts = blocked.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        for (var start = 0; start + parts.Length <= segments.Length; start++)
        {
            var match = true;
            for (var i = 0; i < parts.Length && match; i++)
                match = string.Equals(segments[start + i], parts[i], StringComparison.OrdinalIgnoreCase);
            if (match) return true;
        }
        return false;
    }

    /// <summary>The path in the form that rules compare. Only for comparing, not for opening a file.</summary>
    private static string ComparisonForm(string path) => OperatingSystem.IsWindows()
        ? SystemShareRegex().Replace(DriveShareRegex().Replace(path, "${drive}:"), SystemShareFolder)
        : WithoutDataVolume(path, OperatingSystem.IsMacOS());

    // Windows shares its own folder as ADMIN$, and its printer drivers as PRINT$.
    private static string SystemShareFolder(Match share)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return share.Groups["name"].Value.Equals("ADMIN", StringComparison.OrdinalIgnoreCase)
            ? windows
            : Path.Combine(windows, "System32", "spool", "drivers");
    }

    [GeneratedRegex(@"^[\\/]{2}[^\\/]+[\\/](?<name>ADMIN|PRINT)\$(?=[\\/]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SystemShareRegex();

    // \\localhost\D$ is drive D. Another computer's drive share gets the same rules, because the name does not show whose it is.
    [GeneratedRegex(@"^[\\/]{2}[^\\/]+[\\/](?<drive>[A-Za-z])\$(?=[\\/]|$)")]
    private static partial Regex DriveShareRegex();

    /// <summary>
    /// macOS shows the data volume twice: /Users is also /System/Volumes/Data/Users. That second
    /// name is not a link, so resolving links keeps it.
    /// </summary>
    private static string WithoutDataVolume(string path, bool macOS)
    {
        const string dataVolume = "/System/Volumes/Data";
        if (!macOS || !path.StartsWith(dataVolume, StringComparison.OrdinalIgnoreCase)) return path;
        var rest = path[dataVolume.Length..];
        return rest.Length == 0 ? "/" : rest[0] == '/' ? rest : path;
    }

    /// <summary>macOS can open a file by its number or with special lookup rules. Such a path hides the real one.</summary>
    private static void RejectMacFileIdPath(string path)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var first = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (first is not null && new[] { ".vol", ".nofollow", ".resolve" }.Contains(first, StringComparer.OrdinalIgnoreCase))
            throw new SecurityException($"Unauthorized access to a special macOS path: {path}");
    }

    /// <summary>
    /// The path in the form that the system folder rules use. macOS keeps /var under /private, so a
    /// path with its links resolved starts with /private/var. /private/var/folders holds each user's
    /// own temporary folder and is not a system folder.
    /// </summary>
    internal static string SystemFolderForm(string fullPath, bool macOS)
    {
        var path = WithoutDataVolume(OperatingSystem.IsWindows() ? ComparisonForm(fullPath) : fullPath, macOS).Replace('\\', '/');
        if (!macOS) return path;
        bool Under(string folder) => path.Equals(folder, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        return Under("/private/var") && !Under("/private/var/folders")
            ? "/var" + path["/private/var".Length..]
            : path;
    }

    private static bool IsBlockedDirectoryMatch(string normalizedPath, string[] segments, string blocked)
    {
        var blockedClean = blocked.Trim('/');
        if (blocked.StartsWith("/", StringComparison.Ordinal))
        {
            var absoluteBlocked = blocked.TrimEnd('/');
            var driveRootedBlockedOffset = 3;
            return string.Equals(normalizedPath, absoluteBlocked, PathComparison)
                || normalizedPath.StartsWith(absoluteBlocked + "/", PathComparison)
                || (normalizedPath.Length >= driveRootedBlockedOffset + blockedClean.Length
                    && normalizedPath.Length >= driveRootedBlockedOffset
                    && char.IsLetter(normalizedPath[0])
                    && normalizedPath[1] == ':'
                    && normalizedPath[2] == '/'
                    && string.Compare(normalizedPath, driveRootedBlockedOffset, blockedClean, 0, blockedClean.Length, StringComparison.OrdinalIgnoreCase) == 0
                    && (normalizedPath.Length == driveRootedBlockedOffset + blockedClean.Length
                        || normalizedPath[driveRootedBlockedOffset + blockedClean.Length] == '/'));
        }

        return segments.Any(s => string.Equals(s, blockedClean, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeExtension(string extension)
    {
        var ext = extension.Trim();
        if (ext.Length == 0) return string.Empty;
        if (!ext.StartsWith('.')) ext = "." + ext;
        return ext.ToLowerInvariant();
    }

    private static string NormalizeConfiguredBlockedPath(string path)
    {
        var trimmed = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/', '\\');
        if (trimmed.Length == 0) return trimmed;

        if (IsRootedConfiguredPath(trimmed))
        {
            try
            {
                return Path.GetFullPath(trimmed)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '/', '\\');
            }
            catch
            {
                return trimmed;
            }
        }

        return trimmed.Trim('/', '\\');
    }

    private static bool IsRootedConfiguredPath(string path) =>
        Path.IsPathRooted(path)
        || path.StartsWith("/", StringComparison.Ordinal)
        || Regex.IsMatch(path, @"^[A-Za-z]:[\\/]");

    /// <summary>
    /// Validates that a file's extension is safe to process.
    /// </summary>
    public void ValidateFileType(string path, bool allowUnknown = false, HashSet<string>? overrides = null)
    {
        if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path)) return;

        var ext = Path.GetExtension(path)?.ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) return;

        // 1. Check blacklist (highest priority - NEVER bypassable)
        if (BlockedExtensions.Contains(ext) || AdditionalBlockedExtensions.Contains(ext))
        {
            throw new SecurityException($"Access denied to dangerous file type: {ext}. These system-level file types are strictly forbidden.");
        }

        // 2. Check whitelist and session overrides
        if (!AllowedExtensions.Contains(ext) && !allowUnknown && (overrides == null || !overrides.Contains(ext)))
        {
            throw new SecurityException($"File type '{ext}' is not in the allowed data-connector whitelist. Use 'SET ALLOW_FILE_TYPE_ACCESS = '{ext}';' override if necessary.");
        }
    }

    /// <summary>
    /// Refuses only the file types that an administrator blocked. For the content of a folder, where the general
    /// lists of <see cref="ValidateFileType"/> do not apply.
    /// </summary>
    internal void ValidateAdministratorFileType(string path)
    {
        var ext = Path.GetExtension(path);
        if (!string.IsNullOrEmpty(ext) && AdditionalBlockedExtensions.Contains(ext))
            throw new SecurityException($"Access denied to file type {ext.ToLowerInvariant()}. It was blocked by an administrator.");
    }

    /// <summary>
    /// Prevents scripts from modifying or creating files that contain application logic (Script Immutability).
    /// </summary>
    public void ValidateWriteAccess(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        var ext = Path.GetExtension(path)?.ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) return;

        if (BlockedWriteExtensions.Contains(ext))
        {
            throw new SecurityException($"Script Immutability Guardrail: Modification of application logic files ({ext}) is strictly prohibited via script execution. These files must be managed by a human operator.");
        }
    }

    /// <summary>
    /// True when the path's extension is a dangerous executable / code-signing type that must never
    /// be written into managed storage (the never-bypassable <see cref="BlockedExtensions"/> blacklist).
    /// Shared by <c>ETL_SQL.Core.Storage.GuardedArtifactStorage</c> so the artifact-storage boundary
    /// and script file I/O enforce one list (P1.6).
    /// </summary>
    public bool IsDangerousExecutable(string path)
    {
        var ext = Path.GetExtension(path)?.ToLowerInvariant();
        return !string.IsNullOrEmpty(ext) && (BlockedExtensions.Contains(ext) || AdditionalBlockedExtensions.Contains(ext));
    }

    /// <summary>
    /// True when the path's extension is an application-logic / script type subject to the script-
    /// immutability guardrail (<see cref="BlockedWriteExtensions"/>). Such files are only legitimately
    /// written to the Scripts artifact area; the storage boundary blocks them everywhere else (P1.6).
    /// </summary>
    public bool IsApplicationLogicFile(string path)
    {
        var ext = Path.GetExtension(path)?.ToLowerInvariant();
        return !string.IsNullOrEmpty(ext) && BlockedWriteExtensions.Contains(ext);
    }

    /// <summary>
    /// Checks if an operation count or recursion depth exceeds the configured safety limits.
    /// </summary>
    /// <param name="type">The category of operation being counted (FileSystem or internal mock).</param>
    /// <param name="count">Total operations executed so far in this script.</param>
    /// <param name="depth">Current recursive nesting depth.</param>
    /// <param name="allowLargeCount">
    ///   When <c>true</c> (set via <c>SET ALLOW_FILE_OPERATIONS = n</c>), permits exceeding
    ///   <see cref="MaxFileOperations"/> — but only if <paramref name="path"/> is inside an
    ///   <see cref="ApprovedSafeZones"/> entry. Ignored for internal operations.
    /// </param>
    /// <param name="allowDeepRecursion">
    ///   When <c>true</c> (set via <c>SET ALLOW_RECURSIVE_LAYERS = n</c>), permits exceeding
    ///   <see cref="MaxRecursiveDepth"/> — also gated on <see cref="ApprovedSafeZones"/>.
    ///   The two flags are independent: granting one does not imply the other.
    /// </param>
    /// <param name="path">
    ///   Optional path context used to verify the safe-zone gate when a bypass flag is active.
    ///   Pass the script path or the target file path for the current operation.
    /// </param>
    public void CheckRunawayProtection(OperationType type, int count, int depth, bool allowLargeCount = false, bool allowDeepRecursion = false, string? path = null)
    {
        int maxOps = (type == OperationType.FileSystem) ? MaxFileOperations : MaxInternalOperations;
        int maxDepth = MaxRecursiveDepth;

        if (count <= maxOps && depth <= maxDepth) return;

        bool isSafeZone = IsTestMode || IsWithinSafeZone(path);

        if (count > maxOps && !allowLargeCount)
        {
            string typeName = type == OperationType.FileSystem ? "File" : "Internal/Mock";
            string syntax = type == OperationType.FileSystem ? "SET ALLOW_FILE_OPERATIONS = n;" : "SET MAX_INTERNAL_OPERATIONS = n;";
            throw new SecurityException($"Runaway protection: {typeName} operation count ({count}) exceeds the safety limit of {maxOps}. Use '{syntax}' override if allowed.");
        }

        if (count > maxOps && allowLargeCount && !isSafeZone && type == OperationType.FileSystem)
        {
            var zones = string.Join(", ", ApprovedSafeZones);
            throw new SecurityException($"Runaway protection: Operation count ({count}) override is only permitted within an approved safe zone. Path: '{path}'. Safe Zones: [{zones}]");
        }

        if (count > maxOps && allowLargeCount && isSafeZone)
        {
            _logger.Warning("Security Override: Large operation count ({Count}) authorized via safe zone '{Path}'.", count, path);
        }

        if (depth > maxDepth && !allowDeepRecursion)
        {
            throw new SecurityException($"Runaway protection: Recursive operation depth ({depth}) exceeds the safety limit of {maxDepth}. A directory depth increase requires an approved safe zone and does not apply to script nesting.");
        }

        if (depth > maxDepth && allowDeepRecursion && !isSafeZone)
        {
            var zones = string.Join(", ", ApprovedSafeZones);
            throw new SecurityException($"Runaway protection: Recursive operation depth ({depth}) override is only permitted within an approved safe zone. Path: '{path}'. Safe Zones: [{zones}]");
        }

        if (depth > maxDepth && allowDeepRecursion && isSafeZone)
        {
            _logger.Warning("Security Override: Deep recursion depth ({Depth}) authorized via safe zone '{Path}'.", depth, path);
        }
    }

    /// <summary>
    /// Validates that an allocation request does not exceed the memory safety ceiling.
    /// </summary>
    public void ValidateStringSize(long length, long maxSize, bool allowLarge = false, string? safeZonePath = null)
    {
        if (length <= maxSize) return;

        bool isSafeZone = IsWithinSafeZone(safeZonePath);

        if (!allowLarge || !isSafeZone)
        {
            throw new SecurityException($"Memory Safety Guardrail: String result size ({length} bytes) exceeds the safety limit of {MaxStringResultSize} bytes. Use a safe zone and 'SET ALLOW_LARGE_STRING_RESULTS ON;' if this is intentional.");
        }

        _logger.Warning("Security Override: Large string result ({Length} bytes) authorized via safe zone '{Path}'.", length, safeZonePath);
    }

    /// <summary>
    /// Validates that a resource limit override (SET MAX_...) is authorized. 
    /// Overrides that exceed the global administrative limit require the script to be in an Approved Safe Zone.
    /// </summary>
    public void ValidateThresholdOverride(ThresholdType type, object newValue, IExecutionContext context)
    {
        if (IsTestMode) return;

        bool isExceeding = false;
        string limitName = type.ToString();
        object globalLimit = null!;

        switch (type)
        {
            case ThresholdType.MaxParallelDegree:
                isExceeding = Convert.ToInt32(newValue) > MaxParallelDegree;
                globalLimit = MaxParallelDegree;
                break;
            case ThresholdType.MaxStringResultSize:
                isExceeding = Convert.ToInt64(newValue) > MaxStringResultSize;
                globalLimit = MaxStringResultSize;
                break;
            case ThresholdType.RegexMatchTimeout:
                isExceeding = TimeSpan.FromMilliseconds(Convert.ToDouble(newValue)) > RegexMatchTimeout;
                globalLimit = (int)RegexMatchTimeout.TotalMilliseconds;
                break;
            case ThresholdType.MaxFileOperations:
                isExceeding = Convert.ToInt32(newValue) > MaxFileOperations;
                globalLimit = MaxFileOperations;
                break;
            case ThresholdType.MaxRecursiveDepth:
                isExceeding = Convert.ToInt32(newValue) > MaxCteRecursionDepth;
                globalLimit = MaxCteRecursionDepth;
                break;
            case ThresholdType.MaxGenerateRows:
                isExceeding = Convert.ToInt32(newValue) > 1000000;
                globalLimit = 1000000;
                break;
            case ThresholdType.MaxSmtpEmailsPerScript:
                isExceeding = Convert.ToInt32(newValue) > MaxSmtpEmailsPerScript;
                globalLimit = MaxSmtpEmailsPerScript;
                break;
            case ThresholdType.MaxInternalOperations:
                isExceeding = Convert.ToInt32(newValue) > 10000000; // Allow up to 10M for internal ops if authorized
                globalLimit = 100000; // Default limit
                break;

            default:
                // Other thresholds (JoinSpill, etc.) are tuning knobs, not security ceilings, 
                // and can be changed anywhere.
                return;
        }

        if (!isExceeding) return;

        bool isSafeZone = IsWithinSafeZone(context.CurrentScriptPath);

        if (!isSafeZone)
        {
            throw new SecurityException($"Security Guardrail: Increasing {limitName} to {newValue} exceeds the global limit of {globalLimit}. This override is only permitted for scripts executing within an Approved Safe Zone.");
        }

        _logger.Warning("Security Override: {Limit} increased to {Value} authorized via safe zone '{Path}'.", limitName, newValue, context.CurrentScriptPath);
    }

    /// <summary>
    /// Decrypts any encrypted connection strings within a script using a master password.
    /// </summary>
    public string DecryptScript(string text, string password)
    {
        if (string.IsNullOrEmpty(password)) return text;

        return EncRegex().Replace(text, m =>
        {
            try
            {
                var quote = m.Value[0];
                var encrypted = m.Value.Trim('\'', '\"');
                var decrypted = CryptoUtils.Decrypt(encrypted, password);
                return quote + decrypted + quote;
            }
            catch { return m.Value; }
        });
    }

    /// <summary>
    /// Returns true when a script explicitly opts into saving plaintext secrets.
    /// </summary>
    public bool AllowsPlaintextSecrets(string text)
    {
        return GetLastOnOffSetting(text, "ALLOW_PLAINTEXT_SECRETS", DefaultAllowPlaintextSecrets);
    }

    public bool NoSaveSensitiveEnabled(string text)
        => GetLastOnOffSetting(text, "NO_SAVE_SENSITIVE", DefaultNoSaveSensitive);

    public bool NoSaveConnectionEnabled(string text)
        => GetLastOnOffSetting(text, "NO_SAVE_CONNECTION", DefaultNoSaveConnection);

    public bool ConnectionEncryptionEnabled(string text)
        => GetLastOnOffSetting(text, "CONNECTION_ENCRYPTION", DefaultConnectionEncryption);

    /// <summary>
    /// True when the script has a protected <c>DECLARE</c> (<c>ENCRYPTED</c>, <c>SECRET</c>,
    /// <c>SENSITIVE</c> or <c>PASSWORD</c>) whose literal is still plaintext, and no save option lets it
    /// stay that way: <c>ALLOW_PLAINTEXT_SECRETS</c> keeps it, <c>NO_SAVE_SENSITIVE</c> and
    /// <c>NO_SAVE_CONNECTION</c> scrub it without a password. Comments, <c>ENC:</c>, <c>SECRET:</c>,
    /// <c>SHARED:</c> and <c>${...}</c> values do not count. Values given at run time (<c>--var</c>,
    /// <c>RUN SCRIPT ... WITH</c>) are not in the text, so they never do.
    /// </summary>
    public bool ProtectedDeclarationsNeedSealing(string text) =>
        !string.IsNullOrEmpty(text)
        && !AllowsPlaintextSecrets(text)
        && !NoSaveSensitiveEnabled(text)
        && !NoSaveConnectionEnabled(text)
        && MatchesOutsideStringLiterals(DeclareLiteralRegex(), text, maskComments: true)
            .Any(m => IsUnsealedProtectedDeclaration(m, out _));

    public string? ExtractLiteralUsePassword(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var match = MatchesOutsideStringLiterals(LiteralUsePasswordRegex(), text, maskComments: true).FirstOrDefault();
        if (match is null) return null;
        var raw = match.Value;
        var quoteIndex = raw.IndexOf(match.Groups[1].Value, StringComparison.Ordinal);
        var lastQuoteIndex = raw.LastIndexOf(match.Groups[1].Value, StringComparison.Ordinal);
        if (quoteIndex < 0 || lastQuoteIndex <= quoteIndex) return null;
        return raw.Substring(quoteIndex + 1, lastQuoteIndex - quoteIndex - 1).Replace(match.Groups[1].Value + match.Groups[1].Value, match.Groups[1].Value);
    }

    public bool RequiresSavePassword(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (NoSaveConnectionEnabled(text)) return false;
        if (ConnectionEncryptionEnabled(text) && MatchesOutsideStringLiterals(ConnRegex(), text, maskComments: true).Any()) return true;
        if (NoSaveSensitiveEnabled(text)) return false;
        return NeedsEncryption(text);
    }

    /// <summary>
    /// True when an unattended run with no script password must fail closed: the script holds
    /// plaintext credentials (connection credentials or a protected <c>DECLARE</c>) or requires
    /// connection encryption, and no opt-out (<c>ALLOW_PLAINTEXT_SECRETS</c>,
    /// <c>NO_SAVE_SENSITIVE</c>, <c>NO_SAVE_CONNECTION</c>, or per-connection <c>ENCRYPT=OFF</c>)
    /// applies.
    /// </summary>
    public bool UnattendedCredentialsNeedSealing(string text) =>
        !string.IsNullOrEmpty(text)
        && !AllowsPlaintextSecrets(text)
        && RequiresSavePassword(text);

    /// <summary>
    /// Rewrites literal USE PASSWORD statements to prompt form unless the script opts into plaintext secrets.
    /// </summary>
    public string SanitizeUsePasswordForSave(string text)
    {
        if (string.IsNullOrEmpty(text) || AllowsPlaintextSecrets(text)) return text;
        return ReplaceOutsideStringLiterals(LiteralUsePasswordRegex(), text, _ => "USE PASSWORD PROMPT;", maskComments: true);
    }

    /// <summary>
    /// Applies the safe save transform: strip literal USE PASSWORD values and encrypt connection credentials.
    /// </summary>
    public string SecureScriptForSave(string text, string password) => SecureScript(text, password, writePlaceholders: true);

    /// <summary>
    /// The transform of a run. It never writes the placeholders of <c>NO_SAVE_SENSITIVE</c> and
    /// <c>NO_SAVE_CONNECTION</c>, because the next run could not connect with them (#755). With a password it
    /// encrypts what a save would have replaced.
    /// </summary>
    public string SecureScriptForRun(string text, string password) => SecureScript(text, password, writePlaceholders: false);

    /// <summary>
    /// Names what a save would replace with placeholders in the text that a run leaves on disk, or null if nothing.
    /// That is more than a run encrypts: also connections with <c>ENCRYPT=OFF</c>, credential options of other
    /// statements, values that are already encrypted, and server names. References are not in it: they give nothing away.
    /// </summary>
    public string? DescribeWhatASaveWouldReplace(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var hidesConnections = NoSaveConnectionEnabled(text);
        if (!hidesConnections && !NoSaveSensitiveEnabled(text)) return null;

        var credentialOptions = MatchesOutsideStringLiterals(StringOptionRegex(), text, maskComments: true)
            .Where(option => SecretResolvableFields.IsCredential(option.Groups["key"].Value))
            .Select(option => option.Groups[3].Value).ToList();
        var protectedValues = MatchesOutsideStringLiterals(DeclareLiteralRegex(), text, maskComments: true)
            .Where(IsProtectedDeclaration).Select(declare => UnquoteLiteral(declare.Groups["lit"].Value));
        var connections = MatchesOutsideStringLiterals(ConnRegex(), text, maskComments: true).ToList();
        var targets = connections
            .Select(connection => (Type: connection.Groups["type"].Value,
                Value: TryExtractFirstQuotedString(connection.Groups[2].Value, out _, out var target, out _, out _) ? target : ""))
            .ToList();

        var found = new List<string>();
        if (HoldsPlaintextCredentials(text))
            found.Add("plaintext credentials");
        if (credentialOptions.Concat(protectedValues).Concat(targets.Select(target => target.Value)).Any(CryptoUtils.IsEncrypted))
            found.Add("encrypted credentials");
        if (hidesConnections
            && (targets.Any(target => IsUnsealedCredentialOptionValue(target.Value))
                || connections.SelectMany(connection => StringOptionRegex().Matches(connection.Groups[2].Value))
                    .Any(option => !LineageName.IsOption(option.Groups["key"].Value)
                        && !SecretResolvableFields.IsCredential(option.Groups["key"].Value)
                        && IsUnsealedCredentialOptionValue(option.Groups[3].Value))))
            found.Add("server names or other connection details");

        return found.Count switch
        {
            0 => null,
            3 => $"{found[0]}, {found[1]} and {found[2]}",
            _ => string.Join(" and ", found),
        };
    }

    private string SecureScript(string text, string password, bool writePlaceholders)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var noSaveSensitive = NoSaveSensitiveEnabled(text);
        var noSaveConnection = NoSaveConnectionEnabled(text);
        var connectionEncryption = ConnectionEncryptionEnabled(text);
        var allowPlaintext = AllowsPlaintextSecrets(text);

        var secured = (allowPlaintext && !noSaveSensitive && !noSaveConnection)
            ? text
            : ReplaceOutsideStringLiterals(LiteralUsePasswordRegex(), text, _ => "USE PASSWORD PROMPT;", maskComments: true);

        noSaveSensitive &= writePlaceholders;
        noSaveConnection &= writePlaceholders;
        if (noSaveConnection)
        {
            secured = ScrubSensitiveLiterals(secured);
            return ScrubConnectionDetails(secured);
        }

        if (connectionEncryption && !string.IsNullOrEmpty(password))
        {
            secured = EncryptConnectionDetails(secured, password);
            if (!noSaveSensitive) secured = EncryptProtectedDeclarations(secured, password);
        }
        else if (!noSaveSensitive && !string.IsNullOrEmpty(password))
        {
            secured = EncryptScript(secured, password);
        }

        if (noSaveSensitive)
            secured = ScrubSensitiveLiterals(ScrubConnectionTargetSecrets(secured));

        return secured;
    }

    private static readonly string[] CredentialKeyFragments =
        ["password", "pwd", "key", "secret", "token", "signature", "credential", "passphrase"];

    private static bool IsCredentialKey(string key)
    {
        var k = key.Trim();
        return k.Equals("sas", StringComparison.OrdinalIgnoreCase)
            || CredentialKeyFragments.Any(f => k.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Scrubs, in each connection's positional target, every credential <see cref="EncryptScript"/>
    /// would have sealed: URL userinfo passwords, connection-string keys that name a credential
    /// (not only <c>Password</c>/<c>Pwd</c>), and opaque values of connectors that take no file
    /// path. Hosts, databases and file paths stay readable.
    /// </summary>
    private static string ScrubConnectionTargetSecrets(string text)
    {
        return ReplaceOutsideStringLiterals(ConnRegex(), text, m =>
        {
            var isFilePathConnector = FilePathConnectorTypes.Contains(m.Groups["type"].Value);
            var newContent = ReplaceFirstQuotedString(m.Groups[2].Value, (q, inner) =>
            {
                if (IsSealedOrIndirectCredential(inner)) return $"{q}{inner}{q}";
                var url = UrlWithPasswordRegex().Match(inner);
                if (url.Success)
                {
                    var schemeEnd = inner.IndexOf("://", StringComparison.Ordinal) + 3;
                    var colon = inner.IndexOf(':', schemeEnd);
                    var at = url.Index + url.Length - 1;
                    return $"{q}{inner[..(colon + 1)]}<secret>{inner[at..]}{q}";
                }
                if (inner.Contains('='))
                {
                    var parts = inner.Split(';');
                    for (var i = 0; i < parts.Length; i++)
                    {
                        var eq = parts[i].IndexOf('=');
                        if (eq > 0 && IsCredentialKey(parts[i][..eq]))
                            parts[i] = parts[i][..(eq + 1)] + "<secret>";
                    }
                    return $"{q}{string.Join(';', parts)}{q}";
                }
                if (!isFilePathConnector && !Path.HasExtension(inner))
                    return $"{q}<secret>{q}";
                return $"{q}{inner}{q}";
            });
            return m.Groups[1].Value + newContent + m.Groups[3].Value;
        }, maskComments: true);
    }

    /// <summary>
    /// Marks each character inside a string literal (<c>'...'</c> with <c>''</c> escapes, or
    /// <c>"..."</c>). Comments are skipped so an apostrophe in <c>-- don't</c> does not open a
    /// literal. The sealing rewrites ignore matches that start inside a literal: a
    /// <c>CREATE CONNECTION</c> or <c>USE PASSWORD</c> in dynamic SQL is data, and rewriting it
    /// breaks the script's quoting so the script no longer parses.
    /// </summary>
    /// <param name="maskComments">Also mask <c>--</c> and <c>/* */</c> comments, so a commented-out
    /// statement is neither matched nor rewritten. Comments are left untouched by save and first-run
    /// transforms; the linter warns on credential-shaped text in comments instead.</param>
    private static bool[] StringLiteralMask(string text, bool maskComments = false)
    {
        var mask = new bool[text.Length];
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                var start = i;
                while (i < text.Length && text[i] != '\n') i++;
                if (maskComments) Array.Fill(mask, true, start, i - start);
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var start = i;
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                if (maskComments) Array.Fill(mask, true, start, i - start);
            }
            else if (c == '\'' || c == '"')
            {
                mask[i++] = true;
                while (i < text.Length)
                {
                    mask[i] = true;
                    if (text[i] != c) { i++; continue; }
                    if (i + 1 < text.Length && text[i + 1] == c)
                    {
                        mask[i + 1] = true;
                        i += 2;
                        continue;
                    }
                    i++;
                    break;
                }
            }
            else
            {
                i++;
            }
        }
        return mask;
    }

    /// <summary>
    /// Matches of <paramref name="regex"/> that start outside string literals. A match that starts
    /// inside one is skipped and the search resumes one character later, so a skipped match cannot
    /// swallow a real statement that follows it.
    /// </summary>
    private static IEnumerable<Match> MatchesOutsideStringLiterals(Regex regex, string text, bool maskComments = false)
    {
        var mask = StringLiteralMask(text, maskComments);
        var match = regex.Match(text);
        while (match.Success)
        {
            if (!mask[match.Index])
            {
                yield return match;
                match = match.NextMatch();
            }
            else
            {
                match = regex.Match(text, match.Index + 1);
            }
        }
    }

    private static string ReplaceOutsideStringLiterals(Regex regex, string text, MatchEvaluator evaluator, bool maskComments = false)
    {
        var result = new System.Text.StringBuilder(text.Length);
        var copied = 0;
        var replaced = false;
        foreach (var match in MatchesOutsideStringLiterals(regex, text, maskComments))
        {
            result.Append(text, copied, match.Index - copied).Append(evaluator(match));
            copied = match.Index + match.Length;
            replaced = true;
        }
        return replaced ? result.Append(text, copied, text.Length - copied).ToString() : text;
    }

    private static bool GetLastOnOffSetting(string text, string settingName, bool defaultValue)
    {
        if (string.IsNullOrEmpty(text)) return defaultValue;
        var value = defaultValue;
        foreach (var match in MatchesOutsideStringLiterals(SettingOnOffRegex(), text, maskComments: true))
        {
            if (string.Equals(match.Groups[1].Value, settingName, StringComparison.OrdinalIgnoreCase))
                value = string.Equals(match.Groups[2].Value, "ON", StringComparison.OrdinalIgnoreCase);
        }
        return value;
    }

    private static string ScrubSensitiveLiterals(string text)
    {
        var scrubbed = ReplaceOutsideStringLiterals(StringOptionRegex(), text, m =>
        {
            var key = m.Groups["key"].Value;
            if (!SecretResolvableFields.IsCredential(key)) return m.Value;
            return $"{m.Groups[1].Value}{m.Groups[2].Value}{ScrubbedLiteral}{m.Groups[2].Value}";
        }, maskComments: true);
        scrubbed = ReplaceOutsideStringLiterals(DeclareLiteralRegex(), scrubbed, m =>
        {
            if (!IsProtectedDeclaration(m)) return m.Value;
            var q = m.Groups["lit"].Value[0];
            return ReplaceDeclareLiteral(m, $"{q}{ScrubbedLiteral}{q}");
        }, maskComments: true);
        return scrubbed;
    }

    /// <summary>
    /// True when the DECLARE names a protected type (<c>ENCRYPTED</c>, or its aliases <c>SECRET</c>
    /// and <c>SENSITIVE</c>) or carries the <c>PASSWORD</c> modifier.
    /// </summary>
    private static bool IsProtectedDeclaration(Match declare)
    {
        foreach (var raw in declare.Groups["words"].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var paren = raw.IndexOf('(');
            var word = paren >= 0 ? raw[..paren] : raw;
            if (ProtectedDeclareWords.Contains(word, StringComparer.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string ReplaceDeclareLiteral(Match declare, string newLiteral)
    {
        var lit = declare.Groups["lit"];
        var start = lit.Index - declare.Index;
        return declare.Value[..start] + newLiteral + declare.Value[(start + lit.Length)..];
    }

    /// <summary>The runtime value of a quoted literal: quotes removed, doubled quotes undone.</summary>
    private static string UnquoteLiteral(string literal)
    {
        var q = literal[0].ToString();
        return literal[1..^1].Replace(q + q, q, StringComparison.Ordinal);
    }

    /// <summary>The placeholder <c>NO_SAVE_SENSITIVE</c> writes in place of a scrubbed value.</summary>
    private const string ScrubbedLiteral = "<secret>";
    private const string ScrubbedTarget = "<connection>";
    private const string ScrubbedOption = "<placeholder>";

    /// <summary>One of the placeholders that a save writes for a connection. There is nothing left to protect in it.</summary>
    private static bool IsConnectionPlaceholder(string value) => value is ScrubbedLiteral or ScrubbedTarget or ScrubbedOption;

    /// <summary>
    /// A protected DECLARE literal that still needs sealing: plaintext, not an <c>ENC:</c>,
    /// <c>SECRET:</c> or <c>SHARED:</c> reference, not an interpolated <c>${...}</c> template, and not
    /// the <c>&lt;secret&gt;</c> placeholder. The VS Code save policy (<c>savePolicy.ts</c>) follows the
    /// same rule; <c>tests/fixtures/protected-declaration-save-cases.json</c> checks both.
    /// </summary>
    private static bool IsUnsealedProtectedDeclaration(Match declare, out string value)
    {
        value = string.Empty;
        if (!IsProtectedDeclaration(declare)) return false;
        value = UnquoteLiteral(declare.Groups["lit"].Value);
        return value.Length > 0
            && !IsSealedOrIndirectCredential(value)
            && !value.Contains("${", StringComparison.Ordinal)
            && value != ScrubbedLiteral;
    }

    /// <summary>
    /// Seals the literal of every protected DECLARE (<c>ENCRYPTED</c>, <c>SECRET</c>, <c>SENSITIVE</c>,
    /// or <c>PASSWORD</c>) to <c>ENC:</c> with the script password. The engine decrypts it again when
    /// the DECLARE runs.
    /// </summary>
    private static string EncryptProtectedDeclarations(string text, string password) =>
        ReplaceOutsideStringLiterals(DeclareLiteralRegex(), text, m =>
            IsUnsealedProtectedDeclaration(m, out var value)
                ? ReplaceDeclareLiteral(m, $"'{CryptoUtils.Encrypt(value, password)}'")
                : m.Value,
            maskComments: true);

    private static bool TryExtractFirstQuotedString(
        string content,
        out char quote,
        out string inner,
        out int startIndex,
        out int endExclusive)
    {
        quote = '\0';
        inner = string.Empty;
        startIndex = 0;
        endExclusive = 0;

        int i = 0;
        while (i < content.Length && char.IsWhiteSpace(content[i])) i++;
        if (i >= content.Length || (content[i] != '\'' && content[i] != '"')) return false;

        var q = content[i];
        int end = i + 1;
        while (end < content.Length)
        {
            if (content[end] == q)
            {
                if (end + 1 < content.Length && content[end + 1] == q)
                {
                    end += 2;
                    continue;
                }
                quote = q;
                startIndex = i;
                endExclusive = end + 1;
                inner = content[(i + 1)..end].Replace(new string(q, 2), q.ToString(), StringComparison.Ordinal);
                return true;
            }
            end++;
        }

        return false;
    }

    private static string ReplaceFirstQuotedString(string content, Func<char, string, string> replacer)
    {
        if (!TryExtractFirstQuotedString(content, out var q, out var inner, out var startIndex, out var endExclusive))
            return content;

        return content[..startIndex] + replacer(q, inner) + content[endExclusive..];
    }

    private static string ScrubConnectionDetails(string text)
    {
        return ReplaceOutsideStringLiterals(ConnRegex(), text, m =>
        {
            var parenContent = m.Groups[2].Value;
            var newContent = ReplaceFirstQuotedString(parenContent, (q, _) => $"{q}{ScrubbedTarget}{q}");
            // A lineage name is made to be seen, and without it the saved script would start another history.
            newContent = StringOptionRegex().Replace(newContent, opt =>
                LineageName.IsOption(opt.Groups["key"].Value)
                    ? opt.Value
                    : $"{opt.Groups[1].Value}{opt.Groups[2].Value}{ScrubbedOption}{opt.Groups[2].Value}");
            return m.Groups[1].Value + newContent + m.Groups[3].Value;
        }, maskComments: true);
    }

    /// <summary>
    /// True when a positional connection target carries an unsealed credential: either a URL with
    /// <c>user:password@</c> userinfo, or a <c>key=value</c> connection string containing a
    /// credential-named key (<see cref="IsCredentialKey"/>) with a non-empty, unsealed, non-template
    /// value. Passwordless key-value strings (such as SQLite <c>Data Source=...;Mode=ReadOnly;</c>
    /// or integrated-auth connection strings) return false.
    /// </summary>
    private static bool CarriesCredential(string value)
    {
        if (UrlWithPasswordRegex().IsMatch(value))
            return true;

        if (!value.Contains('='))
            return false;

        foreach (var part in value.Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            if (IsCredentialKey(key) && IsUnsealedCredentialOptionValue(val))
                return true;
        }
        return false;
    }

    private static bool IsSealedOrIndirectCredential(string value) =>
        ETL_SQL.Common.CryptoUtils.IsEncrypted(value)
        || value.StartsWith("SECRET:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("SHARED:", StringComparison.OrdinalIgnoreCase);

    private static string EncryptConnectionDetails(string text, string password)
    {
        return ReplaceOutsideStringLiterals(ConnRegex(), text, m =>
        {
            var parenContent = m.Groups[2].Value;
            var newContent = ReplaceFirstQuotedString(parenContent, (q, inner) =>
            {
                if (IsSealedOrIndirectCredential(inner)) return $"{q}{inner}{q}";
                return $"{q}{CryptoUtils.Encrypt(inner, password)}{q}";
            });
            newContent = StringOptionRegex().Replace(newContent, opt =>
            {
                var value = opt.Groups[3].Value;
                if (LineageName.IsOption(opt.Groups["key"].Value) || IsSealedOrIndirectCredential(value)) return opt.Value;
                return $"{opt.Groups[1].Value}{opt.Groups[2].Value}{CryptoUtils.Encrypt(value, password)}{opt.Groups[2].Value}";
            });
            return m.Groups[1].Value + newContent + m.Groups[3].Value;
        }, maskComments: true);
    }

    /// <summary>
    /// Encrypts any plaintext connection credentials and protected DECLARE literals
    /// (<c>ENCRYPTED</c>, <c>SECRET</c>, <c>SENSITIVE</c>, <c>PASSWORD</c>) within a script using a master password.
    /// </summary>
    public string EncryptScript(string text, string password)
    {
        if (string.IsNullOrEmpty(password)) return text;

        // COMPAT_BREAK: 0.24 — protected DECLARE literals used to stay plaintext in the saved script.
        return EncryptProtectedDeclarations(EncryptConnectionCredentials(text, password), password);
    }

    /// <summary>
    /// Encrypts the credentials of a script that somebody publishes, and removes literal script passwords. The settings
    /// that let a file keep plaintext (<c>ALLOW_PLAINTEXT_SECRETS</c>, <c>NO_SAVE_*</c>, <c>ENCRYPT=OFF</c>) are about the
    /// author's file and not about the published copy, so none of them applies.
    /// </summary>
    public static string EncryptForPublishing(string text, string password) =>
        EncryptProtectedDeclarations(
            EncryptConnectionCredentials(RemoveLiteralScriptPasswords(text), password, evenIfOptedOut: true),
            password);

    public static string RemoveLiteralScriptPasswords(string text) =>
        ReplaceOutsideStringLiterals(LiteralUsePasswordRegex(), text, _ => "", maskComments: true);

    /// <summary>True when the script holds a credential in plaintext, whatever its settings allow.</summary>
    public static bool HoldsPlaintextCredentials(string text) =>
        MatchesOutsideStringLiterals(DeclareLiteralRegex(), text, maskComments: true).Any(m => IsUnsealedProtectedDeclaration(m, out _))
        || MatchesOutsideStringLiterals(LiteralUsePasswordRegex(), text, maskComments: true).Any()
        || MatchesOutsideStringLiterals(StringOptionRegex(), text, maskComments: true)
            .Any(option => SecretResolvableFields.IsCredential(option.Groups["key"].Value) && IsUnsealedCredentialOptionValue(option.Groups[3].Value))
        || MatchesOutsideStringLiterals(ConnRegex(), text, maskComments: true)
            .Any(connection => TryExtractFirstQuotedString(connection.Groups[2].Value, out _, out var target, out _, out _)
                && IsUnsealedPositionalTarget(connection.Groups["type"].Value, target));

    private static bool IsWholeTemplateValue(string value) =>
        value.StartsWith("${", StringComparison.Ordinal)
        && value.EndsWith('}')
        && value.IndexOf('}') == value.Length - 1;

    private static bool IsUnsealedPositionalTarget(string connectorType, string inner)
    {
        if (string.IsNullOrEmpty(inner)
            || IsSealedOrIndirectCredential(inner)
            || IsConnectionPlaceholder(inner)
            || IsWholeTemplateValue(inner))
        {
            return false;
        }

        var isFilePathConnector = FilePathConnectorTypes.Contains(connectorType);
        if (CarriesCredential(inner))
            return true;

        // Key-value connection strings without credential keys (e.g. Mode=ReadOnly, Integrated Security=true)
        // are not opaque tokens.
        if (inner.Contains('='))
            return false;

        return !isFilePathConnector && !Path.HasExtension(inner);
    }

    private static bool IsUnsealedCredentialOptionValue(string value) =>
        !string.IsNullOrEmpty(value)
        && !IsSealedOrIndirectCredential(value)
        && !value.Contains("${", StringComparison.Ordinal)
        && !IsConnectionPlaceholder(value);

    private static string EncryptConnectionCredentials(string text, string password, bool evenIfOptedOut = false)
    {
        return ReplaceOutsideStringLiterals(ConnRegex(), text, m =>
        {
            var parenContent = m.Groups[2].Value;
            var connectorType = m.Groups["type"].Value;

            if (!evenIfOptedOut && EncryptOffOptionRegex().IsMatch(parenContent))
                return m.Value;

            var prefix = string.Empty;
            var optionsPart = parenContent;

            // 1. Encrypt the positional target when it carries a credential, or when it is an opaque
            //    value (no file extension) of a connector that does not take a file-system path.
            if (TryExtractFirstQuotedString(parenContent, out var q, out var inner, out var startIndex, out var endExclusive))
            {
                var replacement = IsUnsealedPositionalTarget(connectorType, inner)
                    ? $"{q}{CryptoUtils.Encrypt(inner, password)}{q}"
                    : parenContent[startIndex..endExclusive];
                prefix = parenContent[..startIndex] + replacement;
                optionsPart = parenContent[endExclusive..];
            }

            // 2. Encrypt every credential-named option (SecretResolvableFields.CredentialKeys).
            var newOptionsPart = StringOptionRegex().Replace(optionsPart, opt =>
            {
                var key = opt.Groups["key"].Value;
                var val = opt.Groups[3].Value;
                if (SecretResolvableFields.IsCredential(key) && IsUnsealedCredentialOptionValue(val))
                    return opt.Groups[1].Value + opt.Groups[2].Value + CryptoUtils.Encrypt(UnquoteLiteral(opt.Groups[2].Value + val + opt.Groups[2].Value), password) + opt.Groups[2].Value;
                return opt.Value;
            });

            var newContent = prefix + newOptionsPart;
            if (newContent == parenContent)
                return m.Value;

            return m.Groups[1].Value + newContent + m.Groups[3].Value;
        }, maskComments: true);
    }

    private static bool ConnectionNeedsEncryption(Match m)
    {
        var parenContent = m.Groups[2].Value;
        var connectorType = m.Groups["type"].Value;

        if (EncryptOffOptionRegex().IsMatch(parenContent))
            return false;

        var optionsStart = 0;
        if (TryExtractFirstQuotedString(parenContent, out _, out var inner, out _, out var endExclusive))
        {
            if (IsUnsealedPositionalTarget(connectorType, inner))
                return true;
            optionsStart = endExclusive;
        }

        foreach (Match opt in StringOptionRegex().Matches(parenContent[optionsStart..]))
        {
            var key = opt.Groups["key"].Value;
            var val = opt.Groups[3].Value;
            if (SecretResolvableFields.IsCredential(key) && IsUnsealedCredentialOptionValue(val))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Checks if a script contains any plaintext connection credentials or protected DECLARE
    /// literals that should be encrypted.
    /// </summary>
    public bool NeedsEncryption(string text)
    {
        if (MatchesOutsideStringLiterals(DeclareLiteralRegex(), text, maskComments: true).Any(m => IsUnsealedProtectedDeclaration(m, out _)))
            return true;

        return MatchesOutsideStringLiterals(ConnRegex(), text, maskComments: true).Any(ConnectionNeedsEncryption);
    }
    /// <summary>
    /// Checks if a path is considered a critical system path that should never be registered as a Safe Zone.
    /// </summary>
    public bool IsSystemPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);

            // 1. Root of any drive is a system path
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)) return true;

            var normalizedPath = fullPath.Replace('\\', '/');
            var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // 2. Check against critical system directories (Windows & Linux)
            string[] criticalBlocks = { "Windows", "System32", "etc", "root", "bin", "sbin", "usr", "var", "etc", "Boot" };
            foreach (var blocked in criticalBlocks)
            {
                if (segments.Any(s => string.Equals(s, blocked, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }
        catch { return true; } // Safety first: if invalid path, treat as system path
    }

    /// <summary>
    /// Resolves all symlink components in a path, including symlinks in parent directories.
    /// Walks each component and calls ResolveLinkTarget so that a symlink anywhere in the
    /// path hierarchy is canonicalized. Returns the original path if resolution fails.
    /// </summary>
    public static string ResolvePathSymlinks(string path) => ResolvePathSymlinks(path, strict: false);

    private static string ResolvePathSymlinks(string path, bool strict, int remainingLinks = 40)
    {
        try
        {
            var root = Path.GetPathRoot(path) ?? string.Empty;
            var parts = path.Substring(root.Length)
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                       StringSplitOptions.RemoveEmptyEntries);

            // Path is the root itself (e.g. "C:\", "/") — return as-is to preserve root semantics.
            // Trimming the separator would convert "C:\" to "C:" which Path.GetFullPath resolves
            // to the current directory on that drive, defeating root-access blocking.
            if (parts.Length == 0) return root;

            var current = root;
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                // .NET's File.Exists/Directory.Exists report the link itself, so a dangling symlink
                // (target not created yet) still counts as existing here and is resolved below.
                if (File.Exists(current) || Directory.Exists(current))
                {
                    try
                    {
                        FileSystemInfo fsInfo = Directory.Exists(current)
                            ? (FileSystemInfo)new DirectoryInfo(current)
                            : new FileInfo(current);
                        var target = fsInfo.ResolveLinkTarget(returnFinalTarget: true);
                        if (target != null)
                        {
                            if (remainingLinks == 0) throw new IOException("Too many symbolic links.");
                            current = ResolvePathSymlinks(Path.GetFullPath(target.FullName), strict, remainingLinks - 1);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        if (strict) throw new SecurityException("Unable to resolve a filesystem link.");
                        // Best-effort callers still check the remaining path components.
                        continue;
                    }
                }
            }
            return current;
        }
        catch when (!strict)
        {
            // Swallow: return the original path so ValidatePath can still run its checks.
            return path;
        }
    }

    public void CheckDirectoryDepth(IExecutionContext context, int depth, string path, bool remote = false)
    {
        if (context.DirectoryDepthLimit is not int limit)
        {
            // Remote paths cannot prove membership in a local safe zone, so ON never covers them.
            CheckRunawayProtection(OperationType.FileSystem, 0, depth, allowDeepRecursion: context.AllowDeepRecursion && !remote, path: path);
            return;
        }

        if (depth > limit)
            throw new SecurityException($"Runaway protection: Recursive operation depth ({depth}) exceeds the session limit of {limit}.");
        if (depth <= MaxRecursiveDepth) return;

        // Remote paths cannot prove membership in a local safe zone.
        if (remote || !IsWithinSafeZone(context.CurrentScriptPath) || !IsWithinSafeZone(path))
            throw new SecurityException($"Recursive operation depth ({depth}) exceeds the safety limit of {MaxRecursiveDepth}. An increase requires both the script and the local directory in an approved safe zone.");

        CheckRunawayProtection(OperationType.FileSystem, 0, depth, allowDeepRecursion: true, path: path);
    }

    private bool IsWithinSafeZone(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return MatchingZone(ResolvePathSymlinks(Path.GetFullPath(path), strict: true)) is not null;
    }

    public ScriptSealOutcome TrySealScriptForSave(string scriptText, string? password = null)
    {
        var allowPlaintext = AllowsPlaintextSecrets(scriptText);
        var effectivePassword = !string.IsNullOrEmpty(password)
            ? password
            : ExtractLiteralUsePassword(scriptText);

        if (RequiresSavePassword(scriptText) && string.IsNullOrEmpty(effectivePassword))
        {
            return new ScriptSealOutcome(
                scriptText,
                Changed: false,
                RequiresPassword: true,
                AllowsPlaintextSecrets: allowPlaintext);
        }

        var secured = SecureScriptForSave(scriptText, effectivePassword ?? "");
        return new ScriptSealOutcome(
            secured,
            !string.Equals(secured, scriptText, StringComparison.Ordinal),
            RequiresPassword: false,
            AllowsPlaintextSecrets: allowPlaintext);
    }
}

public sealed record ScriptSealOutcome(
    string ScriptText,
    bool Changed,
    bool RequiresPassword,
    bool AllowsPlaintextSecrets);

public class SecurityException : Exception
{
    public SecurityException(string message) : base(message) { }
}
