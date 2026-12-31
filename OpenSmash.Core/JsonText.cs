// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Text.Json;

namespace OpenSmash.Core
{
    public static class JsonText
    {
        /// <summary>a JSON value's text, "" when it is none. A name cut in the middle of an emoji is no text to JsonElement.GetString,
        /// which throws InvalidOperationException for it: one such name took the whole board with it.</summary>
        public static string Text(this JsonElement v)
        {
            if (v.ValueKind != JsonValueKind.String) return "";
            try { return v.GetString() ?? ""; } catch (InvalidOperationException) { return ""; }
        }
    }
}
