using System;
using System.Text;

namespace OpenSmash.Core
{
    /// <summary>A mod list as one line of text (tools/mods.py, list_code): what the launchers copy to and take from the
    /// clipboard for Mods > Share mods.</summary>
    public static class ModListCode
    {
        /// <summary>tools/mods.py's LIST_CODE</summary>
        public const string Prefix = "OSMODS1:";

        /// <summary>The code in a pasted text, without what a chat put around it (a greeting before, a line after,
        /// invisible characters inside); null when the text holds none. The code ends at the first space or line end.</summary>
        public static string Find(string text)
        {
            int at = (text ?? "").IndexOf(Prefix, StringComparison.Ordinal);
            if (at < 0) return null;
            var code = new StringBuilder(Prefix);
            foreach (char c in text.Substring(at + Prefix.Length))
            {
                if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_') code.Append(c);
                else if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) continue;
                else break;
            }
            return code.Length > Prefix.Length ? code.ToString() : null;
        }
    }
}
