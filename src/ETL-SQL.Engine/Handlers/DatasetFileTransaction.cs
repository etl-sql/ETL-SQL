using System;
using System.IO;
using ETL_SQL.Core.Execution.Effects;

namespace ETL_SQL.Engine.Handlers;

/// <summary>
/// A dataset file written to a hidden staging file beside the destination and renamed over it.
/// Effects (route DATASET): creating the destination directory; the commit, whose point
/// is the rename and which includes the backup copy taken just before it; and the restore after a
/// commit that replaced a file and was not completed. A commit to a new path is left in place then:
/// the catalog may have accepted it even though the reply was lost, and the Portal later removes a
/// file that no catalog row names. The staging and backup files are not effects: they are removed
/// here, and startup reconciliation removes any a crashed run left behind.
/// </summary>
internal sealed class DatasetFileTransaction : IDisposable
{
    private readonly string _operation;
    private readonly string _destinationPath;
    private readonly string _backupPath;
    private bool _committed;
    private bool _completed;

    private DatasetFileTransaction(string destinationPath, string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        _operation = operation;
        _destinationPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(_destinationPath)
            ?? throw new InvalidOperationException("Dataset destination has no parent directory.");
        if (!Directory.Exists(directory))
            MutationGuard.LocalFile(operation, () => Directory.CreateDirectory(directory));

        var token = Guid.NewGuid().ToString("N");
        var baseName = Path.GetFileNameWithoutExtension(_destinationPath);
        var extension = Path.GetExtension(_destinationPath);
        StagingPath = Path.Combine(directory, $".{baseName}.tmp-{token}{extension}");
        _backupPath = Path.Combine(directory, $".{baseName}.bak-{token}{extension}");
    }

    public string StagingPath { get; }

    /// <param name="operation">The statement, for the effect register: never a path.</param>
    public static DatasetFileTransaction Create(string destinationPath, string operation) =>
        new(destinationPath, operation);

    public void Commit()
    {
        var staged = new FileInfo(StagingPath);
        if (!staged.Exists || staged.Length == 0)
            throw new InvalidDataException("Dataset output was not created or is empty.");

        MutationGuard.LocalFile(_operation, () =>
        {
            if (File.Exists(_destinationPath))
                File.Copy(_destinationPath, _backupPath, overwrite: true);

            try
            {
                File.Move(StagingPath, _destinationPath, overwrite: true);
                _committed = true;
            }
            catch
            {
                RestoreBackup();
                throw;
            }
        });
    }

    public void Complete()
    {
        _completed = true;
        SafeDelete(_backupPath);
    }

    public void Dispose()
    {
        if (_committed && !_completed && File.Exists(_backupPath))
        {
            // Undoing a commit is itself an effect (route DATASET).
            MutationGuard.LocalFile(_operation, () =>
            {
                File.Move(_backupPath, _destinationPath, overwrite: true);
            });
        }

        SafeDelete(StagingPath);
        SafeDelete(_backupPath);
    }

    public static void Cleanup(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            SafeDelete(path);
    }

    private void RestoreBackup()
    {
        if (File.Exists(_backupPath))
            File.Move(_backupPath, _destinationPath, overwrite: true);
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best effort; startup reconciliation removes abandoned dataset staging files.
        }
    }
}
