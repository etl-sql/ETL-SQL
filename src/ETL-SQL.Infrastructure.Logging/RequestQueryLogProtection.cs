using System.Collections;
using ETL_SQL.Core.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ETL_SQL.Common;

/// <summary>
/// Wraps a web host's logger factory so every provider, at every configured level, receives events whose
/// request query values are already masked. Filtering a category would not do: a provider-specific level
/// in configuration brings the category back.
/// </summary>
public static class RequestQueryLogProtection
{
    /// <param name="services">A collection that already holds the host's <see cref="ILoggerFactory"/>.</param>
    /// <param name="currentQuery">
    /// Returns the raw query string of the request being served, or null. Called for every event, on whichever
    /// thread logs, so it must not read the HttpContext.
    /// </param>
    public static IServiceCollection AddRequestQueryLogProtection(this IServiceCollection services, Func<string?> currentQuery)
    {
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(ILoggerFactory) && !d.IsKeyedService)
            ?? throw new InvalidOperationException("Logging must be registered before request query protection.");
        services.Remove(registered);

        Func<IServiceProvider, ILoggerFactory> inner;
        if (registered.ImplementationType is { } type)
        {
            services.AddSingleton(type);
            inner = provider => (ILoggerFactory)provider.GetRequiredService(type);
        }
        else if (registered.ImplementationFactory is { } create)
            inner = provider => (ILoggerFactory)create(provider);
        else
            inner = _ => (ILoggerFactory)registered.ImplementationInstance!;

        return services.AddSingleton<ILoggerFactory>(provider => new MaskingFactory(inner(provider), currentQuery));
    }

    private sealed class MaskingFactory(ILoggerFactory inner, Func<string?> currentQuery) : ILoggerFactory
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) =>
            new MaskingLogger(inner.CreateLogger(categoryName), categoryName, currentQuery);
        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);
        public void Dispose() => inner.Dispose();
    }

    private sealed class MaskingLogger(Microsoft.Extensions.Logging.ILogger inner, string category, Func<string?> currentQuery)
        : Microsoft.Extensions.Logging.ILogger
    {
        private readonly bool _webServer = category.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal);
        // Request lines carry protocol versions, ports and status codes that a short value such as "1" would
        // erase. Their query is a field of its own, so only their exceptions need short-value masking.
        private readonly bool _requestLine = category == "Microsoft.AspNetCore.Hosting.Diagnostics";

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => inner.IsEnabled(logLevel);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            var query = currentQuery();
            var text = state.ToString() ?? "";
            var fields = Mask(state as IEnumerable<KeyValuePair<string, object?>>, query, out var changed);
            var masked = MaskText(text, query);
            return changed || masked != text ? inner.BeginScope(new MaskedState(fields, masked)) : inner.BeginScope(state);
        }

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!inner.IsEnabled(logLevel)) return;
            var query = currentQuery();
            var text = formatter(state, exception);
            var maskedText = MaskText(text, query);
            var fields = Mask(state as IEnumerable<KeyValuePair<string, object?>>, query, out var changed);
            var maskedException = MaskException(exception, query, _webServer);
            if (!changed && maskedText == text && ReferenceEquals(maskedException, exception))
                inner.Log(logLevel, eventId, state, exception, formatter);
            else
                inner.Log(logLevel, eventId, new MaskedState(fields, maskedText), maskedException, static (masked, _) => masked.ToString());
        }

        private string MaskText(string text, string? query) => RequestQueryMask.MaskText(text, query, _webServer, !_requestLine);

        private List<KeyValuePair<string, object?>> Mask(IEnumerable<KeyValuePair<string, object?>>? fields, string? query, out bool changed)
        {
            changed = false;
            var result = new List<KeyValuePair<string, object?>>();
            foreach (var (key, value) in fields ?? [])
            {
                var text = value?.ToString() ?? "";
                var masked = _webServer && key is ("QueryString" or "Query") ? RequestQueryMask.MaskQuery(text) : MaskText(text, query);
                changed |= masked != text;
                result.Add(new(key, masked == text ? value : masked));
            }
            return result;
        }
    }

    internal static Exception? MaskException(Exception? exception, string? query, bool requestTargets = false)
    {
        if (exception is null) return null;
        var text = exception.ToString();
        // An untouched exception keeps its type for providers that inspect it.
        return RequestQueryMask.MaskText(text, query, requestTargets) == text
            ? exception
            : SecretRedactor.RedactException(exception, part => RequestQueryMask.MaskText(part, query, requestTargets));
    }

    private sealed class MaskedState(List<KeyValuePair<string, object?>> fields, string text) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public KeyValuePair<string, object?> this[int index] => fields[index];
        public int Count => fields.Count;
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => fields.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public override string ToString() => text;
    }
}
