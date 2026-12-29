using System;
using System.Collections.Generic;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;

namespace ETL_SQL.Common;

public static class ConfigurationExtensions
{
    /// <summary>
    /// File beside appsettings.json that holds the service secrets the installers generate.
    /// appsettings.json is shared with the CLI and readable by every local user, so the JWT signing
    /// secret, dataset at-rest key, API keys and identity signing secret live here instead, readable
    /// only by the service account and administrators.
    /// </summary>
    public const string InstalledSecretsFileName = "appsettings.secrets.json";

    /// <summary>
    /// The settings the installers move into <see cref="InstalledSecretsFileName"/>, as
    /// colon-separated paths. The MSI bootstrap (InstalledConfigurationBootstrap) uses this list; keep
    /// build-linux-packages.sh in sync (InstallerConfigurationScriptTests compares them).
    /// </summary>
    public static readonly IReadOnlyList<string> InstalledSecretPaths =
    [
        "Portal:Jwt:Secret", "Portal:Jwt:PreviousSecrets", "Portal:Dataset:AtRestKey",
        "Portal:Dataset:PreviousAtRestKeys", "Portal:FirstRun:AdminPassword", "Orchestrator:ApiKey",
        "Orchestrator:PreviousApiKeys", "Orchestrator:IdentitySigningSecret", "Portal:Orchestrator:ApiKey",
        "Portal:Orchestrator:IdentitySigningSecret",
    ];

    /// <summary>
    /// Layers <see cref="InstalledSecretsFileName"/> from <paramref name="directory"/> directly above
    /// the appsettings*.json sources, so it overrides them and environment variables and the command
    /// line still override it. A caller who cannot read the file (an ordinary user running the CLI)
    /// simply does not see it. Call before <see cref="AddSecureConfiguration"/>, which snapshots the
    /// sources present when it is added.
    /// </summary>
    public static IConfigurationBuilder AddInstalledSecrets(this IConfigurationBuilder builder, string directory)
    {
        var path = System.IO.Path.Combine(directory, InstalledSecretsFileName);
        if (!CanRead(path)) return builder;

        var source = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
        {
            Path = System.IO.Path.GetFullPath(path),
            Optional = true,
            ReloadOnChange = true,
        };
        source.ResolveFileProvider();
        var sources = builder.Sources;
        var lastAppSettings = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource json
                && IsAppSettingsFile(json.Path))
                lastAppSettings = i;
        }
        sources.Insert(lastAppSettings + 1, source);
        return builder;
    }

    /// <summary>
    /// The release defaults in an MSI install. The MSI replaces this file on every upgrade and never
    /// touches appsettings.json, which holds only the operator's settings there.
    /// </summary>
    public const string DefaultsFileName = "appsettings.defaults.json";

    /// <summary>
    /// Layers <see cref="DefaultsFileName"/> and then the installer's registry values from
    /// <paramref name="directory"/> directly below the first appsettings*.json source, so the
    /// operator's appsettings.json overrides both. Outside an MSI install neither exists and nothing
    /// changes.
    /// </summary>
    public static IConfigurationBuilder AddInstallerLayers(this IConfigurationBuilder builder, string directory, IInstallerRegistry? registry = null)
    {
        var defaults = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
        {
            Path = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, DefaultsFileName)),
            Optional = true,
            ReloadOnChange = true,
        };
        defaults.ResolveFileProvider();
        var installer = new InstallerRegistryConfigurationSource(directory, registry ?? WindowsInstallerRegistry.Instance);

        var sources = builder.Sources;
        var firstAppSettings = sources.Count;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource json
                && IsAppSettingsFile(json.Path))
            {
                firstAppSettings = i;
                break;
            }
        }
        sources.Insert(firstAppSettings, installer);
        sources.Insert(firstAppSettings, defaults);
        return builder;
    }

    /// <summary>
    /// The settings of the host installed in <paramref name="directory"/>, layered as the host reads
    /// them (defaults, installer values, appsettings.json, secrets) without this process's
    /// environment variables. Used by admin commands that act on an install folder.
    /// </summary>
    public static IConfiguration BuildInstalledSettings(string directory, IInstallerRegistry? registry = null) =>
        new ConfigurationBuilder()
            .AddJsonFile(System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, "appsettings.json")), optional: true)
            .AddInstallerLayers(directory, registry)
            .AddInstalledSecrets(directory)
            .Build();

    private static bool IsAppSettingsFile(string? path)
    {
        var name = System.IO.Path.GetFileName(path ?? string.Empty);
        return name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, InstalledSecretsFileName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, DefaultsFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanRead(string path)
    {
        try
        {
            using var stream = System.IO.File.Open(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds a secure configuration layer that automatically decrypts any values starting with 'ENC:'.
    /// Decryption is performed using the machine-bound key by default. A value that cannot be
    /// decrypted stops the host at startup, naming the key but never the value.
    /// </summary>
    public static IConfigurationBuilder AddSecureConfiguration(this IConfigurationBuilder builder)
    {
        // We use a separate source that will be added to the end of the builder's list.
        // When Build() is called, this source will run its provider.
        return builder.Add(new SecureConfigurationSource(builder.Build()));
    }

    private class SecureConfigurationSource : IConfigurationSource
    {
        private readonly IConfiguration _existingConfig;

        public SecureConfigurationSource(IConfiguration existingConfig)
        {
            _existingConfig = existingConfig;
        }

        public IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            return new SecureConfigurationProvider(_existingConfig);
        }
    }

    private class SecureConfigurationProvider : ConfigurationProvider
    {
        private readonly IConfiguration _existingConfig;

        public SecureConfigurationProvider(IConfiguration existingConfig)
        {
            _existingConfig = existingConfig;
        }

        public override void Load()
        {
            var machineKey = SecurityService.GetMachineKey();

            foreach (var pair in _existingConfig.AsEnumerable())
            {
                if (pair.Value != null && pair.Value.StartsWith("ENC:"))
                {
                    try
                    {
                        Data[pair.Key] = CryptoUtils.Decrypt(pair.Value, machineKey);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Keeping the ENC: text would only fail later, as a wrong password or
                        // connection string far from its cause. Stop at startup instead.
                        // COMPAT_BREAK: 0.24 — the ENC: text used to be passed on as the value.
                        throw new InvalidOperationException(
                            $"Configuration value '{pair.Key}' is encrypted (ENC:) but cannot be decrypted with this machine's key. " +
                            "Encrypt it again on this machine or replace it with the plain value.", ex);
                    }
                }
            }
        }
    }
}
