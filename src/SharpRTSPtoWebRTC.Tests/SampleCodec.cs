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

using SharpRTP;
using System;

namespace SharpRTSPtoWebRTC.Tests
{
    /// <summary>
    /// A codec SharpRTP knows nothing of, "X-SAMPLE", its RTP payload format made up here: a payload header of a byte - S
    /// (0x80) on a frame's first packet, E (0x40) on its last - then the frame's bytes, as many as fit; the last packet
    /// marked. A frame of a first byte of 'K' is a key frame. It shows a codec added from outside SharpRTP, of its public
    /// interfaces alone.
    /// </summary>
    internal static class SampleCodec
    {
        public const string Name = "X-SAMPLE";

        public const byte Start = 0x80, End = 0x40;

        public static bool IsKeyFrame(ReadOnlySpan<byte> frame) => frame.Length > 0 && frame[0] == (byte)'K';
    }

    internal sealed class SamplePacketizer : IRTPPacketizer
    {
        private byte[] _packet = Array.Empty<byte>();

        public bool IsKeyFrame(ReadOnlySpan<byte> frame) => SampleCodec.IsKeyFrame(frame);

        public bool Packetize(ReadOnlySpan<byte> frame, uint timestamp, IRTPPayloadWriter writer)
        {
            int room = writer.MaxPayload - 1;
            if (room <= 0)
                throw new ArgumentException("No room for a byte of a frame after the payload header", nameof(writer));
            if (_packet.Length < writer.MaxPayload)
                _packet = new byte[writer.MaxPayload];
            bool sent = true;
            int offset = 0;
            do
            {
                int count = Math.Min(room, frame.Length - offset);
                bool last = offset + count == frame.Length;
                _packet[0] = (byte)((offset == 0 ? SampleCodec.Start : 0) | (last ? SampleCodec.End : 0));
                frame.Slice(offset, count).CopyTo(_packet.AsSpan(1));
                sent &= writer.Write(_packet.AsSpan(0, 1 + count), timestamp, last);
                offset += count;
            }
            while (offset < frame.Length);
            return sent;
        }
    }

    internal sealed class SampleDepacketizer : IRTPDepacketizer
    {
        private byte[] _frame = new byte[4096];
        private int _length;
        // within a frame: of its start, and of the next sequence number it takes
        private bool _inFrame;
        private ushort _next;

        public void Depacketize(ReadOnlySpan<byte> payload, ushort sequenceNumber, uint timestamp, bool marker, IRTPFrameSink sink)
        {
            if (payload.Length == 0)
                return;
            byte header = payload[0];
            if (_inFrame && sequenceNumber != _next)
            {
                // a packet of the frame lost
                _inFrame = false;
                sink.Lost();
            }
            if ((header & SampleCodec.Start) != 0)
            {
                _inFrame = true;
                _length = 0;
            }
            if (!_inFrame)
                return; // of a frame whose start was lost
            var data = payload.Slice(1);
            if (_frame.Length < _length + data.Length)
                Array.Resize(ref _frame, Math.Max(_frame.Length * 2, _length + data.Length));
            data.CopyTo(_frame.AsSpan(_length));
            _length += data.Length;
            _next = (ushort)(sequenceNumber + 1);
            if ((header & SampleCodec.End) != 0)
            {
                _inFrame = false;
                sink.Frame(_frame, 0, _length, timestamp);
            }
        }
    }
}
