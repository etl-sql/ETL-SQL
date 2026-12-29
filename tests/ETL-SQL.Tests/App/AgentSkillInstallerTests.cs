using System;
using System.IO;
using System.Threading.Tasks;
using ETL_SQL.App;
using ETL_SQL.Common;
using ETL_SQL.Core;
using Xunit;

namespace ETL_SQL.Tests.CliCommands
{
    /// <summary>
    /// <c>etl-sql skill</c> ships the repo's agent skill inside the binary. The embedded copy is the
    /// repo file itself, so an edit to the skill cannot leave installed copies on an older text.
    /// </summary>
    public sealed class AgentSkillInstallerTests : IDisposable
    {
        private readonly string _baseDir = Path.Combine(Path.GetTempPath(), $"etlsql_skill_{Guid.NewGuid():N}");

        public void Dispose()
        {
            if (Directory.Exists(_baseDir)) Directory.Delete(_baseDir, recursive: true);
        }

        private static readonly string RepoRoot =
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        private static string RepoSkill() =>
            File.ReadAllText(Path.Combine(RepoRoot, "tools", "agent-skills", "etl-sql", "SKILL.md"));

        private string InstalledPath => Path.Combine(_baseDir, "etl-sql", "SKILL.md");

        [Fact]
        public void TheBundledSkillIsTheRepoSkill()
        {
            Assert.Equal(RepoSkill(), AgentSkillInstaller.ReadBundledSkill());
        }

        [Fact]
        public async Task WithoutInstall_PrintsOnlyTheSkillToStdout()
        {
            using var stdout = new StringWriter();
            var exit = await AgentSkillInstaller.RunAsync(new CliContext { Command = "skill" }, NullLogger.Instance, stdout);

            Assert.Equal(0, exit);
            Assert.Equal(RepoSkill(), stdout.ToString());
        }

        [Fact]
        public async Task Install_WritesSkillUnderEtlSqlFolder_AndIsIdempotent()
        {
            var ctx = new CliContext { Command = "skill", SkillInstallDirectory = _baseDir };

            Assert.Equal(0, await AgentSkillInstaller.RunAsync(ctx, NullLogger.Instance, TextWriter.Null));
            Assert.Equal(RepoSkill(), File.ReadAllText(InstalledPath));
            Assert.Equal(0, await AgentSkillInstaller.RunAsync(ctx, NullLogger.Instance, TextWriter.Null));
        }

        [Fact]
        public async Task Install_RefusesToReplaceADifferentCopyWithoutForce()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(InstalledPath)!);
            File.WriteAllText(InstalledPath, "local edits");

            var refused = await AgentSkillInstaller.RunAsync(
                new CliContext { Command = "skill", SkillInstallDirectory = _baseDir }, NullLogger.Instance, TextWriter.Null);
            Assert.Equal(1, refused);
            Assert.Equal("local edits", File.ReadAllText(InstalledPath));

            var forced = await AgentSkillInstaller.RunAsync(
                new CliContext { Command = "skill", SkillInstallDirectory = _baseDir, SkillForce = true }, NullLogger.Instance, TextWriter.Null);
            Assert.Equal(0, forced);
            Assert.Equal(RepoSkill(), File.ReadAllText(InstalledPath));
        }
    }
}
