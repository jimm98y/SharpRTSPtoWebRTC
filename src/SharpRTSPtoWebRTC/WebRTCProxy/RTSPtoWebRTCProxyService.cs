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
using SharpWebRTC;
using SharpWebRTC.SDP;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SharpRTSPClient;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Threading;

namespace SharpRTSPtoWebRTC.WebRTCProxy
{
    public class RTSPtoWebRTCProxyService 
    {
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<RTSPtoWebRTCProxyService> _logger;
        private readonly IConfiguration _config;

        private const string CONFIG_KEY_MAX_VIEWERS = "MaxViewers";
        private const int DEFAULT_MAX_VIEWERS = 100;
        private readonly int _maxViewers;

        // Admission: at most so many viewers being set up at once - of an offer until connected, failed or timed out - and so
        //  many of one address. A burst of offers is set up a few at a time rather than all at once, which took the CPU the
        //  handshakes needed and none connected; and of one client, or of many, the setups cannot all be taken.
        private const string CONFIG_KEY_MAX_PENDING_VIEWERS = "MaxPendingViewers";
        private const int DEFAULT_MAX_PENDING_VIEWERS = 32;
        private const string CONFIG_KEY_MAX_PENDING_PER_ADDRESS = "MaxPendingViewersPerAddress";
        private const int DEFAULT_MAX_PENDING_PER_ADDRESS = 8;
        private const string CONFIG_KEY_PENDING_WAIT = "PendingWaitSeconds";
        private const double DEFAULT_PENDING_WAIT_SECONDS = 10;
        private readonly SemaphoreSlim _pending;
        private readonly int _maxPendingPerAddress;
        private readonly TimeSpan _pendingWait;
        private readonly Dictionary<IPAddress, int> _pendingOf = new Dictionary<IPAddress, int>();

        /// <summary>
        /// Of the viewers being set up, the one place of each, given back once - of connected, closed, or an offer that failed.
        /// </summary>
        internal sealed class PendingSlot
        {
            internal IPAddress Client;
            internal int Released;
        }

        private const string CONFIG_KEY_PUBLIC_IPV4 = "PublicIPv4";
        private const string CONFIG_KEY_PUBLIC_IPV6 = "PublicIPv6";
        private readonly IPAddress _publicIPv4;
        private readonly IPAddress _publicIPv6;

        // the certificate of DTLS of every viewer's connection, a new one a day before it expires: of one each, every viewer
        //  paid the generation of a key
        private PeerConnectionCertificate _certificate;
        private readonly object _certificateLock = new object();

        private PeerConnectionCertificate Certificate()
        {
            lock (_certificateLock)
            {
                if (_certificate == null || _certificate.Expires - DateTime.UtcNow < TimeSpan.FromDays(1))
                    _certificate = PeerConnectionCertificate.Generate();
                return _certificate;
            }
        }

        private readonly ConcurrentDictionary<string, WebRtcViewer> _peerConnections = new ConcurrentDictionary<string, WebRtcViewer>();
        private readonly ConcurrentDictionary<string, Lazy<ProxySession>> _rtspClients = new ConcurrentDictionary<string, Lazy<ProxySession>>();

        /// <summary>
        /// How long a peer connection may stay unanswered before it is closed.
        /// </summary>
        private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
        // of no answer to its offer in this long, a viewer is closed - "AnswerTimeoutSeconds" - rather than of HandshakeTimeout
        private const string CONFIG_KEY_ANSWER_TIMEOUT = "AnswerTimeoutSeconds";
        // of the offer made, not received: of a host this busy that the offer reaches its client seconds later, the client
        //  still has time to answer - of 10 s, of 200 viewers at once, 23 were closed before they had their offers
        private const double DEFAULT_ANSWER_TIMEOUT_SECONDS = 20;
        private readonly TimeSpan _answerTimeout;
        // of the Opus the AAC is transcoded to, 0 to 10 - "OpusComplexity": of less, less of a processor and of its sound
        private const string CONFIG_KEY_OPUS_COMPLEXITY = "OpusComplexity";
        private readonly int _opusComplexity;

        /// <summary>
        /// How long a camera may take to set up its first session: of a camera that refuses, its reconnects of up to 30 s each
        /// held the viewer's request for the best part of an hour.
        /// </summary>
        internal static TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        /// One RTSP client and the things the service has to be able to call off when the last
        /// viewer of that camera goes away.
        /// </summary>
        private sealed class ProxySession
        {
            /// <summary>
            /// Cancels a reconnect that is waiting out its backoff, so tearing the client down does
            /// not leave a delayed retry to bring it back up with nobody watching.
            /// </summary>
            public CancellationTokenSource Reconnects { get; } = new CancellationTokenSource();

            public Task<RTSPtoWebRTCProxy> Proxy { get; set; }
        }

        /// <summary>
        /// A camera URL with any embedded credentials taken out, for logging.
        /// </summary>
        private static string Redact(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri) && !string.IsNullOrEmpty(uri.UserInfo))
            {
                return uri.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.UriEscaped);
            }

            return url;
        }

        public RTSPtoWebRTCProxyService(ILoggerFactory loggerFactory, IConfiguration config)
        {
            _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            _logger = loggerFactory.CreateLogger<RTSPtoWebRTCProxyService>();
            _config = config ?? throw new ArgumentNullException(nameof(config));
            ProxyMetrics.Observe(_peerConnections);

            // each viewer holds ports, a DTLS key and the camera's bitrate of upload: of anyone's asking, a number of them alone
            _maxViewers = int.TryParse(config[CONFIG_KEY_MAX_VIEWERS], out int maxViewers) && maxViewers > 0 ? maxViewers : DEFAULT_MAX_VIEWERS;
            int maxPending = int.TryParse(config[CONFIG_KEY_MAX_PENDING_VIEWERS], out int mp) && mp > 0 ? mp : DEFAULT_MAX_PENDING_VIEWERS;
            _pending = new SemaphoreSlim(maxPending, maxPending);
            _maxPendingPerAddress = int.TryParse(config[CONFIG_KEY_MAX_PENDING_PER_ADDRESS], out int mpa) && mpa > 0 ? mpa : DEFAULT_MAX_PENDING_PER_ADDRESS;
            _pendingWait = TimeSpan.FromSeconds(double.TryParse(config[CONFIG_KEY_PENDING_WAIT], NumberStyles.Float, CultureInfo.InvariantCulture, out double pw) && pw >= 0 ? pw : DEFAULT_PENDING_WAIT_SECONDS);
            _answerTimeout = TimeSpan.FromSeconds(double.TryParse(config[CONFIG_KEY_ANSWER_TIMEOUT], NumberStyles.Float, CultureInfo.InvariantCulture, out double at) && at > 0 ? at : DEFAULT_ANSWER_TIMEOUT_SECONDS);
            _opusComplexity = int.TryParse(config[CONFIG_KEY_OPUS_COMPLEXITY], out int oc) && oc >= 0 && oc <= 10 ? oc : Codecs.OpusAudioEncoder.DEFAULT_COMPLEXITY;

            _adaptTimer = new Timer(_ => Adapt(), null, 1000, 1000);

            if (IPAddress.TryParse(config[CONFIG_KEY_PUBLIC_IPV4], out _publicIPv4))
            {
                _logger.LogInformation($"Public IPv4 address set to {_publicIPv4}.");
            }

            if (IPAddress.TryParse(config[CONFIG_KEY_PUBLIC_IPV6], out _publicIPv6))
            {
                _logger.LogInformation($"Public IPv6 address set to {_publicIPv6}.");
            }
        }

        public Task<SessionDescriptionInit> GetOfferAsync(
            string id,
            string url,
            string userName = null,
            string password = null,
            int startPort = 0,
            int endPort = 0,
            RTPTransport transport = RTPTransport.TCP,
            int rtspStartPort = 0,
            int rtspEndPort = 0,
            string user = null)
        {
            return GetOfferAsync(id, url, userName, password, startPort, endPort, transport, rtspStartPort, rtspEndPort, user, null);
        }

        /// <summary>
        /// As the other, of the address of the client asking: of each, at most "MaxPendingViewersPerAddress" viewers set up
        /// at once (<see cref="TooManyPendingException"/>); of null, of no limit of its own. Of all, at most "MaxPendingViewers":
        /// one more waits "PendingWaitSeconds" for a place, else <see cref="ServerBusyException"/>.
        /// </summary>
        public Task<SessionDescriptionInit> GetOfferAsync(
            string id,
            string url,
            string userName,
            string password,
            int startPort,
            int endPort,
            RTPTransport transport,
            int rtspStartPort,
            int rtspEndPort,
            string user,
            IPAddress client)
        {
            // the URL checked of the other, after the id and the viewers
            return GetOfferAsync(id, new[] { new ProxyStream(url, 0) }, userName, password, startPort, endPort, transport, rtspStartPort, rtspEndPort, user, client);
        }

        /// <summary>
        /// As the other, of a camera of several streams - its main stream and sub streams - each of the bitrate it needs: the
        /// viewer is sent the best of them its path takes, of its estimate of transport-wide congestion control, switched at a
        /// key frame of the stream it goes to, of probes of the path for a better one. A stream is pulled of the camera only
        /// while a viewer is sent it, or is to be. Of one stream, as the other: transport-wide congestion control is not
        /// negotiated, as nothing would adapt of it.
        /// </summary>
        /// <exception cref="ArgumentException">Of no stream, of a URL not absolute, or of several streams, of one of no bitrate.</exception>
        public async Task<SessionDescriptionInit> GetOfferAsync(
            string id,
            IReadOnlyList<ProxyStream> streams,
            string userName,
            string password,
            int startPort,
            int endPort,
            RTPTransport transport,
            int rtspStartPort,
            int rtspEndPort,
            string user,
            IPAddress client)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentNullException(nameof(id), "A unique ID parameter must be supplied when creating a new peer connection.");
            }
            else if (_peerConnections.ContainsKey(id))
            {
                throw new DuplicateSessionException(id);
            }
            else if (_peerConnections.Count >= _maxViewers)
            {
                throw new TooManySessionsException(_maxViewers);
            }

            ProxyStream[] ladder = OrderStreams(streams);

            if (client != null)
            {
                lock (_pendingOf)
                {
                    _pendingOf.TryGetValue(client, out int ofClient);
                    if (ofClient >= _maxPendingPerAddress)
                        throw new TooManyPendingException(_maxPendingPerAddress);
                    _pendingOf[client] = ofClient + 1;
                }
            }

            if (!await _pending.WaitAsync(_pendingWait))
            {
                ReleaseAddress(client);
                throw new ServerBusyException();
            }

            var slot = new PendingSlot { Client = client };
            try
            {
                return await GetAdmittedOfferAsync(id, ladder, userName, password, startPort, endPort, transport, rtspStartPort, rtspEndPort, user, slot);
            }
            catch
            {
                Release(slot);
                throw;
            }
        }

        /// <summary>The streams of a camera, of the lowest bitrate first; each of an absolute URL, and of several, of a bitrate.</summary>
        internal static ProxyStream[] OrderStreams(IReadOnlyList<ProxyStream> streams)
        {
            if (streams == null || streams.Count == 0)
            {
                throw new ArgumentException("A camera has one stream at least.", nameof(streams));
            }

            foreach (var stream in streams)
            {
                if (stream == null || string.IsNullOrWhiteSpace(stream.Url) || !Uri.IsWellFormedUriString(stream.Url, UriKind.Absolute))
                {
                    throw new ArgumentException("Invalid camera URL.", nameof(streams));
                }

                if (streams.Count > 1 && stream.Bitrate <= 0)
                {
                    throw new ArgumentException($"The stream {Redact(stream.Url)} has no bitrate: of a camera of several streams, each is ranked of its own.", nameof(streams));
                }
            }

            // stable: of streams of the same bitrate, as they were given
            return streams.Select((stream, i) => (stream, i)).OrderBy(s => s.stream.Bitrate).ThenBy(s => s.i).Select(s => s.stream).ToArray();
        }

        private void ReleaseAddress(IPAddress client)
        {
            if (client == null)
                return;
            lock (_pendingOf)
            {
                if (_pendingOf.TryGetValue(client, out int ofClient) && ofClient > 1)
                    _pendingOf[client] = ofClient - 1;
                else
                    _pendingOf.Remove(client);
            }
        }

        // the place of a viewer set up - connected - or given up: once, whichever comes first
        private void Release(PendingSlot slot)
        {
            if (slot == null || Interlocked.Exchange(ref slot.Released, 1) != 0)
                return;
            _pending.Release();
            ReleaseAddress(slot.Client);
        }

        private async Task<SessionDescriptionInit> GetAdmittedOfferAsync(
            string id, ProxyStream[] streams, string userName, string password, int startPort, int endPort, RTPTransport transport,
            int rtspStartPort, int rtspEndPort, string user, PendingSlot slot)
        {
            // Of several streams, the viewer starts of the best - of a stream that cannot be set up, of the best below it that
            //  can - and goes down of its path's estimate once its path shows it does not take it: of a queue building, or of
            //  losses. The offer is of the formats of the stream it starts of: of the others, those of another codec are never
            //  switched to.
            bool adaptive = streams.Length > 1;
            int start = streams.Length - 1;
            var unavailable = new List<int>();
            RTSPtoWebRTCProxy proxy;
            while (true)
            {
                try
                {
                    // session must be created in advance in order to know which codec to use
                    proxy = await GetOrCreateClientAsync(_loggerFactory, streams[start].Url, userName, password, transport, rtspStartPort, rtspEndPort);
                    break;
                }
                catch (Exception ex) when (start > 0)
                {
                    _logger.LogWarning($"The stream {Redact(streams[start].Url)} could not be set up, {SanitizeForLog(id)} starts of the one below it: {ex.Message}");
                    unavailable.Add(start);
                    start--;
                }
            }
            string url = streams[start].Url;

            // One socket of each local address, each of a port of the range: rtcp-mux leaves no RTCP port to keep even.
            var ice = new IceAgentOptions();
            if (startPort > 0 && endPort > startPort && endPort <= IPEndPoint.MaxPort)
            {
                _logger.LogDebug($"The peer connection for {Redact(url)} takes its ports from {startPort} to {endPort}.");
                ice.PortMin = startPort;
                ice.PortMax = endPort;
            }

            // A host behind a NAT of one to one - a cloud host - is reachable of its public addresses, on its sockets' ports.
            if (_publicIPv4 != null)
            {
                ice.PublicAddresses.Add(_publicIPv4);
            }

            if (_publicIPv6 != null)
            {
                ice.PublicAddresses.Add(_publicIPv6);
            }

            var peerConnection = new PeerConnection(new PeerConnectionOptions
            {
                Certificate = Certificate(),
                Ice = ice,
                // the camera's bitrate is its own: an estimate below it would only hold the video back, not make it less
                PaceAtSourceRate = true,
                // of one stream, nothing to adapt: no feedback of 20 packets a second of each viewer, nor 4 bytes of each packet
                TransportFeedback = adaptive,
                // of the best stream, an estimate that can tell of it and of its headroom: of 4K, past the 10 Mbit/s default
                MaxBitrate = Math.Max(new PeerConnectionOptions().MaxBitrate, 2 * streams[streams.Length - 1].Bitrate),
                // of several, an estimate that starts as taking the stream it starts of, of its headroom - not of the 600 kbit/s
                //  default, which would switch it down at once - and falls of what the path shows it does not take
                StartBitrate = adaptive ? (long)(streams[start].Bitrate * StreamLadder.Headroom) : new PeerConnectionOptions().StartBitrate,
                // of trace logging alone: the connection and its ICE agent make no message of none
                Trace = _logger.IsEnabled(LogLevel.Trace) ? (Action<string>)(message => _logger.LogTrace($"WebRTC {SanitizeForLog(id)}: {message}")) : null,
            });
            WebRtcViewer viewer = AddTracks(peerConnection, proxy);
            viewer.User = user;
            viewer.Slot = slot;
            viewer.Id = id;
            if (adaptive)
            {
                viewer.Ladder = new StreamLadder(streams, start, userName, password, transport, rtspStartPort, rtspEndPort);
                long at = System.Diagnostics.Stopwatch.GetTimestamp();
                foreach (int index in unavailable)
                {
                    viewer.Ladder.UnavailableUntil[index] = at + StreamLadder.Ticks(StreamLadder.Unavailable);
                }
            }

            peerConnection.LocalCandidate += (s, candidate) => _logger.LogDebug($"Local ICE candidate {candidate}.");
            peerConnection.KeyFrameRequested += (s, track) =>
                _logger.LogDebug($"Peer connection {SanitizeForLog(id)} asks for a key frame of its {track.Kind}: the camera's next one is what it gets.");
            peerConnection.RtcpPacketReceived += (s, e) =>
            {
                // the message is made only when it is logged: this runs for every RTCP packet
                if (!_logger.IsEnabled(LogLevel.Debug))
                    return;
                foreach (var (reporter, block) in e.ReportBlocks)
                {
                    _logger.LogDebug($"RTCP receiver report of {reporter:X8} for {block.SSRC:X8}: {block.FractionLost / 2.56:F1}% lost, {block.CumulativeLost} in all, jitter {block.Jitter}.");
                }
            };

            peerConnection.StateChanged += (s, state) =>
            {
                _logger.LogDebug($"Peer connection {SanitizeForLog(id)} state changed to {state}.");

                // not of Disconnected, which ICE comes back from - of 10 s of no consent; of 30 s, Failed: closed of a blip, a
                //  viewer was lost for good, and of a stall of the host's, every viewer at once
                if (state == PeerConnectionState.Closed || state == PeerConnectionState.Failed)
                {
                    ClosePeerConnection(id, viewer);
                }
                else if (state == PeerConnectionState.Connected)
                {
                    _logger.LogDebug("Peer connection connected.");
                    Release(viewer.Slot);
                }
            };

            // Claim the id before handing the connection anywhere. The check at the top of this
            //  method is only a fast path: two requests carrying the same id both got past it, and
            //  the loser left a peer connection that nothing tracked and nothing could ever close.
            if (!proxy.AddPeerConnection(id, viewer))
            {
                peerConnection.Close();
                throw new DuplicateSessionException(id);
            }

            string offer;
            try
            {
                offer = await peerConnection.CreateOfferAsync();
            }
            catch
            {
                proxy.RemovePeerConnection(id, viewer);
                peerConnection.Close();
                throw;
            }

            // of a range of ports all taken - the camera's StartPort to EndPort - no candidate: an offer of none never connects
            if (!offer.Contains("a=candidate:"))
            {
                proxy.RemovePeerConnection(id, viewer);
                peerConnection.Close();
                throw new TooManySessionsException($"No port from {startPort} to {endPort} is free for another viewer of {Redact(url)}.");
            }

            if (!_peerConnections.TryAdd(id, viewer))
            {
                proxy.RemovePeerConnection(id, viewer);
                peerConnection.Close();
                throw new DuplicateSessionException(id);
            }

            ScheduleHandshakeTimeout(id, viewer);

            return new SessionDescriptionInit { Type = "offer", Sdp = offer, Token = viewer.Token };
        }

        /// <summary>
        /// Drops a peer connection, closes it, and stops the RTSP client once its last viewer is gone.
        /// </summary>
        /// <remarks>
        /// The removal from <see cref="_peerConnections"/> is the gate: whoever takes it does the
        /// closing, so the state change handler and the handshake timeout cannot both tear the same
        /// connection down, and close() raising another state change cannot recurse.
        /// </remarks>
        private void ClosePeerConnection(string id, WebRtcViewer viewer)
        {
            Release(viewer.Slot);

            // that viewer alone, of its id: one that left and a later one of the same id are two, and the leaving one's timer or
            // state is not to close - or leak - the other
            if (!((ICollection<KeyValuePair<string, WebRtcViewer>>)_peerConnections).Remove(new KeyValuePair<string, WebRtcViewer>(id, viewer)))
            {
                viewer.Connection.Close();
                return;
            }

            // Removing it from the map used to be all that happened, which left the ports and the
            //  DTLS state to the garbage collector. Close() is a no-op if it is closed already.
            viewer.Connection.Close();

            // of the stream it is sent of, and of a camera of several the one it was to join: each let go of it
            RTSPtoWebRTCProxy source, pending;
            lock (viewer.Gate)
            {
                viewer.Closed = true;
                source = viewer.Source;
                pending = viewer.Pending;
                viewer.Pending = null;
            }

            if (source != null)
            {
                ReleaseProxy(source, id, viewer);
            }

            if (pending != null)
            {
                ReleaseProxy(pending, id, viewer);
            }
        }

        /// <summary>
        /// A viewer lets go of a stream - closed, or switched to another - and of its last viewer gone, its RTSP client is
        /// stopped.
        /// </summary>
        private void ReleaseProxy(RTSPtoWebRTCProxy proxy, string id, WebRtcViewer viewer)
        {
            if (proxy.RemovePeerConnection(id, viewer) != 0 || proxy.Url == null)
            {
                return;
            }

            if (!_rtspClients.TryGetValue(proxy.Url, out Lazy<ProxySession> lazy) || !lazy.IsValueCreated)
            {
                return;
            }

            ProxySession session = lazy.Value;

            // of the session of this proxy alone: of a URL set up again since, the new one is another's
            if (session.Proxy.Status != TaskStatus.RanToCompletion || session.Proxy.Result != proxy)
            {
                return;
            }

            if (DropClient(proxy.Url, lazy))
            {
                session.Reconnects.Cancel();
                proxy.Stop();
                _logger.LogDebug($"RTSPClient for {Redact(proxy.Url)} stopped.");
            }
        }

        #region Streams of a camera

        // of every viewer of a camera of several streams, once a second: which of them it is to be sent of
        private readonly Timer _adaptTimer;

        private void Adapt()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var pair in _peerConnections)
            {
                WebRtcViewer viewer = pair.Value;
                if (viewer.Ladder != null && viewer.IsConnected)
                {
                    try
                    {
                        Adapt(viewer, now);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"Choosing the stream of {SanitizeForLog(viewer.Id)} failed.");
                    }
                }
            }
        }

        /// <summary>
        /// Of a viewer of a camera of several streams: of an estimate below what its stream needs, the best stream below it
        /// takes; of one that takes the stream above of its headroom, that one; else, once its backoff is past, a probe of the
        /// path for the stream above. One change at a time, each held a while.
        /// </summary>
        internal void Adapt(WebRtcViewer viewer, long now)
        {
            StreamLadder ladder = viewer.Ladder;
            long estimate = viewer.Connection.EstimatedBitrate;
            lock (ladder)
            {
                switch (ladder.Decide(estimate, now, Volatile.Read(ref viewer.VideoSince), out int target, out long probeBitrate, out long needed))
                {
                    case StreamLadder.Decision.GiveUpPending:
                        _logger.LogWarning($"No key frame of {Redact(ladder.Streams[ladder.Pending].Url)} came in {StreamLadder.PendingTimeout.TotalSeconds} s for {SanitizeForLog(viewer.Id)}: it stays on {Redact(ladder.Streams[ladder.Current].Url)}.");
                        ladder.UnavailableUntil[ladder.Pending] = now + StreamLadder.Ticks(StreamLadder.Unavailable);
                        CancelPending(viewer, ladder, now);
                        break;

                    case StreamLadder.Decision.SwitchDown:
                        // not probed again of a while: the path was too narrow a moment ago
                        if (ladder.Backoff < StreamLadder.BackoffAfterDown)
                            ladder.Backoff = StreamLadder.BackoffAfterDown;
                        ladder.NextProbe = now + StreamLadder.Ticks(ladder.Backoff);
                        Switch(viewer, ladder, target, estimate, now);
                        break;

                    case StreamLadder.Decision.SwitchUp:
                        Switch(viewer, ladder, target, estimate, now);
                        break;

                    case StreamLadder.Decision.Probe:
                        ladder.Probing = true;
                        _ = ProbeAsync(viewer, ladder, probeBitrate, needed);
                        break;
                }
            }
        }

        // of the lock of the ladder: the stream asked of, the viewer to join it at its next key frame
        private void Switch(WebRtcViewer viewer, StreamLadder ladder, int index, long estimate, long now)
        {
            ladder.Pending = index;
            ladder.PendingSince = now;
            _logger.LogDebug($"Viewer {SanitizeForLog(viewer.Id)} of an estimate of {estimate / 1000} kbit/s goes from {Redact(ladder.Streams[ladder.Current].Url)} to {Redact(ladder.Streams[index].Url)} at its next key frame.");
            _ = JoinAsync(viewer, ladder, index, now);
        }

        private async Task JoinAsync(WebRtcViewer viewer, StreamLadder ladder, int index, long now)
        {
            ProxyStream stream = ladder.Streams[index];
            RTSPtoWebRTCProxy proxy;
            try
            {
                proxy = await GetOrCreateClientAsync(_loggerFactory, stream.Url, ladder.UserName, ladder.Password, ladder.Transport, ladder.RtspStartPort, ladder.RtspEndPort);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"The stream {Redact(stream.Url)} could not be set up for {SanitizeForLog(viewer.Id)}: {ex.Message}");
                lock (ladder)
                {
                    long at = System.Diagnostics.Stopwatch.GetTimestamp();
                    ladder.UnavailableUntil[index] = at + StreamLadder.Ticks(StreamLadder.Unavailable);
                    if (ladder.Pending == index)
                        ladder.Pending = -1;
                }
                return;
            }

            RTSPtoWebRTCProxy source;
            lock (viewer.Gate)
            {
                source = viewer.Source;
            }

            if (source != null && source != proxy && !proxy.IsCompatibleWith(source))
            {
                _logger.LogWarning($"The stream {Redact(stream.Url)} is of {proxy.VideoCodec} and {proxy.AudioCodec}, not of the formats {SanitizeForLog(viewer.Id)} was offered of {Redact(source.Url)}: it is not switched to.");
                lock (ladder)
                {
                    ladder.Incompatible[index] = true;
                    if (ladder.Pending == index)
                        ladder.Pending = -1;
                }
                // of no viewer of it, not kept pulled
                ReleaseProxy(proxy, viewer.Id, viewer);
                return;
            }

            bool joining;
            lock (viewer.Gate)
            {
                joining = !viewer.Closed && source != proxy;
                if (joining)
                    viewer.Pending = proxy;
            }

            if (!joining || !proxy.AddJoining(viewer))
            {
                lock (viewer.Gate)
                {
                    if (viewer.Pending == proxy)
                        viewer.Pending = null;
                }
                lock (ladder)
                {
                    if (ladder.Pending == index)
                    {
                        ladder.Pending = -1;
                        // of the stream it is sent of already - of two of the same URL - that one's
                        if (source == proxy)
                            ladder.Current = index;
                    }
                }
                if (source != proxy)
                    ReleaseProxy(proxy, viewer.Id, viewer);
                return;
            }

            // of a viewer closed while it was being added, let go of it here, as the closing found it pending of none
            bool closed;
            lock (viewer.Gate)
            {
                closed = viewer.Closed && viewer.Pending == proxy;
                if (closed)
                    viewer.Pending = null;
            }
            if (closed)
                ReleaseProxy(proxy, viewer.Id, viewer);
        }

        // of the lock of the ladder: the stream asked of given up, the viewer left on its own
        private void CancelPending(WebRtcViewer viewer, StreamLadder ladder, long now)
        {
            ladder.Pending = -1;
            ladder.HoldUntil = now + StreamLadder.Ticks(StreamLadder.Hold);
            RTSPtoWebRTCProxy pending;
            lock (viewer.Gate)
            {
                pending = viewer.Pending;
                viewer.Pending = null;
            }
            if (pending != null)
                ReleaseProxy(pending, viewer.Id, viewer);
        }

        /// <summary>A viewer of a camera of several streams joined one at its key frame: the one it left let go of it.</summary>
        private void Joined(WebRtcViewer viewer, RTSPtoWebRTCProxy left)
        {
            StreamLadder ladder = viewer.Ladder;
            if (ladder != null)
            {
                lock (ladder)
                {
                    int from = ladder.Current;
                    if (ladder.Pending >= 0)
                        ladder.Current = ladder.Pending;
                    ladder.Pending = -1;
                    ladder.HoldUntil = System.Diagnostics.Stopwatch.GetTimestamp() + StreamLadder.Ticks(StreamLadder.Hold);
                    ProxyMetrics.Switched(ladder.Current > from);
                    _logger.LogDebug($"Viewer {SanitizeForLog(viewer.Id)} is sent {Redact(ladder.Streams[ladder.Current].Url)} of {ladder.Streams[ladder.Current].Bitrate / 1000} kbit/s.");
                }
            }

            if (left != null)
            {
                ReleaseProxy(left, viewer.Id, viewer);
            }
        }

        private async Task ProbeAsync(WebRtcViewer viewer, StreamLadder ladder, long bitrate, long needed)
        {
            long rate = 0;
            try
            {
                rate = await viewer.Connection.ProbeAsync(bitrate, StreamLadder.ProbeDuration);
            }
            catch (Exception ex)
            {
                _logger.LogDebug($"The probe of {SanitizeForLog(viewer.Id)} failed: {ex.Message}");
            }

            lock (ladder)
            {
                ladder.Probed(rate, needed, System.Diagnostics.Stopwatch.GetTimestamp());
            }
            _logger.LogDebug($"Viewer {SanitizeForLog(viewer.Id)} probed for {bitrate / 1000} kbit/s: its path took {rate / 1000} kbit/s.");
        }

        #endregion // Streams of a camera

        /// <summary>
        /// Closes a peer connection that never finished its handshake.
        /// </summary>
        /// <remarks>
        /// Without an answer there is no remote description, so ICE never starts its checks and
        /// never fails - the connection sits in 'new' holding its ports and keeping the camera
        /// streaming until the process ends. An offer nobody answers is the
        /// normal outcome of a page being closed on the way in.
        /// </remarks>
        private static string SanitizeForLog(string value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            return value.Replace("\r", string.Empty).Replace("\n", string.Empty);
        }

        private void ScheduleHandshakeTimeout(string id, WebRtcViewer viewer)
        {
            // of no answer in "AnswerTimeoutSeconds", closed then: of a client that takes offers and answers none, its places
            //  were held the whole HandshakeTimeout
            Task.Delay(_answerTimeout).ContinueWith(_ =>
            {
                if (viewer.Connection.RemoteDescription == null && _peerConnections.TryGetValue(id, out var current) && current == viewer)
                {
                    _logger.LogWarning($"Peer connection {SanitizeForLog(id)} was not answered within {_answerTimeout.TotalSeconds}s, closing it.");
                    ClosePeerConnection(id, viewer);
                }
            }, TaskScheduler.Default);

            Task.Delay(HandshakeTimeout).ContinueWith(_ =>
            {
                if (viewer.Connection.State == PeerConnectionState.Connected || viewer.Connection.State == PeerConnectionState.Disconnected)
                {
                    return;
                }

                if (_peerConnections.TryGetValue(id, out var current) && current == viewer)
                {
                    string safeId = SanitizeForLog(id);
                    _logger.LogWarning($"Peer connection {safeId} did not complete its handshake within {HandshakeTimeout.TotalSeconds}s, closing it.");
                    ClosePeerConnection(id, viewer);
                }
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Adds the send-only tracks a viewer of this proxy is offered: of the video and the sound the camera sends, those a
        /// browser can play. No telephone-event is offered: nothing here sends DTMF, and the payload type it would take may
        /// well be the one a camera gave its video.
        /// </summary>
        internal static WebRtcViewer AddTracks(PeerConnection peerConnection, RTSPtoWebRTCProxy proxy)
        {
            MediaTrack video = null;
            MediaTrack audio = null;

            var videoFormat = proxy.VideoCodecEnum != ProxyVideoCodecs.Unknown ? proxy.VideoFormat : null;
            if (videoFormat != null)
            {
                // Firefox takes Constrained Baseline alone, and its OpenH264 decodes the other profiles too: the stream is
                //  offered of it as well, on a payload type of the top of the range, out of the way of RTX's from 96 up
                const string baseline = "profile-level-id=42e01f;level-asymmetry-allowed=1;packetization-mode=1";
                int baselineType = 127;
                while (baselineType == proxy.VideoType || baselineType == proxy.AudioType || baselineType == 110 || baselineType == 111)
                    baselineType--;
                video = videoFormat.Name == "H264" && videoFormat.Parameters != baseline
                    ? peerConnection.AddTrack("video", videoFormat, new RtpFormat { PayloadType = baselineType, Name = "H264", ClockRate = videoFormat.ClockRate, Parameters = baseline })
                    : peerConnection.AddTrack("video", videoFormat);
            }

            var audioFormat = proxy.AudioCodecEnum != ProxyAudioCodecs.Unknown ? proxy.AudioFormat : null;
            if (audioFormat != null)
            {
                audio = peerConnection.AddTrack("audio", audioFormat);
            }

            return new WebRtcViewer(peerConnection, video, audio);
        }

        private Task<RTSPtoWebRTCProxy> GetOrCreateClientAsync(ILoggerFactory loggerFactory, string url, string userName, string password, RTPTransport transport, int rtspStartPort, int rtspEndPort)
        {
            // Lazy, because ConcurrentDictionary.GetOrAdd may run its factory on several threads at
            //  once and keep only one result. Every other run had already called Connect, so two
            //  viewers arriving together opened a second RTSP session that nothing would ever stop.
            Lazy<ProxySession> lazy = _rtspClients.GetOrAdd(url, _ => new Lazy<ProxySession>(
                () =>
                {
                    var created = new ProxySession();
                    created.Proxy = CreateClientAsync(loggerFactory, url, userName, password, created, transport, rtspStartPort, rtspEndPort);
                    return created;
                },
                LazyThreadSafetyMode.ExecutionAndPublication));

            return AwaitClientAsync(url, lazy);
        }

        private async Task<RTSPtoWebRTCProxy> AwaitClientAsync(string url, Lazy<ProxySession> lazy)
        {
            try
            {
                return await lazy.Value.Proxy;
            }
            catch
            {
                // A failed connection must not stay in the map: the faulted task was handed to every
                //  later viewer, so one refusal took the camera out until the process restarted.
                DropClient(url, lazy);
                throw;
            }
        }

        /// <summary>
        /// Removes a session, but only if it is still the one registered for that URL.
        /// </summary>
        private bool DropClient(string url, Lazy<ProxySession> lazy)
        {
            // The pair overload of TryRemove is not in netstandard2.0; this is the same compare and
            //  remove, and is atomic on ConcurrentDictionary.
            return ((ICollection<KeyValuePair<string, Lazy<ProxySession>>>)_rtspClients)
                .Remove(new KeyValuePair<string, Lazy<ProxySession>>(url, lazy));
        }

        private async Task<RTSPtoWebRTCProxy> CreateClientAsync(ILoggerFactory loggerFactory, string url, string userName, string password, ProxySession session, RTPTransport transport, int rtspStartPort, int rtspEndPort)
        {
            TaskCompletionSource<bool> result = new TaskCompletionSource<bool>();
            var client = new RTSPClient(loggerFactory);

            IStreamConfigurationData videoStream = null;
            int videoType = -1;
            string videoName = "";

            IStreamConfigurationData audioStream = null;
            int audioType = -1;
            string audioName = "";

            client.NewTrack += (o, e) =>
            {
                if (e.Kind == TrackKind.Video)
                {
                    videoStream = e.StreamConfigurationData;
                    videoType = e.PayloadType;
                    videoName = e.Codec;
                }
                else if (e.Kind == TrackKind.Audio)
                {
                    audioStream = e.StreamConfigurationData;
                    audioType = e.PayloadType;
                    audioName = e.Codec;
                    // the frames of the payloads are of AAC alone, which is transcoded; the rest goes on as RTP -
                    //  the video's too, so its frames are not put together (ProcessRTP would, of every packet)
                    client.ProcessAudioRTP = audioName == "AAC" || audioName == "MPEG4-GENERIC";
                }
            };
            client.ProcessRTP = false;

            int reconnectAttempts = 0;
            client.SetupMessageCompleted += (o, e) =>
            {
                reconnectAttempts = 0;

                // TrySetResult, because this is raised by every completed SETUP and not just the
                //  first: a reconnect raises it again. SetResult threw on the already completed
                //  source, and the client turns an exception out of a handler into a teardown plus
                //  another Stopped, which reconnected and threw again - so one dropped stream put
                //  the proxy into a reconnect loop it never came out of.
                result.TrySetResult(true);
            };

            client.Stopped += (o, e) =>
            {
                if (!ReconnectPolicy.IsWorthRetrying(e.Reason))
                {
                    _logger.LogError($"RTSP client for {Redact(url)} stopped: {e.Reason}. Not reconnecting.");
                    result.TrySetResult(false);
                    return;
                }

                if (++reconnectAttempts > ReconnectPolicy.MAX_ATTEMPTS)
                {
                    _logger.LogError($"RTSP client for {Redact(url)} gave up after {ReconnectPolicy.MAX_ATTEMPTS} reconnect attempts.");
                    result.TrySetResult(false);
                    return;
                }

                _logger.LogDebug($"RTSP client for {Redact(url)} stopped: {e.Reason}. Reconnect attempt {reconnectAttempts}.");

                // Backed off and off the receive thread. Reconnecting straight from the handler
                //  retried as fast as the connection could fail, which hammers the camera.
                Task.Delay(ReconnectPolicy.Delay(reconnectAttempts), session.Reconnects.Token)
                    .ContinueWith(
                        _ =>
                        {
                            try
                            {
                                client.TryReconnect();
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, $"Reconnecting to {Redact(url)} failed.");
                            }
                        },
                        session.Reconnects.Token,
                        TaskContinuationOptions.OnlyOnRanToCompletion,
                        TaskScheduler.Default);
            };

            // The proxy carries a single video track and a single audio track, so take the first of
            //  each kind and nothing else. Without this the client would also set up the first
            //  metadata track, which this proxy has nothing to do with.
            client.AcceptTrack = t => RTSPClient.FirstOfEachKind(t) && t.Kind != TrackKind.Application;

            if (transport != RTPTransport.TCP && rtspStartPort > 0 && rtspEndPort > 0)
            {
                // Only meaningful for the UDP transports; TCP interleaves the RTP in the RTSP
                //  connection and binds nothing.
                client.SetRtpPortRange(rtspStartPort, rtspEndPort);
                _logger.LogDebug($"RTSP client for {Redact(url)} takes its UDP ports from {rtspStartPort}-{rtspEndPort}.");
            }

            _logger.LogDebug($"Connecting to {Redact(url)} over {transport}.");
            client.Connect(url, transport, userName, password, false, null, true);

            if (await Task.WhenAny(result.Task, Task.Delay(ConnectTimeout)) != result.Task)
            {
                session.Reconnects.Cancel();
                client.Stop();
                throw new TimeoutException($"The RTSP server {Redact(url)} did not set up a session in {ConnectTimeout.TotalSeconds} s.");
            }
            bool isConnected = await result.Task;
            if(!isConnected)
            {
                // of the URL its credentials taken out: the message is logged, and of a server of developer pages, shown
                throw new Exception($"Failed to connect to RTSP server {Redact(url)}.");
            }
            return new RTSPtoWebRTCProxy(_logger, client, videoType, videoName, videoStream, audioType, audioName, audioStream) { OpusComplexity = _opusComplexity, Url = url, Joined = Joined };
        }

        /// <summary>
        /// Applies the answer to a pending offer. False where no session has that id - a stale page
        /// answering after its connection was cleaned up, which is a 404 and not a server fault.
        /// </summary>
        /// <exception cref="ArgumentException">Of an answer that is not one to this offer: it is closed.</exception>
        public bool SetAnswer(string id, string token, string user, SessionDescriptionInit description)
        {
            // of the session's token and user alone: of anyone else - who guessed its id - as of no session at all, so that
            //  the answer tells nothing of which ids are in use
            if (!_peerConnections.TryGetValue(id, out var viewer) || !viewer.IsOwnedBy(token, user))
            {
                return false;
            }

            _logger.LogDebug($"Answer SDP: {description.Sdp}");
            // an answer again - of another page that knows the id - is refused, the session left as it is
            if (viewer.Connection.RemoteDescription != null)
            {
                throw new ArgumentException("The session has its answer already.", nameof(description));
            }
            try
            {
                viewer.Connection.SetAnswer(description.Sdp);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is InvalidOperationException || ex is FormatException)
            {
                _logger.LogWarning($"The answer of {SanitizeForLog(id)} is refused: {ex.Message}");
                viewer.Connection.Close();
                throw new ArgumentException(ex.Message, nameof(description), ex);
            }

            foreach (var track in new[] { viewer.Video, viewer.Audio })
            {
                if (track != null && track.IsRejected)
                {
                    _logger.LogWarning($"The viewer {SanitizeForLog(id)} refuses the {track.Kind} of {track.Formats[0].Name}: it cannot play it.");
                }
            }
            return true;
        }

        /// <summary>
        /// Adds a remote ICE candidate. False where no session has that id.
        /// </summary>
        public bool AddIceCandidate(string id, string token, string user, IceCandidateInit iceCandidate)
        {
            if (!_peerConnections.TryGetValue(id, out var viewer) || !viewer.IsOwnedBy(token, user))
            {
                return false;
            }

            _logger.LogDebug($"ICE Candidate: {iceCandidate.Candidate}");
            if (!viewer.Connection.AddRemoteCandidate(iceCandidate.Candidate))
            {
                _logger.LogWarning($"Error adding remote ICE candidate {SanitizeForLog(iceCandidate.Candidate)}.");
            }
            return true;
        }
    }

    /// <summary>
    /// When a dropped RTSP stream is worth reconnecting to, and how long to wait first.
    /// </summary>
    internal static class ReconnectPolicy
    {
        public const int MAX_ATTEMPTS = 100;

        private const int MAX_DELAY_SECONDS = 30;

        /// <summary>
        /// Whether reconnecting to a stream that stopped for this reason could ever work.
        /// </summary>
        /// <remarks>
        /// Retrying a rejected password or a path the server does not have just repeats the same
        /// exchange, and against a camera that locks an account out after so many failures it does
        /// real harm. These used to be retried as hard as a dropped connection.
        /// </remarks>
        public static bool IsWorthRetrying(StoppedReason reason)
        {
            switch (reason)
            {
                case StoppedReason.Unauthorized:
                case StoppedReason.NotFound:
                case StoppedReason.UnsupportedMedia:
                case StoppedReason.EncryptionUnavailable:
                    return false;

                default:
                    return true;
            }
        }

        /// <summary>
        /// How long to wait before the given attempt: 1s, 2s, 4s ... capped at 30s.
        /// </summary>
        public static TimeSpan Delay(int attempt)
        {
            if (attempt < 1)
            {
                attempt = 1;
            }

            // capped before the shift so a long outage cannot overflow it
            double seconds = attempt >= 6 ? MAX_DELAY_SECONDS : Math.Pow(2, attempt - 1);
            return TimeSpan.FromSeconds(Math.Min(MAX_DELAY_SECONDS, seconds));
        }
    }

    /// <summary>
    /// Thrown when an offer is asked for under a session id that is already in use.
    /// </summary>
    /// <remarks>
    /// Its own type so the caller can answer 409 rather than the 500 an ArgumentNullException used
    /// to produce - the request is refused, but nothing about it was null.
    /// </remarks>
    /// <summary>
    /// A viewer refused, of as many as the service takes already ("MaxViewers" of its configuration).
    /// </summary>
    public class TooManySessionsException : Exception
    {
        public TooManySessionsException(int max)
            : base($"There are {max} viewers already.")
        {
        }

        internal TooManySessionsException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// A viewer refused, of as many of its client's address being set up already ("MaxPendingViewersPerAddress").
    /// </summary>
    public class TooManyPendingException : Exception
    {
        public TooManyPendingException(int max)
            : base($"There are {max} viewers of this address being set up already.")
        {
        }
    }

    /// <summary>
    /// A viewer refused, of as many being set up already ("MaxPendingViewers") for as long as it waits ("PendingWaitSeconds").
    /// </summary>
    public class ServerBusyException : Exception
    {
        public ServerBusyException()
            : base("Too many viewers are being set up, try again shortly.")
        {
        }
    }

    public class DuplicateSessionException : Exception
    {
        public DuplicateSessionException(string id)
            : base($"The session id '{id}' is already in use.")
        {
            SessionId = id;
        }

        public string SessionId { get; }
    }
}
