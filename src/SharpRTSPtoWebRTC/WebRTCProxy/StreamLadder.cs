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

using SharpRTSPClient;
using System;
using System.Diagnostics;

namespace SharpRTSPtoWebRTC.WebRTCProxy
{
    /// <summary>
    /// One of the streams of a camera - its main stream, a sub stream - and its quality: the bitrate a viewer's path is to take
    /// for it to be sent this one, of bits each second.
    /// </summary>
    public sealed class ProxyStream
    {
        public ProxyStream()
        {
        }

        public ProxyStream(string url, long bitrate)
        {
            Url = url;
            Bitrate = bitrate;
        }

        /// <summary>The stream's RTSP URL.</summary>
        public string Url { get; set; }

        /// <summary>
        /// What the stream needs of a viewer's path, of bits each second: what the camera is set to send of it, its audio with
        /// it; of a variable bitrate, its highest. The streams of a camera are ranked of it, and a viewer is sent the best of
        /// them its path's estimate takes.
        /// </summary>
        public long Bitrate { get; set; }
    }

    /// <summary>
    /// Of a viewer of a camera of several streams: the streams, of the lowest bitrate first, the one it is sent of and the one
    /// it is to be sent of from that one's next key frame, and when it may change - of its path's estimate, of the probes of a
    /// better stream, backed off of each that failed. Of its own lock.
    /// </summary>
    internal sealed class StreamLadder
    {
        // of a stream above, an estimate of so much more than it needs: the margin of a variable bitrate's peaks
        internal const double Headroom = 1.2;
        // a probe of so much more than the stream above needs, that the estimate it leaves is above the headroom
        internal const double ProbeHeadroom = 1.3;
        internal static readonly TimeSpan ProbeDuration = TimeSpan.FromSeconds(1);
        // the first probe of a viewer, so long after it connects; then of each that failed twice as long, up to the most
        internal static readonly TimeSpan FirstProbe = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan ProbeBackoff = TimeSpan.FromSeconds(10);
        internal static readonly TimeSpan MaxProbeBackoff = TimeSpan.FromSeconds(160);
        // of a switch down, no probe of so long at least: the path was too narrow a moment ago
        internal static readonly TimeSpan BackoffAfterDown = TimeSpan.FromSeconds(20);
        // of a switch, no other of so long: of a stream's start and its estimate settled
        internal static readonly TimeSpan Hold = TimeSpan.FromSeconds(3);
        // of a stream asked of and no key frame of it in so long - of a camera that did not set it up, or of a GOP longer
        //  than this - given up, and of a stream that could not be set up, none asked of again for so long
        internal static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(10);
        internal static readonly TimeSpan Unavailable = TimeSpan.FromSeconds(30);

        public StreamLadder(ProxyStream[] streams, int current, string userName, string password, RTPTransport transport, int rtspStartPort, int rtspEndPort)
        {
            Streams = streams;
            Current = current;
            UserName = userName;
            Password = password;
            Transport = transport;
            RtspStartPort = rtspStartPort;
            RtspEndPort = rtspEndPort;
            UnavailableUntil = new long[streams.Length];
            Incompatible = new bool[streams.Length];
            Backoff = ProbeBackoff;
            NextProbe = Stopwatch.GetTimestamp() + Ticks(FirstProbe);
        }

        public ProxyStream[] Streams { get; }
        public string UserName { get; }
        public string Password { get; }
        public RTPTransport Transport { get; }
        public int RtspStartPort { get; }
        public int RtspEndPort { get; }

        // of the lock
        public int Current;
        public int Pending = -1;
        public long PendingSince;
        public long HoldUntil;
        public long NextProbe;
        public TimeSpan Backoff;
        public bool Probing;
        // of each stream: until when it is not asked of, of a set up that failed; whether it is not of the viewer's formats
        public readonly long[] UnavailableUntil;
        public readonly bool[] Incompatible;

        public static long Ticks(TimeSpan time) => (long)(time.TotalSeconds * Stopwatch.Frequency);

        public bool IsUsable(int index, long now) => !Incompatible[index] && now >= UnavailableUntil[index];

        /// <summary>Of the streams above the current one, the first usable; -1 of none.</summary>
        public int Above(long now)
        {
            for (int i = Current + 1; i < Streams.Length; i++)
            {
                if (IsUsable(i, now))
                    return i;
            }
            return -1;
        }

        /// <summary>What a look at a viewer's estimate comes to.</summary>
        internal enum Decision { None, GiveUpPending, SwitchDown, SwitchUp, Probe }

        /// <summary>
        /// Of the lock: of a stream asked of too long ago, give it up; of an estimate below what the current stream needs, the
        /// best stream below it takes; of one that takes the stream above of its headroom, that one; else, once the backoff is
        /// past, a probe of the path for the stream above, of <paramref name="probeBitrate"/>, its rate taken of
        /// <paramref name="needed"/> or more. One change at a time, each held a while.
        /// </summary>
        public Decision Decide(long estimate, long now, out int target, out long probeBitrate, out long needed) => Decide(estimate, now, 1, out target, out probeBitrate, out needed);

        /// <param name="videoSince">When the viewer was first sent video, of the Stopwatch; 0 of none yet. A probe copies the
        /// video sent last: of none, or of less than <see cref="FirstProbe"/> of it, none.</param>
        public Decision Decide(long estimate, long now, long videoSince, out int target, out long probeBitrate, out long needed)
        {
            target = -1;
            probeBitrate = needed = 0;
            if (Pending >= 0)
                return now - PendingSince > Ticks(PendingTimeout) ? Decision.GiveUpPending : Decision.None;
            if (Probing || now < HoldUntil)
                return Decision.None;

            if (Current > 0 && estimate < Streams[Current].Bitrate)
            {
                target = Below(estimate, now);
                return target >= 0 ? Decision.SwitchDown : Decision.None;
            }

            target = Above(now);
            if (target < 0)
                return Decision.None;
            needed = (long)(Streams[target].Bitrate * Headroom);
            if (estimate >= needed)
                return Decision.SwitchUp;
            if (now < NextProbe || videoSince == 0 || now - videoSince < Ticks(FirstProbe))
                return Decision.None;
            probeBitrate = (long)(Streams[target].Bitrate * ProbeHeadroom);
            return Decision.Probe;
        }

        /// <summary>Of the lock: of a probe done, of the rate the path took - of none, 0 - when the next one is.</summary>
        public void Probed(long rate, long needed, long now)
        {
            Probing = false;
            // of a path that takes the stream above, the next look switches to it; else a probe again later, of each that
            //  failed twice as late
            Backoff = rate >= needed ? ProbeBackoff : TimeSpan.FromTicks(Math.Min(MaxProbeBackoff.Ticks, Backoff.Ticks * 2));
            NextProbe = now + Ticks(Backoff);
        }

        /// <summary>
        /// Of the streams below the current one, the best the estimate takes of the headroom, else the lowest usable; -1 of
        /// none usable below it.
        /// </summary>
        public int Below(long estimate, long now)
        {
            int lowest = -1;
            for (int i = Current - 1; i >= 0; i--)
            {
                if (!IsUsable(i, now))
                    continue;
                if (Streams[i].Bitrate * Headroom <= estimate)
                    return i;
                lowest = i;
            }
            return lowest;
        }
    }
}
