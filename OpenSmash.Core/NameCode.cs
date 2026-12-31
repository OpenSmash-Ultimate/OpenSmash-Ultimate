using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace OpenSmash.Core
{
    /// <summary>What stands behind an account's name: "Name#0007", or with letters "Name#48K1". Text everywhere, 1 to 8 of A-Z and 0-9; the
    /// accounts service answers with a number today ("tag") and may answer with text, there or in a field of its own ("code").
    /// Never asked for by name: only what comes is read.</summary>
    public static class NameCode
    {
        /// <summary>what is shown where there is none</summary>
        public const string None = "0000";

        /// <summary>the code as it is shown and compared, in capitals, a number with at least four digits; null when it is none</summary>
        public static string Of(string text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > 8 || !text.All(char.IsAsciiLetterOrDigit)) return null;
            return text.All(char.IsAsciiDigit) ? text.PadLeft(4, '0') : text.ToUpperInvariant();
        }
        public static string Of(long number) => number < 0 ? null : Of(number.ToString(CultureInfo.InvariantCulture));

        /// <summary>an answer's row: its "code" when that is one, else its "tag", a number or text</summary>
        public static string From(JsonElement row) => Read(row, "code") ?? Read(row, "tag") ?? None;

        static string Read(JsonElement row, string field)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(field, out var v)) return null;
            return v.ValueKind == JsonValueKind.String ? Of(v.Text()) : v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? Of(n) : null;
        }
    }
}
