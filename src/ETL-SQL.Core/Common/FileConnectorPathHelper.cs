using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Common
{
    public static class FileConnectorPathHelper
    {
        /// <summary>
        /// Authorizes a file-connector write at its I/O boundary: the local write guardrail (blocks
        /// script files / dangerous types) plus the enterprise <c>FileSystemPolicyAuthorizer</c>. The
        /// base connection path is authorized at CREATE CONNECTION, but a per-use resolution (e.g. a
        /// <c>${placeholder}</c> target, or a connection created before policy tightened) is only
        /// enterprise-checked here. No-op when there is no execution context.
        /// </summary>
        public static void AuthorizeWrite(ETL_SQL.Core.IExecutionContext? context, string filePath)
        {
            if (context == null || string.IsNullOrEmpty(filePath)) return;
            context.SecurityService.ValidateWriteAccess(filePath);
            new ETL_SQL.Core.Governance.FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, filePath, ETL_SQL.Core.Governance.FileSystemAccessKind.Write,
                    validateFileType: false);
        }

        /// <summary>
        /// Authorizes a file-connector read at its I/O boundary against the enterprise
        /// <c>FileSystemPolicyAuthorizer</c> (approved roots / policy freshness). Defense-in-depth for
        /// per-use path resolution: the base connection path is authorized at CREATE CONNECTION.
        /// No-op when there is no execution context.
        /// </summary>
        public static void AuthorizeRead(ETL_SQL.Core.IExecutionContext? context, string filePath)
        {
            if (context == null || string.IsNullOrEmpty(filePath)) return;
            new ETL_SQL.Core.Governance.FileSystemPolicyAuthorizer(context.SecurityService)
                .Authorize(context, filePath, ETL_SQL.Core.Governance.FileSystemAccessKind.Read,
                    validateFileType: false);
        }

        private static readonly string[] PgpExtensions = [".pgp", ".gpg", ".asc"];

        /// <summary>The extension of the ETL-SQL encryption format, which only ETL-SQL opens (#539).</summary>
        public const string InternalFormatExtension = ".etlenc";

        /// <summary>
        /// Makes the name say what is in the file: <c>.zip</c> for compressed content, then <c>.pgp</c> for
        /// OpenPGP or <c>.etlenc</c> for the ETL-SQL format. <c>sales.csv</c> becomes <c>sales.csv.pgp</c>, and
        /// <c>sales.zip</c> or <c>sales.zip.pgp</c> with <c>sales.csv</c> inside.
        /// </summary>
        public static string CoerceFilePathExtension(string path, bool encrypt, bool compress, bool internalFormat = false)
        {
            if (string.IsNullOrEmpty(path) || (!encrypt && !compress)) return path;

            // COMPAT_BREAK: 0.24. sales.csv became sales.csv.zip, also when it was encrypted and no ZIP tool could open it.
            var content = WithoutEncryptedExtension(path);
            var given = path[content.Length..];
            var isZip = content.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            if (compress && !isZip) content = ReplaceExtension(content);
            else if (!compress && isZip) content = content[..^4];
            if (!encrypt) return content;

            var isInternalName = given.Equals(InternalFormatExtension, StringComparison.OrdinalIgnoreCase);
            if (given.Length > 0 && isInternalName == internalFormat) return content + given;
            return content + (internalFormat ? InternalFormatExtension : PgpExtensions[0]);
        }

        /// <summary>The name of the content inside an encrypted file: the name without .pgp, .gpg, .asc or .etlenc.</summary>
        public static string WithoutEncryptedExtension(string path)
        {
            foreach (var extension in (string[])[.. PgpExtensions, InternalFormatExtension])
                if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return path[..^extension.Length];
            return path;
        }

        // A name that is only an extension, such as .csv, keeps it.
        private static string ReplaceExtension(string path) =>
            System.IO.Path.GetFileNameWithoutExtension(path).Length == 0 ? path + ".zip" : System.IO.Path.ChangeExtension(path, ".zip");

        private static bool IsZipName(string path) =>
            WithoutEncryptedExtension(path).EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The name of the file inside the ZIP of a connection to <paramref name="givenPath"/>: <c>sales.csv</c> for
        /// <c>sales.csv</c> and <c>sales.csv.zip</c>, and with <paramref name="extension"/> for <c>sales.zip</c>.
        /// </summary>
        public static string ZipEntryName(string givenPath, string extension)
        {
            var name = WithoutEncryptedExtension(System.IO.Path.GetFileName(givenPath));
            if (IsZipName(name)) name = name[..^4];
            return System.IO.Path.HasExtension(name) ? name : name + extension;
        }

        /// <summary>
        /// Writes <paramref name="contentFile"/> as the one file of a new ZIP. Fails when the ZIP it would replace holds
        /// another kind of file: <c>sales.csv</c> and <c>sales.json</c> both become <c>sales.zip</c> (#539).
        /// </summary>
        public static void WriteZip(string zipFile, string contentFile, string targetPath, string givenPath, string extension, EncryptionOptions encryption)
        {
            if (System.IO.File.Exists(targetPath) && encryption.CanRead)
            {
                using var existing = OpenZip(targetPath, encryption);
                if (existing != null) FindEntry(existing.Archive, targetPath, givenPath, replacing: true);
            }
            using var zip = System.IO.Compression.ZipFile.Open(zipFile, System.IO.Compression.ZipArchiveMode.Create);
            zip.CreateEntryFromFile(contentFile, ZipEntryName(givenPath, extension));
        }

        private sealed record OpenArchive(System.IO.Compression.ZipArchive Archive, Stream Content) : IDisposable
        {
            public void Dispose()
            {
                Archive.Dispose();
                Content.Dispose();
            }
        }

        // Null for a file that this connection cannot open. Replacing such a file is allowed, as it is for any other name.
        private static OpenArchive? OpenZip(string path, EncryptionOptions encryption)
        {
            Stream? content = null;
            try
            {
                content = encryption.OpenDecrypted(path);
                return new OpenArchive(new System.IO.Compression.ZipArchive(content, System.IO.Compression.ZipArchiveMode.Read), content);
            }
            catch (Exception ex) when (ex is ExecutionException or InvalidDataException)
            {
                content?.Dispose();
                return null;
            }
        }

        /// <summary>
        /// The file to read in a ZIP: the one with the name the connection gives, or else the first. When the name of the
        /// ZIP came from another name, a file of another kind is not the content of this connection.
        /// </summary>
        private static System.IO.Compression.ZipArchiveEntry? FindEntry(System.IO.Compression.ZipArchive archive, string zipPath, string? givenPath,
            bool replacing = false)
        {
            var first = archive.Entries.FirstOrDefault();
            if (first == null || givenPath == null) return first;
            var name = WithoutEncryptedExtension(System.IO.Path.GetFileName(givenPath));
            var named = archive.Entries.FirstOrDefault(e => e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (named != null && !replacing) return named;

            var isDerivedName = !IsZipName(givenPath) && System.IO.Path.HasExtension(name) && WithoutEncryptedExtension(System.IO.Path.GetFileName(zipPath))
                .Equals(ReplaceExtension(name), StringComparison.OrdinalIgnoreCase);
            var other = archive.Entries.FirstOrDefault(e => System.IO.Path.GetExtension(e.Name) is { Length: > 0 } extension
                && !extension.Equals(System.IO.Path.GetExtension(name), StringComparison.OrdinalIgnoreCase));
            if (isDerivedName && other != null)
                throw new ExecutionException(
                    $"'{System.IO.Path.GetFileName(zipPath)}' holds '{other.Name}', which is not the file of this connection, '{name}'. " +
                    $"Files that differ only in their extension share one ZIP name. Give the ZIP its own name in PATH, such as '{name}.zip'.");
            return named ?? first;
        }

        /// <param name="givenPath">The path the connection gives, which says which file of a ZIP to read.</param>
        public static Stream OpenReadStream(string filePath, EncryptionOptions encryption, bool compress, CancellationToken cancellationToken = default,
            string? givenPath = null)
        {
            var content = encryption.OpenDecrypted(filePath, cancellationToken);
            if (!compress || (!encryption.Enabled && !filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                return content;

            try
            {
                var archive = new System.IO.Compression.ZipArchive(content, System.IO.Compression.ZipArchiveMode.Read);
                if (FindEntry(archive, filePath, givenPath) is { } entry)
                    return new ChainedStream(entry.Open(), archive, content);
                archive.Dispose();
                return content;
            }
            catch
            {
                content.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Returns an engine-owned staging path in the target's own folder, so that publication is one rename. In any
        /// other folder the final move can be a copy, and a crash during it leaves a partial file (#260).
        /// </summary>
        public static string GetStagingFilePath(ETL_SQL.Core.IExecutionContext? context, string targetFilePath)
        {
            var dir = System.IO.Path.GetDirectoryName(targetFilePath);
            if (string.IsNullOrEmpty(dir)) dir = Environment.CurrentDirectory;
            else System.IO.Directory.CreateDirectory(dir);

            ReconcileStaleStagingFiles(targetFilePath, TimeSpan.FromHours(24));

            var candidate = System.IO.Path.Combine(
                dir,
                System.IO.Path.GetFileName(targetFilePath) + ".etl-stage-" + Guid.NewGuid().ToString("N"));
            var resolved = context?.ResolvePath(candidate) ?? System.IO.Path.GetFullPath(candidate);
            EnsureSameDirectory(targetFilePath, resolved);
            return resolved;
        }

        /// <summary>
        /// Returns the path for a file's plain content while it is built. When the target is encrypted that content must
        /// not lie readable beside it, so the path is in a temporary folder that only this account can open, and only the
        /// encrypted file is staged.
        /// </summary>
        public static string GetWorkFilePath(ETL_SQL.Core.IExecutionContext? context, string targetFilePath, bool encrypted) =>
            encrypted
                ? CreatePrivateWorkPath()
                : GetStagingFilePath(context, targetFilePath);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> PrivateWorkFolders = new();

        /// <summary>
        /// Returns a path for plain content in a new folder that only this account can open (mode 0700 on Linux and macOS).
        /// The permissions of a file would not do, because decryption and compression create their output anew. The folder
        /// is never used again: after a temporary-folder cleaner, another account could own one of the same name.
        /// <see cref="ETL_SQL.Common.TempFileHelper.SafeDelete"/> removes the file and its folder.
        /// </summary>
        public static string CreatePrivateWorkPath()
        {
            var folder = System.IO.Directory.CreateTempSubdirectory("etlsql-work-").FullName;
            PrivateWorkFolders[folder] = 0;
            return System.IO.Path.Combine(folder, "content");
        }

        /// <summary>Removes the folder of a path from <see cref="CreatePrivateWorkPath"/>, and nothing for any other path.</summary>
        internal static void RemovePrivateWorkFolder(string path)
        {
            var folder = System.IO.Path.GetDirectoryName(path);
            if (folder != null && PrivateWorkFolders.TryRemove(folder, out _) && System.IO.Directory.Exists(folder))
                System.IO.Directory.Delete(folder, recursive: true);
        }

        /// <summary>Publishes a completely written staging file with one rename in the target's folder.</summary>
        public static void PublishStagedFile(string stagingFilePath, string targetFilePath)
        {
            if (string.Equals(stagingFilePath, targetFilePath, StringComparison.OrdinalIgnoreCase)) return;
            EnsureSameDirectory(targetFilePath, stagingFilePath);
            System.IO.File.Move(stagingFilePath, targetFilePath, overwrite: true);
        }

        /// <summary>
        /// Removes only engine-owned staging files for this exact target after they have exceeded
        /// the supplied age. Fresh stages are left alone so concurrent writers cannot be disrupted.
        /// </summary>
        public static int ReconcileStaleStagingFiles(string targetFilePath, TimeSpan minimumAge)
        {
            var fullTarget = System.IO.Path.GetFullPath(targetFilePath);
            var dir = System.IO.Path.GetDirectoryName(fullTarget);
            if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir)) return 0;

            var prefix = System.IO.Path.GetFileName(fullTarget) + ".etl-stage-";
            var cutoff = DateTime.UtcNow - minimumAge;
            var removed = 0;
            foreach (var candidate in System.IO.Directory.EnumerateFiles(dir, prefix + "*", SearchOption.TopDirectoryOnly))
            {
                if (System.IO.File.GetLastWriteTimeUtc(candidate) > cutoff) continue;
                try
                {
                    System.IO.File.Delete(candidate);
                    removed++;
                }
                catch (IOException)
                {
                    // A locked stage may still belong to an active writer. Leave it for the next pass.
                }
                catch (UnauthorizedAccessException)
                {
                    // Cleanup is best effort; publication remains available when cleanup is denied.
                }
            }
            return removed;
        }

        private static void EnsureSameDirectory(string targetFilePath, string stagingFilePath)
        {
            var targetDirectory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(targetFilePath));
            var stagingDirectory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(stagingFilePath));
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!string.Equals(targetDirectory, stagingDirectory, comparison))
            {
                throw new InvalidOperationException(
                    "File publication requires the staging file and target to be in the same directory.");
            }
        }
    }
}
