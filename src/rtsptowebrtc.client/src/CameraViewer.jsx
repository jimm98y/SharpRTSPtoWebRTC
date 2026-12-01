import React, { useEffect, useRef, useState } from 'react';

// A fragment of trickle ICE (RFC 8840) of the candidates, of the ICE credentials of the local description: of each
//  media description, its candidates, of its mid.
function iceFragment(rtcConnection, candidates) {
    const sdp = rtcConnection.localDescription.sdp;
    const ufrag = sdp.match(/a=ice-ufrag:(.*)\r?\n/)?.[1];
    const pwd = sdp.match(/a=ice-pwd:(.*)\r?\n/)?.[1];
    let fragment = `a=ice-ufrag:${ufrag}\r\na=ice-pwd:${pwd}\r\n`;
    const byMid = new Map();
    for (const candidate of candidates) {
        if (!byMid.has(candidate.sdpMid)) byMid.set(candidate.sdpMid, []);
        byMid.get(candidate.sdpMid).push(candidate.candidate);
    }
    for (const [mid, lines] of byMid) {
        const kind = rtcConnection.getTransceivers().find(t => t.mid === mid)?.receiver.track.kind ?? 'audio';
        fragment += `m=${kind} 9 UDP/TLS/RTP/SAVPF 0\r\na=mid:${mid}\r\n` + lines.map(line => `a=${line}\r\n`).join('');
    }
    return fragment;
}

// The previous answer of the credentials and candidates of the server's fragment of an ICE restart: its own candidates
//  dropped, the fragment's of a mid put in the media description of it.
function restartedAnswer(answer, fragment) {
    const ufrag = fragment.match(/a=ice-ufrag:(.*)\r?\n/)?.[1];
    const pwd = fragment.match(/a=ice-pwd:(.*)\r?\n/)?.[1];
    const candidates = new Map();
    let mid = null;
    for (const line of fragment.split(/\r?\n/)) {
        if (line.startsWith('a=mid:')) mid = line.substring(6);
        else if (line.startsWith('a=candidate:')) {
            if (!candidates.has(mid)) candidates.set(mid, []);
            candidates.get(mid).push(line);
        }
    }
    const lines = [];
    for (const line of answer.split(/\r?\n/).filter(l => l.length > 0)) {
        if (line.startsWith('a=candidate:') || line === 'a=end-of-candidates') continue;
        if (line.startsWith('a=ice-ufrag:')) lines.push(`a=ice-ufrag:${ufrag}`);
        else if (line.startsWith('a=ice-pwd:')) lines.push(`a=ice-pwd:${pwd}`);
        else lines.push(line);
        if (line.startsWith('a=mid:')) lines.push(...(candidates.get(line.substring(6)) ?? []));
    }
    return lines.join('\r\n') + '\r\n';
}

// The ICE servers of Link headers (RFC 9725 4.6) - fetch joins several of them of ", " - of rel="ice-server" alone, as
//  RTCPeerConnection takes them: "<turn:host:3478?transport=udp>; rel="ice-server"; username="u"; credential="p"".
function iceServersOfLinks(header) {
    const servers = [];
    if (!header) return servers;
    // the links, at the commas outside "<...>" and quotes
    const links = [];
    let start = 0, quoted = false, inUri = false;
    for (let i = 0; i < header.length; i++) {
        const c = header[i];
        if (quoted) {
            if (c === '\\') i++;
            else if (c === '"') quoted = false;
        }
        else if (inUri) {
            if (c === '>') inUri = false;
        }
        else if (c === '"') quoted = true;
        else if (c === '<') inUri = true;
        else if (c === ',') {
            links.push(header.substring(start, i));
            start = i + 1;
        }
    }
    links.push(header.substring(start));
    for (const link of links) {
        const match = link.match(/<([^>]*)>([\s\S]*)/);
        if (!match) continue;
        const parameters = {};
        for (const [, key, raw] of match[2].matchAll(/;\s*([^=;\s]+)\s*=\s*("(?:[^"\\]|\\.)*"|[^;]*)/g)) {
            let value = raw.trim();
            if (value.startsWith('"')) value = value.slice(1, -1).replace(/\\(.)/g, '$1');
            parameters[key.toLowerCase()] = value;
        }
        if (parameters.rel?.toLowerCase() !== 'ice-server') continue;
        const server = { urls: match[1].trim() };
        if (parameters.username !== undefined) server.username = parameters.username;
        if (parameters.credential !== undefined) server.credential = parameters.credential;
        servers.push(server);
    }
    return servers;
}

// The camera's stream of WHEP: the ICE servers of the endpoint's OPTIONS - the gateway's TURN server, of credentials of
//  their own - its offer POSTed to api/whep/{camera}, the answer and the session's URL of the 201, the candidates PATCHed
//  to the session's URL, and the session DELETEd as the viewer goes. Of "?relay=1", of the TURN server's relay alone.
function CameraViewer({ name }) {
    const videoElement = useRef(null);
    const rtcConnectionRef = useRef(null);
    // Counted up to start the stream again: the effect closes the connection and makes a new one.
    const [attempt, setAttempt] = useState(0);

    useEffect(() => {
        const rtcConnection = new RTCPeerConnection();
        rtcConnectionRef.current = rtcConnection;
        // Set once the component goes away, so a fetch that is still in flight does not carry on
        // talking to a connection that has been closed.
        let closed = false;
        // The session's URL and ETag, of the answer: of the session's secret, so the candidates and the end are its alone.
        let sessionUrl = null;
        let etag = null;
        // the candidates gathered before the answer gave the session's URL, sent of the first PATCH
        let pending = [];
        let retryTimer = null;
        const retry = (delay) => {
            console.warn(`Camera ${name}: starting the stream again in ${delay / 1000}s`);
            clearTimeout(retryTimer);
            retryTimer = setTimeout(() => setAttempt(a => a + 1), delay);
        };
        const endSession = () => {
            // keepalive: of the page being closed, the request still goes, and the server stops pulling of the last viewer
            if (sessionUrl) fetch(sessionUrl, { method: 'DELETE', keepalive: true }).catch(() => { });
            sessionUrl = null;
        };

        // React does not unmount as the page is closed or left: of no DELETE, the server held the viewer until its ICE
        //  consent ran out, 30 s, pulling the camera all the while
        window.addEventListener('pagehide', endSession);

        rtcConnection.addTransceiver('video', { direction: 'recvonly' });
        rtcConnection.addTransceiver('audio', { direction: 'recvonly' });

        // of tracks of no stream of the answer's (no a=msid), the video and the sound of one stream all the same
        const remoteStream = new MediaStream();
        rtcConnection.ontrack = ({ track, receiver, streams: [stream] }) => {
            if (!stream) remoteStream.addTrack(track);
            track.onunmute = () => {
                if (videoElement.current) videoElement.current.srcObject = stream ?? remoteStream;
            };
            // The server closing its end sends a close_notify, of which the connection stays 'connected'.
            const transport = receiver.transport;
            if (transport) transport.onstatechange = () => {
                if (!closed && (transport.state === 'closed' || transport.state === 'failed')) retry(1000);
            };
        };

        const trickle = async (candidates) => {
            try {
                const result = await fetch(sessionUrl, {
                    method: 'PATCH',
                    body: iceFragment(rtcConnection, candidates),
                    headers: { 'Content-Type': 'application/trickle-ice-sdpfrag', ...(etag ? { 'If-Match': etag } : {}) }
                });
                if (!result.ok) throw new Error(`PATCH returned ${result.status} ${result.statusText}`);
            } catch (err) {
                console.error(`Camera ${name}: failed to send ICE candidates`, err);
            }
        };

        // while an ICE restart is under way: its candidates wait for the server to have its new credentials
        let restarting = false;

        rtcConnection.onicecandidate = (event) => {
            // Firefox ends with a candidate of an empty string (end-of-candidates), which the server has no use for.
            if (!event.candidate?.candidate || closed) return;
            if (sessionUrl && !restarting) trickle([event.candidate]);
            else pending.push(event.candidate);
        };

        // An ICE restart of the session (RFC 9725 4.3.2): an offer of new credentials, which are PATCHed of If-Match "*",
        //  and of the 200 the server's new ones made the answer. The session, its DTLS and the camera's stream are kept:
        //  of a network that changed - Wi-Fi to another - the picture comes back of a new path, of no new session.
        const restartIce = async () => {
            if (restarting || !sessionUrl || closed) return false;
            restarting = true;
            try {
                const offer = await rtcConnection.createOffer({ iceRestart: true });
                await rtcConnection.setLocalDescription(offer);
                const ufrag = offer.sdp.match(/a=ice-ufrag:(.*)\r?\n/)?.[1];
                const pwd = offer.sdp.match(/a=ice-pwd:(.*)\r?\n/)?.[1];
                const result = await fetch(sessionUrl, {
                    method: 'PATCH',
                    body: `a=ice-ufrag:${ufrag}\r\na=ice-pwd:${pwd}\r\n`,
                    headers: { 'Content-Type': 'application/trickle-ice-sdpfrag', 'If-Match': '*' }
                });
                if (result.status !== 200) throw new Error(`the ICE restart returned ${result.status} ${result.statusText}`);
                etag = result.headers.get('ETag');
                const fragment = await result.text();
                if (closed) return false;
                await rtcConnection.setRemoteDescription({ type: 'answer', sdp: restartedAnswer(rtcConnection.remoteDescription.sdp, fragment) });
                restarting = false;
                if (pending.length > 0) {
                    trickle(pending);
                    pending = [];
                }
                return true;
            } catch (err) {
                console.error(`Camera ${name}: the ICE restart failed`, err);
                restarting = false;
                return false;
            }
        };

        // A dropped connection: an ICE restart first, and of one that fails, or does not connect in 10 s, a new session.
        const recover = async () => {
            // of a restart under way, its own outcome is waited for
            if (closed || restarting || rtcConnection.connectionState === 'connected') return;
            console.warn(`Camera ${name}: restarting ICE`);
            if (!(await restartIce())) {
                retry(1000);
                return;
            }
            clearTimeout(retryTimer);
            retryTimer = setTimeout(() => {
                if (!closed && rtcConnection.connectionState !== 'connected') retry(0);
            }, 10000);
        };

        // Without this a dropped connection - the gateway restarted, the machine slept - left the last picture
        //  standing until the page was reloaded. Disconnected often comes back of itself, so it is given a moment.
        rtcConnection.onconnectionstatechange = () => {
            if (closed) return;
            const state = rtcConnection.connectionState;
            if (state === 'failed') recover();
            else if (state === 'disconnected') {
                clearTimeout(retryTimer);
                retryTimer = setTimeout(recover, 2000);
            }
            else if (state === 'connected') clearTimeout(retryTimer);
        };

        (async () => {
            try {
                // the ICE servers before the offer, whose candidates are gathered of them; of none told of, or of an
                //  OPTIONS that failed, of the host's candidates alone as before
                const relayOnly = new URLSearchParams(window.location.search).get('relay') === '1';
                try {
                    const options = await fetch(`api/whep/${encodeURIComponent(name)}`, { method: 'OPTIONS' });
                    const iceServers = iceServersOfLinks(options.headers.get('Link'));
                    if (iceServers.length > 0 || relayOnly) {
                        rtcConnection.setConfiguration({ ...rtcConnection.getConfiguration(), iceServers, iceTransportPolicy: relayOnly ? 'relay' : 'all' });
                    }
                } catch (err) {
                    console.warn(`Camera ${name}: no ICE servers of the endpoint`, err);
                }
                if (closed) return;

                const offer = await rtcConnection.createOffer();
                await rtcConnection.setLocalDescription(offer);
                if (closed) return;

                const result = await fetch(`api/whep/${encodeURIComponent(name)}`, {
                    method: 'POST',
                    body: offer.sdp,
                    headers: { 'Content-Type': 'application/sdp' }
                });
                if (result.status !== 201) {
                    throw new Error(`WHEP returned ${result.status} ${result.statusText}: ${await result.text()}`);
                }
                // relative to the endpoint's URL
                sessionUrl = new URL(result.headers.get('Location'), result.url).href;
                etag = result.headers.get('ETag');
                const answer = await result.text();
                if (closed) {
                    endSession();
                    return;
                }

                await rtcConnection.setRemoteDescription({ type: 'answer', sdp: answer });
                if (pending.length > 0) {
                    trickle(pending);
                    pending = [];
                }
            } catch (err) {
                // Without this the whole handshake failed silently and the element just stayed black.
                console.error(`Camera ${name}: could not start the stream`, err);
                if (!closed) retry(5000);
            }
        })();

        return () => {
            // Ending the session tells the server to drop the peer connection and, once the last viewer has
            //  gone, to stop pulling from the camera. Leaving it open leaked both until the connection timed out.
            closed = true;
            clearTimeout(retryTimer);
            window.removeEventListener('pagehide', endSession);
            endSession();
            rtcConnectionRef.current?.close();
            rtcConnectionRef.current = null;
        };
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [attempt]);
    return <video ref={videoElement} autoPlay playsInline muted controls style={{ width: '100%' }}></video>;
}

export default CameraViewer;
