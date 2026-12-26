using System.Collections.Generic;
using System.IO;
using System.Threading;
using ETL_SQL.Core.Governance;

namespace ETL_SQL.Core;

public static class DirectoryListing
{
    private static bool IsReparseOrLink(FileSystemInfo entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget != null;

    public static IEnumerable<FileInfo> Enumerate(
        string currentDir,
        bool recursive,
        int depth,
        IExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        var dirInfo = new DirectoryInfo(currentDir);

        foreach (var fi in dirInfo.EnumerateFiles())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            // Skip symlink/reparse file entries so traversal never escapes the authorized root.
            if (IsReparseOrLink(fi)) continue;
            context.IncrementOperationCount(OperationType.FileSystem, fi.FullName);
            yield return fi;
        }

        if (!recursive) yield break;

        foreach (var subDir in dirInfo.EnumerateDirectories())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            // Never follow directory junctions or symlinks out of the authorized root.
            if (IsReparseOrLink(subDir)) continue;

            int nextDepth = depth + 1;
            context.SecurityService.CheckDirectoryDepth(context, nextDepth, subDir.FullName);
            if (context.ExecutionPolicy?.IsEnrolled ?? EnterprisePolicyRuntime.Current.IsEnrolled)
            {
                OperationPolicyBoundary.EnforceCeiling(
                    context,
                    "Security:MaxRecursiveNestingDepth",
                    nextDepth,
                    "<recursive-nesting-depth>");
            }

            foreach (var child in Enumerate(subDir.FullName, true, nextDepth, context, cancellationToken))
                yield return child;
        }
    }
}
