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

Implement a minimal WebRTC signalling controller, for instance:
```cs
[ApiController]
[Route("api/[controller]")]
public class WebRTCController : ControllerBase
{
    private readonly IList<CameraConfiguration> _cameras;
    private readonly RTSPtoWebRTCProxyService _webRTCServer;

    public WebRTCController(IOptions<List<CameraConfiguration>> cameras, RTSPtoWebRTCProxyService webRTCServer)
    {
        _cameras = cameras.Value;
        _webRTCServer = webRTCServer;
    }

    [HttpGet]
    [Route("getcameras")]
    public IActionResult GetCameras()
    {
        return Ok(_cameras.Select(x => x.Name).ToList());
    }

    [HttpGet]
    [Route("getoffer")]
    public async Task<IActionResult> GetOffer(string id, string name)
    {
        return Ok(await _webRTCServer.GetOfferAsync(id, camera.Url, camera.UserName, camera.Password, camera.StartPort, camera.EndPort, user: User?.Identity?.Name));
    }

    [HttpPost]
    [Route("setanswer")]
    public IActionResult SetAnswer(string id, [FromBody] SessionDescriptionInit answer)
    {
        _webRTCServer.SetAnswer(id, Request.Headers[SessionToken.Header], User?.Identity?.Name, answer);
        return Ok();
    }

    [HttpPost]
    [Route("addicecandidate")]
    public IActionResult AddIceCandidate(string id, [FromBody] IceCandidateInit iceCandidate)
    {
        _webRTCServer.AddIceCandidate(id, Request.Headers[SessionToken.Header], User?.Identity?.Name, iceCandidate);
        return Ok();
    }
}
```

Finally, for the WebRTC viewer you can refer to `src/rtsptowebrtc.client/src/CameraViewer.jsx`.

### WHEP
The sample's page plays each camera over WHEP, of SharpWHIP of SharpWebRTC (`Controllers/WhepController.cs`): the browser POSTs its offer as `application/sdp` to `api/whep/{camera}`, and of the 201, has the answer and the session's `Location`, to which it PATCHes its ICE candidates and which it DELETEs as it goes. Any WHEP player plays the cameras the same way. The service answers the viewer's offer of `GetAnswerAsync`, of the same limits as `GetOfferAsync`. The session's URL holds its token, so it is the session's alone. Of a connection that drops, the page restarts ICE of its session - a PATCH of its new ICE credentials, of `If-Match: *` - and the stream comes back of a new path, of the same session; of a restart that fails, it starts a new session. The API of `getoffer`, `setanswer` and `addicecandidate` - the server's offer, of `GetOfferAsync`, `SetAnswer` and `AddIceCandidate` of the minimal example above - is obsolete, and still served for clients of it, such as SharpMediaPlayer.

Each offer carries a `token`, a secret the server makes for the session: the answer and the ICE candidates of the session are taken only with it in the `X-Session-Token` header, and - of a server of authentication - only of the user who asked for the offer. Anything else is answered 404, as an unknown session is, so neither a guessed id nor another user's session can be taken over.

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

To host this project on a public IP address without using a TURN server, you will have to configure port ranges (`StartPort`, `EndPort`) for each camera in `appsettings.json`. Then you have to configure port forwarding of all the ports in the configured port ranges to this server + port forwarding for the web application. Each viewer takes one UDP port of the range for each local address of the server, so make the range large enough for the viewers you expect. 
When the server is behind a NAT that maps each of its ports to the same port of a public address - a cloud VM, for instance - configure that address with `PublicIPv4` and `PublicIPv6` in `appsettings.json`: it is offered as an ICE candidate of each of the server's ports.
The signalling API has no authentication of its own, so put it behind your own (a reverse proxy, for instance) when it is reachable from the Internet. `MaxViewers` in `appsettings.json` (100 by default) caps the viewers at once: each holds ports, a DTLS key and the camera's bitrate of upload, and more are answered 503. Of those, `MaxPendingViewers` (32) may be being set up at once - from the offer until connected, or until it fails or times out: a viewer that does not answer its offer within `AnswerTimeoutSeconds` (20, of the offer made) is closed - and a viewer more waits `PendingWaitSeconds` (10) for a place, else is answered 503 with `Retry-After`; of one client's address, at most `MaxPendingViewersPerAddress` (8), and more are answered 429 at once. A burst of viewers is so set up a few dozen at a time, and one client cannot take every place. `OpusComplexity` (9, of 0 to 10) is that of the Opus the AAC is transcoded to: of less, less of a processor of each stream, and less of its sound. `TransportFeedback` (false) turns transport-wide congestion control (TWCC) on: the camera's stream is forwarded as it is, so nothing adapts to the bandwidth estimate it gives, and off it saves each viewer 20 feedback packets a second and 4 bytes of each packet. Behind a reverse proxy, the address is that of `X-Forwarded-For` of a proxy on the loopback; of a proxy elsewhere, add it to the `ForwardedHeadersOptions` of `Program.cs`, or every client is of the proxy's address and shares one limit.

### Metrics
Of .NET 10 and later, the proxy keeps the metrics of the meter `SharpRTSPtoWebRTC`, which `dotnet-counters monitor -n RTSPtoWebRTC.Server --counters SharpRTSPtoWebRTC` shows, as OpenTelemetry can export them: the packets of video and audio of the cameras (`rtsp.video.packets`, `rtsp.audio.packets`), those sent to the viewers and those their connections did not send (`webrtc.video.packets`, `webrtc.video.refused`, of audio the same), the AAC frames dropped of the transcoding behind, and of the viewers connected their number, the estimates of their paths and their round trips (the median and the tenth worst) and the packets of video their pacers hold. Of a camera's packets times its viewers against those sent, what was lost on the way is the server's.

## Credits
- SharpWebRTC - WebRTC peer connection, of SharpICE (ICE, STUN, TURN) and SharpSRTP (DTLS-SRTP) https://github.com/jimm98y/SharpWebRTC
- sipsorcery - WebRTC implementation in netstandard which this project was first built on https://github.com/sipsorcery-org/sipsorcery
- SharpRTSP - RTSP client https://github.com/ngraziano/SharpRTSP
- concentus - Opus codec implementation https://github.com/lostromb/concentus
