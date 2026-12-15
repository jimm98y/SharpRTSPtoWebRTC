# SharpRTSP to WebRTC
This is a bridge in between RTSP and WebRTC implemented in C#. It can take any H264/H265/AV1/VP9/VP8 RTSP stream and feed it through WebRTC to the web browser. It does not perform
any video transcoding which makes it lightweight and portable. It does support audio transcoding from AAC to Opus, all implemented in C# for .NET Standard 2.0, .NET Framework 4.7.2, .NET 10 and .NET 11 without any native dependencies.

[![NuGet version](https://img.shields.io/nuget/v/SharpRTSPtoWebRTC.svg?style=flat-square)](https://www.nuget.org/packages/SharpRTSPtoWebRTC)
[![Docker image](https://img.shields.io/docker/v/jimm98y/sharprtsptowebrtc?label=docker&sort=semver&style=flat-square)](https://hub.docker.com/r/jimm98y/sharprtsptowebrtc)

## What can it do?
- Re-stream H264/H265/AV1/VP9/VP8 RTSP from any source to the web browser
- Stream aggregation - there is only a single session in between the gateway and the RTSP source, no matter how many users are watching the stream
- Transcode AAC audio to Opus with a small latency in audio

![Preview](demo.gif)

## Compatibility
Because no video transcoding is being performed, the web browsers must support decoding of the source video codecs in WebRTC.

### H264
This should be supported by the majority of web browsers as it is among the codecs required by WebRTC. There might be an exception for Firefox on Android according to this: https://developer.mozilla.org/en-US/docs/Web/Media/Formats/WebRTC_codecs.

### H265
Although most of the web browsers today support H265 video decoding, it does not mean H265 will also work in WebRTC. As of April 2025, H265 in WebRTC is supported in the latest releases of Safari. It is also supported in Chrome Canary 136+.

### VP8
VP8 is one of the two video codecs every WebRTC browser must support (RFC 7742), so it plays in all major web browsers. VP8 has no profiles to negotiate, so the stream is offered without any format parameters.

### VP9
VP9 is supported in WebRTC by all major web browsers. The stream is offered with the profile the RTSP source signals (`profile-id` in its SDP, profile 0 when it gives none). Profile 0 plays everywhere; 10-bit profile 2 only where the browser can decode it, which is mostly Chrome.

### AV1
Most modern web browsers support AV1 in WebRTC.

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
The player uses WHEP (RFC 9725): it POSTs its offer to `api/whep/{camera}` and gets back the answer and a session URL. It sends its ICE candidates to that URL with PATCH and ends the session with DELETE. The session URL contains a secret token, so nobody else can take over the session. When the connection drops, the player restarts ICE in the same session.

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
Set `UdpPort` in `appsettings.json` and forward that UDP port and the web application's port to the server. All viewers share that one UDP port.
```json
"UdpPort": 8189,
"PublicIPv4": "203.0.113.10"
```
Set `PublicIPv4` (or `PublicIPv6`) only when the server is behind a NAT, as on a cloud VM.

Some viewers can't reach the server directly, for example behind a symmetric NAT or on a network that blocks UDP. For them, turn on the built-in TURN server and also forward its port:
```json
"Turn": { "Enabled": true, "Port": 3478 }
```
The relay runs inside the gateway, so there is no relay port range to forward, and it relays only to the gateway itself. Open the player with `?relay=1` to test it.

Without users in `BasicAuthentication`, anyone can use the WHEP API. Add users, or put the API behind your own authentication, before exposing it to the Internet. The viewer limits (`MaxViewers`, `MaxPendingViewers`) and the audio settings (`OpusComplexity`, `OpusBitrate`) are also in `appsettings.json`.

### Docker
The image is on Docker Hub as [jimm98y/sharprtsptowebrtc](https://hub.docker.com/r/jimm98y/sharprtsptowebrtc), for amd64 and arm64:
```
docker run -p 8080:8080 -p 8189:8189/udp -p 3478:3478/udp -p 3478:3478/tcp -e PublicIPv4=<host IP> jimm98y/sharprtsptowebrtc
```
Or build it from this repository with `docker compose up -d`. The image serves HTTP on port 8080, WebRTC on UDP 8189 and TURN on 3478. Set `PublicIPv4` to the host's address, as browsers can't reach the container's. `docker-compose.yml` shows the configuration. Rebuild with `docker compose build --pull` to pick up .NET and Ubuntu security fixes. Behind a reverse proxy in another container, trust it in `ForwardedHeaders` (`KnownProxies`, `KnownIPNetworks`).

## Credits
- SharpWebRTC - WebRTC peer connection, of SharpICE (ICE, STUN, TURN) and SharpSRTP (DTLS-SRTP) https://github.com/jimm98y/SharpWebRTC
- sipsorcery - WebRTC implementation in netstandard which this project was first built on https://github.com/sipsorcery-org/sipsorcery
- SharpRTSP - RTSP client https://github.com/ngraziano/SharpRTSP
- concentus - Opus codec implementation https://github.com/lostromb/concentus, used as Jimm98y.Concentus, its fork of no allocations per frame and SIMD https://github.com/jimm98y/concentus
