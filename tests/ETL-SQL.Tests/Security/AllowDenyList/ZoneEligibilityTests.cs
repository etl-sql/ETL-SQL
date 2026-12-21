using System;
using System.Collections.Generic;
using System.IO;
using ETL_SQL.Common;
using ETL_SQL.Core.Governance;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Security.AllowDenyList;

public sealed class ZoneEligibilityTests
{
    private static SecurityService Load(string zone)
    {
        var service = new SecurityService(NullLogger.Instance) { IsTestMode = false };
        using var config = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:PathProtectionMode"] = "Defined",
            ["Security:ApprovedSafeZones:0"] = zone
        }).Build();
        service.UpdateFromConfiguration(config);
        return service;
    }

    [Fact]
    public void EnterpriseRootsDoNotGrantLocalAccess()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\Data" : "/var/mydir";
        var document = new OrganizationPolicyDocument
        {
            Filesystem = new FilesystemPolicySection { ApprovedRoots = [root] }
        };
        var values = EnterprisePolicyConfiguration.Flatten(document.ToPolicyValues());
        using var config = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var security = new SecurityService(NullLogger.Instance)
        {
            IsTestMode = false,
            ProtectionMode = PathProtectionMode.Defined
        };
        security.UpdateFromConfiguration(config);
        Assert.Empty(security.ApprovedSafeZones);
        Assert.Throws<SecurityException>(() => security.ValidatePath(Path.Combine(root, "input.csv")));
        Assert.Equal(root, values["Security:EnterpriseApprovedRoots:0"]);
    }

    private sealed class Installed(string folder) : IInstallerRegistry
    {
        public IReadOnlyDictionary<string, string> ReadInstallValues() =>
            new Dictionary<string, string> { ["InstallFolder"] = folder };
    }

    [Fact]
    public void InstallerExceptionRequiresTheMatchingRegistryProvider()
    {
        var folder = OperatingSystem.IsWindows() ? @"C:\Program Files\ETL-SQL" : "/opt/etl-sql";
        var builder = new ConfigurationBuilder();
        builder.Add(new InstallerRegistryConfigurationSource(folder, new Installed(folder)));
        using var config = (ConfigurationRoot)builder.Build();
        var security = new SecurityService(NullLogger.Instance)
        {
            IsTestMode = false,
            ProtectionMode = PathProtectionMode.Defined
        };
        security.UpdateFromConfiguration(config);
        Assert.Contains(folder, security.ApprovedSafeZones);
        security.ValidatePath(Path.Combine(folder, "data.csv"));
        if (OperatingSystem.IsWindows())
        {
            using var fake = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { [InstallerRegistryConfigurationSource.SafeZoneKey] = folder }).Build();
            Assert.Throws<SecurityException>(() => security.UpdateFromConfiguration(fake));
        }
    }

    [SymlinkFact]
    public void ResolvesZoneLinksBeforeEligibilityAndMatching()
    {
        var root = Directory.CreateTempSubdirectory("zone-links-");
        try
        {
            var target = root.CreateSubdirectory("data");
            var alias = Directory.CreateSymbolicLink(Path.Combine(root.FullName, "alias"), target.FullName);
            var service = Load(alias.FullName);
            service.ValidatePath(Path.Combine(target.FullName, "data.csv"));
            var denied = root.CreateSubdirectory(".ssh");
            var link = Directory.CreateSymbolicLink(Path.Combine(root.FullName, "denied"), denied.FullName);
            Assert.Throws<SecurityException>(() => Load(link.FullName));
            Assert.False(service.TryAddScriptZone(link.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    public static IEnumerable<object[]> Forbidden()
    {
        yield return ["relative"];
        yield return [Path.GetPathRoot(Path.GetTempPath())!];
        yield return [Path.Combine(Path.GetTempPath(), ".ssh", "sub")];
        string[] paths = OperatingSystem.IsWindows()
            ? [@"C:\WINDOWS\Temp", @"C:\ProgramData", @"C:\ProgramData\Microsoft\Data", @"C:\PROGRA~1\Data", @"C:\Data\SAMPLE~1\input",
                @"C:\Data.", @"C:\Data ", @"C:\Data:stream", @"\\?\C:\Windows", @"\\server\C$\Data", @"\\server\share"]
            : ["/var", "/var/log", "/var/lib/other", "/etc/x", "/usr/share", "/proc", "/dev", "/root/data"];
        foreach (var path in paths) yield return [path];
    }

    [Theory]
    [MemberData(nameof(Forbidden))]
    public void RejectsIneligibleZone(string path)
    {
        var ex = Assert.Throws<SecurityException>(() => Load(path));
        Assert.Contains("ApprovedSafeZones", ex.Message);
    }

    [Theory]
    [InlineData(".ssh")]
    [InlineData(".aws")]
    [InlineData("System32")]
    [InlineData("etc")]
    public void NestedProtectionSurvivesZone(string segment)
    {
        var zone = OperatingSystem.IsWindows() ? @"C:\Data" : "/var/mydir";
        var security = Load(zone);
        security.ValidatePath(Path.Combine(zone, "bin", "obj", "data.csv"));
        Assert.Throws<SecurityException>(() => security.ValidatePath(Path.Combine(zone, segment, "data.csv")));
    }

    [Fact]
    public void NarrowDataZonesRemainUsable()
    {
        string[] zones = OperatingSystem.IsWindows()
            ? [@"C:\Data", @"C:\ProgramData\Vendor\Data"]
            : ["/var/mydir", "/usr/local/mydata", "/var/lib/etl-sql/sessions", "/workspace"];
        foreach (var zone in zones)
        {
            var security = Load(zone);
            security.ValidatePath(Path.Combine(zone, "input.csv"));
            Assert.Throws<SecurityException>(() => security.ValidatePath(zone + "-other/input.csv"));
        }
    }
}
