using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ETL_SQL.Common;
using ETL_SQL.Core.Data;
using ETL_SQL.Orchestrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ETL_SQL.Tests.Orchestration.CredentialAdmission;

/// <summary>
/// Host-default connector credentials (FTP, SFTP, Azure Blob) stay in the service: a job worker's
/// composition never constructs them, so they are absent from its memory, not merely unused.
/// </summary>
public sealed class HostDefaultCredentialTests
{
    private const string FtpSecret = "synthetic-host-ftp-7c01";
    private const string SftpSecret = "synthetic-host-sftp-7c02";
    // Base64 of "synthetichostblob7c03": the storage SDK parses the account key.
    private const string BlobSecret = "c3ludGhldGljaG9zdGJsb2I3YzAz";

    private static IConfiguration HostConfiguration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Connectors:Ftp:Host"] = "ftp.example.test",
            ["Connectors:Ftp:Password"] = FtpSecret,
            ["Connectors:Sftp:Host"] = "sftp.example.test",
            ["Connectors:Sftp:Password"] = SftpSecret,
            ["Connectors:AzureBlob:ConnectionString"] =
                "DefaultEndpointsProtocol=https;AccountName=synthetic;AccountKey=" + BlobSecret + ";EndpointSuffix=core.windows.net",
        })
        .Build();

    [Fact]
    public void AWorkerReadsNoHostDefaultConnectorSetting()
    {
        var configuration = HostConfiguration();
        var worker = DependencyInjectionExtensions.HostDefaultConnectorSettings(
            configuration, name => name == WorkerConfigurationBoundary.WorkerMarkerEnvironmentName ? "1" : null);
        var service = DependencyInjectionExtensions.HostDefaultConnectorSettings(configuration, _ => null);

        Assert.Null(worker("Connectors:Sftp:Password"));
        Assert.Null(worker("Connectors:Ftp:Password"));
        Assert.Null(worker("Connectors:AzureBlob:ConnectionString"));
        Assert.Equal(SftpSecret, service("Connectors:Sftp:Password"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheWorkerCompositionHoldsNoHostDefaultCredential(bool worker)
    {
        var name = WorkerConfigurationBoundary.WorkerMarkerEnvironmentName;
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, worker ? "1" : null);
            var services = new ServiceCollection();
            services.AddEtlSqlEngine(HostConfiguration());
            using var provider = services.BuildServiceProvider();

            // Only the prototypes built from configuration are factories; invoke each one directly.
            var prototypes = services
                .Where(d => d.ServiceType == typeof(IConnector) && d.ImplementationFactory is not null)
                .Select(d => d.ImplementationFactory!(provider))
                .ToList();
            Assert.Equal(3, prototypes.Count);

            var found = prototypes.SelectMany(p => ReachableStrings(p)).ToList();
            foreach (var secret in new[] { FtpSecret, SftpSecret, BlobSecret })
            {
                // The service composition is the positive control: the scan does see host defaults.
                Assert.True(!worker == found.Any(s => s.Contains(secret, StringComparison.Ordinal)),
                    $"{secret}: expected {(worker ? "absent" : "present")}");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    /// <summary>Every string reachable from <paramref name="root"/> through fields, closures and collections.</summary>
    private static IEnumerable<string> ReachableStrings(object root)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<(object Value, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0)
        {
            var (value, depth) = queue.Dequeue();
            if (value is string text)
            {
                yield return text;
                continue;
            }
            if (value is byte[] bytes)
            {
                // SSH and storage clients keep secrets as bytes.
                yield return System.Text.Encoding.UTF8.GetString(bytes);
                yield return Convert.ToBase64String(bytes);
                continue;
            }
            var type = value.GetType();
            if (type.IsPrimitive || type.IsEnum || type.IsPointer || depth > 8 || !seen.Add(value))
                continue;
            if (value is Delegate callback)
            {
                if (callback.Target is not null) queue.Enqueue((callback.Target, depth + 1));
                continue;
            }
            if (value is IEnumerable items and not IDictionary)
            {
                foreach (var item in items)
                    if (item is not null) queue.Enqueue((item, depth + 1));
            }
            for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
            {
                foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType.IsPointer || field.FieldType.IsByRefLike) continue;
                    if (field.GetValue(value) is { } child) queue.Enqueue((child, depth + 1));
                }
            }
        }
    }
}
