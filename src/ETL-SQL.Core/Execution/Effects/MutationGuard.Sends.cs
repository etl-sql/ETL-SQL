using System;
using System.Net.Http;
using System.Threading.Tasks;

namespace ETL_SQL.Core.Execution.Effects;

/// <summary>
/// A data source that records each of its own sends at the innermost call, inside its retry loop
/// (the design contract). The interface guard opens no entry around its writes, so the
/// per-attempt entries the source begins are not hidden by an outer one.
/// </summary>
public interface IRecordsOwnSends;

/// <summary>How a send that returned is concluded.</summary>
public enum SendConclusion
{
    /// <summary>The response settles the outcome: applied, or definitively refused.</summary>
    Completed,
    /// <summary>The response does not settle whether the receiver applied it (for example a timeout status).</summary>
    Uncertain,
}

/// <summary>
/// Sends made inside connectors: one entry per attempt, begun immediately before the
/// I/O call. Connector code wraps the call expression, so the source sweep can check that each
/// send primitive sits inside a guard.
/// </summary>
public static partial class MutationGuard
{
    /// <summary>
    /// Runs one send. <paramref name="kind"/> null means this call is not an effect (a read, a
    /// credential exchange) and records nothing. An exception after the entry began leaves it
    /// uncertain; a returned result is concluded by <paramref name="conclude"/>, or completed.
    /// </summary>
    /// <param name="key">The deduplication key every resend of this operation carries, if the receiver honours one.</param>
    public static async Task<T> SendAsync<T>(EffectKind? kind, object source, Func<Task<T>> send,
        Func<T, SendConclusion>? conclude = null, RemoteContinuation? remote = null, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(send);
        if (kind is null || s_register.Value is null)
            return await send().ConfigureAwait(false);

        using var scope = Begin(kind.Value, TargetOf(source), key: key);
        var outer = s_inSend.Value;
        s_inSend.Value = true;
        T result;
        try
        {
            result = await send().ConfigureAwait(false);
        }
        finally
        {
            s_inSend.Value = outer;
        }
        if ((conclude?.Invoke(result) ?? SendConclusion.Completed) == SendConclusion.Completed)
            scope.Complete(remote: remote);
        return result;
    }

    /// <inheritdoc cref="SendAsync{T}"/>
    public static Task SendAsync(EffectKind? kind, object source, Func<Task> send, RemoteContinuation? remote = null)
    {
        ArgumentNullException.ThrowIfNull(send);
        return SendAsync<bool>(kind, source, async () =>
        {
            await send().ConfigureAwait(false);
            return true;
        }, remote: remote);
    }

    /// <inheritdoc cref="SendAsync{T}"/>
    public static T Send<T>(EffectKind? kind, object source, Func<T> send, Func<T, SendConclusion>? conclude = null,
        RemoteContinuation? remote = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(send);
        if (typeof(Task).IsAssignableFrom(typeof(T)))
            throw new ArgumentException("An asynchronous send is guarded with SendAsync.", nameof(send));
        if (kind is null || s_register.Value is null)
            return send();

        using var scope = Begin(kind.Value, TargetOf(source));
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
        if ((conclude?.Invoke(result) ?? SendConclusion.Completed) == SendConclusion.Completed)
            scope.Complete(remote: remote);
        return result;
    }

    /// <summary>
    /// The HTTP contract of the inventory: 408, 429 and 5xx
    /// leave the request uncertain, since the receiver may have applied it; any other response
    /// settles it.
    /// </summary>
    public static SendConclusion HttpConclusion(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var status = (int)response.StatusCode;
        return status is 408 or 429 or >= 500 ? SendConclusion.Uncertain : SendConclusion.Completed;
    }

    /// <summary>
    /// Retry gating (the design contract): take a mark at the start of each attempt. With a
    /// register attached, an attempt that began a send may be retried only under a named safe-retry
    /// contract; <see cref="MayRetry"/> says whether it began none. Without a register every retry is allowed.
    /// </summary>
    public static long RetryMark() => s_register.Value?.Sequence ?? 0;

    /// <inheritdoc cref="RetryMark"/>
    public static bool MayRetry(long mark) => s_register.Value is not { } register || register.Sequence == mark;

    /// <summary>
    /// Whether a failed attempt may be split and resent piecewise: never, with a register attached, unless
    /// the destination declares an atomic-batch contract and the failure is a typed definite batch rejection.
    /// No destination declares one, so with a register a failed batch is never bisected.
    /// </summary>
    public static bool MayBisect => s_register.Value is null;

    /// <summary>Whether an HTTP method can change the receiver's state: anything but GET, HEAD and OPTIONS.</summary>
    public static bool IsEffectMethod(HttpMethod method) =>
        method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options;
}
