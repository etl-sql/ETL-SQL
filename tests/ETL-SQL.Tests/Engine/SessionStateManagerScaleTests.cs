using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using ETL_SQL.Common;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Execution;
using ETL_SQL.Data;
using ETL_SQL.Engine.Services;
using ETL_SQL.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ETL_SQL.Tests.Engine;

public class SessionStateManagerScaleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etl-sql-session-scale-" + Guid.NewGuid());

    [Fact]
    public void GetSessions_SkipsRecursiveSizeByDefault()
    {
        var sessionDir = Path.Combine(_root, "session-a");
        var spillDir = Path.Combine(sessionDir, "spill", "nested");
        Directory.CreateDirectory(spillDir);
        File.WriteAllText(Path.Combine(sessionDir, "metadata.db"), "db");
        File.WriteAllText(Path.Combine(spillDir, "chunk.arrow"), new string('x', 1024));

        var manager = CreateManager();

        var summary = Assert.Single(manager.GetSessions());
        Assert.False(summary.IsSizeCalculated);
        Assert.Equal(0, summary.TotalSizeBytes);
        Assert.Null(summary.SizeMB);

        var measured = Assert.Single(manager.GetSessions(includeSize: true));
        Assert.True(measured.IsSizeCalculated);
        Assert.True(measured.TotalSizeBytes >= 1026);
        Assert.NotNull(measured.SizeMB);
    }

    [Fact]
    public async Task ClearSession_WaitsForAFileThatIsInUseForAMoment()
    {
        var sessionDir = SessionWithDatabase("session-busy");
        using var held = new FileStream(Path.Combine(sessionDir, "metadata.db"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnException(object? sender, FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is IOException && e.Exception.Message.Contains("metadata.db")) refused.TrySetResult();
        }

        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            var clear = Task.Run(() => CreateManager().ClearSession("session-busy"));
            await Task.WhenAny(clear, refused.Task); // Linux deletes the file at the first attempt.
            held.Dispose();
            await clear;
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnException;
        }

        Assert.False(Directory.Exists(sessionDir));
    }

    [WindowsFact] // Linux deletes a file that is in use.
    [Trait("Platform", "Windows")]
    public void ClearSession_NamesTheSessionWhenAFileStaysInUse()
    {
        var sessionDir = SessionWithDatabase("session-held");
        using var held = new FileStream(Path.Combine(sessionDir, "metadata.db"), FileMode.Open, FileAccess.Read, FileShare.Read);

        var error = Assert.Throws<ExecutionException>(() => CreateManager().ClearSession("session-held"));

        Assert.Contains("Session 'session-held' was not cleared completely", error.Message);
        Assert.Contains("metadata.db", error.Message);
    }

    private string SessionWithDatabase(string sessionId)
    {
        var sessionDir = Path.Combine(_root, sessionId);
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, "metadata.db"), "db");
        return sessionDir;
    }

    [Fact]
    public void PurgeUnreferencedSpillChunks_RemovesOnlyUnreferencedFiles()
    {
        var sessionDir = Path.Combine(_root, "session-spill");
        var spillDir = Path.Combine(sessionDir, "spill");
        Directory.CreateDirectory(spillDir);
        File.WriteAllText(Path.Combine(sessionDir, "metadata.db"), "db");
        File.WriteAllText(Path.Combine(spillDir, "live.arrow"), "live");
        File.WriteAllText(Path.Combine(spillDir, "orphan.arrow"), "orphan");

        var manager = CreateManager();
        var method = typeof(SessionStateManager).GetMethod(
            "PurgeUnreferencedSpillChunksAtRoot",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        method!.Invoke(manager, new object[]
        {
            "session-spill",
            new List<SavedTempTable>
            {
                new("#t", [new ColumnDefinition("id", "INT", false)], ["live.arrow"])
            },
            _root
        });

        Assert.True(File.Exists(Path.Combine(spillDir, "live.arrow")));
        Assert.False(File.Exists(Path.Combine(spillDir, "orphan.arrow")));
    }

    private SessionStateManager CreateManager()
    {
        var logger = NullLogger.Instance;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new[] { new KeyValuePair<string, string?>("Session:PersistentSessionTTLHours", "24") })
            .Build();

        return new SessionStateManager(logger, config, new SqliteSessionMetadataStoreFactory(), _root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
