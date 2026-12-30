using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Data;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// A store the engine owns for the life of a session (temp tables, variables, catalog views, spill).
/// Writing one changes no state outside the engine, so it is not an effect.
/// </summary>
public interface IEngineLocalDataSource;

/// <summary>A data source whose writes are a specific kind of effect, where its interfaces do not say.</summary>
public interface IEffectKindDeclaring
{
    EffectKind WriteEffectKind { get; }
}

/// <summary>
/// The one wrapper at the mutation interfaces. Each send is begun in the
/// attempt's register immediately before the I/O call, completed on return, and left uncertain on
/// any exception or cancellation after it began. With no register attached, the send runs unchanged.
/// Product code reaches <see cref="IDataSource.WriteBatches(IAsyncEnumerable{DataTable}, bool, CancellationToken)"/>,
/// <see cref="IDataSource.TruncateAsync"/>, <see cref="IColumnarDataSink.WriteColumnBatches"/>,
/// <see cref="IStoredProcedureSource.ExecuteProcedureAsync"/> and mutating native statements only
/// through this class; a source sweep enforces it (V-PATH-EFFECT).
/// </summary>
public static partial class MutationGuard
{
    private static readonly AsyncLocal<EffectRegister?> s_register = new();
    private static readonly AsyncLocal<bool> s_inSend = new();
    private static readonly AsyncLocal<EffectKind?> s_callEffect = new();
    private static readonly AsyncLocal<StatementPosition?> s_position = new();

    /// <summary>
    /// The engine reports the statement it is about to run, so each send begun under it carries the
    /// statement's position. Call it at the start of the async method that runs
    /// the statement: the value then flows to everything the statement awaits, and the caller's position
    /// returns when that method does. Without a register it does nothing beyond one read.
    /// </summary>
    public static void AtStatement(AstNode statement)
    {
        if (s_register.Value is not null)
            s_position.Value = new StatementPosition(statement.Line, statement.Column);
    }

    /// <summary>
    /// For a source that records its own sends: the kind of effect the engine is making through the
    /// call running now (a write, a truncate, a mutating statement), or null for a read. Inside a
    /// recorded send it is null, so nothing below the send records again.
    /// </summary>
    public static EffectKind? CallEffect => s_inSend.Value ? null : s_callEffect.Value;

    /// <summary>
    /// Refuses a route that hosted runs do not support yet, at its entry and before it does anything, when
    /// this flow records its effects (durable dispatch X-6: refusing where the route is reached is exact, where a static
    /// check of the script can only approximate). Without a register it does nothing. An included script is
    /// supported once the run is bound: with an <see cref="ArtifactBinding"/> attached, the include
    /// is checked against it where its text is read instead.
    /// </summary>
    public static void RefuseUnsupportedRoute(UnsupportedRoute route)
    {
        if (route == UnsupportedRoute.IncludedScript && ArtifactBinding.Current is not null) return;
        if (s_register.Value is not null)
            throw new ETL_SQL.Core.Common.Exceptions.ExecutionException(
                $"Hosted runs do not support this statement yet ({route}). It was refused before it ran.");
    }

    /// <summary>The register of the attempt running on this flow, if one is attached.</summary>
    public static EffectRegister? Current => s_register.Value;

    /// <summary>
    /// Attaches <paramref name="register"/> to this flow and everything it starts: nested statements,
    /// executed scripts and child evaluators share it. Disposing restores the previous register.
    /// </summary>
    public static IDisposable Attach(EffectRegister register)
    {
        ArgumentNullException.ThrowIfNull(register);
        var previous = s_register.Value;
        s_register.Value = register;
        return new Restore(previous);
    }

    /// <summary>
    /// The kind of effect a write to <paramref name="source"/> is, or null when the source is local to
    /// the engine. A source that declares nothing and is neither a database nor a file is
    /// <see cref="EffectKind.Unclassified"/>, whose remote continuation is always unknown.
    /// </summary>
    public static EffectKind? WriteKind(IDataSource source) => source switch
    {
        IEngineLocalDataSource => null,
        IEffectKindDeclaring declaring => declaring.WriteEffectKind,
        // Before IDatabaseSource: the file connectors also implement it, and their writes are local files.
        IFileBackedDataSource => EffectKind.LocalFile,
        IDatabaseSource => EffectKind.DatabaseStatement,
        _ => EffectKind.Unclassified,
    };

    /// <summary>
    /// Begins one send. Call it immediately before the I/O call; call <see cref="MutationScope.Complete"/>
    /// on return, and dispose it in every case. A send begun inside another guarded send records
    /// nothing: the outer entry covers it.
    /// </summary>
    public static MutationScope Begin(EffectKind kind, string target, object? transaction = null, string? key = null)
    {
        var register = s_register.Value;
        if (register is null || s_inSend.Value)
            return default;
        return new MutationScope(register.Begin(kind, target, transaction, key, s_position.Value));
    }

    /// <summary>Writes rows to a destination the script names. A protected value is refused, temp tables included.</summary>
    public static Task WriteBatches(IDataSource destination, IAsyncEnumerable<DataTable> batches, bool append = false,
        CancellationToken cancellationToken = default) =>
        Write(destination, ProtectionBoundary.Checked(batches, cancellationToken), append, cancellationToken);

    /// <summary>
    /// Writes rows to a temp table the script names and hands the batches over without copying them. A temp
    /// table is not an effect, so nothing is recorded. A protected value is refused, as in <see cref="WriteBatches"/>.
    /// </summary>
    public static Task WriteOwnedBatches(InMemoryDataSource tempTable, IAsyncEnumerable<DataTable> batches, bool append = false,
        CancellationToken cancellationToken = default) =>
        tempTable.WriteOwnedBatches(ProtectionBoundary.Checked(batches, cancellationToken), append);

    /// <summary>
    /// Writes rows to a work table of the running query (CTE, VALUES, subquery), which the script can't
    /// name or keep. Protected values stay protected in it, so they may pass.
    /// </summary>
    public static Task WriteWorkTable(InMemoryDataSource workTable, IAsyncEnumerable<DataTable> batches, bool append = false,
        CancellationToken cancellationToken = default) =>
        Write(workTable, batches, append, cancellationToken);

    private static Task Write(IDataSource destination, IAsyncEnumerable<DataTable> batches, bool append,
        CancellationToken cancellationToken) =>
        destination is IEngineLocalDataSource
            ? RunRecorded(destination, () => destination.WriteBatches(batches, append, cancellationToken))
            : RunRecorded(destination, () => Confirmed(destination, batches, sent => destination.WriteAsync(sent, append, cancellationToken)));

    private static Task RunRecorded(IDataSource destination, Func<Task> send) =>
        s_register.Value is null ? send() : RunAsync(WriteKind(destination), destination, send);

    /// <summary>Counts the rows that a connector takes, and compares them with the rows that it says arrived (#633).</summary>
    private static async Task Confirmed(IDataSource destination, IAsyncEnumerable<DataTable> batches,
        Func<IAsyncEnumerable<DataTable>, Task<WriteResult>> write)
    {
        long sent = 0;
        (await write(Counted())).RequireAll(destination.ConnectorType, sent);

        async IAsyncEnumerable<DataTable> Counted([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var batch in batches.WithCancellation(cancellationToken))
            {
                sent += batch.Rows.Count;
                yield return batch;
            }
        }
    }

    /// <summary>Changes single rows of a table (#342). A protected value is refused, and each change must be confirmed.</summary>
    public static Task ApplyChanges(IRowChanges destination, IAsyncEnumerable<RowChange> changes, CancellationToken cancellationToken)
    {
        return RunRecorded(destination, async () =>
        {
            long sent = 0;
            (await destination.ApplyAsync(Checked(), cancellationToken)).RequireAll(destination.ConnectorType, sent);

            async IAsyncEnumerable<RowChange> Checked([EnumeratorCancellation] CancellationToken token = default)
            {
                await foreach (var change in changes.WithCancellation(token))
                {
                    foreach (var value in change.Values.Values) ProtectionBoundary.ForDestination(value);
                    sent++;
                    yield return change;
                }
            }
        });
    }

    /// <summary>Replaces a table with a result computed from its own rows, once <paramref name="check"/> has accepted the current ones.</summary>
    public static Task ReplaceChecked(ICheckedReplacement destination, IAsyncEnumerable<DataTable> batches, CurrentRowsCheck check,
        CancellationToken cancellationToken)
    {
        var allowed = ProtectionBoundary.Checked(batches, cancellationToken);
        return RunRecorded(destination, () => Confirmed(destination, allowed, sent => destination.ReplaceAsync(sent, check, cancellationToken)));
    }

    public static Task TruncateAsync(IDataSource destination) =>
        s_register.Value is null
            ? destination.TruncateAsync()
            : RunAsync(WriteKind(destination), destination, destination.TruncateAsync);

    public static Task WriteColumnBatches(IColumnarDataSink sink, IAsyncEnumerable<ColumnBatch> batches, bool append = false,
        CancellationToken cancellationToken = default) =>
        s_register.Value is null
            ? sink.WriteColumnBatches(batches, append, cancellationToken)
            : RunAsync(sink is IDataSource source ? WriteKind(source) : EffectKind.Unclassified, sink,
                () => sink.WriteColumnBatches(batches, append, cancellationToken));

    public static async Task<ProcedureCallResult> ExecuteProcedureAsync(IStoredProcedureSource source, string procedureName,
        IReadOnlyList<ProcedureArgument> arguments, CancellationToken cancellationToken)
    {
        foreach (var argument in arguments) ProtectionBoundary.ForNative(argument.Value);
        if (s_register.Value is null)
            return await source.ExecuteProcedureAsync(procedureName, arguments, cancellationToken).ConfigureAwait(false);
        // A procedure may change anything; it is a statement on the source, whatever the source declares.
        ProcedureCallResult result = null!;
        await RunAsync(source is IDataSource data ? WriteKind(data) ?? EffectKind.DatabaseStatement : EffectKind.DatabaseStatement,
            source, async () => result = await source.ExecuteProcedureAsync(procedureName, arguments, cancellationToken).ConfigureAwait(false))
            .ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// A native statement that may change data. <paramref name="send"/> starts it; the entry begins
    /// before that call, so a provider that sends eagerly is covered. The entry completes when the
    /// results are read to the end, and is uncertain if reading fails, is cancelled or stops early.
    /// Read-only statements are not wrapped; the sweep lists them with their reasons.
    /// </summary>
    public static IAsyncEnumerable<DataTable> Statement(IDataSource source, Func<IAsyncEnumerable<DataTable>> send) =>
        s_register.Value is null ? send()
        : source is IRecordsOwnSends ? OwnStatement(WriteKind(source), send)
        : GuardedStatement(source, send);

    // The source records its own sends; the statement only tells it that this call is an effect.
    private static async IAsyncEnumerable<DataTable> OwnStatement(EffectKind? kind, Func<IAsyncEnumerable<DataTable>> send,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var outer = s_callEffect.Value;
        s_callEffect.Value = kind;
        IAsyncEnumerator<DataTable> results;
        try
        {
            results = send().GetAsyncEnumerator(cancellationToken);
        }
        finally
        {
            s_callEffect.Value = outer;
        }

        await using (results.ConfigureAwait(false))
        {
            while (true)
            {
                bool more;
                s_callEffect.Value = kind;
                try
                {
                    more = await results.MoveNextAsync().ConfigureAwait(false);
                }
                finally
                {
                    s_callEffect.Value = outer;
                }
                if (!more)
                    break;
                yield return results.Current;
            }
        }
    }

    private static async IAsyncEnumerable<DataTable> GuardedStatement(IDataSource source, Func<IAsyncEnumerable<DataTable>> send,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var kind = WriteKind(source);
        using var scope = kind is null ? default : Begin(kind.Value, TargetOf(source), TransactionOf(source));
        var outer = s_inSend.Value;
        s_inSend.Value = true;
        IAsyncEnumerator<DataTable> results;
        try
        {
            results = send().GetAsyncEnumerator(cancellationToken);
        }
        finally
        {
            s_inSend.Value = outer;
        }

        await using (results.ConfigureAwait(false))
        {
            while (true)
            {
                bool more;
                s_inSend.Value = true;
                try
                {
                    more = await results.MoveNextAsync().ConfigureAwait(false);
                }
                finally
                {
                    s_inSend.Value = outer;
                }
                if (!more)
                    break;
                yield return results.Current;
            }
        }
        scope.Complete();
    }

    /// <summary>
    /// What a register entry names: the source's type, never its connection string, path or URL, so no
    /// credential or query string can leave the worker in a summary (durable dispatch c1 disclosure 3).
    /// </summary>
    public static string TargetOf(object source) => source.GetType().Name;

    // A source that records its own sends gets no outer entry, which would hide them; it is told the
    // call is an effect instead.
    private static Task RunAsync(EffectKind? kind, object source, Func<Task> send) =>
        source is IRecordsOwnSends ? RunOwnAsync(kind, send) : RunAsync(kind, TargetOf(source), send, TransactionOf(source));

    private static async Task RunOwnAsync(EffectKind? kind, Func<Task> send)
    {
        var outer = s_callEffect.Value;
        s_callEffect.Value = kind;
        try
        {
            await send().ConfigureAwait(false);
        }
        finally
        {
            s_callEffect.Value = outer;
        }
    }

    private static async Task RunAsync(EffectKind? kind, string target, Func<Task> send, object? transaction = null)
    {
        if (kind is null)
        {
            await send().ConfigureAwait(false);
            return;
        }

        using var scope = Begin(kind.Value, target, transaction);
        var outer = s_inSend.Value;
        s_inSend.Value = true;
        try
        {
            await send().ConfigureAwait(false);
        }
        finally
        {
            s_inSend.Value = outer;
        }
        scope.Complete();
    }

    private sealed class Restore(EffectRegister? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                s_register.Value = previous;
        }
    }
}

/// <summary>One guarded send; empty when no register is attached or an outer send covers it.</summary>
public readonly struct MutationScope : IDisposable
{
    private readonly EffectScope? _scope;

    internal MutationScope(EffectScope scope) => _scope = scope;

    public void Complete(bool handoffAcknowledged = true, RemoteContinuation? remote = null) =>
        _scope?.Complete(handoffAcknowledged, remote);

    public void Dispose() => _scope?.Dispose();
}
