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

using Microsoft.Extensions.Logging.Abstractions;
using SharpICE;
using SharpRTSPClient;
using SharpRTSPtoWebRTC.WebRTCProxy;
using SharpWebRTC;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace SharpRTSPtoWebRTC.Tests
{
    /// <summary>
    /// A camera of several streams: a viewer switched from one to another at the other's key frame, of no packet of the one it
    /// left after it, its timestamps going on; the key frames found of each codec; and which stream the estimate chooses.
    /// </summary>
    [TestClass]
    public class StreamSwitchingTests
    {
        private static readonly byte[] Sps = { 0x67, 0x4D, 0x00, 0x28, 0x95, 0xA0 };
        private static readonly byte[] Pps = { 0x68, 0xCE, 0x3C, 0x80 };

        private static RTSPtoWebRTCProxy H264Proxy() => new RTSPtoWebRTCProxy(
            NullLogger<RTSPtoWebRTCProxyService>.Instance, new RTSPClient(), 96, "H264", new H264StreamConfigurationData(Sps, Pps), -1, "", null);

        private static RawRtpDataEventArgs Packet(byte[] payload, uint timestamp, bool marker, ushort sequence)
        {
            byte[] data = new byte[12 + payload.Length];
            data[0] = 0x80;
            data[1] = (byte)((marker ? 0x80 : 0) | 96);
            payload.CopyTo(data, 12);
            return new RawRtpDataEventArgs(data, 0, null, false, marker, true, payload.Length, 96, sequence, 1, timestamp, 2, 12);
        }

        private static IceAgentOptions Loopback(IceRole role) => new IceAgentOptions
        {
            Role = role,
            IncludeLoopback = true,
            AddressFilter = a => IPAddress.IsLoopback(a) && a.AddressFamily == AddressFamily.InterNetwork,
        };

        private static async Task Until(Func<bool> condition, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(15))
                    Assert.Fail($"Timed out waiting for {what}.");
                await Task.Delay(20);
            }
        }

        [TestMethod]
        public async Task AViewerJoinsAtTheKeyFrameOfTheOtherStream()
        {
            var main = H264Proxy();
            var sub = H264Proxy();
            var joined = new ConcurrentQueue<RTSPtoWebRTCProxy>();
            sub.Joined = (v, left) => joined.Enqueue(left);

            using var offerer = new PeerConnection(new PeerConnectionOptions { Ice = Loopback(IceRole.Controlling), TransportFeedback = false });
            using var answerer = new PeerConnection(new PeerConnectionOptions { Ice = Loopback(IceRole.Controlled) });
            WebRtcViewer viewer = RTSPtoWebRTCProxyService.AddTracks(offerer, main);
            Assert.IsTrue(main.AddPeerConnection("viewer", viewer));
            offerer.SetAnswer(await answerer.CreateAnswerAsync(await offerer.CreateOfferAsync()));
            await Until(() => offerer.State == PeerConnectionState.Connected && answerer.State == PeerConnectionState.Connected, "both to connect");

            // of each packet received, its timestamp, NAL unit type, and the stream it is of - the byte after its NAL header
            var received = new ConcurrentQueue<(uint Timestamp, int Type, byte Of)>();
            answerer.RtpPacketReceived += (s, e) =>
            {
                var payload = e.Buffer.AsSpan(e.PayloadOffset, e.PayloadCount);
                received.Enqueue((e.Timestamp, payload[0] & 0x1F, payload.Length > 1 ? payload[1] : (byte)0));
            };

            ushort mainSequence = 0, subSequence = 0;
            uint mainTimestamp = 1000;
            void MainFrame()
            {
                main.ReceiveVideo(Packet(new byte[] { 0x41, 0xAA, 1, 2, 3 }, mainTimestamp, true, mainSequence++));
                mainTimestamp += 3000;
            }

            for (int i = 0; i < 5; i++)
            {
                MainFrame();
                await Task.Delay(20);
            }

            // to join the sub stream: of its frame of no key frame, nothing; the main stream goes on
            lock (viewer.Gate)
                viewer.Pending = sub;
            Assert.IsTrue(sub.AddJoining(viewer));
            sub.ReceiveVideo(Packet(new byte[] { 0x41, 0xBC, 9 }, 500_000, true, subSequence++));
            MainFrame();
            await Task.Delay(50);
            Assert.IsTrue(joined.IsEmpty, "joined of no key frame");

            // its key frame - its parameter sets first - and a frame after it: of them alone from now
            sub.ReceiveVideo(Packet(new byte[] { 0x67, 0xBB, 0x00, 0x28 }, 503_000, false, subSequence++));
            sub.ReceiveVideo(Packet(new byte[] { 0x68, 0xBB }, 503_000, false, subSequence++));
            sub.ReceiveVideo(Packet(new byte[] { 0x65, 0xBB, 7, 7 }, 503_000, true, subSequence++));
            MainFrame();
            sub.ReceiveVideo(Packet(new byte[] { 0x41, 0xBB, 8 }, 506_000, true, subSequence++));

            await Until(() => received.Any(r => r.Type == 1 && r.Of == 0xBB), "the sub stream's frame after its key frame");
            Assert.IsTrue(joined.TryDequeue(out var left) && left == main, "the stream it left told of");
            Assert.AreSame(sub, viewer.Source);
            Assert.IsNull(viewer.Pending);
            Assert.AreEqual(0, main.RemovePeerConnection("viewer", viewer), "the main stream has it no longer");

            var packets = received.ToArray();
            Assert.IsFalse(packets.Any(p => p.Of == 0xBC), "the sub stream's frame before its key frame");
            int first = Array.FindIndex(packets, p => p.Of == 0xBB);
            Assert.IsFalse(packets.Skip(first).Any(p => p.Of == 0xAA), "the main stream after the switch");
            Assert.AreEqual(6, packets.Count(p => p.Of == 0xAA), "the main stream's frames before the switch");

            // going on from the main stream's last timestamp, of the time since, and of the sub stream's own after it
            uint lastMain = packets.Last(p => p.Of == 0xAA).Timestamp;
            uint keyFrame = packets.First(p => p.Type == 5).Timestamp;
            uint after = packets.First(p => p.Type == 1 && p.Of == 0xBB).Timestamp;
            uint gap = unchecked(keyFrame - lastMain);
            Assert.IsTrue(gap > 0 && gap < 90_000, $"{gap} ticks from the main stream's last frame to the sub stream's key frame");
            Assert.AreEqual(3000u, unchecked(after - keyFrame));
        }

        [TestMethod]
        public void KeyFramesOfH264AreFoundOfTheirFirstPacket()
        {
            var proxy = H264Proxy();
            Assert.IsFalse(proxy.IsKeyFrameStart(new byte[] { 0x41, 0x9A }), "of a P slice");
            Assert.IsTrue(proxy.IsKeyFrameStart(new byte[] { 0x67, 0x42 }), "of an SPS");
            Assert.IsFalse(proxy.IsKeyFrameStart(new byte[] { 0x65, 0x88 }), "of the IDR after its SPS");

            // of the next AU (after a marker): an IDR of two slices, each of FU-A, the first slice alone
            proxy = H264Proxy();
            Assert.IsTrue(proxy.IsKeyFrameStart(new byte[] { 0x7C, 0x85, 0 }), "of the first fragment of the IDR's first slice");
            Assert.IsFalse(proxy.IsKeyFrameStart(new byte[] { 0x7C, 0x45, 0 }), "of its last fragment");
            Assert.IsFalse(proxy.IsKeyFrameStart(new byte[] { 0x7C, 0x85, 0 }), "of the second slice");
            Assert.IsFalse(proxy.IsKeyFrameStart(new byte[] { 0x7C, 0x81, 0 }), "of a fragment of a P slice");

            // of a STAP-A of the SPS first
            proxy = H264Proxy();
            Assert.IsTrue(proxy.IsKeyFrameStart(new byte[] { 0x78, 0x00, 0x04, 0x67, 0x42, 0, 0 }));
        }

        [TestMethod]
        public void KeyFramesOfH265AreFoundOfTheirFirstPacket()
        {
            var proxy = new RTSPtoWebRTCProxy(NullLogger<RTSPtoWebRTCProxyService>.Instance, new RTSPClient(), 96, "H265", null, -1, "", null);
            Assert.IsFalse(proxy.IsKeyFrameStart(new byte[] { 0x02, 0x01, 0 }), "of a trailing picture");
            Assert.IsTrue(proxy.IsKeyFrameStart(new byte[] { 0x40, 0x01, 0 }), "of a VPS");

            proxy = new RTSPtoWebRTCProxy(NullLogger<RTSPtoWebRTCProxyService>.Instance, new RTSPClient(), 96, "H265", null, -1, "", null);
            // a fragmentation unit (49) of an IDR_W_RADL (19), its first
            Assert.IsTrue(proxy.IsKeyFrameStart(new byte[] { 0x62, 0x01, 0x93, 0 }));
        }

        private static StreamLadder Ladder(int current = 0) =>
            new StreamLadder(new[] { new ProxyStream("rtsp://camera/sub", 600_000), new ProxyStream("rtsp://camera/main", 4_000_000) }, current, null, null, RTPTransport.TCP, 0, 0);

        [TestMethod]
        public void OfAnEstimateOfTheSubStreamAProbeForTheMainOne()
        {
            var ladder = Ladder();
            long now = ladder.NextProbe;
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(700_000, now - 1, out _, out _, out _), "before the first probe");
            Assert.AreEqual(StreamLadder.Decision.Probe, ladder.Decide(700_000, now, out int target, out long probe, out long needed));
            Assert.AreEqual(1, target);
            Assert.AreEqual(5_200_000, probe);
            Assert.AreEqual(4_800_000, needed);
            // of no video sent yet, or of less than the first probe's wait of it, nothing to copy: no probe
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(700_000, now, 0, out _, out _, out _));
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(700_000, now, now - 1, out _, out _, out _));
            Assert.AreEqual(StreamLadder.Decision.Probe, ladder.Decide(700_000, now, now - StreamLadder.Ticks(StreamLadder.FirstProbe), out _, out _, out _));
        }

        [TestMethod]
        public void OfAnEstimateOfTheMainStreamUp()
        {
            var ladder = Ladder();
            Assert.AreEqual(StreamLadder.Decision.SwitchUp, ladder.Decide(5_000_000, ladder.NextProbe - 1, out int target, out _, out _));
            Assert.AreEqual(1, target);
        }

        [TestMethod]
        public void OfAnEstimateBelowTheMainStreamDown()
        {
            var ladder = Ladder(1);
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(4_500_000, ladder.NextProbe, out _, out _, out _), "of the best one");
            Assert.AreEqual(StreamLadder.Decision.SwitchDown, ladder.Decide(3_000_000, ladder.NextProbe, out int target, out _, out _));
            Assert.AreEqual(0, target);
            // of a sub stream not to be had, none
            ladder.UnavailableUntil[0] = long.MaxValue;
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(3_000_000, ladder.NextProbe, out _, out _, out _));
        }

        [TestMethod]
        public void OneChangeAtATimeEachHeld()
        {
            var ladder = Ladder();
            long now = ladder.NextProbe;
            ladder.Pending = 1;
            ladder.PendingSince = now;
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(5_000_000, now, out _, out _, out _), "of a stream asked of");
            Assert.AreEqual(StreamLadder.Decision.GiveUpPending, ladder.Decide(5_000_000, now + StreamLadder.Ticks(StreamLadder.PendingTimeout) + 1, out _, out _, out _));
            ladder.Pending = -1;
            ladder.HoldUntil = now + 100;
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(5_000_000, now, out _, out _, out _), "held");
            ladder.Probing = true;
            Assert.AreEqual(StreamLadder.Decision.None, ladder.Decide(5_000_000, now + 100, out _, out _, out _), "probing");
        }

        [TestMethod]
        public void AProbeThatFailedIsTriedAgainTwiceAsLate()
        {
            var ladder = Ladder();
            ladder.Probed(1_000_000, 4_800_000, 0);
            Assert.AreEqual(TimeSpan.FromSeconds(20), ladder.Backoff);
            ladder.Probed(0, 4_800_000, 0);
            Assert.AreEqual(TimeSpan.FromSeconds(40), ladder.Backoff);
            for (int i = 0; i < 10; i++)
                ladder.Probed(0, 4_800_000, 0);
            Assert.AreEqual(StreamLadder.MaxProbeBackoff, ladder.Backoff);
            Assert.AreEqual(StreamLadder.Ticks(StreamLadder.MaxProbeBackoff), ladder.NextProbe);
            ladder.Probed(5_000_000, 4_800_000, 0);
            Assert.AreEqual(StreamLadder.ProbeBackoff, ladder.Backoff);
        }

        [TestMethod]
        public void TheStreamsOfTheLowestBitrateFirst()
        {
            var streams = RTSPtoWebRTCProxyService.OrderStreams(new[] { new ProxyStream("rtsp://camera/main", 4_000_000), new ProxyStream("rtsp://camera/sub", 600_000) });
            CollectionAssert.AreEqual(new[] { "rtsp://camera/sub", "rtsp://camera/main" }, streams.Select(s => s.Url).ToArray());
            // of one stream, no bitrate needed; of several, each
            Assert.AreEqual(1, RTSPtoWebRTCProxyService.OrderStreams(new[] { new ProxyStream("rtsp://camera/main", 0) }).Length);
            Assert.ThrowsExactly<ArgumentException>(() => RTSPtoWebRTCProxyService.OrderStreams(new[] { new ProxyStream("rtsp://camera/main", 4_000_000), new ProxyStream("rtsp://camera/sub", 0) }));
            Assert.ThrowsExactly<ArgumentException>(() => RTSPtoWebRTCProxyService.OrderStreams(new[] { new ProxyStream("not a url", 0) }));
            Assert.ThrowsExactly<ArgumentException>(() => RTSPtoWebRTCProxyService.OrderStreams(new ProxyStream[0]));
        }
    }
}
