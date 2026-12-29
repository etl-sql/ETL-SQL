using System;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Core.Common.Exceptions;

public class ETLException : Exception
{
    public ETLException(string message) : base(SecretRedactor.Redact(message) ?? string.Empty) { }
    public ETLException(string message, Exception innerException) : base(SecretRedactor.Redact(message) ?? string.Empty, innerException) { }
}

public class SyntaxException : ETLException
{
    public int Line { get; }
    public int Column { get; }

    public SyntaxException(string message, int line = 0, int column = 0)
        : base(Sanitize(message, line, column))
    {
        Line = line;
        Column = column;
    }

    private static string Sanitize(string message, int line, int column)
    {
        if (string.IsNullOrEmpty(message)) return $"at line {line}, col {column}";
        var sanitized = SecretRedactor.Redact(message);
        return $"{sanitized} at line {line}, col {column}";
    }
}

/// <summary>
/// Safe, sanitized classification for transient connector errors eligible for opt-in native-block
/// retry (<c>OPTION (RETRY = n)</c>). Set at the connector boundary without exposing raw provider
/// exceptions.
/// </summary>
public enum TransientFailureKind
{
    None = 0,
    Deadlock,
    SerializationFailure,
    ConnectionLost
}

public class ExecutionException : ETLException
{
    public string? StatementContext { get; }
    public int Line { get; }
    public int Column { get; }
    public int ErrorNumber { get; }
    public int Severity { get; }
    public int State { get; }
    public TransientFailureKind TransientKind { get; init; } = TransientFailureKind.None;

    public ExecutionException(string message, string? statementContext = null, int line = 0, int column = 0, int errorNumber = 50000, int severity = 16, int state = 1) : base(message)
    {
        StatementContext = statementContext;
        Line = line;
        Column = column;
        ErrorNumber = errorNumber;
        Severity = severity;
        State = state;
    }

    public ExecutionException(string message, Exception innerException, string? statementContext = null, int line = 0, int column = 0, int errorNumber = 50000, int severity = 16, int state = 1)
        : base(message, innerException)
    {
        StatementContext = statementContext;
        Line = line;
        Column = column;
        ErrorNumber = errorNumber;
        Severity = severity;
        State = state;
    }
}

/// <summary>
/// A mutating Gateway request was dispatched, but no authoritative terminal outcome was received.
/// Callers must not retry it automatically; an operator must reconcile the durable triage case.
/// </summary>
public sealed class AmbiguousGatewayWriteException : ExecutionException
{
    public string OperationId { get; }

    public AmbiguousGatewayWriteException(string operationId)
        : base($"Gateway write operation '{operationId}' has an ambiguous outcome and requires operator triage.")
    {
        OperationId = operationId;
    }
}

public class ConnectionException : ExecutionException
{
    public string ConnectionAlias { get; }
    public ConnectionException(string message, string alias, Exception? inner = null)
        : base($"Connection '{alias}' failed: {message}", inner!, null)
    {
        ConnectionAlias = alias;
    }
}

public class RowSkipException : ETLException
{
    public RowSkipException(string message) : this(message, message) { }

    /// <param name="message">The full message, which may quote the offending row's values.</param>
    /// <param name="reason">The same rule without row values, safe to write to logs.</param>
    public RowSkipException(string message, string reason) : base(message) => Reason = reason;

    /// <summary>The violated rule and column, without row values.</summary>
    public string Reason { get; }
}

/// <summary>#260: another session changed a table between a statement's read and its write. Nothing was changed.</summary>
public sealed class DestinationChangedException(string table) : ExecutionException(
    $"[DESTINATION_CHANGED] {table} was changed by another session while this statement was running, so writing its result would undo that change. "
    + "No changes were made. Run the statement again.");

/// <summary>#341: writing a whole table back would remove or change something that the statement does not name. Nothing was changed.</summary>
public sealed class RewriteLosesDataException(string table, string loss, string instead) : ExecutionException(
    $"[REWRITE_LOSES_DATA] UPDATE, DELETE and MERGE write all of {table} back, and that would lose data: {loss}. No changes were made. {instead}");
