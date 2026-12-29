using System.Globalization;

namespace ETL_SQL.Orchestrator.Execution;

/// <summary>
/// Exact parsing, validation, and truncation-down formatting for container <c>--cpus</c> limits.
/// Prevents rounding above the approved budget, rounding below Docker's minimum (where <c>0</c>
/// means unlimited CPU), culture-dependent formatting, and signed 64-bit nano-CPU overflow.
/// </summary>
internal static class SandboxCpuBudget
{
    /// <summary>
    /// Smallest CPU limit emitted. Docker documents 0.01 as the lowest CPU limit and interprets
    /// <c>--cpus 0</c> as unlimited.
    /// </summary>
    internal const decimal MinimumCpus = 0.01m;

    /// <summary>
    /// Largest CPU count Docker can represent as signed 64-bit nano-CPUs (<c>long.MaxValue / 10^9</c>).
    /// </summary>
    internal const decimal MaximumCpus = 9_223_372_036.854775807m;

    /// <summary>Largest value representable after truncation to three fractional digits.</summary>
    internal const decimal MaximumQuantizedCpus = 9_223_372_036.854m;

    private const int MaxFractionDigits = 9;
    private const long NanoCpusPerCore = 1_000_000_000L;

    /// <summary>
    /// Parses a CPU count strictly as ASCII digits with an optional fraction (surrounding whitespace
    /// ignored; no sign, exponent, group separators, or non-ASCII digits). Never rounds the input.
    /// </summary>
    internal static bool TryParseExact(string? text, out decimal value)
    {
        value = 0m;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        var point = trimmed.IndexOf('.', StringComparison.Ordinal);
        if (point >= 0 && trimmed.IndexOf('.', point + 1) >= 0)
            return false;

        var whole = point < 0 ? trimmed : trimmed[..point];
        var fraction = point < 0 ? string.Empty : trimmed[(point + 1)..];
        if (whole.Length == 0 || (point >= 0 && fraction.Length == 0))
            return false;
        if (!whole.All(char.IsAsciiDigit) || !fraction.All(char.IsAsciiDigit))
            return false;

        whole = whole.TrimStart('0');
        fraction = fraction.TrimEnd('0');
        if (whole.Length > 10 || fraction.Length > MaxFractionDigits)
            return false;

        var normalized = (whole.Length == 0 ? "0" : whole)
            + (fraction.Length == 0 ? string.Empty : "." + fraction);
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var exact))
            return false;

        if (exact < MinimumCpus || exact > MaximumCpus)
            return false;

        value = exact;
        return true;
    }

    /// <summary>
    /// Truncates an approved CPU budget down toward zero to three fractional digits and verifies
    /// the emitted invariant text parses back within bounds and never exceeds <paramref name="approvedCpus"/>.
    /// </summary>
    internal static bool TryQuantize(decimal approvedCpus, out string formatted, out decimal quantized)
    {
        formatted = string.Empty;
        quantized = 0m;

        if (approvedCpus < MinimumCpus || approvedCpus > MaximumCpus)
            return false;

        var candidate = decimal.Round(approvedCpus, 3, MidpointRounding.ToZero);
        if (candidate < MinimumCpus || candidate > approvedCpus || candidate > MaximumCpus)
            return false;

        if (candidate > MaximumQuantizedCpus || candidate * NanoCpusPerCore > long.MaxValue)
            return false;

        var text = candidate.ToString("0.###", CultureInfo.InvariantCulture);
        if (!TryParseExact(text, out var parsed)
            || parsed != candidate
            || parsed < MinimumCpus
            || parsed > approvedCpus
            || parsed > MaximumCpus)
        {
            return false;
        }

        formatted = text;
        quantized = candidate;
        return true;
    }

    /// <summary>
    /// Validates and truncates a floating-point CPU limit down to three fractional digits, ensuring
    /// the emitted value stays finite, at least <see cref="MinimumCpus"/>, within Docker's signed
    /// 64-bit nano-CPU range, and never above <paramref name="maxCpuCores"/>.
    /// </summary>
    internal static bool TryQuantizeFromDouble(double maxCpuCores, out string formatted, out decimal quantized)
    {
        formatted = string.Empty;
        quantized = 0m;

        if (double.IsNaN(maxCpuCores)
            || double.IsInfinity(maxCpuCores)
            || maxCpuCores < (double)MinimumCpus
            || maxCpuCores > (double)MaximumQuantizedCpus)
        {
            return false;
        }

        decimal exact;
        try
        {
            exact = (decimal)maxCpuCores;
        }
        catch (OverflowException)
        {
            return false;
        }

        if (!TryQuantize(exact, out var text, out var candidate))
            return false;

        if ((double)candidate > maxCpuCores)
            return false;

        formatted = text;
        quantized = candidate;
        return true;
    }

    internal static void Validate(SandboxResourceLimits limits)
    {
        if (limits.ExactMaxCpuCores is { } exact)
        {
            if (double.IsNaN(limits.MaxCpuCores)
                || double.IsInfinity(limits.MaxCpuCores)
                || limits.MaxCpuCores < (double)MinimumCpus
                || (double)exact != limits.MaxCpuCores
                || !TryQuantize(exact, out _, out _))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(limits.MaxCpuCores),
                    "The sandbox CPU limit must be a valid budget between 0.01 and 9223372036.854775807 cores.");
            }
            return;
        }

        if (!TryQuantizeFromDouble(limits.MaxCpuCores, out _, out _))
        {
            throw new ArgumentOutOfRangeException(
                nameof(limits.MaxCpuCores),
                "The sandbox CPU limit must be a valid budget between 0.01 and 9223372036.854 cores.");
        }
    }

    internal static string FormatDockerCpus(SandboxResourceLimits limits)
    {
        if (limits.ExactMaxCpuCores is { } exact)
        {
            if ((double)exact == limits.MaxCpuCores && TryQuantize(exact, out var exactFormatted, out _))
                return exactFormatted;

            throw new ArgumentOutOfRangeException(
                nameof(limits.MaxCpuCores),
                "The sandbox CPU limit cannot be formatted safely for the container runtime.");
        }

        if (TryQuantizeFromDouble(limits.MaxCpuCores, out var formatted, out _))
            return formatted;

        throw new ArgumentOutOfRangeException(
            nameof(limits.MaxCpuCores),
            "The sandbox CPU limit cannot be formatted safely for the container runtime.");
    }
}
