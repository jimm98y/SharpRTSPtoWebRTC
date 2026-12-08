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

using SharpICE;
using SharpRTP;
using SharpWebRTC;
using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace SharpRTSPtoWebRTC.Tests
{
    /// <summary>
    /// A codec of a packetizer and depacketizer of its own, not SharpRTP's (<see cref="SampleCodec"/>): registered of
    /// <see cref="PeerConnectionOptions.Packetizers"/> and <see cref="PeerConnectionOptions.Depacketizers"/>, it is
    /// negotiated, sent of SendFrame and received of FrameReceived as SharpRTP's codecs are.
    /// </summary>
    [TestClass]
    public class ExternalCodecTests
    {
        private static PeerConnectionOptions Options(IceRole role)
        {
            var options = new PeerConnectionOptions
            {
                Ice = new IceAgentOptions { Role = role, IncludeLoopback = true, AddressFilter = a => IPAddress.IsLoopback(a) && a.AddressFamily == AddressFamily.InterNetwork },
            };
            options.Packetizers[SampleCodec.Name] = format => new SamplePacketizer();
            options.Depacketizers[SampleCodec.Name] = format => new SampleDepacketizer();
            return options;
        }

        private static async Task Until(Func<bool> condition, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(10))
                    Assert.Fail($"Timed out waiting for {what}");
                await Task.Delay(10);
            }
        }

        // of no byte pattern: random, but of a first byte saying what frame it is
        private static byte[] Frame(char first, int length, int seed)
        {
            var frame = new byte[length];
            new Random(seed).NextBytes(frame);
            frame[0] = (byte)first;
            return frame;
        }

        [TestMethod]
        public void SharpRTPHasNoPacketizerOfTheSampleCodec()
        {
            Assert.IsNull(RTPPayloadFormats.CreatePacketizer(new RTPPayloadFormat(SampleCodec.Name, 90000)));
            Assert.IsNull(RTPPayloadFormats.CreateDepacketizer(new RTPPayloadFormat(SampleCodec.Name, 90000)));
        }

        [TestMethod]
        public async Task FramesOfACodecAddedFromOutsideArriveAsTheyWereSent()
        {
            using var sender = new PeerConnection(Options(IceRole.Controlling));
            using var receiver = new PeerConnection(Options(IceRole.Controlled));
            var track = sender.AddTrack("video", new RtpFormat { PayloadType = 100, Name = SampleCodec.Name, ClockRate = 90000 });
            string offer = await sender.CreateOfferAsync();
            StringAssert.Contains(offer, $"a=rtpmap:100 {SampleCodec.Name}/90000");
            string answer = await receiver.CreateAnswerAsync(offer);
            StringAssert.Contains(answer, $"a=rtpmap:100 {SampleCodec.Name}/90000", "the receiver takes the codec of its depacketizer");
            sender.SetAnswer(answer);
            await Until(() => sender.State == PeerConnectionState.Connected && receiver.State == PeerConnectionState.Connected, "both to connect");

            var received = new ConcurrentQueue<(byte[] Frame, uint Timestamp, string Codec)>();
            receiver.FrameReceived += (s, e) => received.Enqueue((e.Buffer.AsSpan(e.Offset, e.Count).ToArray(), e.Timestamp, e.Format.Name));

            // a key frame of many packets, then frames of one
            var frames = new List<byte[]> { Frame('K', 10_000, 1), Frame('P', 300, 2), Frame('P', 1, 3) };
            for (int i = 0; i < frames.Count; i++)
                Assert.IsTrue(sender.SendFrame(track, frames[i], (uint)(3000 * (i + 1)), 100), $"frame {i} sent");

            await Until(() => received.Count == frames.Count, "each frame");
            var got = received.ToArray();
            for (int i = 0; i < frames.Count; i++)
            {
                CollectionAssert.AreEqual(frames[i], got[i].Frame, $"frame {i}");
                Assert.AreEqual((uint)(3000 * (i + 1)), got[i].Timestamp, $"frame {i}'s timestamp");
                Assert.AreEqual(SampleCodec.Name, got[i].Codec);
            }
        }

        private sealed class Packets : IRTPPayloadWriter
        {
            public readonly List<(byte[] Payload, bool Marker)> Sent = new List<(byte[], bool)>();

            public int MaxPayload => 100;

            public bool Write(ReadOnlySpan<byte> payload, uint timestamp, bool marker)
            {
                Sent.Add((payload.ToArray(), marker));
                return true;
            }
        }

        private sealed class Frames : IRTPFrameSink
        {
            public readonly List<byte[]> Received = new List<byte[]>();
            public int Lost;

            public void Frame(byte[] buffer, int offset, int count, uint timestamp) => Received.Add(buffer.AsSpan(offset, count).ToArray());

            void IRTPFrameSink.Lost() => Lost++;
        }

        [TestMethod]
        public void AFrameOfAPacketLostIsDroppedAndToldOf()
        {
            var packets = new Packets();
            var packetizer = new SamplePacketizer();
            byte[] first = Frame('K', 250, 1), second = Frame('P', 50, 2);
            packetizer.Packetize(first, 3000, packets);
            packetizer.Packetize(second, 6000, packets);
            Assert.HasCount(4, packets.Sent, "the key frame in three packets, the next in one");
            Assert.IsTrue(packets.Sent[2].Marker && packets.Sent[3].Marker && !packets.Sent[0].Marker);

            var depacketizer = new SampleDepacketizer();
            var frames = new Frames();
            ushort sequence = 10;
            for (int i = 0; i < packets.Sent.Count; i++, sequence++)
            {
                if (i == 1)
                    continue; // lost
                depacketizer.Depacketize(packets.Sent[i].Payload, sequence, i < 3 ? 3000u : 6000u, packets.Sent[i].Marker, frames);
            }

            Assert.AreEqual(1, frames.Lost, "the key frame, of a packet lost");
            Assert.HasCount(1, frames.Received);
            CollectionAssert.AreEqual(second, frames.Received[0], "the next frame whole");
        }
    }
}
