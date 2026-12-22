using ETL_SQL.Common;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// The secure configuration layer decrypts ENC: values with the machine key, and stops startup on one
/// it cannot decrypt instead of handing the ciphertext on as if it were the secret.
/// </summary>
public sealed class SecureConfigurationTests
{
    [Fact]
    public void AnEncryptedValueIsDecryptedWithTheMachineKey()
    {
        var encrypted = CryptoUtils.Encrypt("Server=db;Password=s3cret", SecurityService.GetMachineKey());

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Warehouse"] = encrypted })
            .AddSecureConfiguration()
            .Build();

        Assert.Equal("Server=db;Password=s3cret", configuration["ConnectionStrings:Warehouse"]);
    }

    [Fact]
    [Trait("CompatBreak", "0.24")]
    public void AValueThatCannotBeDecryptedStopsStartupNamingOnlyTheKey()
    {
        var foreign = CryptoUtils.Encrypt("Server=db;Password=s3cret", "a key from another machine");

        var error = Assert.Throws<InvalidOperationException>(() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Warehouse"] = foreign })
            .AddSecureConfiguration()
            .Build());

        Assert.Contains("'ConnectionStrings:Warehouse'", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(foreign, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", error.Message, StringComparison.Ordinal);
    }
}
