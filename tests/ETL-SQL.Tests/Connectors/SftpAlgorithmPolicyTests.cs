using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Connectors;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Diagnostics;
using ETL_SQL.Data;
using Moq;
using Renci.SshNet;
using Xunit;

namespace ETL_SQL.Tests.Connectors;

/// <summary>#289: which SSH algorithms an SFTP connection offers. The lists are written out so a library update that adds or drops one is noticed.</summary>
[Trait("CompatBreak", "0.24")]
public class SftpAlgorithmPolicyTests
{
    private static readonly string[] PostQuantum = ["mlkem768x25519-sha256", "sntrup761x25519-sha512", "sntrup761x25519-sha512@openssh.com"];

    private static Renci.SshNet.ConnectionInfo Info(SftpAlgorithmPolicy policy)
    {
        var info = new Renci.SshNet.ConnectionInfo("host", "user", new PasswordAuthenticationMethod("user", "pw"));
        policy.ApplyTo(info);
        return info;
    }

    [Fact]
    public void Default_OffersOnlyCurrentAlgorithms_PostQuantumFirst()
    {
        var info = Info(new SftpAlgorithmPolicy());

        Assert.Equal(
            PostQuantum.Concat(["curve25519-sha256", "curve25519-sha256@libssh.org", "ecdh-sha2-nistp256", "ecdh-sha2-nistp384",
                "ecdh-sha2-nistp521", "diffie-hellman-group-exchange-sha256", "diffie-hellman-group16-sha512",
                "diffie-hellman-group18-sha512", "diffie-hellman-group14-sha256"]),
            info.KeyExchangeAlgorithms.Keys);
        Assert.Equal(
            ["ssh-ed25519-cert-v01@openssh.com", "ecdsa-sha2-nistp256-cert-v01@openssh.com", "ecdsa-sha2-nistp384-cert-v01@openssh.com",
                "ecdsa-sha2-nistp521-cert-v01@openssh.com", "rsa-sha2-512-cert-v01@openssh.com", "rsa-sha2-256-cert-v01@openssh.com",
                "ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521", "rsa-sha2-512", "rsa-sha2-256"],
            info.HostKeyAlgorithms.Keys);
        Assert.Equal(
            ["aes128-ctr", "aes192-ctr", "aes256-ctr", "aes128-gcm@openssh.com", "aes256-gcm@openssh.com", "chacha20-poly1305@openssh.com"],
            info.Encryptions.Keys);
        Assert.Equal(
            ["hmac-sha2-256", "hmac-sha2-512", "hmac-sha2-256-etm@openssh.com", "hmac-sha2-512-etm@openssh.com"],
            info.HmacAlgorithms.Keys);
    }

    [Fact]
    public void Legacy_OffersEverythingTheLibraryHas()
    {
        var all = new Renci.SshNet.ConnectionInfo("host", "user", new PasswordAuthenticationMethod("user", "pw"));
        var info = Info(new SftpAlgorithmPolicy(Legacy: true));

        Assert.Equal(all.KeyExchangeAlgorithms.Keys, info.KeyExchangeAlgorithms.Keys);
        Assert.Equal(all.HostKeyAlgorithms.Keys, info.HostKeyAlgorithms.Keys);
        Assert.Equal(all.Encryptions.Keys, info.Encryptions.Keys);
        Assert.Equal(all.HmacAlgorithms.Keys, info.HmacAlgorithms.Keys);
        Assert.Contains("3des-cbc", info.Encryptions.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequirePostQuantum_OffersOnlyPostQuantumKeyExchange(bool legacy) =>
        Assert.Equal(PostQuantum, Info(new SftpAlgorithmPolicy(legacy, RequirePostQuantum: true)).KeyExchangeAlgorithms.Keys);

    [Theory]
    [InlineData("ON", true)]
    [InlineData("true", true)]
    [InlineData("OFF", false)]
    [InlineData("False", false)]
    public void Options_AreRead(string value, bool expected)
    {
        var policy = SftpAlgorithmPolicy.FromOptions(new Dictionary<string, string> { ["LEGACY_ALGORITHMS"] = value, ["REQUIRE_PQ_KEX"] = value });
        Assert.Equal(new SftpAlgorithmPolicy(expected, expected), policy);
    }

    [Theory]
    [InlineData("LEGACY_ALGORITHMS")]
    [InlineData("REQUIRE_PQ_KEX")]
    public void AnUnknownValue_IsRefused_RatherThanReadAsOff(string option)
    {
        var error = Assert.Throws<ExecutionException>(() =>
            SftpAlgorithmPolicy.FromOptions(new Dictionary<string, string> { [option] = "enabled" }));
        Assert.Contains(option, error.Message);
    }

    [Theory]
    [InlineData("ON", 1)]
    [InlineData("OFF", 0)]
    public void Legacy_IsLogged_WhenTheConnectionIsCreated(string value, int warnings)
    {
        var logger = new Mock<ILogger>();
        var context = new Mock<IExecutionContext>();
        context.SetupGet(c => c.Logger).Returns(logger.Object);
        context.SetupGet(c => c.SecurityService).Returns(new ETL_SQL.Services.SecurityService(NullLogger.Instance));
        context.SetupGet(c => c.ServiceProvider).Returns(new Mock<IServiceProvider>().Object);

        new SftpConnector().CreateDataSource(context.Object, "sftp.example.com",
            new Dictionary<string, string> { ["USER"] = "u", ["LEGACY_ALGORITHMS"] = value });

        var logged = logger.Invocations.Count(i => i.Method.Name == nameof(ILogger.Warning) && $"{i.Arguments[0]}".Contains("LEGACY_ALGORITHMS"));
        Assert.Equal(warnings, logged);
    }

    [Fact]
    public async Task Diagnostics_ReportAnUnknownValue_InsteadOfFailing()
    {
        var steps = await new SftpConnector().DiagnoseAuthenticationAsync(new("a", "SFTP", "localhost",
            new Dictionary<string, string> { ["USER"] = "u", ["PASSWORD"] = "p", ["REQUIRE_PQ_KEX"] = "enabled" }, 5));
        var step = Assert.Single(steps, s => s.Status == DiagnosticStatus.Failed);
        Assert.Equal("KEY_EXCHANGE", step.Layer);
        Assert.Contains("REQUIRE_PQ_KEX", step.Detail);
    }

    [Fact]
    public void NoOptions_MeansTheHardenedDefault() => Assert.Equal(new SftpAlgorithmPolicy(), SftpAlgorithmPolicy.FromOptions(null));
}
