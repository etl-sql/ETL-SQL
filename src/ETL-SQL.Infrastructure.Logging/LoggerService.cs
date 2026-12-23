using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using ETL_SQL.Core.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Context;
using Serilog.Events;
using Serilog.Parsing;

namespace ETL_SQL.Common;
/// <summary>
/// Default implementation of ILogger that handles multiple Serilog sinks (App, Script, Test),
/// Console output, and UI callbacks.
/// </summary>
public class LoggerService : ILogger, ILoggerService, IDisposable
{
    private static readonly MessageTemplateParser TemplateParser = new();
    private static readonly Serilog.Core.Logger TemplateBinder = new LoggerConfiguration().CreateLogger();
    private static readonly Serilog.Formatting.Display.MessageTemplateTextFormatter ConsoleFormatter = new("{Message:l}");
    private Serilog.Core.Logger? _appLogger;
    private Serilog.Core.Logger? _scriptLogger;
    private Serilog.Core.Logger? _testLogger;
    private readonly AsyncLocal<string?> _sessionId = new();
    private readonly AsyncLocal<IDisposable?> _sessionContext = new();

    public bool IsSilent { get; set; }
    public bool IsVerbose { get; set; }
    public bool IsFileLogging { get; set; }
    public bool SuppressConsole { get; set; }
    public bool IsJsonMode { get; set; }

    /// <summary>
    /// Keeps standard output free for a command's own result: warnings and errors go to standard error, and
    /// anything less is left to the log file.
    /// </summary>
    public bool ProblemsToStandardError { get; set; }

    /// <summary>
    /// Set by web hosts: the raw query string of the request being served. Its values are masked in the
    /// log sinks and on the console. <see cref="OnMessage"/> feeds the caller's own output and keeps them.
    /// </summary>
    public Func<string?>? RequestQuery { get; set; }
    public event Action<string, string?, ConsoleColor>? OnMessage;

    public bool IsDebugEnabled => IsVerbose;
    public bool IsVerboseEnabled => IsVerbose;

    /// <summary>
    /// When set, enriches every Serilog log event with a SessionId property and
    /// prefixes console output with [sid:{value}] for correlation across concurrent sessions.
    /// </summary>
    public string? SessionId
    {
        get => _sessionId.Value;
        set
        {
            _sessionId.Value = value;
            _sessionContext.Value?.Dispose();
            _sessionContext.Value = value != null
                ? LogContext.PushProperty("SessionId", value)
                : null;
        }
    }

    public void Log(LogLevel level, string message, Exception? ex = null)
    {
        if (IsSilent && level != LogLevel.Error) return;
        if (level == LogLevel.Debug && !IsVerbose) return;

        WriteCore(level, "{Message}", ex, message);
    }

    // ── Structured-template overloads ─────────────────────────────────────
    // Pass the raw template + args to Serilog so named properties are
    // preserved in file/Seq sinks for structured querying.

    public void Debug(string template, params object?[] args)
    {
        if (IsSilent || !IsVerbose) return;
        WriteCore(LogLevel.Debug, template, null, args);
    }

    public void Info(string template, params object?[] args)
    {
        if (IsSilent) return;
        WriteCore(LogLevel.Info, template, null, args);
    }

    public void Warning(string template, params object?[] args)
    {
        if (IsSilent) return;
        WriteCore(LogLevel.Warning, template, null, args);
    }

    public void Error(string template, Exception? ex, params object?[] args)
    {
        WriteCore(LogLevel.Error, template, ex, args);
    }

    public void WriteStaticDocumentation(TrustedDocumentation content, ConsoleColor color = ConsoleColor.White)
    {
        if (IsSilent) return;

        var safeContent = SecretRedactor.RedactRuntimeSecrets(content.Text) ?? string.Empty;
        var consoleMessage = _sessionId.Value != null
            ? $"[{_sessionId.Value}] {safeContent}"
            : safeContent;

        if (!SuppressConsole)
        {
            if (color != ConsoleColor.White) Console.ForegroundColor = color;
            Console.WriteLine(consoleMessage);
            if (color != ConsoleColor.White) Console.ResetColor();
        }

        OnMessage?.Invoke(consoleMessage, _sessionId.Value, color);
    }

    // ── Shared write path ──────────────────────────────────────────────────
    private void WriteCore(LogLevel level, string template, Exception? ex, params object?[] args)
    {
        var serilogLevel = level switch
        {
            LogLevel.Error => LogEventLevel.Error,
            LogLevel.Warning => LogEventLevel.Warning,
            LogLevel.Debug => LogEventLevel.Debug,
            _ => LogEventLevel.Information
        };

        var color = level switch
        {
            LogLevel.Error => ConsoleColor.Red,
            LogLevel.Warning => ConsoleColor.Yellow,
            LogLevel.Debug => ConsoleColor.DarkGray,
            _ => ConsoleColor.White
        };

        // 1. Serilog structured write — named properties preserved in file/Seq sinks
        var safeTemplate = SecretRedactor.Redact(template) ?? string.Empty;
        var safeArgs = args.Select(RedactLogArgument).ToArray();
        // COMPAT_BREAK: 0.20.0 — the property name protects bare secret values as well as objects.
        var argumentIndex = 0;
        foreach (var property in TemplateParser.Parse(safeTemplate).Tokens.OfType<PropertyToken>())
        {
            var index = property.TryGetPositionalValue(out var position) ? position : argumentIndex;
            if (index < safeArgs.Length && SecretRedactor.IsSensitiveKey(property.PropertyName))
                safeArgs[index] = SecretRedactor.Mask;
            argumentIndex++;
        }
        var safeException = SecretRedactor.RedactException(ex);
        var query = RequestQuery?.Invoke();
        var logTemplate = safeTemplate;
        var logArgs = safeArgs;
        var logException = safeException;
        if (!string.IsNullOrEmpty(query))
        {
            logTemplate = RequestQueryMask.MaskText(safeTemplate, query);
            logArgs = safeArgs.Select(arg => MaskQueryValue(arg, query)).ToArray();
            logException = RequestQueryLogProtection.MaskException(safeException, query);
        }
        _appLogger?.Write(serilogLevel, logException, logTemplate, logArgs);
        _scriptLogger?.Write(serilogLevel, logException, logTemplate, logArgs);
        _testLogger?.Write(serilogLevel, logException, logTemplate, logArgs);

        // 3. Console — format template and prefix SessionId when set
        var consoleMessage = safeTemplate;
        if (TemplateBinder.BindMessageTemplate(safeTemplate, safeArgs, out var parsedTemplate, out var properties))
        {
            using var writer = new StringWriter();
            ConsoleFormatter.Format(new LogEvent(DateTimeOffset.Now, serilogLevel, null, parsedTemplate, properties), writer);
            consoleMessage = writer.ToString();
        }
        if (_sessionId.Value != null) consoleMessage = $"[{_sessionId.Value}] {consoleMessage}";
        if (safeException != null) consoleMessage += $"{Environment.NewLine}Exception: {safeException.Message}";

        if (ProblemsToStandardError)
        {
            if (level is LogLevel.Warning or LogLevel.Error)
                Console.Error.WriteLine(RequestQueryMask.MaskText(consoleMessage, query));
        }
        else if (((!IsSilent || level == LogLevel.Error) && !SuppressConsole) || (level == LogLevel.Error && !IsJsonMode))
        {
            if (color != ConsoleColor.White) Console.ForegroundColor = color;
            Console.WriteLine(RequestQueryMask.MaskText(consoleMessage, query));
            if (color != ConsoleColor.White) Console.ResetColor();
        }

        // 4. UI Callback - pass current SessionId for filtering
        OnMessage?.Invoke(consoleMessage, _sessionId.Value, color);

    }

    internal void WriteHostEvent<TState>(string category, Microsoft.Extensions.Logging.LogLevel level,
        EventId eventId, TState state, Exception? exception, IExternalScopeProvider scopes)
    {
        if (_appLogger == null || level == Microsoft.Extensions.Logging.LogLevel.None) return;
        var sink = _appLogger.ForContext("SourceContext", category).ForContext("EventId", eventId.Id);
        var scopeProperties = new Dictionary<string, object?>();
        scopes.ForEachScope((scope, properties) =>
        {
            if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                foreach (var pair in pairs) properties[pair.Key] = pair.Value;
            else properties["Scope"] = scope;
        }, scopeProperties);
        foreach (var pair in scopeProperties)
            sink = sink.ForContext(pair.Key, SecretRedactor.IsSensitiveKey(pair.Key) ? SecretRedactor.Mask : RedactLogArgument(pair.Value));

        var fields = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToList();
        var template = fields?.FirstOrDefault(p => p.Key == "{OriginalFormat}").Value as string;
        var values = fields?.Where(p => p.Key != "{OriginalFormat}").Select(p => (p.Key,
            Value: SecretRedactor.IsSensitiveKey(p.Key) ? SecretRedactor.Mask : RedactLogArgument(p.Value))).ToList();
        var arguments = values?.Select(p => p.Value).ToArray();
        var tokens = TemplateParser.Parse(template ?? string.Empty).Tokens.OfType<PropertyToken>().ToList();
        if (values != null && !tokens.Any(token => token.IsPositional))
        {
            // Bind by name: a host may list its fields in another order than its template uses them.
            var byName = values.GroupBy(p => p.Key).ToDictionary(group => group.Key, group => new Queue<object>(group.Select(p => p.Value)));
            arguments = tokens.Select(token =>
                byName.TryGetValue(token.PropertyName, out var queue) && queue.TryDequeue(out var value) ? value : "<null>").ToArray();
        }
        if (template == null)
        {
            template = "{State}";
            arguments = [RedactLogArgument(state)];
        }
        sink.Write((LogEventLevel)Math.Clamp((int)level, 0, 5), SecretRedactor.RedactException(exception),
            SecretRedactor.Redact(template) ?? string.Empty, arguments!);
    }

    private static object MaskQueryValue(object arg, string query)
    {
        var text = arg.ToString() ?? string.Empty;
        var masked = RequestQueryMask.MaskText(text, query);
        return masked == text ? arg : masked;
    }

    private static object RedactLogArgument(object? arg)
    {
        if (arg is null) return "<null>";
        if (arg is Exception ex) return (object?)SecretRedactor.RedactException(ex) ?? "<null>";
        if (arg is string text) return SecretRedactor.Redact(text) ?? string.Empty;
        if (arg is bool or byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal or DateTime or DateTimeOffset or TimeSpan or Guid)
            return arg;

        // Arbitrary ToString/destructuring can expose nested credentials. Serialize only a
        // sanitized tree; unsupported or cyclic objects fail closed without logging their error.
        try
        {
            var element = JsonSerializer.SerializeToElement(arg, new JsonSerializerOptions { MaxDepth = 16 });
            return JsonSerializer.Serialize(SanitizeElement(element));
        }
        catch (Exception)
        {
            return "[unavailable log object]";
        }
    }

    private static object? SanitizeElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(
            property => property.Name,
            property => SecretRedactor.IsSensitiveKey(property.Name) ? SecretRedactor.Mask : SanitizeElement(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(SanitizeElement).ToArray(),
        JsonValueKind.String => SecretRedactor.Redact(element.GetString()),
        _ => element
    };

    public void InitializeAppLogger(IConfiguration configuration, string defaultDirectory = "logs/app")
    {
        var level = configuration["Logging:LogLevel:Default"] ?? "Information";
        if (!Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(level, true, out var minimum))
            throw new ArgumentException("Logging:LogLevel:Default is invalid.");
        InitializeAppLogger(configuration["Logging:AppLog:Directory"] ?? defaultDirectory,
            configuration.GetValue("Logging:AppLog:RetentionDays", 30),
            configuration.GetValue("Logging:AppLog:FileSizeLimitMb", 10),
            minimum, configuration["Logging:AppLog:Format"] ?? "Text");
    }

    public void InitializeAppLogger(string logDirectory, int retentionDays = 30, int fileSizeLimitMb = 10)
        => InitializeAppLogger(logDirectory, retentionDays, fileSizeLimitMb, Microsoft.Extensions.Logging.LogLevel.Debug, "Text");

    public void InitializeAppLogger(string logDirectory, int retentionDays, int fileSizeLimitMb,
        Microsoft.Extensions.Logging.LogLevel minimumLevel, string format)
    {
        logDirectory = ResolvePath(logDirectory);
        Directory.CreateDirectory(logDirectory);
        PurgeOldLogs(logDirectory, retentionDays, "*.log");

        _appLogger?.Dispose();
        Serilog.Formatting.ITextFormatter formatter = format.ToUpperInvariant() switch
        {
            "TEXT" => new Serilog.Formatting.Display.MessageTemplateTextFormatter(
                "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}]{SessionId: [sid=]:l} {Message:lj} {Properties:j}{NewLine}{Exception}"),
            "JSON" => new Serilog.Formatting.Json.JsonFormatter(renderMessage: true),
            _ => throw new ArgumentException("Logging:AppLog:Format must be Text or Json.")
        };
        _appLogger = new LoggerConfiguration()
            .MinimumLevel.Is((LogEventLevel)Math.Clamp((int)minimumLevel, 0, 5))
            .Filter.ByIncludingOnly(_ => minimumLevel != Microsoft.Extensions.Logging.LogLevel.None)
            .Enrich.FromLogContext()
            .WriteTo.File(
                formatter: formatter,
                path: Path.Combine(logDirectory, "etlsql-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: fileSizeLimitMb > 0 ? (long?)fileSizeLimitMb * 1024 * 1024 : null,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: null,
                retainedFileTimeLimit: retentionDays > 0 ? TimeSpan.FromDays(retentionDays) : null)
            .CreateLogger();
    }

    public void InitializeScriptLogger(string sourceScript, string logDirectory, int retentionDays = 30, int fileSizeLimitMb = 10)
    {
        IsFileLogging = true;
        logDirectory = ResolvePath(logDirectory);
        Directory.CreateDirectory(logDirectory);
        PurgeOldLogs(logDirectory, retentionDays, "*.log");

        string scriptName = Path.GetFileNameWithoutExtension(sourceScript);
        string dateStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        _scriptLogger?.Dispose();
        _scriptLogger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .WriteTo.File(
                path: Path.Combine(logDirectory, $"{scriptName}_{dateStamp}-.log"),
                rollingInterval: RollingInterval.Infinite,
                fileSizeLimitBytes: fileSizeLimitMb > 0 ? (long?)fileSizeLimitMb * 1024 * 1024 : null,
                rollOnFileSizeLimit: true,
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}]{SessionId: [sid=]:l} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        Log(LogLevel.Info, "--- ETL-SQL Script Log Started ---");
    }

    public void InitializeTestLogger(string logDirectory, int retentionDays = 30, int fileSizeLimitMb = 50)
    {
        logDirectory = ResolvePath(logDirectory);
        Directory.CreateDirectory(logDirectory);

        _testLogger?.Dispose();
        _testLogger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .WriteTo.File(
                path: Path.Combine(logDirectory, "test-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: fileSizeLimitMb > 0 ? (long?)fileSizeLimitMb * 1024L * 1024L : null,
                rollOnFileSizeLimit: true,
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}]{SessionId: [sid=]:l} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        Log(LogLevel.Info, "=== ETL-SQL Test Logger Initialized ===");
    }

    private string ResolvePath(string path)
    {
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(path);
    }

    private void PurgeOldLogs(string directory, int days, string pattern)
    {
        if (days <= 0) return;
        var cutoff = DateTime.Now.AddDays(-days);
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(directory, pattern).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return; // no log directory yet, or not listable: nothing to purge
        }

        // Per file: one log still held open (often today's) must not stop the purge of older ones.
        foreach (var file in files)
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // retried at the next purge
            }
        }
    }

    public void Dispose()
    {
        _sessionContext.Value?.Dispose();
        _testLogger?.Dispose();
        _scriptLogger?.Dispose();
        _appLogger?.Dispose();
    }
}
