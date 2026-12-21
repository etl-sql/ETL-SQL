using System;
using ETL_SQL.Core.Data;

namespace ETL_SQL.Engine;

/// <summary>
/// Tracks one computation. <see cref="Open"/> hands out an operand's real value and remembers that it
/// was protected; <see cref="Close"/> protects the result if any operand was.
/// </summary>
internal sealed class ProtectionScope(bool openSealed = false)
{
    /// <summary>True when an <c>ENC:</c> literal is decrypted as it is read.</summary>
    public bool OpenSealed { get; } = openSealed;

    public bool IsProtected { get; private set; }

    public object? Open(object? value)
    {
        if (value is not ProtectedValue) return value;
        IsProtected = true;
        return ProtectedValue.Reveal(value, RevealCapability.Computation);
    }

    public object? Close(object? result) => IsProtected ? ProtectedValue.Protect(result) : result;

    /// <summary>True for an error that may quote a protected operand and must be replaced.</summary>
    public bool MustReplace(Exception ex) => IsProtected && ProtectedValueException.MustReplace(ex);
}
