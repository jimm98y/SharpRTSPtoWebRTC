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

using SharpRTSPtoWebRTC.WebRTCProxy;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SharpRTSPtoWebRTC.Tests
{
    /// <summary>
    /// The AAC frames of an RTP packet, copied into one buffer of the pool for the transcoder: each after its length, in
    /// order; of a list or of any enumerable alike, and of empty frames none.
    /// </summary>
    [TestClass]
    public class AudioFramePackingTests
    {
        private static List<byte[]> Unpack(byte[] packed, int length)
        {
            var frames = new List<byte[]>();
            for (int at = 0; at + 2 <= length;)
            {
                int frameLength = packed[at] | packed[at + 1] << 8;
                frames.Add(packed.AsSpan(at + 2, frameLength).ToArray());
                at += 2 + frameLength;
            }
            return frames;
        }

        private static byte[] Frame(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 7 + seed)).ToArray();

        [TestMethod]
        public void FramesComeOutAsTheyWentIn()
        {
            var frames = new[] { Frame(1, 1), Frame(300, 2), Frame(0, 3), Frame(700, 4) };
            IEnumerable<ReadOnlyMemory<byte>>[] inputs =
            {
                frames.Select(f => new ReadOnlyMemory<byte>(f)).ToList(),          // the RTSP client's list
                frames.Select(f => new ReadOnlyMemory<byte>(f)),                   // any enumerable
            };
            foreach (var input in inputs)
            {
                byte[] packed = RTSPtoWebRTCProxy.Pack(input, out int length);
                Assert.AreEqual(2 + 1 + 2 + 300 + 2 + 700, length);
                var unpacked = Unpack(packed, length);
                Assert.AreEqual(3, unpacked.Count);
                CollectionAssert.AreEqual(frames[0], unpacked[0]);
                CollectionAssert.AreEqual(frames[1], unpacked[1]);
                CollectionAssert.AreEqual(frames[3], unpacked[2]);
            }
        }

        [TestMethod]
        public void NoFramesAreNoBuffer()
        {
            Assert.IsNull(RTSPtoWebRTCProxy.Pack(new List<ReadOnlyMemory<byte>>(), out int length));
            Assert.AreEqual(0, length);
            Assert.IsNull(RTSPtoWebRTCProxy.Pack(new List<ReadOnlyMemory<byte>> { ReadOnlyMemory<byte>.Empty }, out length));
            Assert.AreEqual(0, length);
        }
    }
}
