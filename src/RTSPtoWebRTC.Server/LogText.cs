// SharpRTSPtoWebRTC
// Copyright (C) 2026 Lukas Volf
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RTSPtoWebRTC.Server
{
    /// <summary>
    /// Text of a request, made safe to log (CWE-117): its control characters - the line breaks above all - its invisible
    /// format characters, such as the bidirectional overrides and the tags, and its private use, unassigned and broken
    /// surrogate code points escaped, as \uXXXX, or \UXXXXXXXX beyond the BMP. A camera's name of the URL, or an offer's
    /// text in an exception's message, can then neither start a log entry of its own nor hide what it is. Text of none -
    /// accents, quotes, emoji - is logged as it is.
    /// </summary>
    public static class LogText
    {
        // A character beyond the BMP, its surrogate pair first, and its category decided of the whole of it below: of
        //  .NET's regular expressions, \p{..} is of UTF-16 code units alone. Then of one code unit: Cc, the C0 and C1
        //  controls, \r, \n and U+0085 of them; Cf, format characters, U+202E and the zero widths of them; Co, private
        //  use; Cn, unassigned; U+2028 and U+2029, the line and paragraph separators; and a surrogate of no pair.
        private static readonly Regex Unsafe = new Regex(
            @"[\uD800-\uDBFF][\uDC00-\uDFFF]|[\p{Cc}\p{Cf}\p{Co}\p{Cn}\u2028\u2029\uD800-\uDFFF]",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static string Of(string value)
        {
            if (value == null)
                return "(null)";
            return Unsafe.Replace(value, Escape);
        }

        private static string Escape(Match match)
        {
            string text = match.Value;
            if (text.Length == 2)
            {
                // beyond the BMP: escaped of its category alone - an emoji is logged as it is
                var rune = new Rune(text[0], text[1]);
                switch (Rune.GetUnicodeCategory(rune))
                {
                    case UnicodeCategory.Format:
                    case UnicodeCategory.PrivateUse:
                    case UnicodeCategory.OtherNotAssigned:
                        return "\\U" + rune.Value.ToString("x8", CultureInfo.InvariantCulture);
                    default:
                        return text;
                }
            }
            return "\\u" + ((int)text[0]).ToString("x4", CultureInfo.InvariantCulture);
        }
    }
}
