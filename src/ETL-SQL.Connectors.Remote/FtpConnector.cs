using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using FluentFTP;
using FluentFTP.Client.BaseClient;

namespace ETL_SQL.Connectors
{
    public class FtpConnector : IRemoteFileSystem, IDataSource, IConnector, IEffectKindDeclaring
    {
        /// <summary>Its writes and remote file changes are recorded at the mutation interfaces as this kind (route FTP).</summary>
        public EffectKind WriteEffectKind => EffectKind.RemoteFileTransfer;

        private readonly ILogger _logger;
        private readonly IExecutionContext? _context;

        public string Name => "FTP_CONN";
        public IReadOnlyList<string> Aliases => new[] { "FTP" };
        public string Path => $"ftp://{_host}";
        public Dictionary<string, string>? Options => null;
        public string ConnectorType => "FTP";
        public WriteContract Writes => WriteContract.ReadOnly;
        public WriteContract DescribeWrites(IReadOnlyDictionary<string, string> options) => WriteContract.ReadOnly;

        private readonly AsyncFtpClient? _client;

        /// <summary>
        /// Allows tests and fixtures to apply additional post-construction configuration
        /// to the underlying AsyncFtpClient before the first connection (e.g. AddressResolver
        /// for Docker passive-mode port mapping).
        /// </summary>
        internal void ConfigureClient(Action<AsyncFtpClient> configure)
        {
            if (_client != null) configure(_client);
        }
        private readonly string? _host;
        private readonly int _port;
        private readonly string? _certFingerprint;
        private readonly bool _allowUntrustedCert;
        private readonly bool _allowPlaintextAuth;

        public FtpConnector()
        {
            _logger = NullLogger.Instance;
        }

        public FtpConnector(string host, string username, string password)
            : this(host, username, password, 21)
        {
        }

        public FtpConnector(string host, string username, string password, int port)
        {
            _logger = NullLogger.Instance;
            (_host, _port) = NormalizeEndpoint(host, port);
            _client = CreateClient(_host, _port, username, password);
            _client.ValidateCertificate += OnValidateCertificate;
        }

        public FtpConnector(IExecutionContext context, string host, string username, string password)
            : this(context, host, username, password, 21)
        {
        }

        public FtpConnector(IExecutionContext context, string host, string username, string password, int port,
            string? useSsl = null, bool passive = true, int timeoutSeconds = 30,
            string? certFingerprint = null, bool allowUntrustedCert = false, bool allowPlaintextAuth = false)
        {
            _context = context;
            _allowPlaintextAuth = allowPlaintextAuth;
            _logger = context.Logger;
            (_host, _port) = NormalizeEndpoint(host, port);
            _certFingerprint = certFingerprint;
            _allowUntrustedCert = allowUntrustedCert;
            _client = CreateClient(_host, _port, username, password, useSsl, passive, timeoutSeconds);
            _client.ValidateCertificate += OnValidateCertificate;

            // Security Hardening: egress control
            ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, _host);
        }

        public async Task<string> GetVersionAsync(IExecutionContext context, string connectionString)
        {
            // Security constraint: validate host before connecting
            var host = GetHost(connectionString);
            if (host != null) ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);
            return await Task.FromResult("FTP Server");
        }
        public HashSet<string> GetSupportedFunctions() => new();
        public HashSet<string> GetSupportedKeywords() => new();
        public Dictionary<string, string[]> GetSupportedOptions() => new()
        {
            ["HOST"] = Array.Empty<string>(),
            ["USER"] = Array.Empty<string>(),
            ["PASSWORD"] = Array.Empty<string>(),
            ["PORT"] = Array.Empty<string>(),
            ["TIMEOUT_SECONDS"] = new[] { "Default: 30" },
            ["USE_SSL"] = new[] { "OFF", "EXPLICIT", "IMPLICIT" },
            ["PASSIVE"] = new[] { "ON", "OFF" },
            ["CERT_FINGERPRINT"] = Array.Empty<string>(),
            ["ALLOW_UNTRUSTED_CERT"] = new[] { "OFF", "ON" },
            ["ALLOW_PLAINTEXT_AUTH"] = new[] { "OFF", "ON" }
        };
        public Dictionary<string, string[]> GetOptionValues() => new();
        public string GetHelp() => "FTP Connector for remote file operations.\nOptions:\n  USER: The username for the FTP connection.\n  PASSWORD: The password for the FTP connection.\n  PORT: The FTP control port. Default: 21.\n  TIMEOUT_SECONDS: Control and data socket timeout in seconds. Default: 30.\n  USE_SSL: OFF (default), EXPLICIT or IMPLICIT; ON and TRUE mean EXPLICIT.\n  PASSIVE: ON (default) or OFF.\n  CERT_FINGERPRINT: Optional pinned TLS certificate SHA-256 (or SHA1:<hex>) fingerprint for FTPS.\n  ALLOW_UNTRUSTED_CERT: ON or OFF (default). Allows unverified TLS certificates when no CERT_FINGERPRINT pin is configured.\n  ALLOW_PLAINTEXT_AUTH: ON or OFF (default). A USER and PASSWORD need USE_SSL unless this is ON.\nMethods: GET_FILE, PUT_FILE, REMOTE_FILE_LIST.";

        public IDataSource CreateDataSource(IExecutionContext context, string connectionString, Dictionary<string, string>? options = null)
        {
            string user = options?.GetValueOrDefault("USER") ?? "";
            string pass = options?.GetValueOrDefault("PASSWORD") ?? "";
            if (pass.StartsWith("ENC:"))
            {
                pass = context.DecryptValue(pass) ?? "";
            }
            var port = 21;
            if (options?.TryGetValue("PORT", out var portText) == true && int.TryParse(portText, out var parsedPort))
                port = parsedPort;
            string? useSsl = options?.GetValueOrDefault("USE_SSL");
            bool passive = ParsePassive(options?.GetValueOrDefault("PASSIVE"));
            int timeoutSeconds = ParseTimeoutSeconds(context, options);
            string? certFingerprint = options?.GetValueOrDefault("CERT_FINGERPRINT");
            bool allowUntrustedCert = ParseAllowUntrustedCert(options?.GetValueOrDefault("ALLOW_UNTRUSTED_CERT"));
            EnforceCredentialTransport(user, useSsl, ConnectorOptionValues.IsTrue(options, "ALLOW_PLAINTEXT_AUTH"), context.Logger);
            if (IsLegacyFingerprintPin(certFingerprint))
                context.Logger.Warning(
                    "FTP CERT_FINGERPRINT uses SHA-1. It still matches, but pin the certificate's SHA-256 fingerprint instead (SHA256:<hex>).");
            // A catalog connection may carry its host only in the HOST option.
            string host = string.IsNullOrWhiteSpace(connectionString)
                ? options?.GetValueOrDefault("HOST") ?? ""
                : connectionString;
            return new FtpConnector(context, host, user, pass, port, useSsl, passive, timeoutSeconds, certFingerprint, allowUntrustedCert,
                ConnectorOptionValues.IsTrue(options, "ALLOW_PLAINTEXT_AUTH"));
        }

        public Task<IEnumerable<string>> GetTablesAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetTablesAsync instead.");
        public Task<IEnumerable<string>> GetViewsAsync(IExecutionContext context, string connectionString) => throw new NotSupportedException("Use IDataSource.GetViewsAsync instead.");
        public Task<IEnumerable<string>> GetColumnsAsync(IExecutionContext context, string connectionString, string tableName) => throw new NotSupportedException("Use IDataSource.GetColumnsAsync instead.");
        public Task<IEnumerable<string>> GetProceduresAsync(IExecutionContext context, string connectionString) => Task.FromResult(Enumerable.Empty<string>());

        public string BuildConnectionString(Dictionary<string, string> properties) =>
            ConnectionStringBuilder.Build(Name, properties);

        private CancellationToken Cancellation => _context?.CancellationToken ?? CancellationToken.None;

        private async Task<AsyncFtpClient> EnsureConnectedAsync()
        {
            if (_client == null) throw new ExecutionException("FTP Client is not initialized.");
            if (_context != null)
                ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(_context, _host);
            if (!_client.IsConnected)
            {
                // Every way of building the connector is checked here too, including the ones the TUI and
                // the Orchestrator register from configuration, which skip CreateDataSource (TODO CR02).
                if (!_allowPlaintextAuth && _client.Config.EncryptionMode == FtpEncryptionMode.None
                    && !IsAnonymousLogin(_client.Credentials?.UserName))
                    throw new ExecutionException(PlaintextLoginRefused);
                await _client.Connect(Cancellation);
            }
            return _client;
        }

        public IAsyncEnumerable<FileMetaData> ListFilesAsync(string path) =>
            ConnectorExceptionWrapper.WrapAsync(ListFilesCoreAsync(path), "FTP", ShouldWrapProviderException);

        private async IAsyncEnumerable<FileMetaData> ListFilesCoreAsync(string path)
        {
            var client = await EnsureConnectedAsync();
            foreach (var i in await client.GetListing(path, Cancellation))
            {
                if (i.Name is "." or "..") continue;
                yield return new FileMetaData
                {
                    Name = i.Name,
                    FullPath = i.FullName,
                    Size = i.Size,
                    LastModified = i.Modified,
                    IsDirectory = i.Type == FtpObjectType.Directory,
                    CreationTime = i.Created != DateTime.MinValue ? i.Created : null,
                    Permissions = FormatFtpPermissions(i),
                    Owner = string.IsNullOrWhiteSpace(i.RawOwner) ? null : i.RawOwner,
                    IsSymlink = i.Type == FtpObjectType.Link
                };
            }
        }

        private static string? FormatFtpPermissions(FtpListItem item)
        {
            if (string.IsNullOrWhiteSpace(item.RawPermissions)
                && item.Chmod <= 0
                && item.OwnerPermissions == FtpPermission.None
                && item.GroupPermissions == FtpPermission.None
                && item.OthersPermissions == FtpPermission.None)
            {
                return null;
            }

            static void AppendTriad(char[] buf, int offset, FtpPermission p)
            {
                buf[offset] = (p & FtpPermission.Read) != 0 ? 'r' : '-';
                buf[offset + 1] = (p & FtpPermission.Write) != 0 ? 'w' : '-';
                buf[offset + 2] = (p & FtpPermission.Execute) != 0 ? 'x' : '-';
            }

            var chars = new char[9];
            AppendTriad(chars, 0, item.OwnerPermissions);
            AppendTriad(chars, 3, item.GroupPermissions);
            AppendTriad(chars, 6, item.OthersPermissions);
            return new string(chars);
        }

        public async Task UploadFileAsync(string localPath, string remotePath, bool overwrite = true)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                var existsMode = overwrite ? FtpRemoteExists.Overwrite : FtpRemoteExists.Skip;
                var status = await client.UploadFile(localPath, remotePath, existsMode, token: Cancellation);
                if (status == FtpStatus.Skipped && !overwrite) throw new ExecutionException($"Remote file already exists (overwrite=OFF): {remotePath}");
                if (status == FtpStatus.Failed) throw new ExecutionException($"Failed to upload file to FTP: {remotePath}");
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public Task DownloadFileAsync(string remotePath, string localPath, bool overwrite = true) =>
            DownloadFileAsync(remotePath, localPath, overwrite, Cancellation);

        public async Task DownloadFileAsync(string remotePath, string localPath, bool overwrite, CancellationToken cancellationToken)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                var existsMode = overwrite ? FtpLocalExists.Overwrite : FtpLocalExists.Skip;
                var status = await client.DownloadFile(localPath, remotePath, existsMode, token: cancellationToken);
                if (status == FtpStatus.Skipped && !overwrite) throw new ExecutionException($"Local file already exists (overwrite=OFF): {localPath}");
                if (status == FtpStatus.Failed) throw new ExecutionException($"Failed to download file from FTP: {remotePath}");
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task DeleteFileAsync(string remotePath)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                await client.DeleteFile(remotePath, Cancellation);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task<bool> FileExistsAsync(string remotePath)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                return await client.FileExists(remotePath, Cancellation);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task<bool> DirectoryExistsAsync(string remotePath)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                return await client.DirectoryExists(remotePath, Cancellation);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task RenameFileAsync(string remoteSource, string remoteDest, bool overwrite = true)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                await RemoteRename.RunAsync("FTP", remoteSource, remoteDest, overwrite,
                    path => client.FileExists(path, Cancellation),
                    (from, to) => client.Rename(from, to, Cancellation),
                    path => client.DeleteFile(path, Cancellation));
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task RenameDirectoryAsync(string remoteSource, string remoteDest, bool overwrite = true, CancellationToken cancellationToken = default)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                if (!overwrite && await client.DirectoryExists(remoteDest, cancellationToken))
                    throw new ExecutionException($"Remote destination directory already exists (OVERWRITE=OFF): {remoteDest}");

                var existsMode = overwrite ? FtpRemoteExists.Overwrite : FtpRemoteExists.Skip;
                var moved = await client.MoveDirectory(remoteSource, remoteDest, existsMode, cancellationToken);
                if (!moved)
                    throw new ExecutionException($"Failed to rename/move FTP directory '{remoteSource}' to '{remoteDest}'.");
            }
            catch (ExecutionException) { throw; }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task CreateDirectoryAsync(string remotePath)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                await client.CreateDirectory(remotePath, Cancellation);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task<RemoteFileVerificationInfo?> GetFileVerificationInfoAsync(string remotePath, CancellationToken cancellationToken = default)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                var size = await client.GetFileSize(remotePath, -1, cancellationToken);
                return size >= 0 ? new RemoteFileVerificationInfo(size, Md5Hex: null) : null;
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public async Task DeleteDirectoryAsync(string remotePath)
        {
            try
            {
                var client = await EnsureConnectedAsync();
                await client.DeleteDirectory(remotePath, Cancellation);
            }
            catch (Exception ex) when (ShouldWrapProviderException(ex))
            {
                throw ConnectorExceptionWrapper.Wrap("FTP", ex);
            }
        }

        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ConnectorExceptionWrapper.WrapAsync(ReadBatchesCore(batchSize), "FTP", ShouldWrapProviderException);

        private async IAsyncEnumerable<DataTable> ReadBatchesCore(int batchSize)
        {
            var table = new DataTable();
            table.Schema = ListingSchema.Remote();
            await foreach (var f in ListFilesAsync(""))
            {
                await table.AddRowAsync(new Row
                {
                    ["file_name"] = f.Name,
                    ["full_path"] = f.FullPath,
                    ["size"] = f.Size,
                    ["last_modified"] = f.LastModified,
                    ["is_directory"] = f.IsDirectory,
                    ["creation_time"] = f.CreationTime,
                    ["permissions"] = f.Permissions,
                    ["owner"] = f.Owner,
                    ["is_symlink"] = f.IsSymlink
                });
            }
            yield return table;
        }

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) => throw new NotSupportedException("Writing batches to FTP directly is not supported. Use SEND FILE.");
        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult((IEnumerable<string>)FileMetaData.StandardColumns);
        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }
        public IDataSource WithTable(string tableName) => this;

        public async ValueTask DisposeAsync()
        {
            if (_client == null) return;
            if (_client.IsConnected)
            {
                await _client.Disconnect();
            }
            await _client.DisposeAsync();
        }

        public string? GetHost(string connectionString, Dictionary<string, string>? options = null)
        {
            if (options != null && options.TryGetValue("HOST", out var host)) return host;
            return NormalizeEndpoint(connectionString, 21).Host;
        }

        private static AsyncFtpClient CreateClient(string host, int port, string username, string password,
            string? useSsl = null, bool passive = true, int timeoutSeconds = 30)
        {
            var encryption = ParseEncryptionMode(useSsl);
            var client = new AsyncFtpClient(host, username, password, port);
            client.Config.EncryptionMode = encryption;
            client.Config.ValidateAnyCertificate = false;
            int timeoutMs = checked(Math.Min(timeoutSeconds, int.MaxValue / 1000) * 1000);
            client.Config.ConnectTimeout = timeoutMs;
            client.Config.ReadTimeout = timeoutMs;
            client.Config.WriteTimeout = timeoutMs;
            client.Config.DataConnectionConnectTimeout = timeoutMs;
            client.Config.DataConnectionReadTimeout = timeoutMs;
            client.Config.DataConnectionWriteTimeout = timeoutMs;
            if (!passive)
                client.Config.DataConnectionType = FtpDataConnectionType.PORT;
            return client;
        }

        private void OnValidateCertificate(BaseFtpClient control, FtpSslValidationEventArgs e)
        {
            var decision = EvaluateServerCertificate(_certFingerprint, _allowUntrustedCert, e.PolicyErrors, e.Certificate);
            var host = _host ?? "(unknown)";

            switch (decision)
            {
                case TlsCertDecision.TrustedByChain:
                case TlsCertDecision.TrustedByPin:
                    e.Accept = true;
                    return;

                case TlsCertDecision.UntrustedAllowed:
                    e.Accept = true;
                    _logger.Warning(
                        "FTPS certificate for {Host} failed policy checks ({PolicyErrors}) but ALLOW_UNTRUSTED_CERT is set; accepting unverified TLS certificate. Pin CERT_FINGERPRINT or install a trusted CA certificate for production transfers.",
                        host, e.PolicyErrors);
                    return;

                case TlsCertDecision.RejectedMismatch:
                    e.Accept = false;
                    _logger.Error(
                        "FTPS certificate for {Host} did not match pinned CERT_FINGERPRINT; rejecting TLS connection.",
                        null, host);
                    return;

                default:
                    e.Accept = false;
                    _logger.Error(
                        "FTPS certificate validation failed for {Host} ({PolicyErrors}). Install a trusted certificate, pin CERT_FINGERPRINT, or set ALLOW_UNTRUSTED_CERT = ON for explicit opt-out.",
                        null, host, e.PolicyErrors);
                    return;
            }
        }

        internal enum TlsCertDecision
        {
            TrustedByChain,
            TrustedByPin,
            UntrustedAllowed,
            RejectedUntrusted,
            RejectedMismatch
        }

        /// <summary>
        /// Evaluates a server TLS certificate for FTPS connections. System CA validation is enforced by default;
        /// an explicit <c>CERT_FINGERPRINT</c> pin requires an exact match even when <c>ALLOW_UNTRUSTED_CERT</c> is set.
        /// </summary>
        internal static TlsCertDecision EvaluateServerCertificate(
            string? pin,
            bool allowUntrusted,
            SslPolicyErrors policyErrors,
            X509Certificate? certificate)
        {
            if (!string.IsNullOrWhiteSpace(pin))
            {
                return CertificateFingerprintMatches(pin, certificate)
                    ? TlsCertDecision.TrustedByPin
                    : TlsCertDecision.RejectedMismatch;
            }

            if (policyErrors == SslPolicyErrors.None)
                return TlsCertDecision.TrustedByChain;

            return allowUntrusted
                ? TlsCertDecision.UntrustedAllowed
                : TlsCertDecision.RejectedUntrusted;
        }

        /// <summary>True for a <c>SHA1:</c> certificate pin (TODO CR02 audit note). It still matches; the caller warns.</summary>
        internal static bool IsLegacyFingerprintPin(string? pin)
        {
            if (string.IsNullOrWhiteSpace(pin)) return false;
            var trimmed = pin.Trim();
            var colon = trimmed.IndexOf(':');
            return colon > 0 && trimmed[..colon].Trim().ToUpperInvariant() is "SHA1" or "SHA-1";
        }

        /// <summary>
        /// A login without TLS is refused unless ALLOW_PLAINTEXT_AUTH = ON (TODO CR02). FTP sends USER
        /// and PASSWORD as plain commands, so anyone on the path reads them. Anonymous logins are exempt.
        /// </summary>
        // COMPAT_BREAK: 0.24. FTP with USER and PASSWORD requires USE_SSL unless ALLOW_PLAINTEXT_AUTH = ON.
        internal static void EnforceCredentialTransport(string user, string? useSsl, bool allowPlaintextAuth, ILogger logger)
        {
            if (IsAnonymousLogin(user)) return;
            if (ParseEncryptionMode(useSsl) != FtpEncryptionMode.None) return;
            if (!allowPlaintextAuth) throw new ExecutionException(PlaintextLoginRefused);
            logger.Warning("FTP sends USER and PASSWORD in clear text because ALLOW_PLAINTEXT_AUTH = ON. Use USE_SSL = 'EXPLICIT' when the server supports FTPS.");
        }

        private const string PlaintextLoginRefused =
            "FTP sends USER and PASSWORD in clear text without TLS. Set USE_SSL = 'EXPLICIT' (or 'IMPLICIT'). " +
            "If the server cannot do TLS, set ALLOW_PLAINTEXT_AUTH = ON to send the login in clear text. The connection was not opened.";

        private static bool IsAnonymousLogin(string? user) =>
            (user ?? "").Trim().ToUpperInvariant() is "" or "ANONYMOUS" or "FTP";

        internal static bool CertificateFingerprintMatches(string? pin, X509Certificate? certificate)
        {
            if (string.IsNullOrWhiteSpace(pin) || certificate == null)
                return false;

            string trimmed = pin.Trim();
            int colon = trimmed.IndexOf(':');
            string? prefix = colon > 0 ? trimmed[..colon].Trim().ToUpperInvariant() : null;
            bool hasKnownAlgoPrefix = prefix is "SHA256" or "SHA-256" or "SHA1" or "SHA-1";
            string algo = hasKnownAlgoPrefix ? prefix!.Replace("-", "") : "SHA256";
            string expectedHex = NormalizeHex(hasKnownAlgoPrefix ? trimmed[(colon + 1)..] : trimmed);
            if (string.IsNullOrEmpty(expectedHex))
                return false;

            string actualHex = algo == "SHA1"
                ? certificate.GetCertHashString(HashAlgorithmName.SHA1)
                : certificate.GetCertHashString(HashAlgorithmName.SHA256);

            return string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeHex(string value) =>
            value.Trim().Replace(":", "").Replace("-", "").Replace(" ", "");

        internal static int ParseTimeoutSeconds(IExecutionContext? context, Dictionary<string, string>? options)
        {
            if (options != null && options.TryGetValue("TIMEOUT_SECONDS", out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                if (!int.TryParse(raw.Trim(), out var parsed) || parsed <= 0)
                {
                    throw new ExecutionException(
                        $"FTP option TIMEOUT_SECONDS = '{raw}' is not valid. Use a positive integer number of seconds.");
                }
                return parsed;
            }

            return ConnectorTimeouts.ResolveCommandTimeoutSeconds(context, options, 30);
        }

        internal static bool ParseAllowUntrustedCert(string? value)
        {
            var text = value?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(text) || IsFalse(text)) return false;
            if (ConnectorOptionValues.IsTrue(text)) return true;
            throw new ExecutionException(
                $"FTP option ALLOW_UNTRUSTED_CERT = '{value}' is not recognized. Use OFF (the default) or ON.");
        }

        /// <summary>
        /// Reads USE_SSL. An unrecognized value is an error: it used to mean no encryption, so a
        /// misspelled TLS setting sent the credentials in clear text.
        /// </summary>
        internal static FtpEncryptionMode ParseEncryptionMode(string? value)
        {
            var text = value?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(text)) return FtpEncryptionMode.None;
            if (text == "EXPLICIT") return FtpEncryptionMode.Explicit;
            if (text == "IMPLICIT") return FtpEncryptionMode.Implicit;
            if (ConnectorOptionValues.IsTrue(text)) return FtpEncryptionMode.Explicit;
            if (IsFalse(text)) return FtpEncryptionMode.None;
            throw new ExecutionException(
                $"FTP option USE_SSL = '{value}' is not recognized. Use OFF, EXPLICIT or IMPLICIT " +
                "(ON and TRUE mean EXPLICIT). The connection was not opened.");
        }

        /// <summary>Reads PASSIVE: on unless OFF (or another false spelling); anything else is an error.</summary>
        internal static bool ParsePassive(string? value)
        {
            var text = value?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(text) || ConnectorOptionValues.IsTrue(text)) return true;
            if (IsFalse(text)) return false;
            throw new ExecutionException(
                $"FTP option PASSIVE = '{value}' is not recognized. Use ON (the default) or OFF.");
        }

        private static bool IsFalse(string text) => text is "OFF" or "FALSE" or "NO" or "0";

        private static (string Host, int Port) NormalizeEndpoint(string host, int fallbackPort)
        {
            if (Uri.TryCreate(host, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                var explicitPort = GetExplicitPort(host);
                return int.TryParse(explicitPort, out var uriPort)
                    ? (uri.Host, uriPort)
                    : (uri.Host, fallbackPort);
            }

            var colonIndex = host.LastIndexOf(':');
            if (colonIndex > 0 && colonIndex == host.IndexOf(':') &&
                int.TryParse(host[(colonIndex + 1)..], out var parsedPort))
            {
                return (host[..colonIndex], parsedPort);
            }

            return (host, fallbackPort);
        }

        private static string? GetExplicitPort(string endpoint)
        {
            var schemeSeparator = endpoint.IndexOf("://", StringComparison.Ordinal);
            var authority = schemeSeparator >= 0 ? endpoint[(schemeSeparator + 3)..] : endpoint;
            var terminator = authority.IndexOfAny(new[] { '/', '?', '#' });
            if (terminator >= 0)
            {
                authority = authority[..terminator];
            }

            var atIndex = authority.LastIndexOf('@');
            if (atIndex >= 0)
            {
                authority = authority[(atIndex + 1)..];
            }

            if (authority.StartsWith("[", StringComparison.Ordinal))
            {
                var closeBracket = authority.IndexOf(']');
                return closeBracket >= 0
                    && authority.Length > closeBracket + 1
                    && authority[closeBracket + 1] == ':'
                    ? authority[(closeBracket + 2)..]
                    : null;
            }

            var colonIndex = authority.LastIndexOf(':');
            return colonIndex > 0 && colonIndex == authority.IndexOf(':')
                ? authority[(colonIndex + 1)..]
                : null;
        }

        private static bool ShouldWrapProviderException(Exception ex) =>
            ex.GetType().Namespace?.StartsWith("FluentFTP", StringComparison.Ordinal) == true
                || ex is System.Net.Sockets.SocketException or TimeoutException or InvalidOperationException
                || ex is System.IO.IOException or AuthenticationException;
    }
}
