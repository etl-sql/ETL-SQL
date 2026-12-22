using System;
using System.IO;
using System.Linq;
using System.Text;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Governance;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Security.AllowDenyList;

public class LocalConfigurationTests
{
    private static SecurityService Load(string settings)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"Security\":{" + settings + "}}"));
        using var config = (ConfigurationRoot)new ConfigurationBuilder().AddJsonStream(stream).Build();
        var service = new SecurityService(NullLogger.Instance);
        service.UpdateFromConfiguration(config);
        return service;
    }

    [Theory]
    [InlineData("", "*")]
    [InlineData("\"AllowedHosts\":[]", null)]
    [InlineData("\"AllowedHosts\":[\"*\"]", "*")]
    [InlineData("\"AllowedHosts\":[\"example.org\"]", "example.org")]
    [Trait("CompatBreak", "0.24")]
    public void Hosts(string settings, string? expected)
    {
        var hosts = Load(settings).AllowedHosts;
        if (expected is null) Assert.Empty(hosts);
        else Assert.Equal(expected, Assert.Single(hosts));
    }

    [Theory]
    [InlineData("PathProtectionMode", "\"0\"")]
    [InlineData("PathProtectionMode", "\"2\"")]
    [InlineData("PathProtectionMode", "\"invalid-private\"")]
    [InlineData("PathProtectionMode", "\"Defined,Restricted\"")]
    [InlineData("AllowedHosts", "[\"invalid-private/path\"]")]
    [InlineData("AllowedHosts", "\"invalid-private\"")]
    [InlineData("DeniedEgressRanges", "[\"invalid-private\"]")]
    [InlineData("EgressFenceExemptions", "[\"invalid-private/path\"]")]
    [Trait("CompatBreak", "0.24")]
    public void InvalidSetting(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Load($"\"{key}\":{value}"));
        Assert.Contains("Security:" + key, error.Message);
        Assert.DoesNotContain("invalid-private", error.Message);
    }

    [Theory]
    [InlineData("unRESTRICTED", PathProtectionMode.Unrestricted)]
    [InlineData("Restricted", PathProtectionMode.Restricted)]
    [InlineData("defined", PathProtectionMode.Defined)]
    public void NamedMode(string name, PathProtectionMode expected)
    {
        Assert.Equal(expected, Load($"\"PathProtectionMode\":\"{name}\"").ProtectionMode);
    }

    [Theory]
    [InlineData("[]", "[]", "")]
    [InlineData("[]", "[\"only.example\"]", "only.example")]
    [InlineData("[\"middle.example\"]", "[\"only.example\"]", "only.example,tail.example")]
    public void EmptyLayerStopsInheritance(string middle, string top, string expected)
    {
        static MemoryStream Layer(string list) =>
            new(Encoding.UTF8.GetBytes("{\"Security\":{\"AllowedHosts\":" + list + "}}"));
        using var first = Layer("[\"*\",\"tail.example\"]");
        using var second = Layer(middle);
        using var third = Layer(top);
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddJsonStream(first).AddJsonStream(second).AddJsonStream(third).Build();
        var service = new SecurityService(NullLogger.Instance);
        service.UpdateFromConfiguration(config);
        Assert.Equal(expected, string.Join(",", service.AllowedHosts.OrderBy(host => host)));
    }

    [Fact]
    public void LaterValidModeCannotHideAnInvalidSource()
    {
        const string key = "Security:PathProtectionMode";
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>(key, "0") })
            .AddInMemoryCollection(new[] { new System.Collections.Generic.KeyValuePair<string, string?>(key, "Restricted") })
            .Build();
        var service = new SecurityService(NullLogger.Instance);
        Assert.Throws<InvalidOperationException>(() => service.UpdateFromConfiguration(config));
    }

    [Fact]
    public void OnlyExactExemptionsSurvive()
    {
        try
        {
            Load("\"EgressFenceExemptions\":[\"*\",\"example.org\"],\"DeniedEgressRanges\":[\"192.0.2.0/24\"]");
            Assert.Equal("example.org", Assert.Single(InfrastructureEgressFence.Exemptions));
            Assert.Single(InfrastructureEgressFence.DeniedRanges);
        }
        finally
        {
            InfrastructureEgressFence.SetLocalExemptions(null);
            InfrastructureEgressFence.SetLocalDeniedRanges(null);
        }
    }
}
