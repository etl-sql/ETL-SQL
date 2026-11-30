using System.Diagnostics;

namespace ETL_SQL.Tests.Docs;

/// <summary>
/// Runs scripts/Compile-Changelog.ps1 against a disposable CHANGELOG.md and changelog.d/ so the
/// release step is pinned: fragments that share a heading merge under one heading, in a fixed
/// order, after the entries already under [Unreleased], and released sections stay byte-identical.
/// </summary>
public sealed class CompileChangelogTests : IDisposable
{
    private const string Released = """
        ## [0.1.0] — 2026-01-01

        ### Fixed

        - Released entry that must not move.
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "compile-changelog-" + Guid.NewGuid().ToString("N"));

    public CompileChangelogTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "scripts"));
        Directory.CreateDirectory(Path.Combine(_root, "changelog.d"));
        File.Copy(Path.Combine(RepoRoot(), "scripts", "Compile-Changelog.ps1"), Path.Combine(_root, "scripts", "Compile-Changelog.ps1"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task FragmentsSharingAHeading_MergeUnderOneHeadingInCanonicalOrder()
    {
        WriteChangelog("");
        WriteFragment("a.md", "### Security\n\n- Security one.\n\n### Fixed\n\n- Fixed one.\n  Continued line.\n");
        WriteFragment("b.md", "### Added\n\n- Added one.\n\n### Security\n\n- Security two.\n");
        WriteFragment("c.md", "### fixed\n\n- Fixed two.\n\n### Breaking Changes\n\n- Breaking one.\n");

        var result = await Compile();

        Assert.True(result.ExitCode == 0, result.Output);
        var unreleased = Unreleased();
        Assert.Equal(["Breaking Changes", "Added", "Fixed", "Security"], Headings(unreleased));
        Assert.Contains("### Fixed\n\n- Fixed one.\n  Continued line.\n- Fixed two.\n", unreleased);
        Assert.Contains("### Security\n\n- Security one.\n- Security two.\n", unreleased);
        Assert.EndsWith(Released.ReplaceLineEndings("\n") + "\n", ReadChangelog());
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "changelog.d"), "*.md"));
    }

    [Fact]
    public async Task ExistingUnreleasedEntries_StayFirstUnderTheirHeading()
    {
        WriteChangelog("### Fixed\n\n- Already compiled.\n\n### Internal\n\n- Internal note.\n");
        WriteFragment("new.md", "### Fixed\n\n- From a fragment.\n\n### Custom Section\n\n- Unlisted heading.\n");

        var result = await Compile();

        Assert.True(result.ExitCode == 0, result.Output);
        var unreleased = Unreleased();
        Assert.Equal(["Fixed", "Internal", "Custom Section"], Headings(unreleased));
        Assert.Contains("### Fixed\n\n- Already compiled.\n- From a fragment.\n", unreleased);
    }

    [Fact]
    public async Task FragmentWithTextBeforeAHeading_FailsWithoutChangingAnything()
    {
        WriteChangelog("### Fixed\n\n- Already compiled.\n");
        WriteFragment("bad.md", "- An entry with no heading.\n\n### Added\n\n- Fine.\n");
        var before = ReadChangelog();

        var result = await Compile();

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("bad.md", result.Output);
        Assert.Equal(before, ReadChangelog());
        Assert.True(File.Exists(Path.Combine(_root, "changelog.d", "bad.md")));
    }

    private void WriteChangelog(string unreleasedBody) =>
        File.WriteAllText(Path.Combine(_root, "CHANGELOG.md"),
            "# Changelog\n\n## [Unreleased]\n\n" + unreleasedBody + "\n" + Released.ReplaceLineEndings("\n") + "\n");

    private void WriteFragment(string name, string content) =>
        File.WriteAllText(Path.Combine(_root, "changelog.d", name), content);

    private string ReadChangelog() =>
        File.ReadAllText(Path.Combine(_root, "CHANGELOG.md")).ReplaceLineEndings("\n");

    private string Unreleased()
    {
        var text = ReadChangelog();
        var start = text.IndexOf("## [Unreleased]", StringComparison.Ordinal);
        var end = text.IndexOf("## [0.1.0]", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, text);
        return text[start..end];
    }

    private static string[] Headings(string section) =>
        section.Split('\n').Where(l => l.StartsWith("### ", StringComparison.Ordinal)).Select(l => l[4..].Trim()).ToArray();

    private async Task<(int ExitCode, string Output)> Compile()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "pwsh",
            WorkingDirectory = _root,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-File", Path.Combine(_root, "scripts", "Compile-Changelog.ps1"), "-SkipCoverageCheck" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output + await error);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ETL-SQL.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
