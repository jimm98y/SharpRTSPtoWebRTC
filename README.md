# SharpRTSP to WebRTC
This is a bridge in between RTSP and WebRTC implemented in C#. It can take any H264/H265/AV1/VP9 RTSP stream and feed it through WebRTC to the web browser. It does not perform
any video transcoding which makes it lightweight and portable. It does support audio transcoding from AAC to Opus, all implemented in netstandard and NET10 without any native dependencies.

[![NuGet version](https://img.shields.io/nuget/v/SharpRTSPtoWebRTC.svg?style=flat-square)](https://www.nuget.org/packages/SharpRTSPtoWebRTC)

## What can it do?
- Re-stream H264/H265/AV1/VP9 RTSP from any source to the web browser
- Stream aggregation - there is only a single session in between the gateway and the RTSP source, no matter how many users are watching the stream
- Transcode AAC audio to Opus with a small latency in audio

![Preview](demo.gif)

## Compatibility
Because no video transcoding is being performed, the web browsers must support decoding of the source video codecs in WebRTC.

### H264
This should be supported by the majority of web browsers as it is among the codecs required by WebRTC. There might be an exception for Firefox on Android according to this: https://developer.mozilla.org/en-US/docs/Web/Media/Formats/WebRTC_codecs.

### H265
Although most of the web browsers today support H265 video decoding, it does not mean H265 will also work in WebRTC. As of April 2025, H265 in WebRTC is supported in the latest releases of Safari. It is also supported in Chrome Canary 136+.

### AV1
Most modern web browsers support AV1 in WebRTC.

### VP9
VP9 is supported in WebRTC by all major web browsers. The stream is offered with the profile the RTSP source signals (`profile-id` in its SDP, profile 0 when it gives none). Profile 0 plays everywhere; 10-bit profile 2 only where the browser can decode it, which is mostly Chrome.

## Samples
### RTSPtoWebRTCGateway
There is a sample ASP.NET Core app that demonstrates the functionality on multiple live streams. To change the default configuration, just modify the `appsettings.json`:
```json
"Cameras": [
    {
      "Name": "name1",
      "Url": "rtsp://url1",
      "UserName": "MyUserName",
      "Password": "MyPassword"
    },
    {
      "Name": "name2",
      "Url": "rtsp://url2",
      "UserName": null,
      "Password": null
    }
  ]
```

### Minimal example
Start with the standard "React and ASP.NET Core" project template. In `Program.cs`, add the following piece of code to register the `RTSPtoWebRTCProxyService`:
```cs
builder.Services.AddSingleton<RTSPtoWebRTCProxyService>();
```

Then (optionally) add the configuration of streams from `appsettings.json`:
```cs
builder.Services.Configure<List<CameraConfiguration>>(builder.Configuration.GetSection("Cameras"));
```

The viewers connect over WHEP: map an endpoint of SharpWHIP of SharpWebRTC to the service, as the sample's `src/RTSPtoWebRTC.Server/Controllers/WhepController.cs` does. Its `WhepEndpoint` handles the HTTP - the offer POSTed as `application/sdp` to `api/whep/{camera}`, its candidates PATCHed as `application/trickle-ice-sdpfrag`, its end DELETEd - and its handler calls the service:
```cs
// of the POST: the viewer's offer answered, and the session's URL of its token
var answer = await _webRTCServer.GetAnswerAsync(id, offer, camera.Url, camera.UserName, camera.Password, camera.StartPort, camera.EndPort,
    camera.Transport, camera.RtspStartPort, camera.RtspEndPort, User?.Identity?.Name, HttpContext.Connection.RemoteIpAddress);
return new HttpSignalingSession { Location = $"sessions/{id}/{answer.Token}", Answer = answer.Sdp };

// of a PATCH: its candidates, or of new ICE credentials, an ICE restart
_webRTCServer.AddIceCandidates(id, token, User?.Identity?.Name, fragment.Ufrag, fragment.Candidates);
var restarted = await _webRTCServer.RestartIceAsync(id, token, User?.Identity?.Name, fragment);

// of the DELETE
_webRTCServer.Close(id, token, User?.Identity?.Name);
```

Finally, for the WebRTC viewer you can refer to `src/rtsptowebrtc.client/src/CameraViewer.jsx`; any WHEP player plays the cameras too.

### WHEP
The browser POSTs its offer as `application/sdp` to `api/whep/{camera}`, and of the 201, has the answer and the session's `Location`, to which it PATCHes its ICE candidates and which it DELETEs as it goes. The session's URL holds its token, a secret the server makes for the session: its candidates, ICE restarts and end are taken only of it, and - of a server of authentication - only of the user who made the session. Anything else is answered 404, as an unknown session is, so neither a guessed URL nor another user's session can be taken over. Of a connection that drops, the page restarts ICE of its session - a PATCH of its new ICE credentials, of `If-Match: *` - and the stream comes back of a new path, of the same session; of a restart that fails, it starts a new session.

### Authentication
The page and the API take HTTP Basic authentication of the users of `BasicAuthentication` in `appsettings.json`. Each user's password is best kept as a hash, which the server makes:
```
dotnet RTSPtoWebRTC.Server.dll hash-password "the password"
```
```json
"BasicAuthentication": {
  "Realm": "RTSPtoWebRTC",
  "Users": {
    "viewer": "pbkdf2-sha256$210000$...$..."
  }
}
```
The browser asks for the user and password once, as the page loads. A .NET client gives them in the URL of the API, `https://viewer:password@host/api/webrtc`, which `WebRtcSource` of SharpMediaPlayer sends as the Authorization header. Of no users, the API is open, and the server says so as it starts. Basic authentication sends the password readable by anyone on the path over plain HTTP: use HTTPS beyond the loopback.

### Hosting on a public IP address
It is recommended to use a TURN server such as https://github.com/coturn/coturn when hosting this project on the Internet. The server's own STUN and TURN servers go in `appsettings.json`, and `IceTcp` adds ICE candidates of TCP (RFC 6544) for viewers that UDP does not reach:
```json
"StunServers": [ "stun:stun.example.com:3478" ],
"TurnServers": [ { "Uri": "turn:turn.example.com:3478?transport=udp", "Username": "user", "Password": "password" } ],
"IceTcp": true
```
A STUN or TURN server that does not answer delays each viewer's offer by up to its timeout (1.5 s of STUN, 5 s of TURN).

To host this project on a public IP address without using a TURN server, set `UdpPort` in `appsettings.json` - 8189, for instance - and forward that one UDP port to this server, as well as the port of the web application: every viewer's ICE then uses that port, of one socket of each local address shared by all of them. Without it, configure port ranges (`StartPort`, `EndPort`) for each camera in `appsettings.json` and forward all the ports in them: each viewer then takes one UDP port of the range for each local address of the server, so make the range large enough for the viewers you expect. 
When the server is behind a NAT that maps each of its ports to the same port of a public address - a cloud VM, for instance - configure that address with `PublicIPv4` and `PublicIPv6` in `appsettings.json`: it is offered as an ICE candidate of each of the server's ports.

With `UdpPort` set, the gateway can also be its own TURN server, for viewers that cannot reach it directly: behind a symmetric NAT, on networks that block UDP, or behind proxies that let only TLS through.
```json
"UdpPort": 8189,
"Turn": { "Enabled": true, "Port": 3478, "TlsPort": 443, "CertificatePath": "turn.pfx", "CertificatePassword": "...", "Host": "gateway.example.com" }
```
Browsers learn of it from the `Link` headers of the WHEP endpoint's `OPTIONS` and `201` responses. Each response gets its own credentials, which expire after `CredentialLifetimeSeconds` (3600 by default) and are signed with `Secret` (a random one is generated at each start when it is empty). `Host` is the name viewers use to reach the server; when empty, it is the host the viewer requested the page from. Without `TlsPort` and `CertificatePath`, the server listens on UDP and TCP only. There is no limit on how many relay allocations the clients of one address may hold, other than the server-wide one of three per viewer of `MaxViewers`. To limit them, add `"MaxAllocationsPerAddress"` to the `Turn` section; a browser takes one allocation for each TURN address it is given, two or three, so `16` allows about five relayed viewers behind one NAT.

Relayed data never leaves the process: the TURN server hands each viewer's datagrams straight to its ICE agent, and the agent's replies straight back to the viewer's TURN connection. No relay socket is opened and nothing goes over the loopback, so there is no relay port range to forward, only `Port` (UDP and TCP) and `TlsPort`. For the same reason it relays only to the gateway's own `UdpPort`, so it cannot be used as an open relay to anywhere else. A relayed viewer still costs more than a direct one, because each packet is framed for TURN and copied once more. ICE prefers direct paths, so only viewers that need the relay use it. Open the player with `?relay=1` to force the relay when testing.
Without users in `BasicAuthentication`, the WHEP API is open: put it behind authentication of your own (a reverse proxy, for instance) when it is reachable from the Internet. `MaxViewers` in `appsettings.json` (100 by default) caps the viewers at once: each holds ports, a DTLS key and the camera's bitrate of upload, and more are answered 503. Of those, `MaxPendingViewers` (32) may be being set up at once - from the offer until connected, or until it fails or times out: a viewer that does not connect within 30 s is closed - and a viewer more waits `PendingWaitSeconds` (10) for a place, else is answered 503 with `Retry-After`; of one client's address, at most `MaxPendingViewersPerAddress` (8), and more are answered 429 at once. A burst of viewers is so set up a few dozen at a time, and one client cannot take every place. `OpusComplexity` (4, of 0 to 10) is that of the Opus the AAC is transcoded to: of less, less of a processor of each stream, and less of its sound. From 5 up the encoder adds its pitch pre-filter and TF analysis, some 25% more of its CPU for a little more of the sound of tonal content: 9, the encoder's own default, where the server has the processor to spare. `OpusBitrate` (32000, of each channel) is its bitrate, as Chrome sends its own Opus: the encoder's own, some 51 kbit/s of mono, costs 12% more of its encoding. `TransportFeedback` (false) turns transport-wide congestion control (TWCC) on: the camera's stream is forwarded as it is, so nothing adapts to the bandwidth estimate it gives, and off it saves each viewer 20 feedback packets a second and 4 bytes of each packet. Behind a reverse proxy, the address is that of `X-Forwarded-For` of a proxy on the loopback; of a proxy elsewhere, add it to the `ForwardedHeadersOptions` of `Program.cs`, or every client is of the proxy's address and shares one limit.

### Metrics
Of .NET 10 and later, the proxy keeps the metrics of the meter `SharpRTSPtoWebRTC`, which `dotnet-counters monitor -n RTSPtoWebRTC.Server --counters SharpRTSPtoWebRTC` shows, as OpenTelemetry can export them: the packets of video and audio of the cameras (`rtsp.video.packets`, `rtsp.audio.packets`), those sent to the viewers and those their connections did not send (`webrtc.video.packets`, `webrtc.video.refused`, of audio the same), the AAC frames dropped of the transcoding behind, and of the viewers connected their number, the estimates of their paths and their round trips (the median and the tenth worst) and the packets of video their pacers hold. Of a camera's packets times its viewers against those sent, what was lost on the way is the server's.

## Credits
- SharpWebRTC - WebRTC peer connection, of SharpICE (ICE, STUN, TURN) and SharpSRTP (DTLS-SRTP) https://github.com/jimm98y/SharpWebRTC
- sipsorcery - WebRTC implementation in netstandard which this project was first built on https://github.com/sipsorcery-org/sipsorcery
- SharpRTSP - RTSP client https://github.com/ngraziano/SharpRTSP
- concentus - Opus codec implementation https://github.com/lostromb/concentus, used as Jimm98y.Concentus, its fork of no allocations per frame and SIMD https://github.com/jimm98y/concentus
