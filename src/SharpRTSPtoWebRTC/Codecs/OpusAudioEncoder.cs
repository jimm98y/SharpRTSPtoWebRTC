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

using Concentus;
using Concentus.Enums;
using SharpWebRTC.SDP;
using System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SharpRTSPtoWebRTC.Codecs
{
    /// <summary>
    /// OPUS audio encoder based upon the Concentus OPUS codec implementation: of the AAC a camera sends, transcoded, what a
    /// browser plays.
    /// </summary>
    internal class OpusAudioEncoder
    {
        // private const int FRAME_SIZE_MILLISECONDS = 20;
        private const int OPUS_FRAME_SIZE = 960;
        private const int MAX_PACKET_SIZE = 1275;
        private const int SAMPLE_RATE = 48000;
        private const int DEFAULT_FORMAT_ID = 111;

        // Chrome uses in SDP two audio channels, but if the audio itself contains only one channel, we must pass it as 2 channels in SDP but create a decoder/encoder with only one channel
        public static RtpFormat GetOpusAudioFormat(int channels, int formatId = DEFAULT_FORMAT_ID)
        {
            string stereo = GetStereoFormatParameters(channels >= 2);
            return new RtpFormat { PayloadType = formatId, Name = "opus", ClockRate = SAMPLE_RATE, Channels = Math.Max(2, channels), Parameters = "minptime=10;useinbandfec=1" + (stereo == null ? "" : ";" + stereo) };
        }

        /// <summary>
        /// What an Opus offer has to say for the browser to play stereo, or null for mono.
        /// </summary>
        /// <remarks>
        /// The rtpmap of Opus always says two channels, so it tells the browser nothing: Chrome
        /// decodes to mono unless the offer has stereo=1. sprop-stereo=1 says it is what is sent.
        /// </remarks>
        public static string GetStereoFormatParameters(bool stereo)
        {
            return stereo ? "stereo=1;sprop-stereo=1" : null;
        }

        private readonly ILogger _log;
        // 4, not the encoder's own 9: from 5 up CELT runs its pitch pre-filter and TF analysis, which cost 5 to 10 alike.
        //  Of 1000 AAC streams on 8 cores, 9 left the transcoders behind and a third of the audio dropped; 4 spends
        //  some 25% less on the encode, at a little of the sound of tonal content. 9 still to be had of OpusComplexity.
        public const int DEFAULT_COMPLEXITY = 4;
        // of each channel, 32 kbit/s, as Chrome sends its Opus: of the encoder's own, of 20 ms of mono some 51 kbit/s, of the
        //  pulses of the bands so many more that of 1000 streams its encoding was 12% more, for little of a camera's sound
        public const int DEFAULT_BITRATE = 32000;
        private int _channels = 1;
        private readonly int _complexity;
        private readonly int _bitrate;
        private byte[] _byteBuffer;

        private IOpusEncoder _opusEncoder;

        /// <param name="bitrate">Of each channel, of bits a second.</param>
        public OpusAudioEncoder(int channels, ILogger log = null, int complexity = DEFAULT_COMPLEXITY, int bitrate = DEFAULT_BITRATE)
        {
            _channels = channels;
            _complexity = complexity;
            _bitrate = bitrate;
            _log = log ?? NullLogger.Instance;
        }

        /// <summary>
        /// Encodes exactly one OPUS frame of interleaved PCM.
        /// </summary>
        /// <remarks>
        /// Takes a span so a caller holding a longer buffer can encode a frame out of the middle of it
        ///  without copying the frame out first.
        /// </remarks>
        /// <returns>The packet, in the encoder's buffer: valid until the next call, so sent or copied before it.</returns>
        public ReadOnlySpan<byte> EncodeOpus(ReadOnlySpan<short> pcm)
        {
            if (_opusEncoder == null)
            {
                // Concentus's own, not OpusCodecFactory's: the factory takes a libopus it finds on the machine instead - a
                //  native library of whatever build and version, loaded of the server's process. Not of the factory's
                //  AttemptToUseNativeLibrary either, which is of the whole process, of the application's own use of it too
#pragma warning disable CS0618 // obsolete only to point to the factory
                _opusEncoder = new Concentus.Structs.OpusEncoder(SAMPLE_RATE, _channels, OpusApplication.OPUS_APPLICATION_AUDIO);
#pragma warning restore CS0618
                _opusEncoder.ForceMode = OpusMode.MODE_CELT_ONLY;
                _opusEncoder.Complexity = _complexity;
                _opusEncoder.Bitrate = _bitrate * _channels;
                _byteBuffer = new byte[MAX_PACKET_SIZE];
            }

            try
            {
                int frameSize = GetFrameSize();
                int size = _opusEncoder.Encode(pcm, frameSize, _byteBuffer, _byteBuffer.Length);

                if (size > 1)
                {
                    return _byteBuffer.AsSpan(0, size);
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex.Message);
            }

            return ReadOnlySpan<byte>.Empty;
        }

        public int GetFrameSize()
        {
            return OPUS_FRAME_SIZE;
        }
    }

    /// <summary>
    /// Carries RTP timestamps from a source clock over to the one OPUS is sent on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Scales the step between packets rather than the timestamp itself. RTP timestamps wrap at
    /// 2^32, and scaling the absolute value does not survive that: at 44.1kHz the source wraps about
    /// every 27 hours, and the scaled value jumped from roughly 380 million back to nearly zero - a
    /// backwards step of some two hours on the output clock, where a wrap should have been a step of
    /// one frame. A camera left running hits this.
    /// </para>
    /// <para>
    /// Stepping means the division has to carry its remainder: 1024 source samples at 44.1kHz are
    /// worth 1114.6 output ticks, and truncating that on every frame would lose about 43 seconds a
    /// day.
    /// </para>
    /// </remarks>
    internal sealed class OpusClockScaler
    {
        /// <summary>
        /// A step larger than this is a new stream rather than a wrap - after a reconnect the camera
        /// picks a fresh random start, and the two values have nothing to do with one another.
        /// </summary>
        private const int DISCONTINUITY_SECONDS = 30;

        private readonly ulong _sourceClock;
        private readonly ulong _outputClock;

        private bool _started;
        private uint _lastSource;
        private uint _output;
        private ulong _remainder;

        public OpusClockScaler(int sourceClock, int outputClock)
        {
            if (sourceClock <= 0)
                throw new ArgumentOutOfRangeException(nameof(sourceClock));

            if (outputClock <= 0)
                throw new ArgumentOutOfRangeException(nameof(outputClock));

            _sourceClock = (ulong)sourceClock;
            _outputClock = (ulong)outputClock;
        }

        /// <summary>
        /// The output timestamp for a source timestamp, which must be given in arrival order.
        /// </summary>
        public uint Next(uint sourceTimestamp)
        {
            if (!_started)
            {
                _started = true;
                _lastSource = sourceTimestamp;
                _output = (uint)((ulong)sourceTimestamp * _outputClock / _sourceClock);
                _remainder = 0;
                return _output;
            }

            // unchecked, so a wrap is the small step it should be rather than a huge negative one
            uint delta = unchecked(sourceTimestamp - _lastSource);
            _lastSource = sourceTimestamp;

            if (delta > _sourceClock * DISCONTINUITY_SECONDS)
            {
                // carry the output clock straight on rather than stepping it by however far apart
                //  two unrelated random values happened to be
                _remainder = 0;
                return _output;
            }

            ulong scaled = (delta * _outputClock) + _remainder;
            _output = unchecked(_output + (uint)(scaled / _sourceClock));
            _remainder = scaled % _sourceClock;

            return _output;
        }
    }

    /// <summary>
    /// Hands out the RTP timestamps of consecutive Opus frames, so each is exactly one frame after
    /// the one before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Where a frame starts can be worked out afresh for every AAC frame that comes in - its source
    /// timestamp scaled to 48kHz, less what is still buffered - but that lands a sample either side
    /// of where the frames already sent put it: 1024 samples at 44.1kHz are 1114.56 at 48kHz, and
    /// the resampler hands them out a whole sample at a time. The frames then went out 959 and 961
    /// apart rather than 960, and the receiver heard a sample's gap or overlap between them as one
    /// to conceal - which, on almost every other frame, came out as choppy audio.
    /// </para>
    /// <para>
    /// So the frames are counted on from the first, and the source is only followed when it moves
    /// away by more than a frame: a gap in the stream, a reconnect, or drift built up over a long
    /// time - not the rounding.
    /// </para>
    /// </remarks>
    internal sealed class OpusTimeline
    {
        private readonly int _tolerance;

        private bool _started;
        private uint _next;

        /// <param name="tolerance">How far, in samples, where the source says the next frame starts
        /// may be from where counting on puts it before the source is followed instead.</param>
        public OpusTimeline(int tolerance)
        {
            if (tolerance < 0)
                throw new ArgumentOutOfRangeException(nameof(tolerance));

            _tolerance = tolerance;
        }

        /// <summary>
        /// Lines the next frame up with where the source says it starts, unless that is within the
        /// tolerance of where it is anyway.
        /// </summary>
        public void Align(uint expected)
        {
            // unchecked, so a wrap of the 32 bit clock is the small difference it is
            int difference = unchecked((int)(expected - _next));

            if (!_started || difference > _tolerance || difference < -_tolerance)
            {
                _next = expected;
                _started = true;
            }
        }

        /// <summary>
        /// The timestamp of the next frame, which then moves the timeline on by its length.
        /// </summary>
        public uint Take(int frameSamples)
        {
            uint timestamp = _next;
            _next = unchecked(_next + (uint)frameSamples);
            return timestamp;
        }
    }

    /// <summary>
    /// Holds decoded interleaved PCM until there is a whole encoder frame of it.
    /// </summary>
    /// <remarks>
    /// A buffer with a read cursor rather than a List that frames are taken off the front of:
    /// removing from the front of a List shifts everything left of it down, and that happened for
    /// every one of the ~50 frames a second. Compacts before it grows, so a steady stream settles on
    /// one allocation rather than growing without limit as the cursor walks forward.
    /// </remarks>
    internal sealed class PcmSampleBuffer
    {
        private const int MIN_CAPACITY = 4096;

        private short[] _samples = new short[0];
        private int _head; // first sample not yet read
        private int _tail; // one past the last sample written

        /// <summary>
        /// How many samples are waiting to be read.
        /// </summary>
        public int Count => _tail - _head;

        /// <summary>
        /// The buffer's current capacity. Here so a test can show it stops growing.
        /// </summary>
        public int Capacity => _samples.Length;

        public void Append(short[] data, int count)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if (count < 0 || count > data.Length)
                throw new ArgumentOutOfRangeException(nameof(count));

            if (count == 0)
                return;

            if (_tail + count > _samples.Length)
            {
                int live = Count;

                if (live + count <= _samples.Length)
                {
                    // what is already there is enough room once the read part is dropped
                    Array.Copy(_samples, _head, _samples, 0, live);
                }
                else
                {
                    var grown = new short[Math.Max(live + count, Math.Max(_samples.Length * 2, MIN_CAPACITY))];
                    Array.Copy(_samples, _head, grown, 0, live);
                    _samples = grown;
                }

                _head = 0;
                _tail = live;
            }

            Array.Copy(data, 0, _samples, _tail, count);
            _tail += count;
        }

        /// <summary>
        /// The next <paramref name="count"/> samples, without consuming them.
        /// </summary>
        /// <remarks>
        /// The span points into the buffer, so it is only good until the next <see cref="Append"/>.
        /// Encode out of it and <see cref="Advance"/> past it before adding anything else.
        /// </remarks>
        public ReadOnlySpan<short> Peek(int count)
        {
            if (count < 0 || count > Count)
                throw new ArgumentOutOfRangeException(nameof(count));

            return new ReadOnlySpan<short>(_samples, _head, count);
        }

        public void Advance(int count)
        {
            if (count < 0 || count > Count)
                throw new ArgumentOutOfRangeException(nameof(count));

            _head += count;
        }
    }
}
