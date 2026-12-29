using System;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ETL_SQL.Core.Common;

namespace ETL_SQL.Core.Data;

/// <summary>
/// Why engine code needs the value inside a <see cref="ProtectedValue"/>. There is no general-purpose
/// reason: display, native SQL and data writes have none, so they can only mask or refuse.
/// The architecture tests pin which files may name each capability.
/// </summary>
public sealed class RevealCapability
{
    /// <summary>The engine computes with the value and protects whatever it derives from it.</summary>
    public static readonly RevealCapability Computation = new();

    /// <summary>Connector authentication, or the key or password of an encryption operation.</summary>
    public static readonly RevealCapability Credential = new();

    /// <summary>The value is about to be sealed with session key material.</summary>
    public static readonly RevealCapability SealedPersistence = new();

    private RevealCapability() { }
}

/// <summary>
/// A value of a protected class, or one derived from it. Protection belongs to the value, so it
/// follows assignment, expressions and script boundaries whatever the variable is called.
/// </summary>
/// <remarks>
/// Text, JSON and the debugger show <see cref="SecretRedactor.Mask"/>, which gives away neither the
/// content nor its length. It is deliberately not <see cref="IConvertible"/>: code that does not know
/// about protection fails without quoting the value instead of passing it on.
/// </remarks>
[DebuggerDisplay(SecretRedactor.Mask)]
[JsonConverter(typeof(MaskingConverter))]
public sealed class ProtectedValue
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly object _value;

    private ProtectedValue(object value) => _value = value;

    /// <summary>Protects a value. NULL has nothing to protect, and a protected value is returned as it is.</summary>
    public static object? Protect(object? value) =>
        value is null or DBNull or ProtectedValue ? value : new ProtectedValue(value);

    /// <summary>The value itself for code that holds a capability; any other value unchanged.</summary>
    public static object? Reveal(object? value, RevealCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        return value is ProtectedValue p ? p._value : value;
    }

    /// <summary>Applies a computation to the real value and protects the result.</summary>
    public static object? Lift(object? value, Func<object?, object?> compute)
    {
        if (value is not ProtectedValue p) return compute(value);
        try { return Protect(compute(p._value)); }
        catch (Exception ex) when (ProtectedValueException.MustReplace(ex)) { throw ProtectedValueException.Failed(ex); }
    }

    /// <summary>Applies a computation to two values and protects the result if either is protected.</summary>
    public static object? Lift(object? left, object? right, Func<object?, object?, object?> compute)
    {
        if (left is not ProtectedValue && right is not ProtectedValue) return compute(left, right);
        try { return Protect(compute(Inner(left), Inner(right))); }
        catch (Exception ex) when (ProtectedValueException.MustReplace(ex)) { throw ProtectedValueException.Failed(ex); }
    }

    /// <summary>The type a variable display names: the real one, never this wrapper.</summary>
    public static Type? TypeOf(object? value) => Inner(value)?.GetType();

    private static object? Inner(object? value) => value is ProtectedValue p ? p._value : value;

    public override string ToString() => SecretRedactor.Mask;
    public override bool Equals(object? obj) => obj is ProtectedValue other && _value.Equals(other._value);
    public override int GetHashCode() => _value.GetHashCode();

    private sealed class MaskingConverter : JsonConverter<ProtectedValue>
    {
        public override ProtectedValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("A protected value is never read from JSON.");

        public override void Write(Utf8JsonWriter writer, ProtectedValue value, JsonSerializerOptions options) =>
            writer.WriteStringValue(SecretRedactor.Mask);
    }
}
