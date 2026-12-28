using System;
using System.IO;
using System.Linq;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Services;

public partial class SecurityService
{
    private static bool ProtectedSegment(string part) =>
        CriticalSystemDirectories.Concat(SensitiveDirectories).Concat(RestrictedDirectories)
            .Any(name => name is not (".git" or ".config" or "bin" or "obj" or ".idea" or ".vscode" or "node_modules"
                or "AppData" or "ProgramData" or "Program Files" or "Program Files (x86)") &&
                part.Equals(name, PathComparison));

    public bool TryAddScriptZone(string directory)
    {
        try
        {
            ApprovedSafeZones.Add(CanonicalZone(directory));
            return true;
        }
        catch (SecurityException)
        {
            return false;
        }
    }

    private static string CanonicalZone(string path, bool installer = false)
    {
        const string error = "Invalid local configuration setting 'Security:ApprovedSafeZones'.";
        try
        {
            if (!Path.IsPathFullyQualified(path)) throw new SecurityException(error);
            FileSystemPolicyAuthorizer.RejectNonCanonicalWindowsForms(path);
            static void RejectAlias(string candidate)
            {
                if (!OperatingSystem.IsWindows()) return;
                if (Path.GetPathRoot(candidate)!.TrimEnd('\\', '/').EndsWith('$') ||
                    System.Text.RegularExpressions.Regex.IsMatch(candidate, @"~[0-9]"))
                    throw new SecurityException(error);
            }
            RejectAlias(path);
            var full = Path.TrimEndingDirectorySeparator(ResolvePathSymlinks(Path.GetFullPath(path), strict: true));
            FileSystemPolicyAuthorizer.RejectNonCanonicalWindowsForms(full);
            RejectAlias(full);
            var parts = full[Path.GetPathRoot(full)!.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts.Any(ProtectedSegment) ||
                ComparisonForm(full).Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), PathComparison)) throw new SecurityException(error);
            bool At(int index, string name) => index < parts.Length && parts[index].Equals(name, PathComparison);
            for (var i = 0; i < parts.Length; i++)
            {
                var last = i == parts.Length - 1;
                if (((At(i, "Program Files") || At(i, "Program Files (x86)")) && (!installer || last)) ||
                    (At(i, "ProgramData") && (last || At(i + 1, "Microsoft"))) ||
                    (At(i, "AppData") && (last || At(i + 2, "Microsoft"))) ||
                    (last && (At(i, ".config") || At(i, ".git") || At(i, "Users") ||
                        (i > 0 && At(i - 1, "Users") && At(i, "Public")))))
                    throw new SecurityException(error);
            }
            if (!OperatingSystem.IsWindows())
            {
                RejectMacFileIdPath(full);
                parts = SystemFolderForm(full, OperatingSystem.IsMacOS()).Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) throw new SecurityException(error);
                if (parts[0] is "bin" or "sbin" or "root" or "proc" or "boot" or "dev" or "sys" or "run" or "lost+found" ||
                    parts[0].StartsWith("lib", StringComparison.Ordinal) ||
                    (At(0, "srv") && parts.Length == 1) ||
                    (At(0, "usr") && (!At(1, "local") || parts.Length < 3)) ||
                    (At(0, "var") && (parts.Length == 1 || parts[1] is "log" or "cache" or "spool" or "run" ||
                        (At(1, "lib") && !At(2, "etl-sql")))))
                    throw new SecurityException(error);
            }
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException or SecurityException)
        {
            throw new SecurityException(error);
        }
    }

    private string? MatchingZone(string fullPath)
    {
        foreach (var zone in ApprovedSafeZones)
        {
            var root = Path.TrimEndingDirectorySeparator(zone);
            if (string.IsNullOrEmpty(root)) continue;
            if (fullPath.Equals(root, PathComparison)) return root;
            if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, PathComparison)) continue;
            var tail = fullPath[(root.Length + 1)..];
            if (tail.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(ProtectedSegment))
                throw new SecurityException("Protected directory inside a safe zone.");
            return root;
        }
        return null;
    }
}
