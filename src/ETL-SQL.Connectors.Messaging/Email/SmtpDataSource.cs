using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution.Effects;
using ETL_SQL.Data;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace ETL_SQL.Connectors.Email
{
    /// <summary>
    /// Data source implementation for sending emails via SMTP.
    /// </summary>
    public class SmtpDataSource : IDataSource, IRecordsOwnSends, IEffectKindDeclaring
    {
        /// <summary>Each message submission is one effect; a failure during it is uncertain (route SMTP).</summary>
        public EffectKind WriteEffectKind => EffectKind.EmailSubmit;

        private readonly Dictionary<string, string> _options;
        private readonly IExecutionContext? _context;

        /// <summary>Gets the SMTP host from the connection options.</summary>
        public string Path => _options.TryGetValue("HOST", out var h) ? h : "localhost";

        /// <summary>The options used to create this data source.</summary>
        public Dictionary<string, string>? Options => _options;
        /// <summary>The type name of the connector (SMTP).</summary>
        public string ConnectorType => "SMTP";
        public WriteContract Writes => SmtpConnector.Contract;

        /// <summary>
        /// Initializes a new instance of the <see cref="SmtpDataSource"/> class.
        /// </summary>
        /// <param name="options">SMTP configuration options (HOST, PORT, USERNAME, etc.).</param>
        /// <param name="logger">The logger instance.</param>
        public SmtpDataSource(IExecutionContext context, Dictionary<string, string> options)
        {
            ArgumentNullException.ThrowIfNull(context);
            _context = context;
            _options = options;

            // Security Hardening: egress control
            if (_options.TryGetValue("HOST", out var host))
            {
                ETL_SQL.Core.Governance.ConnectorPolicyAuthorizer.EnforceEnterpriseHost(context, host);
            }
        }

        /// <summary>Reading batches is not supported for SMTP.</summary>
        public IAsyncEnumerable<DataTable> ReadBatches(int batchSize = 10000) =>
            ReadBatches(batchSize, CancellationToken.None);

        public async IAsyncEnumerable<DataTable> ReadBatches(
            int batchSize,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield break; // Read not supported
        }

        /// <summary>Writes batches of data by sending each row as an email.</summary>
        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append = false) =>
            WriteBatches(batches, append, CancellationToken.None);

        public Task WriteBatches(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken) =>
            WriteAsync(batches, append, cancellationToken);

        public async Task<WriteResult> WriteAsync(IAsyncEnumerable<DataTable> batches, bool append, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            long sent = 0;
            if (!append) await TruncateAsync();
            await foreach (var batch in batches.WithCancellation(effectiveCancellationToken))
            {
                foreach (var row in batch.Rows)
                {
                    effectiveCancellationToken.ThrowIfCancellationRequested();
                    await SendEmail(row, effectiveCancellationToken);
                    sent++;
                }
            }
            return new WriteResult(sent);
        }

        /// <summary>Sends a single email based on the data in the provided row.</summary>
        /// <param name="row">Row containing email fields (To, Cc, Subject, Body, etc.).</param>
        public Task SendEmail(Row row) => SendEmail(row, CancellationToken.None);

        public async Task SendEmail(Row row, CancellationToken cancellationToken)
        {
            var effectiveCancellationToken = EffectiveCancellationToken(cancellationToken);
            _context?.RecordSmtpEmailSend();

            // Everything that can fail (address parsing, attachment I/O, the SMTP session) runs inside
            // one try so attachment streams are always released and provider errors leave sanitized.
            var message = new MimeMessage();
            var attachmentStreams = new List<IDisposable>();
            try
            {
                await ComposeAndSendAsync(row, message, attachmentStreams, effectiveCancellationToken);
            }
            catch (Exception ex) when (ex is not ETL_SQL.Core.Common.Exceptions.ExecutionException
                                       && ex is not ETL_SQL.Services.SecurityException
                                       && ex is not OperationCanceledException)
            {
                // COMPAT_BREAK: 0.22.0 — the raw MailKit/MimeKit exception is no longer chained as
                // InnerException and its message is sanitized.
                throw ConnectorExceptionWrapper.Wrap("SMTP", ex);
            }
            finally
            {
                foreach (var stream in attachmentStreams) stream.Dispose();
                message.Dispose();
            }
        }

        private async Task ComposeAndSendAsync(Row row, MimeMessage message, List<IDisposable> attachmentStreams,
            CancellationToken effectiveCancellationToken)
        {
            string from = (row.Columns.TryGetValue("From", out var f) ? f?.ToString() : (_options.TryGetValue("DEFAULT_FROM", out var df) ? df : "etl-sql@localhost")) ?? "etl-sql@localhost";
            message.From.Add(MailboxAddress.Parse(from));

            if (row.Columns.TryGetValue("To", out var to))
            {
                var addrList = to?.ToString()?.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
                foreach (var addr in addrList.Select(a => a.Trim()))
                    if (!string.IsNullOrEmpty(addr)) message.To.Add(MailboxAddress.Parse(addr));
            }

            if (row.Columns.TryGetValue("Cc", out var cc))
            {
                var addrList = cc?.ToString()?.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
                foreach (var addr in addrList.Select(a => a.Trim()))
                    if (!string.IsNullOrEmpty(addr)) message.Cc.Add(MailboxAddress.Parse(addr));
            }

            if (row.Columns.TryGetValue("Bcc", out var bcc))
            {
                var addrList = bcc?.ToString()?.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
                foreach (var addr in addrList.Select(a => a.Trim()))
                    if (!string.IsNullOrEmpty(addr)) message.Bcc.Add(MailboxAddress.Parse(addr));
            }

            message.Subject = (row.Columns.TryGetValue("Subject", out var sub) ? sub?.ToString() : "") ?? "";

            var body = new TextPart("plain")
            {
                Text = (row.Columns.TryGetValue("Body", out var b) ? b?.ToString() : "") ?? ""
            };

            // Handle Attachments
            if (row.Columns.TryGetValue("Attachments", out var att) && att != null)
            {
                var multipart = new Multipart("mixed");
                multipart.Add(body);

                var paths = att.ToString()?.Split(',', ';').Select(p => p.Trim());
                if (paths != null)
                {
                    foreach (var path in paths)
                    {
                        if (string.IsNullOrWhiteSpace(path))
                        {
                            continue;
                        }

                        if (_context == null)
                            throw new InvalidOperationException("Execution context is required for attachment path resolution.");

                        var resolvedPath = _context.ResolvePath(path);
                        _context.SecurityService.ValidatePath(resolvedPath);

                        if (System.IO.File.Exists(resolvedPath))
                        {
                            var ms = new System.IO.MemoryStream();
                            attachmentStreams.Add(ms);
                            await using (var fs = System.IO.File.OpenRead(resolvedPath))
                            {
                                await fs.CopyToAsync(ms, effectiveCancellationToken);
                            }
                            ms.Position = 0;

                            var attachment = new MimePart(MimeTypes.GetMimeType(resolvedPath))
                            {
                                Content = new MimeContent(ms),
                                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                                ContentTransferEncoding = ContentEncoding.Base64,
                                FileName = System.IO.Path.GetFileName(resolvedPath)
                            };
                            multipart.Add(attachment);
                        }
                    }
                }
                message.Body = multipart;
            }
            else
            {
                message.Body = body;
            }

            using var client = new SmtpClient();
            int timeoutSeconds = _options.TryGetValue("TIMEOUT_SECONDS", out var ts) && int.TryParse(ts, out var tVal) ? tVal : 10;
            client.Timeout = timeoutSeconds * 1000;

            string host = _options.TryGetValue("HOST", out var h) ? h : "localhost";
            int port = _options.TryGetValue("PORT", out var p) && int.TryParse(p, out var pt) ? pt : 587; // Security: Default to 587 (STARTTLS) instead of 25 (plaintext)
            bool useSsl = ConnectorOptionValues.IsTrue(_options, "USE_SSL");

            bool hasCredentials = _options.ContainsKey("USERNAME") && _options.ContainsKey("PASSWORD");
            bool allowPlaintextAuth = ConnectorOptionValues.IsTrue(_options, "ALLOW_PLAINTEXT_AUTH");
            try
            {
                await client.ConnectAsync(host, port, TlsMode(useSsl, port, hasCredentials, allowPlaintextAuth), effectiveCancellationToken);
            }
            catch (NotSupportedException) when (!useSsl && hasCredentials && !allowPlaintextAuth)
            {
                // MailKit refuses before AUTH when STARTTLS is required but not offered.
                throw new ExecutionException(
                    $"SMTP server '{host}' on port {port} does not offer STARTTLS, so USERNAME and PASSWORD were not sent. " +
                    "Use the server's TLS port with USE_SSL = TRUE, or set ALLOW_PLAINTEXT_AUTH = ON to send the login in clear text.");
            }

            if (_options.TryGetValue("USERNAME", out var user) && _options.TryGetValue("PASSWORD", out var pass))
            {
                if (!client.IsSecure)
                    _context?.Logger.Warning(
                        $"SMTP server '{host}' did not start TLS; the login is sent in clear text because ALLOW_PLAINTEXT_AUTH = ON.");
                if (pass.StartsWith("ENC:") && _context != null)
                {
                    pass = _context.DecryptValue(pass) ?? "";
                }
                await client.AuthenticateAsync(user, pass, effectiveCancellationToken);
            }

            await MutationGuard.SendAsync(EffectKind.EmailSubmit, this, () => client.SendAsync(message, effectiveCancellationToken));
            await client.DisconnectAsync(true, effectiveCancellationToken);
        }

        public Task TruncateAsync() => Task.CompletedTask;

        /// <summary>
        /// USE_SSL = TRUE requires TLS: implicit TLS on 465, otherwise STARTTLS that must succeed. The
        /// boolean overload of ConnectAsync meant implicit TLS on every port, which fails on 587 (the
        /// documented pairing), and FALSE meant STARTTLS only when offered, which a man in the middle
        /// can strip. FALSE keeps that opportunistic behavior for relays without TLS.
        /// </summary>
        internal static SecureSocketOptions TlsMode(bool useSsl, int port) => TlsMode(useSsl, port, false, false);

        /// <summary>
        /// With USERNAME and PASSWORD, TLS is required even without USE_SSL (TODO CR02): the login is
        /// never sent to a server that did not start TLS. ALLOW_PLAINTEXT_AUTH = ON keeps the old
        /// opportunistic behavior, and an unauthenticated relay keeps it too.
        /// </summary>
        // COMPAT_BREAK: 0.24. Credentials over SMTP require TLS unless ALLOW_PLAINTEXT_AUTH = ON.
        internal static SecureSocketOptions TlsMode(bool useSsl, int port, bool hasCredentials, bool allowPlaintextAuth) =>
            !useSsl && !(hasCredentials && !allowPlaintextAuth) ? SecureSocketOptions.StartTlsWhenAvailable
            : port == 465 ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;

        public Task<IEnumerable<string>> GetColumnsAsync() => Task.FromResult(new[] { "To", "From", "Cc", "Bcc", "Subject", "Body", "Attachments" }.AsEnumerable());

        public object? Snapshot() => null;
        public void Restore(object? snapshot) { }

        public IDataSource WithTable(string tableName) => this;

        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
        }

        private CancellationToken EffectiveCancellationToken(CancellationToken cancellationToken) =>
            cancellationToken.CanBeCanceled ? cancellationToken : (_context?.CancellationToken ?? CancellationToken.None);
    }
}
