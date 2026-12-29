using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core.Common;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Data;

/// <summary>
/// Refuses protected values where they would leave the engine: native SQL, data writes, commands and
/// code. The message names the rule, never the value or its length.
/// </summary>
public static partial class ProtectionBoundary
{
    /// <summary>A value about to be bound to native SQL, a procedure call or an external program.</summary>
    public static object? ForNative(object? value) => value is ProtectedValue
        ? throw new ProtectedValueException(ProtectedValueException.ToNative,
            "a protected value can't be passed to native SQL, a stored procedure or an external program. Use it only to authenticate a connection or as an encryption key.")
        : value;

    /// <summary>A value about to be written, sent or used as the operand of a command.</summary>
    public static object? ForDestination(object? value) => value is ProtectedValue
        ? throw new ProtectedValueException(ProtectedValueException.ToDestination,
            "a protected value can't be written to a file, table or message, or used as a path or command option. Use it only to authenticate a connection or as an encryption key.")
        : value;

    /// <summary>A row about to be written to a spill file, which keeps rows as typed columns or plain text.</summary>
    public static void ForSpill(Row row, int columnCount)
    {
        for (var i = 0; i < columnCount; i++) ForSpill(row[i]);
    }

    /// <inheritdoc cref="ForSpill(Row, int)"/>
    public static object? ForSpill(object? value) => value is ProtectedValue
        ? throw new ProtectedValueException(ProtectedValueException.ToDestination,
            "the query needs a spill file and one of its columns is protected. Select the protected column in a smaller query, or raise the memory grant.")
        : value;

    /// <summary>Text about to be parsed and run.</summary>
    public static object? ForCode(object? value) => value is ProtectedValue
        ? throw new ProtectedValueException(ProtectedValueException.AsCode,
            "text built from a protected value can't be run as code. Refer to the variable by name inside the code instead.")
        : value;

    /// <summary>
    /// Evaluates a command operand: a path, an option, a message field or a column value. Handlers use
    /// this unless they mask, store or compute with the value, so a new command refuses by default.
    /// </summary>
    public static async ValueTask<object?> EvaluateOperand(this IEvaluationContext context, Expression? expression, Row row) =>
        ForDestination(await context.EvaluateValue(expression, row));

    /// <summary>
    /// Evaluates a connection option. A protected value is opened only for an option that holds a credential;
    /// a path, host or database name would show it in errors and catalog views. A sealed literal, which is how
    /// script encryption stores connection details, is opened in any option and noted in <paramref name="opened"/>.
    /// A lineage name is the exception: it is shown, and script encryption leaves it as it is.
    /// </summary>
    public static ValueTask<object?> EvaluateConnectionOption(
        this IEvaluationContext context, string key, Expression? expression, Row row, ISet<string>? opened = null)
    {
        if (LineageName.IsOption(key)) return EvaluateLineageName(context, expression, row);
        var isSealed = IsSealedLiteral(expression);
        if (isSealed) opened?.Add(key);
        return isSealed || IsCredentialOption(key)
            ? context.EvaluateValue(expression, row, decryptSensitive: true)
            : context.EvaluateOperand(expression, row);
    }

    private static async ValueTask<object?> EvaluateLineageName(IEvaluationContext context, Expression? expression, Row row)
    {
        var value = IsSealedLiteral(expression) ? null : await context.EvaluateValue(expression, row);
        return value is ProtectedValue || IsSealedLiteral(expression)
            ? throw new ProtectedValueException(ProtectedValueException.ToDestination,
                $"{LineageName.Option} is shown in lineage as plain text, so it can't be an encrypted or protected value. Use a general name that tells your users where the data comes from, such as 'Sales Warehouse', without a server name or connection string.")
            : value;
    }

    /// <summary>The name that stands for a connection's target in a set of opened settings.</summary>
    public const string TargetSetting = "";

    /// <summary>
    /// The name that stands for a target from a protected variable. Its public parts still count as settings of the
    /// connection, so that a resumed run sees another server, but they must not be shown or confirmed.
    /// </summary>
    public const string ProtectedTarget = "PROTECTED TARGET";

    /// <summary>
    /// Evaluates a connection target. A protected one is opened only when it is a connection string or URL
    /// that has a credential in it. A sealed literal and a protected value are both noted in <paramref name="opened"/>.
    /// </summary>
    public static async ValueTask<object?> EvaluateConnectionTarget(
        this IEvaluationContext context, Expression? expression, Row row, ISet<string> opened)
    {
        if (IsSealedLiteral(expression))
        {
            opened.Add(TargetSetting);
            return await context.EvaluateValue(expression, row, decryptSensitive: true);
        }
        var value = await context.EvaluateValue(expression, row);
        if (value is not ProtectedValue) return value;
        if (await context.EvaluateValue(expression, row, decryptSensitive: true) is not string text || !HasCredentialField(text))
            return ForDestination(value);
        opened.Add(ProtectedTarget);
        return text;
    }

    /// <summary>True when a connection's target or options show a credential.</summary>
    public static bool HoldsCredential(string? target, IReadOnlyDictionary<string, string>? options) =>
        HasCredentialField(target ?? "")
        || options?.Any(o => !string.IsNullOrEmpty(o.Value) && (IsCredentialOption(o.Key) || HasCredentialField(o.Value))) == true;

    /// <summary>
    /// A keyed digest of a connection's settings without its credentials and without the settings in
    /// <paramref name="opened"/>. Equal digests mean that two connections have the same public settings.
    /// </summary>
    public static string DigestPublicSettings(
        string type, string? target, IReadOnlyDictionary<string, string>? options, IReadOnlySet<string> opened, string key)
    {
        var settings = new List<string> { type.ToUpperInvariant() };
        // A target built from options repeats them, so one opened setting keeps the whole target out.
        if (opened.All(o => o == ProtectedTarget || IsCredentialOption(o))) settings.Add(WithoutCredentials(target ?? ""));
        foreach (var (name, value) in (options ?? new Dictionary<string, string>()).OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
            if (!IsCredentialOption(name) && !opened.Contains(name))
                settings.Add(name.ToUpperInvariant() + "=" + WithoutCredentials(value));
        return Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(key), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(settings)));
    }

    private static string WithoutCredentials(string target) => UrlUserInfo().Replace(
        FieldWithValue().Replace(target, m => IsCredentialOption(m.Groups[1].Value.Replace(" ", "")) ? "" : m.Value), "://");

    /// <summary>
    /// Evaluates the password a command sets on an account at the service it talks to. The caller may send it only
    /// in that request's password field. When it is protected, the caller must not show the answer, which can repeat it.
    /// </summary>
    public static async ValueTask<(string? Password, bool IsProtected)> EvaluateAccountPassword(
        this IEvaluationContext context, Expression expression, Row row)
    {
        var value = await context.EvaluateValue(expression, row);
        return value is ProtectedValue
            ? ((await context.EvaluateValue(expression, row, decryptSensitive: true))?.ToString(), true)
            : (value?.ToString(), false);
    }

    private static bool IsSealedLiteral(Expression? expression) =>
        expression is LiteralExpression { Value: string text } && CryptoUtils.IsEncrypted(text);

    public static bool IsCredentialOption(string key) =>
        (SecretRedactor.IsSensitiveKey(key) && !key.EndsWith("PATH", StringComparison.OrdinalIgnoreCase)
            && !key.EndsWith("FILE", StringComparison.OrdinalIgnoreCase))
        || key.Trim().ToUpperInvariant() is "KEY" or "ENCRYPTION_KEY" or "SAS" or "SIGNATURE";

    private static bool HasCredentialField(string target) =>
        TargetField().Matches(target).Any(m => IsCredentialOption(m.Groups[1].Value.Replace(" ", "")))
        || UrlUserInfo().IsMatch(target);

    [GeneratedRegex(@"(?:^|[;?&])\s*([\w .-]+?)\s*=", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TargetField();

    [GeneratedRegex(@"(?:^|[;?&])\s*([\w .-]+?)\s*=[^;&]*", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FieldWithValue();

    [GeneratedRegex(@"://[^/\s:@]*:[^@\s/]+@", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UrlUserInfo();

    /// <summary>Checks rows on their way to a destination, before each batch reaches it.</summary>
    internal static async IAsyncEnumerable<DataTable> Checked(IAsyncEnumerable<DataTable> batches,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var batch in batches.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            foreach (var row in batch.Rows)
                for (var i = 0; i < batch.Schema.ColumnCount; i++) ForDestination(row[i]);
            yield return batch;
        }
    }
}
