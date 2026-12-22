using System.Text.RegularExpressions;
using Xunit;

namespace ETL_SQL.Tests.Docs;

/// <summary>The Compose files used to hold fixed keys and a fixed admin password. They now read every secret from the environment.</summary>
[Trait("CompatBreak", "0.24")]
public sealed class ComposeSecretsCompatBreakTests
{
    [Theory]
    [InlineData("docker-compose.yml",
        "ORCH_API_KEY ORCH_IDENTITY_SIGNING_SECRET PORTAL_JWT_SECRET PORTAL_DATASET_KEY PORTAL_ADMIN_PASSWORD")]
    [InlineData("deploy/docker/docker-compose.environment.yml", "ORCH_IDENTITY_SIGNING_SECRET")]
    public void SecretsComeFromTheEnvironment_AndComposeStopsWithoutThem(string file, string required)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), file)).Replace("\r\n", "\n");

        foreach (var name in required.Split(' '))
        {
            // ${NAME:?message} stops Compose when the variable is missing.
            Assert.Contains("${" + name + ":?", text);
            Assert.DoesNotMatch(@"\$\{" + name + @"(:?-[^}]*)?\}", text);
        }

        var settings = Regex.Matches(text, @"^\s*- \w*(?:ApiKey|Secret|Password|AtRestKey)=(?<value>.*)$", RegexOptions.Multiline);
        Assert.NotEmpty(settings);
        Assert.All(settings, setting => Assert.StartsWith("${", setting.Groups["value"].Value));
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
