using System;
using System.Linq;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Core.Data;

/// <summary>A failure that concerns a protected value. The message never contains the value or its length.</summary>
public class ProtectedValueException : ExecutionException
{
    public const string ToNative = "PROTECTED_VALUE_TO_NATIVE";
    public const string ToDestination = "PROTECTED_VALUE_TO_DESTINATION";
    public const string AsCode = "PROTECTED_VALUE_AS_CODE";
    public const string ExpressionFailed = "PROTECTED_VALUE_EXPRESSION_FAILED";

    /// <summary>A diagnostic, not a failure: a declaration without protection received a protected value.</summary>
    public const string ConflictRetained = "PROTECTION_CONFLICT_RETAINED";

    public string Code { get; }

    public ProtectedValueException(string code, string message) : base($"{code}: {message}") => Code = code;

    /// <summary>
    /// Replaces an error raised while computing with a protected value: such errors usually quote their
    /// operand. The original is not kept as the inner exception, because logs print that too.
    /// </summary>
    public static ProtectedValueException Failed(Exception original) => new(ExpressionFailed,
        $"an expression that uses a protected value failed ({original.GetType().Name}). The details are withheld because they can contain the value.");

    /// <summary>False for control flow, cancellation, lost audit events and errors that are already value-free.</summary>
    public static bool MustReplace(Exception ex) => ex is not (ProtectedValueException or OperationCanceledException
        or Governance.AuditUnavailableException or IControlFlowSignal);
}

/// <summary>
/// A protection failure that ends the whole run. No CATCH runs for it at any level, so a script can't
/// go on after a value it should have protected from the start.
/// </summary>
public abstract class ProtectionRunEndedException(string code, string message) : ProtectedValueException(code, message)
{
    /// <summary>True for such a failure, also when a parallel block or another error wraps it.</summary>
    public static bool IsIn(Exception? exception) => exception switch
    {
        null => false,
        ProtectionRunEndedException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsIn),
        _ => IsIn(exception.InnerException),
    };
}

/// <summary>A script chosen at run time protects a variable, and its caller gave it a public value.</summary>
public sealed class ProtectionConflictException(string variable) : ProtectionRunEndedException(ConflictCode,
    $"the script protects {variable}, but its caller treats the value as public. The script did not start and the run was stopped. " +
    "The value may already appear in earlier output: if it is secret, rotate it. " +
    "Declare the source protected in the caller before passing it to a dynamically selected script.")
{
    public const string ConflictCode = "PROTECTION_CONFLICT";
}

/// <summary>A resumed run lacks protected values its checkpoint could not seal, so it did not save them.</summary>
public sealed class ProtectedValueNotSavedException(System.Collections.Generic.IEnumerable<string> variables)
    : ProtectionRunEndedException(NotSavedCode,
        $"the checkpoint holds no value for {string.Join(", ", variables)}, because protected values are saved only when a key " +
        "provider is configured. Supply them again as run variables (--var), or start a new run.")
{
    public const string NotSavedCode = "PROTECTED_VALUE_NOT_SAVED";
}

/// <summary>A resumed run can't make a connection again whose credentials its checkpoint did not save.</summary>
public sealed class ConnectionNotSavedException(string connections, string reason)
    : ProtectionRunEndedException(ProtectedValueNotSavedException.NotSavedCode,
        $"the checkpoint holds no credentials for {connections}, because they are saved only when a key provider is configured, and {reason}. " +
        "Start a new run, or configure a key provider.");

/// <summary>A script differs from the text that was checked before the run started.</summary>
public sealed class PreflightPinMismatchException(string? detail = null) : ProtectionRunEndedException(PinCode,
    detail ?? "a script file changed after the run checked it, so it was not run. Start a new run.")
{
    public const string PinCode = "PREFLIGHT_PIN_MISMATCH";
}

/// <summary>Marks an exception that steers a script (RETURN, BREAK, CONTINUE, GOTO) and reports no failure.</summary>
public interface IControlFlowSignal { }
