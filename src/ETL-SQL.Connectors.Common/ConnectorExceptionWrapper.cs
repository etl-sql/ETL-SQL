using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Core.Common;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Connectors.Shared
{
    public static partial class ConnectorExceptionWrapper
    {
        // Patterns that may reveal hostnames, credentials, or file paths in provider exception messages.
        [GeneratedRegex(
            @"(?:Server|Data\s+Source|Host|Password|Pwd|User\s+Id|Uid|Username|Database|Initial\s+Catalog|Dsn)\s*=\s*[^\s;,""'`]+" // connection string key=value
            + @"|'[^']{1,64}'@'[^']{1,128}'"           // MySQL 'user'@'host'
            + @"|""[^""]{1,64}""@""[^""]{1,128}"""     // quoted user@host
            + @"|(?:[A-Za-z]:\\|/(?:etc|home|root|usr|var|srv|opt|tmp)/)[^\s'""]*" // Windows and Unix paths
            + @"|\b(?:\d{1,3}\.){3}\d{1,3}\b"          // IPv4 addresses
            + @"|(?:[a-zA-Z0-9-]{2,63}\.){1,5}[a-zA-Z]{2,6}(?::\d{2,5})?\b", // hostnames (host.domain.tld[:port])
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
        private static partial Regex SensitivePatterns();

        // COMPAT_BREAK: 0.25 — a server's message showed values from the data (#619)
        private static string SanitizeMessage(string message) =>
            SensitivePatterns().Replace(ErrorText.WithoutValues(message), "<redacted>");

        public static TransientFailureKind ClassifyTransportLoss(Exception ex)
        {
            for (var cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is System.Net.Sockets.SocketException or System.IO.IOException or System.IO.EndOfStreamException)
                    return TransientFailureKind.ConnectionLost;
            }
            return TransientFailureKind.None;
        }

        public static ExecutionException Wrap(
            string connectorName,
            Exception ex,
            TransientFailureKind transientKind = TransientFailureKind.None)
        {
            if (ex is ExecutionException executionException) return executionException;
            var resolvedKind = transientKind != TransientFailureKind.None
                ? transientKind
                : ClassifyTransportLoss(ex);
            // COMPAT_BREAK: 0.20.0 — raw provider details must not escape through InnerException/ToString.
            return new ExecutionException($"{connectorName} connector error: {SanitizeMessage(ex.Message)}")
            {
                TransientKind = resolvedKind
            };
        }

        /// <summary>
        /// Converts a provider exception, reporting a cancellation when the run was already cancelled. Some drivers
        /// (SQL Server, ODBC) raise an ordinary database error for a command that was cancelled.
        /// </summary>
        public static Exception WrapOrCancel(
            string connectorName,
            Exception ex,
            CancellationToken cancellationToken,
            TransientFailureKind transientKind = TransientFailureKind.None) =>
            cancellationToken.IsCancellationRequested
                ? new OperationCanceledException(
                    $"{connectorName} operation was cancelled: {SanitizeMessage(ex.Message)}", cancellationToken)
                : Wrap(connectorName, ex, transientKind);

        /// <summary>
        /// Runs an async provider operation, converting any matching provider exception into a
        /// sanitized <see cref="ExecutionException"/> at the connector boundary. Centralizes the
        /// catch-when(shouldWrap) -> Wrap pattern so providers don't each hand-roll it.
        /// </summary>
        public static async Task<T> RunAsync<T>(
            string connectorName,
            Func<Exception, bool> shouldWrap,
            Func<Task<T>> operation)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex) when (shouldWrap(ex))
            {
                throw Wrap(connectorName, ex);
            }
        }

        public static IAsyncEnumerable<T> WrapAsync<T>(
            IAsyncEnumerable<T> source,
            string connectorName,
            Func<Exception, bool> shouldWrap,
            CancellationToken cancellationToken = default) =>
            WrapAsync(source, connectorName, shouldWrap, classifyTransient: null, cancellationToken);

        public static async IAsyncEnumerable<T> WrapAsync<T>(
            IAsyncEnumerable<T> source,
            string connectorName,
            Func<Exception, bool> shouldWrap,
            Func<Exception, TransientFailureKind>? classifyTransient,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await using var enumerator = source.GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync();
                }
                catch (Exception ex) when (shouldWrap(ex))
                {
                    var kind = classifyTransient?.Invoke(ex) ?? TransientFailureKind.None;
                    throw WrapOrCancel(connectorName, ex, cancellationToken, kind);
                }

                if (!moved) yield break;
                yield return enumerator.Current;
            }
        }
    }
}
