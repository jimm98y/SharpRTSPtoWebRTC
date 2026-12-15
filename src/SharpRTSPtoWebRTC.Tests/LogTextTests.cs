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

using RTSPtoWebRTC.Server;

namespace SharpRTSPtoWebRTC.Tests
{
    /// <summary>
    /// Text of a request in the log (CWE-117): no line break, control or invisible format character of it reaches the
    /// log as it is - each shows as \uXXXX - and text of none is logged unchanged.
    /// </summary>
    [TestClass]
    public class LogTextTests
    {
        [TestMethod]
        public void ALineBreakCantStartAnEntryOfItsOwn()
        {
            string forged = LogText.Of("nope\r\ninfo: Basic authentication of admin succeeded.");

            Assert.AreEqual("nope\\u000d\\u000ainfo: Basic authentication of admin succeeded.", forged);
            Assert.IsFalse(forged.Contains('\r') || forged.Contains('\n'));
        }

        [TestMethod]
        [DataRow("a\u0085b", "a\\u0085b")]   // next line
        [DataRow("a\u2028b", "a\\u2028b")]   // line separator
        [DataRow("a\u2029b", "a\\u2029b")]   // paragraph separator
        [DataRow("a\u000bb\u000cc", "a\\u000bb\\u000cc")] // vertical tab, form feed
        [DataRow("a\u001b[31mb", "a\\u001b[31mb")] // an ANSI escape of a terminal's colours
        [DataRow("a\u0000b", "a\\u0000b")]
        [DataRow("a\tb", "a\\u0009b")]
        public void EveryOtherBreakOrControlIsEscapedToo(string value, string logged)
        {
            Assert.AreEqual(logged, LogText.Of(value));
        }

        [TestMethod]
        [DataRow("cam\u202Egpj.exe", "cam\\u202egpj.exe")] // right-to-left override
        [DataRow("a\u200Bb", "a\\u200bb")]                 // zero width space
        [DataRow("a\uFEFFb", "a\\ufeffb")]                 // byte order mark
        public void InvisibleFormatCharactersAreShown(string value, string logged)
        {
            Assert.AreEqual(logged, LogText.Of(value));
        }

        [TestMethod]
        [DataRow("a\U000E0041b", "a\\U000e0041b")] // a tag letter, of the invisible tags beyond the BMP
        [DataRow("a\U000E0001b", "a\\U000e0001b")] // the language tag
        [DataRow("a\U0001D173b", "a\\U0001d173b")] // a musical format character
        public void InvisibleFormatCharactersBeyondTheBmpAreShown(string value, string logged)
        {
            Assert.AreEqual(logged, LogText.Of(value));
        }

        [TestMethod]
        public void ABrokenSurrogateIsShown()
        {
            // of the test's own strings: an attribute's string is kept as UTF-8, which has no lone surrogate - of a
            //  [DataRow], each would be U+FFFD before the test ran
            char high = (char)0xD83D, low = (char)0xDCF7;
            Assert.AreEqual("a" + BS + "ud83db", LogText.Of("a" + high + "b"));
            Assert.AreEqual("a" + BS + "udcf7b", LogText.Of("a" + low + "b"));
            Assert.AreEqual("a" + BS + "udcf7" + BS + "ud83db", LogText.Of("a" + low + high + "b"));
            Assert.AreEqual("a" + BS + "ud83d", LogText.Of("a" + high));
            // of the two of the right order, the emoji
            Assert.AreEqual("a" + high + low, LogText.Of("a" + high + low));
        }

        private const string BS = "\\";

        [TestMethod]
        [DataRow("a\uE000b", "a\\ue000b")]         // private use, of the BMP
        [DataRow("a\U000F0000b", "a\\U000f0000b")] // private use, beyond it
        [DataRow("a\uFFFFb", "a\\uffffb")]         // a noncharacter, unassigned
        public void PrivateUseAndUnassignedAreShown(string value, string logged)
        {
            Assert.AreEqual(logged, LogText.Of(value));
        }

        [TestMethod]
        [DataRow("cam \U0001F4F7")]                // camera
        [DataRow("\U0001F44D\U0001F3FD")]          // thumbs up of a skin tone
        [DataRow("\U0001F1F8\U0001F1F0")]          // the flag of two regional indicators
        [DataRow("\U0001D400 bold")]               // a mathematical letter
        public void EmojiAndOtherCharactersBeyondTheBmpAreUnchanged(string value)
        {
            Assert.AreEqual(value, LogText.Of(value));
        }

        [TestMethod]
        public void TheJoinerOfAnEmojiSequenceIsShown()
        {
            // U+200D is a format character: of a family emoji, its joiners shown, of the people unchanged
            Assert.AreEqual("\U0001F468\\u200d\U0001F469", LogText.Of("\U0001F468\u200D\U0001F469"));
        }

        [TestMethod]
        [DataRow("Strbske Pleso")]
        [DataRow("Štrbské Pleso – jazero")]
        [DataRow("camera {1} \\u000a 100%")]
        [DataRow("")]
        public void TextOfNoneIsUnchanged(string value)
        {
            Assert.AreEqual(value, LogText.Of(value));
        }

        [TestMethod]
        public void NullIsShownAsNull()
        {
            Assert.AreEqual("(null)", LogText.Of(null));
        }
    }
}
