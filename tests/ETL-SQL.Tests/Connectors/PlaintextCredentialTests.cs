using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Analysis.Linting;
using ETL_SQL.Analysis.Linting.Rules;
using ETL_SQL.Common;
using ETL_SQL.Connectors;
using ETL_SQL.Connectors.Email;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Data;
using MailKit.Security;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>
/// Credentials never cross the network in clear text unless the script says so (TODO CR02). Measured
/// before the fix: SMTP with USERNAME and PASSWORD used STARTTLS only when the server offered it, so a
/// man in the middle who removed the offer received the password; FTP sent USER and PASSWORD in clear
/// text by default.
/// </summary>
[Trait("Connector", "MULTIPLE")]
[Trait("CompatBreak", "0.24.0")]
public sealed class PlaintextCredentialTests
{
    // ── SMTP mode matrix ─────────────────────────────────────────────────────────────

    [Theory]
    // USE_SSL = TRUE: unchanged, TLS is required.
    [InlineData(true, 587, true, false, SecureSocketOptions.StartTls)]
    [InlineData(true, 465, true, false, SecureSocketOptions.SslOnConnect)]
    [InlineData(true, 587, false, false, SecureSocketOptions.StartTls)]
    // Credentials without USE_SSL: TLS is now required.
    [InlineData(false, 587, true, false, SecureSocketOptions.StartTls)]
    [InlineData(false, 25, true, false, SecureSocketOptions.StartTls)]
    [InlineData(false, 465, true, false, SecureSocketOptions.SslOnConnect)]
    // Credentials with the opt-out: today's opportunistic STARTTLS.
    [InlineData(false, 587, true, true, SecureSocketOptions.StartTlsWhenAvailable)]
    // No credentials (an internal relay): unchanged.
    [InlineData(false, 25, false, false, SecureSocketOptions.StartTlsWhenAvailable)]
    [InlineData(false, 587, false, true, SecureSocketOptions.StartTlsWhenAvailable)]
    public void Smtp_TlsMode_Matrix(bool useSsl, int port, bool hasCredentials, bool allowPlaintextAuth, SecureSocketOptions expected)
    {
        Assert.Equal(expected, SmtpDataSource.TlsMode(useSsl, port, hasCredentials, allowPlaintextAuth));
    }

    /// <summary>
    /// A minimal SMTP server that never offers STARTTLS and accepts any AUTH PLAIN. It records the
    /// commands it received so a test can see whether the password was sent.
    /// </summary>
    internal sealed class PlainSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public ConcurrentQueue<string> Commands { get; } = new();
        /// <summary>The header and body lines of every message.</summary>
        public ConcurrentQueue<string> MessageLines { get; } = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public PlainSmtpServer()
        {
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var reader = new StreamReader(stream, Encoding.ASCII);
                var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 localhost test");
                var inData = false;
                while (await reader.ReadLineAsync() is { } line)
                {
                    if (inData)
                    {
                        if (line == ".") { inData = false; await writer.WriteLineAsync("250 queued"); }
                        else MessageLines.Enqueue(line);
                        continue;
                    }
                    Commands.Enqueue(line);
                    var verb = line.Split(' ')[0].ToUpperInvariant();
                    switch (verb)
                    {
                        case "EHLO":
                            await writer.WriteLineAsync("250-localhost");
                            await writer.WriteLineAsync("250 AUTH PLAIN");
                            break;
                        case "AUTH": await writer.WriteLineAsync("235 ok"); break;
                        case "DATA": inData = true; await writer.WriteLineAsync("354 go"); break;
                        case "QUIT": await writer.WriteLineAsync("221 bye"); return;
                        default: await writer.WriteLineAsync("250 ok"); break;
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await _loop;
        }
    }

    /// <summary>A real engine context (connectors check host policy through it) and the warnings it logs.</summary>
    private static (IExecutionContext Context, List<string> Warnings) Context()
    {
        var services = ETL_SQL.App.DependencyInjectionSetup.BuildServiceProvider();
        var messages = new List<string>();
        Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<ILogger>(services).OnMessage += (message, _, color) => { if (color == ConsoleColor.Yellow) lock (messages) messages.Add(message); };
        return (Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<ETL_SQL.Engine.Evaluator>(services), messages);
    }

    private static Row Mail()
    {
        var row = new Row();
        row["To"] = "ops@example.test";
        row["From"] = "etl@example.test";
        row["Subject"] = "cr02";
        row["Body"] = "body";
        return row;
    }

    [Fact]
    public async Task Smtp_CredentialsToAServerWithoutStartTls_FailBeforeSendingThePassword()
    {
        await using var server = new PlainSmtpServer();
        var (context, _) = Context();
        var smtp = new SmtpDataSource(context, new Dictionary<string, string>
        {
            ["HOST"] = "127.0.0.1",
            ["PORT"] = server.Port.ToString(),
            ["USERNAME"] = "etl",
            ["PASSWORD"] = "synthetic-password",
        });

        var error = await Assert.ThrowsAsync<ExecutionException>(() => smtp.SendEmail(Mail()));
        Assert.Contains("ALLOW_PLAINTEXT_AUTH", error.Message);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Smtp_CredentialsWithTheOptOut_SendAndWarn()
    {
        await using var server = new PlainSmtpServer();
        var (context, warnings) = Context();
        var smtp = new SmtpDataSource(context, new Dictionary<string, string>
        {
            ["HOST"] = "127.0.0.1",
            ["PORT"] = server.Port.ToString(),
            ["USERNAME"] = "etl",
            ["PASSWORD"] = "synthetic-password",
            ["ALLOW_PLAINTEXT_AUTH"] = "ON",
        });

        await smtp.SendEmail(Mail());
        Assert.Contains(server.Commands, c => c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(warnings, w => w.Contains("clear text", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Smtp_RelayWithoutCredentials_StillSendsWithoutTls()
    {
        await using var server = new PlainSmtpServer();
        var (context, _) = Context();
        var smtp = new SmtpDataSource(context, new Dictionary<string, string>
        {
            ["HOST"] = "127.0.0.1",
            ["PORT"] = server.Port.ToString(),
        });

        await smtp.SendEmail(Mail());
        Assert.Contains(server.Commands, c => c.StartsWith("DATA", StringComparison.OrdinalIgnoreCase));
    }

    // ── FTP ──────────────────────────────────────────────────────────────────────────

    private static Dictionary<string, string> Ftp(params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string> { ["USER"] = "etl", ["PASSWORD"] = "synthetic-password" };
        foreach (var (key, value) in extra) options[key] = value;
        return options;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("OFF")]
    [InlineData("FALSE")]
    public void Ftp_CredentialsWithoutTls_AreRefused(string? useSsl)
    {
        var (context, _) = Context();
        var options = useSsl == null ? Ftp() : Ftp(("USE_SSL", useSsl));
        var error = Assert.Throws<ExecutionException>(() => new FtpConnector().CreateDataSource(context, "ftp.example.test", options));
        Assert.Contains("ALLOW_PLAINTEXT_AUTH", error.Message);
        Assert.Contains("USE_SSL", error.Message);
    }

    [Theory]
    [InlineData("EXPLICIT")]
    [InlineData("IMPLICIT")]
    [InlineData("ON")]
    public void Ftp_CredentialsWithTls_AreAccepted(string useSsl)
    {
        var (context, warnings) = Context();
        new FtpConnector().CreateDataSource(context, "ftp.example.test", Ftp(("USE_SSL", useSsl)));
        Assert.Empty(warnings);
    }

    [Fact]
    public void Ftp_CredentialsWithTheOptOut_AreAcceptedWithAWarning()
    {
        var (context, warnings) = Context();
        new FtpConnector().CreateDataSource(context, "ftp.example.test", Ftp(("ALLOW_PLAINTEXT_AUTH", "ON")));
        Assert.Contains(warnings, w => w.Contains("clear text", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Ftp_ConnectorBuiltFromConfiguration_RefusesALoginWithoutTls()
    {
        // Security review: the TUI and Orchestrator register FtpConnector(host, user, password) from
        // configuration, which never went through CreateDataSource. Port 1 has no server; the check
        // must fail before the connection is tried.
        var connector = new FtpConnector("127.0.0.1", "etl", "synthetic-password", 1);
        var error = await Assert.ThrowsAsync<ExecutionException>(async () =>
        {
            await foreach (var _ in connector.ListFilesAsync("/")) { }
        });
        Assert.Contains("clear text", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("FTP")]
    public void Ftp_AnonymousLogin_NeedsNoTls(string user)
    {
        var (context, _) = Context();
        new FtpConnector().CreateDataSource(context, "ftp.example.test",
            new Dictionary<string, string> { ["USER"] = user, ["PASSWORD"] = "guest@example.test" });
    }

    // ── Legacy fingerprint pins (Gemini audit note) ──────────────────────────────────

    [Theory]
    [InlineData("SHA1:AA:BB", true)]
    [InlineData("sha-1:aabb", true)]
    [InlineData("SHA256:AABB", false)]
    [InlineData("AABBCC", false)]
    public void Ftp_Sha1CertificatePin_IsLegacy(string pin, bool legacy)
    {
        Assert.Equal(legacy, FtpConnector.IsLegacyFingerprintPin(pin));
    }

    [Theory]
    [InlineData("MD5:aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99", true)]
    [InlineData("aa:bb:cc:dd:ee:ff:00:11:22:33:44:55:66:77:88:99", true)]
    [InlineData("aabbccddeeff00112233445566778899", true)]
    [InlineData("SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU", false)]
    [InlineData("47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU", false)]
    public void Sftp_Md5HostKeyPin_IsLegacy(string pin, bool legacy)
    {
        Assert.Equal(legacy, SftpConnector.IsLegacyFingerprintPin(pin));
    }

    [Fact]
    public void Ftp_Sha1Pin_LogsADeprecationWarning()
    {
        var (context, warnings) = Context();
        new FtpConnector().CreateDataSource(context, "ftp.example.test",
            Ftp(("USE_SSL", "EXPLICIT"), ("CERT_FINGERPRINT", "SHA1:AABBCCDDEEFF00112233445566778899AABBCCDD")));
        Assert.Contains(warnings, w => w.Contains("SHA-256", StringComparison.Ordinal));
    }

    // ── Linter ───────────────────────────────────────────────────────────────────────

    private static async Task<List<LintResult>> Lint(string sql)
    {
        var linter = new Linter();
        linter.AddRule(new ConnectionTransportSecurityRule());
        var script = new Parser(new Lexer(sql).Tokenize()).Parse();
        return (await linter.AnalyzeAsync(script, new DefaultLintContext())).ToList();
    }

    [Theory]
    [InlineData("CREATE CONNECTION m AS SMTP(HOST='mail', USERNAME='u', PASSWORD='p', ALLOW_PLAINTEXT_AUTH='ON');")]
    [InlineData("CREATE CONNECTION f AS FTP('ftp.example.test', USER='u', PASSWORD='p', ALLOW_PLAINTEXT_AUTH='ON');")]
    public async Task Linter_WarnsWhenCredentialsMayTravelInClearText(string sql)
    {
        var result = Assert.Single(await Lint(sql));
        Assert.Equal(LintSeverity.Warning, result.Severity);
        Assert.Contains("ALLOW_PLAINTEXT_AUTH", result.Message);
    }

    [Theory]
    [InlineData("CREATE CONNECTION f AS FTP('ftp.example.test', USER='u', PASSWORD='p');")]
    [InlineData("CREATE CONNECTION f AS FTP('ftp.example.test', USER='u', PASSWORD='p', USE_SSL='OFF');")]
    public async Task Linter_ErrorsWhenFtpCredentialsHaveNoTlsAndNoOptOut(string sql)
    {
        var result = Assert.Single(await Lint(sql));
        Assert.Equal(LintSeverity.Error, result.Severity);
    }

    [Theory]
    [InlineData("CREATE CONNECTION m AS SMTP(HOST='mail', USERNAME='u', PASSWORD='p');")]
    [InlineData("CREATE CONNECTION m AS SMTP(HOST='mail', USERNAME='u', PASSWORD='p', USE_SSL='TRUE');")]
    [InlineData("CREATE CONNECTION f AS FTP('ftp.example.test', USER='u', PASSWORD='p', USE_SSL='EXPLICIT');")]
    [InlineData("CREATE CONNECTION f AS FTP('ftp.example.test', USER='anonymous', PASSWORD='me@example.test');")]
    [InlineData("CREATE CONNECTION m AS SMTP(HOST='relay');")]
    public async Task Linter_IsQuietWhenTlsIsRequired(string sql)
    {
        Assert.Empty(await Lint(sql));
    }
}
