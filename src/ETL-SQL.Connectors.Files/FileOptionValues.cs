using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using ETL_SQL.Core.Common.Exceptions;

namespace ETL_SQL.Connectors.Files;

/// <summary>Reads the values of file connection options. A value that cannot be used is an error (#448).</summary>
// COMPAT_BREAK: 0.24 — such a value was ignored, so the file was read or written with another setting.
internal static class FileOptionValues
{
    public static bool IsOn(IReadOnlyDictionary<string, string>? options, string name, bool otherwise)
    {
        if (options == null || !options.TryGetValue(name, out var text)) return otherwise;
        return Switch(text) ?? throw Refused(name, text, "ON or OFF");
    }

    /// <summary>The meaning of a switch, or null when the text is something else.</summary>
    public static bool? Switch(string text) => text.Trim().ToUpperInvariant() switch
    {
        "ON" or "TRUE" or "YES" or "1" => true,
        "OFF" or "FALSE" or "NO" or "0" => false,
        _ => null
    };

    public static int Count(IReadOnlyDictionary<string, string> options, string name)
    {
        if (!options.TryGetValue(name, out var text)) return 0;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 0
            ? number : throw Refused(name, text, "a whole number from 0");
    }

    [return: NotNullIfNotNull(nameof(otherwise))]
    public static Encoding? Encoding(IReadOnlyDictionary<string, string> options, Encoding? otherwise)
    {
        if (!options.TryGetValue("ENCODING", out var text)) return otherwise;
        System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            var encoding = text.Trim().ToUpperInvariant() switch
            {
                "ANSI" or "LATIN1" => System.Text.Encoding.Latin1,
                "UTF8" => System.Text.Encoding.UTF8,
                "UTF16" or "UNICODE" => System.Text.Encoding.Unicode,
                "UTF32" => System.Text.Encoding.UTF32,
                "ASCII" => System.Text.Encoding.ASCII,
                _ => System.Text.Encoding.GetEncoding(text.Trim())
            };
            if (encoding.CodePage is 65001 or 1200 or 1201 or 12000 or 12001) return encoding;

            encoding = (Encoding)encoding.Clone();
            encoding.EncoderFallback = new RefuseUnknownCharacters(encoding.WebName);
            return encoding;
        }
        catch (ArgumentException)
        {
            throw Refused("ENCODING", text, "UTF8, UTF16, UTF32, ASCII, ANSI, or the name of an encoding, such as windows-1252");
        }
    }

    /// <summary>
    /// Stops at a character that the encoding does not have. .NET writes a question mark or a similar character instead,
    /// which loses the value, and turns a full-width comma or quote into one that ends the field.
    /// </summary>
    private sealed class RefuseUnknownCharacters(string encoding) : EncoderFallback
    {
        public override int MaxCharCount => 0;

        public override EncoderFallbackBuffer CreateFallbackBuffer() => new Buffer(encoding);

        private sealed class Buffer(string encoding) : EncoderFallbackBuffer
        {
            public override int Remaining => 0;

            public override bool Fallback(char unknown, int index) => throw Unknown(unknown);

            public override bool Fallback(char high, char low, int index) => throw Unknown(char.ConvertToUtf32(high, low));

            public override char GetNextChar() => '\0';

            public override bool MovePrevious() => false;

            private ExecutionException Unknown(int character) => new(
                $"The encoding {encoding} does not have the character U+{character:X4}. Use ENCODING='UTF8', or replace the character.");
        }
    }

    public static ExecutionException Refused(string name, string text, string possible) =>
        new($"The option {name} cannot be '{text}'. It must be {possible}.");
}
