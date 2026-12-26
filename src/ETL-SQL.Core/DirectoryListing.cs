using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;

namespace ETL_SQL.Core;

public static class DirectoryListing
{
    // COMPAT_BREAK: 0.24 - Local listings now share nine snake_case columns (#473).
    public static IReadOnlyList<string> Columns { get; } = Array.AsReadOnly<string>(
        ["file_name", "path", "extension", "size", "last_modified", "is_read_only", "creation_time",
         "relative_path", "is_hidden"]);

    public static DataTable CreateTable() => new() { Schema = CreateSchema() };

    public static TableSchema CreateSchema()
    {
        var schema = new TableSchema(Columns);
        schema.AddAlias("Name", schema.GetIndex("file_name"));
        schema.AddAlias("FileName", schema.GetIndex("file_name"));
        schema.AddAlias("LastModified", schema.GetIndex("last_modified"));
        schema.AddAlias("IsReadOnly", schema.GetIndex("is_read_only"));
        schema.AddAlias("CreationTime", schema.GetIndex("creation_time"));
        return schema;
    }

    public static Row CreateRow(DataTable table, FileInfo file, string root)
    {
        var row = table.NewRow();
        row["file_name"] = file.Name;
        row["path"] = file.FullName;
        row["extension"] = file.Extension;
        row["size"] = (decimal)file.Length;
        row["last_modified"] = file.LastWriteTime;
        row["is_read_only"] = file.IsReadOnly;
        row["creation_time"] = file.CreationTime;
        row["relative_path"] = Path.GetRelativePath(root, file.FullName);
        row["is_hidden"] = (file.Attributes & FileAttributes.Hidden) != 0;
        return row;
    }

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
