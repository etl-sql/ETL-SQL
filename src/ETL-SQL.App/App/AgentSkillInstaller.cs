using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;

namespace ETL_SQL.App
{
    /// <summary>
    /// <c>etl-sql skill</c>: prints the coding-agent skill bundled with this binary, or installs it as
    /// <c>&lt;directory&gt;/etl-sql/SKILL.md</c>. The directory is always the caller's choice — each agent
    /// reads skills from its own place, and guessing one would write files where nobody asked.
    /// </summary>
    internal static class AgentSkillInstaller
    {
        internal const string ResourceName = "ETL_SQL.App.AgentSkill.SKILL.md";

        internal static async Task<int> RunAsync(CliContext ctx, ILogger logger, TextWriter stdout)
        {
            var skill = ReadBundledSkill();

            if (string.IsNullOrWhiteSpace(ctx.SkillInstallDirectory))
            {
                // Plain text on stdout, nothing else, so `etl-sql skill > SKILL.md` is the whole install.
                await stdout.WriteAsync(skill);
                return 0;
            }

            var skillDir = Path.Combine(Path.GetFullPath(ctx.SkillInstallDirectory), "etl-sql");
            var target = Path.Combine(skillDir, "SKILL.md");

            if (File.Exists(target))
            {
                var existing = await File.ReadAllTextAsync(target);
                if (string.Equals(existing, skill, StringComparison.Ordinal))
                {
                    logger.WriteLine($"ETL-SQL skill is already current at {target}", ConsoleColor.Green);
                    return 0;
                }
                if (!ctx.SkillForce)
                {
                    logger.WriteLine($"{target} exists and differs from this version's skill. Re-run with --force to replace it.", ConsoleColor.Yellow);
                    return 1;
                }
            }

            try
            {
                Directory.CreateDirectory(skillDir);
                await File.WriteAllTextAsync(target, skill);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.WriteLine($"Could not write {target}: {ex.Message}", ConsoleColor.Red);
                return 1;
            }

            logger.WriteLine($"Installed the ETL-SQL skill to {target}", ConsoleColor.Green);
            return 0;
        }

        internal static string ReadBundledSkill()
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException($"This build does not embed {ResourceName}.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
