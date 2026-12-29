using System;
using System.Collections.Generic;
using System.Text;

namespace ETL_SQL.Core.Data;

/// <summary>
/// Counts and cuts text by character (Unicode code point), so an emoji is one character and is never cut in half (#388).
/// .NET strings hold such a character in two units.
/// </summary>
public static class Characters
{
    private static bool AreUnits(ReadOnlySpan<char> text) => text.IndexOfAnyInRange('\uD800', '\uDFFF') < 0;

    /// <summary>How many units the character at <paramref name="index"/> has.</summary>
    public static int Width(ReadOnlySpan<char> text, int index) =>
        char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;

    public static int Count(ReadOnlySpan<char> text)
    {
        if (AreUnits(text)) return text.Length;
        var count = 0;
        for (var i = 0; i < text.Length; i += Width(text, i)) count++;
        return count;
    }

    /// <summary>The unit where the character number <paramref name="skip"/> after <paramref name="from"/> starts, or the length.</summary>
    public static int IndexOf(string text, long skip, int from = 0)
    {
        if (skip <= 0) return from;
        if (AreUnits(text.AsSpan(from))) return (int)Math.Min(text.Length, from + skip);
        while (skip-- > 0 && from < text.Length) from += Width(text, from);
        return from;
    }

    /// <summary>The 1-based position of the character at a unit, or 0 when <paramref name="index"/> is negative.</summary>
    public static int Position(string text, int index) => index < 0 ? 0 : Count(text.AsSpan(0, index)) + 1;

    /// <summary>The first <paramref name="count"/> characters.</summary>
    public static string First(string text, long count)
    {
        var end = IndexOf(text, count);
        return end == text.Length ? text : text[..end];
    }

    /// <summary>SQL SUBSTRING: a start before 1 counts, but gives no characters.</summary>
    public static string Slice(string text, long start, long? length)
    {
        var skip = Math.Max(start, 1) - 1;
        var take = length is { } count ? start + count - 1 - skip : long.MaxValue;
        if (take <= 0) return "";
        var from = IndexOf(text, Math.Min(skip, text.Length));
        return text[from..IndexOf(text, Math.Min(take, text.Length), from)];
    }

    public static string Reverse(string text)
    {
        var reversed = text.ToCharArray();
        Array.Reverse(reversed);
        if (AreUnits(text)) return new string(reversed);
        for (var i = 0; i + 1 < reversed.Length; i++)
        {
            if (!char.IsLowSurrogate(reversed[i]) || !char.IsHighSurrogate(reversed[i + 1])) continue;
            (reversed[i], reversed[i + 1]) = (reversed[i + 1], reversed[i]);
            i++;
        }
        return new string(reversed);
    }

    /// <summary>The characters, one string each.</summary>
    public static List<string> Split(string text)
    {
        var characters = new List<string>(text.Length);
        for (var i = 0; i < text.Length; i += Width(text, i)) characters.Add(text.Substring(i, Width(text, i)));
        return characters;
    }

    /// <summary>The runs of <paramref name="size"/> characters: abcd has abc and bcd for 3.</summary>
    public static IEnumerable<string> Runs(string text, int size)
    {
        var start = 0;
        for (var end = IndexOf(text, size); Count(text.AsSpan(start, end - start)) == size; end += Width(text, end))
        {
            yield return text[start..end];
            if (end == text.Length) yield break;
            start += Width(text, start);
        }
    }

    /// <summary>
    /// Writes each character of two texts as one unit, so that code that compares unit by unit compares characters.
    /// The result is only for comparing the two with each other.
    /// </summary>
    public static (string, string) ForComparing(string left, string right)
    {
        if (AreUnits(left) && AreUnits(right)) return (left, right);
        var standIns = new Dictionary<string, char>(StringComparer.Ordinal);
        // A private character that neither text has.
        var next = '\uE000';
        string Write(string text)
        {
            var result = new StringBuilder(text.Length);
            foreach (var character in Split(text))
            {
                if (character.Length == 1) { result.Append(character); continue; }
                if (!standIns.TryGetValue(character, out var standIn))
                {
                    while (left.Contains(next) || right.Contains(next)) next++;
                    standIns[character] = standIn = next++;
                }
                result.Append(standIn);
            }
            return result.ToString();
        }
        return (Write(left), Write(right));
    }

    /// <summary>Removes any of <paramref name="characters"/> from the ends.</summary>
    public static string Trim(string text, string characters, bool start, bool end)
    {
        if (AreUnits(characters))
        {
            var units = characters.ToCharArray();
            // An empty array would mean white space.
            if (units.Length == 0) return text;
            return start && end ? text.Trim(units) : start ? text.TrimStart(units) : text.TrimEnd(units);
        }
        var set = new HashSet<string>(Split(characters), StringComparer.Ordinal);
        var parts = Split(text);
        var (first, last) = (0, parts.Count);
        while (start && first < last && set.Contains(parts[first])) first++;
        while (end && last > first && set.Contains(parts[last - 1])) last--;
        return string.Concat(parts.GetRange(first, last - first));
    }

    /// <summary>The number of the first character.</summary>
    public static int CodePoint(string text) => Width(text, 0) == 2 ? char.ConvertToUtf32(text[0], text[1]) : text[0];
}
