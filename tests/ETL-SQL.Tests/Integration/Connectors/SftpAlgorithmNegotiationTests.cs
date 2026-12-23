using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using ETL_SQL.App;
using ETL_SQL.Connectors;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Diagnostics;
using ETL_SQL.Core.Parser;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Integration.Connectors;

/// <summary>#289: what SFTP connections negotiate with a real OpenSSH 10.3 server, pinned by digest.</summary>
[Trait("Category", "Integration")]
[Trait("Connector", "SFTP")]
public sealed class SftpAlgorithmNegotiationTests : IDisposable
{
    private const string Image = "lscr.io/linuxserver/openssh-server@sha256:a4fbc36e47f31ff1c2283d010e71f8b6579e546b4cba90dde14610eeb710dc05";
    private const string LegacyOnly = "-o KexAlgorithms=diffie-hellman-group14-sha1 -o HostKeyAlgorithms=ssh-rsa -o Ciphers=3des-cbc -o MACs=hmac-sha1";
    private const string NoPostQuantum = "-o KexAlgorithms=curve25519-sha256";

    private readonly string _dir = Directory.CreateTempSubdirectory("etlsql-sftp-alg-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<IContainer> Server(string sshdOptions, string authorizedKey = "")
    {
        var setup = "adduser -D -h /srv/u u && echo 'u:pw' | chpasswd && mkdir -p /srv/u/.ssh && echo '" + authorizedKey + "' > /srv/u/.ssh/authorized_keys"
            + " && chown -R u /srv/u/.ssh && chmod 700 /srv/u/.ssh && chmod 600 /srv/u/.ssh/authorized_keys && ssh-keygen -A"
            + " && exec /usr/sbin/sshd.pam -D -e -p 22 -o PasswordAuthentication=yes " + sshdOptions;
        var container = new ContainerBuilder(Image)
            .WithEntrypoint("/bin/sh", "-c").WithCommand(setup)
            .WithPortBinding(22, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening on"))
            .Build();
        await container.StartAsync();
        return container;
    }

    private static SftpConnector Connect(IContainer server, SftpAlgorithmPolicy policy, string? keyFile = null) =>
        new(null, server.Hostname, server.GetMappedPublicPort(22), "u", keyFile == null ? "pw" : null, keyFile, null, 30,
            policy, allowUnpinnedHostKey: true);

    private static async Task<string> Negotiate(IContainer server, SftpAlgorithmPolicy policy, string? keyFile = null)
    {
        await using var sftp = Connect(server, policy, keyFile);
        await foreach (var _ in sftp.ListFilesAsync(".")) { }
        return sftp.NegotiatedAlgorithms!;
    }

    [Fact]
    public async Task ACurrentServer_NegotiatesPostQuantumKeyExchange_ByDefaultAndWhenRequired()
    {
        await using var server = await Server("");

        foreach (var policy in new[] { new SftpAlgorithmPolicy(), new SftpAlgorithmPolicy(RequirePostQuantum: true), new SftpAlgorithmPolicy(Legacy: true) })
        {
            var negotiated = await Negotiate(server, policy);
            Assert.Contains("mlkem768x25519-sha256", negotiated);
            Assert.DoesNotContain("sha1", negotiated);
            Assert.DoesNotContain("cbc", negotiated);
        }
    }

    [Fact]
    public async Task ALegacyServer_IsRefusedByDefault_AndReachedWithLegacyAlgorithms()
    {
        await using var server = await Server(LegacyOnly);

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => Negotiate(server, new SftpAlgorithmPolicy()));
        Assert.Contains("LEGACY_ALGORITHMS", refused.ToString());

        var negotiated = await Negotiate(server, new SftpAlgorithmPolicy(Legacy: true));
        foreach (var name in new[] { "diffie-hellman-group14-sha1", "ssh-rsa", "3des-cbc", "hmac-sha1" })
            Assert.Contains(name, negotiated);
    }

    [Fact]
    public async Task AServerWithoutPostQuantum_WorksByDefault_AndIsRefusedWhenRequired()
    {
        await using var server = await Server(NoPostQuantum);

        Assert.Contains("curve25519-sha256", await Negotiate(server, new SftpAlgorithmPolicy()));

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => Negotiate(server, new SftpAlgorithmPolicy(Legacy: true, RequirePostQuantum: true)));
        Assert.Contains("REQUIRE_PQ_KEX", refused.ToString());
        Assert.DoesNotContain("Set LEGACY_ALGORITHMS", refused.ToString()); // that would not help here
    }

    [Fact]
    public async Task AnRsaKeyIsNeverUsedWithASha1Signature_UnlessLegacyIsOn()
    {
        using var rsa = RSA.Create(2048);
        var keyFile = Path.Combine(_dir, "id_rsa.pem");
        await File.WriteAllTextAsync(keyFile, rsa.ExportRSAPrivateKeyPem());
        await using var sha1Only = await Server("-o PubkeyAcceptedAlgorithms=ssh-rsa", OpenSshPublicKey(rsa));
        await using var current = await Server("", OpenSshPublicKey(rsa));

        await Assert.ThrowsAnyAsync<Exception>(() => Negotiate(sha1Only, new SftpAlgorithmPolicy(), keyFile));
        await Negotiate(sha1Only, new SftpAlgorithmPolicy(Legacy: true), keyFile);
        await Negotiate(current, new SftpAlgorithmPolicy(), keyFile);
    }

    [Fact]
    public async Task AScriptsOptions_ReachTheConnection()
    {
        await using var server = await Server(LegacyOnly);
        string Script(string options) => $"""
            CREATE CONNECTION old AS SFTP(HOST='{server.Hostname}', PORT={server.GetMappedPublicPort(22)}, USER='u', PASSWORD='pw', ALLOW_UNPINNED_HOST_KEY=ON{options});
            SEND FILE '{Path.Combine(_dir, "f.txt").Replace('\\', '/')}' TO '/srv/u/f.txt' AT old;
            """;
        await File.WriteAllTextAsync(Path.Combine(_dir, "f.txt"), "hello");

        async Task<Exception?> Run(string sql)
        {
            await using var ev = DependencyInjectionSetup.BuildServiceProvider().GetRequiredService<ETL_SQL.Engine.Evaluator>();
            return await Record.ExceptionAsync(() => ev.Evaluate(new Parser(new Lexer(sql).Tokenize(), sql).Parse()));
        }

        Assert.Contains("LEGACY_ALGORITHMS", (await Run(Script("")))?.ToString() ?? "succeeded");
        Assert.Null(await Run(Script(", LEGACY_ALGORITHMS=ON")));
    }

    [Fact]
    public async Task Diagnostics_NameTheAlgorithmMismatch_AndHonorTheOptions()
    {
        await using var server = await Server(LegacyOnly);
        Task<System.Collections.Generic.IReadOnlyList<DiagnosticStep>> Diagnose(string legacy) =>
            new SftpConnector().DiagnoseAuthenticationAsync(new("a", "SFTP", server.Hostname, new System.Collections.Generic.Dictionary<string, string>
            {
                ["PORT"] = server.GetMappedPublicPort(22).ToString(),
                ["USER"] = "u",
                ["PASSWORD"] = "pw",
                ["LEGACY_ALGORITHMS"] = legacy
            }, 10));

        var refused = Assert.Single(await Diagnose("OFF"), s => s.Status == DiagnosticStatus.Failed);
        Assert.Equal("KEY_EXCHANGE", refused.Layer);
        Assert.Contains("LEGACY_ALGORITHMS", refused.Remedy);
        Assert.Contains(await Diagnose("ON"), s => s is { Layer: "AUTH", Status: DiagnosticStatus.Ok });
    }

    private static string OpenSshPublicKey(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        static byte[] Field(byte[] data) => [.. BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(data.Length)), .. data];
        static byte[] Integer(byte[] data) => Field(data[0] >= 0x80 ? [0, .. data] : data);
        return "ssh-rsa " + Convert.ToBase64String([.. Field("ssh-rsa"u8.ToArray()), .. Integer(p.Exponent!), .. Integer(p.Modulus!)]);
    }
}
