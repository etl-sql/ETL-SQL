using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// File output and file operations. Product code reaches the mutating members of
/// <see cref="IRemoteFileSystem"/> only through these wrappers, and a script file operation that
/// changes local files runs inside <see cref="LocalFileAsync"/> or <see cref="LocalFile"/>. The
/// source sweep enforces both (V-PATH-EFFECT).
/// </summary>
public static partial class MutationGuard
{
    private static readonly ConcurrentDictionary<Type, bool> s_serverSideCopy = new();

    /// <summary>
    /// The kind of a change on <paramref name="fileSystem"/>: what the connector declares, otherwise
    /// <see cref="EffectKind.RemoteFileTransfer"/>, whose remote continuation is unknown.
    /// </summary>
    public static EffectKind RemoteKind(IRemoteFileSystem fileSystem) =>
        fileSystem is IEffectKindDeclaring declaring ? declaring.WriteEffectKind : EffectKind.RemoteFileTransfer;

    public static Task UploadFileAsync(IRemoteFileSystem fileSystem, string localPath, string remotePath, bool overwrite = true) =>
        Remote(fileSystem, () => fileSystem.UploadFileAsync(localPath, remotePath, overwrite));

    public static Task UploadFileAsync(IRemoteFileSystem fileSystem, string localPath, string remotePath, bool overwrite,
        CancellationToken cancellationToken) =>
        Remote(fileSystem, () => fileSystem.UploadFileAsync(localPath, remotePath, overwrite, cancellationToken));

    /// <summary>A download writes a local file: a <see cref="EffectKind.LocalFile"/> effect, whatever it reads.</summary>
    public static Task DownloadFileAsync(IRemoteFileSystem fileSystem, string remotePath, string localPath, bool overwrite = true) =>
        s_register.Value is null
            ? fileSystem.DownloadFileAsync(remotePath, localPath, overwrite)
            : RunAsync(EffectKind.LocalFile, fileSystem, () => fileSystem.DownloadFileAsync(remotePath, localPath, overwrite));

    public static Task DownloadFileAsync(IRemoteFileSystem fileSystem, string remotePath, string localPath, bool overwrite,
        CancellationToken cancellationToken) =>
        s_register.Value is null
            ? fileSystem.DownloadFileAsync(remotePath, localPath, overwrite, cancellationToken)
            : RunAsync(EffectKind.LocalFile, fileSystem,
                () => fileSystem.DownloadFileAsync(remotePath, localPath, overwrite, cancellationToken));

    public static Task DeleteFileAsync(IRemoteFileSystem fileSystem, string remotePath) =>
        Remote(fileSystem, () => fileSystem.DeleteFileAsync(remotePath));

    public static Task RenameFileAsync(IRemoteFileSystem fileSystem, string remoteSource, string remoteDest, bool overwrite = true) =>
        Remote(fileSystem, () => fileSystem.RenameFileAsync(remoteSource, remoteDest, overwrite));

    /// <summary>
    /// A server-side copy. A connector without one throws <see cref="NotSupportedException"/> from the
    /// interface's default member before anything is sent, so that case records nothing; any other
    /// failure after the call began leaves the entry uncertain.
    /// </summary>
    public static Task CopyFileAsync(IRemoteFileSystem fileSystem, string remoteSource, string remoteDest, bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        if (s_register.Value is null || !HasServerSideCopy(fileSystem))
            return fileSystem.CopyFileAsync(remoteSource, remoteDest, overwrite, cancellationToken);
        return Remote(fileSystem, () => fileSystem.CopyFileAsync(remoteSource, remoteDest, overwrite, cancellationToken));
    }

    public static Task RenameDirectoryAsync(IRemoteFileSystem fileSystem, string remoteSource, string remoteDest, bool overwrite = true,
        CancellationToken cancellationToken = default) =>
        Remote(fileSystem, () => fileSystem.RenameDirectoryAsync(remoteSource, remoteDest, overwrite, cancellationToken));

    public static Task CreateDirectoryAsync(IRemoteFileSystem fileSystem, string remotePath) =>
        Remote(fileSystem, () => fileSystem.CreateDirectoryAsync(remotePath));

    public static Task DeleteDirectoryAsync(IRemoteFileSystem fileSystem, string remotePath) =>
        Remote(fileSystem, () => fileSystem.DeleteDirectoryAsync(remotePath));

    /// <summary>
    /// One script operation on local files, such as COPY FILE or DELETE DIRECTORY, recorded as a single
    /// <see cref="EffectKind.LocalFile"/> send. <paramref name="operation"/> names the statement, never a
    /// path. Remote sends inside it must not be wrapped here: the outer entry would hide them.
    /// </summary>
    public static Task LocalFileAsync(string operation, Func<Task> send)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        return s_register.Value is null ? send() : RunAsync(EffectKind.LocalFile, operation, send);
    }

    /// <inheritdoc cref="LocalFileAsync"/>
    public static async Task<T> LocalFileAsync<T>(string operation, Func<Task<T>> send)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(send);
        if (s_register.Value is null)
            return await send().ConfigureAwait(false);

        T result = default!;
        await RunAsync(EffectKind.LocalFile, operation, async () => result = await send().ConfigureAwait(false)).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc cref="LocalFileAsync"/>
    public static void LocalFile(string operation, Action send)
    {
        ArgumentNullException.ThrowIfNull(send);
        LocalFile(operation, () =>
        {
            send();
            return true;
        });
    }

    /// <inheritdoc cref="LocalFileAsync"/>
    public static T LocalFile<T>(string operation, Func<T> send)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        // A task would end the entry when the operation starts, not when it finishes.
        if (typeof(Task).IsAssignableFrom(typeof(T)) || typeof(T) == typeof(ValueTask) || typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(ValueTask<>))
            throw new ArgumentException("An asynchronous operation is guarded with LocalFileAsync.", nameof(send));
        if (s_register.Value is null)
            return send();

        using var scope = Begin(EffectKind.LocalFile, operation);
        var outer = s_inSend.Value;
        s_inSend.Value = true;
        T result;
        try
        {
            result = send();
        }
        finally
        {
            s_inSend.Value = outer;
        }
        scope.Complete();
        return result;
    }

    private static Task Remote(IRemoteFileSystem fileSystem, Func<Task> send) =>
        s_register.Value is null ? send() : RunAsync(RemoteKind(fileSystem), fileSystem, send);

    /// <summary>Whether the connector implements <see cref="IRemoteFileSystem.CopyFileAsync"/> instead of inheriting the refusing default.</summary>
    private static bool HasServerSideCopy(IRemoteFileSystem fileSystem) =>
        s_serverSideCopy.GetOrAdd(fileSystem.GetType(), static type =>
        {
            var map = type.GetInterfaceMap(typeof(IRemoteFileSystem));
            var copy = typeof(IRemoteFileSystem).GetMethod(nameof(IRemoteFileSystem.CopyFileAsync), BindingFlags.Public | BindingFlags.Instance)!;
            var index = Array.IndexOf(map.InterfaceMethods, copy);
            return index < 0 || map.TargetMethods[index].DeclaringType != typeof(IRemoteFileSystem);
        });
}
