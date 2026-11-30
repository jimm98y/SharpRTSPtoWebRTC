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

#### Cameras of several streams
Most IP cameras serve the same scene as several RTSP streams - a main stream and one or two sub streams of lower resolution and bitrate. List them under `Streams`, each with its `Bitrate`: what it needs of a viewer's connection, in kbit/s (what the camera is set to send for it, its highest of a variable bitrate, its audio included). Each viewer is then sent the best stream its connection takes:
```json
"Cameras": [
    {
      "Name": "entrance",
      "UserName": "MyUserName",
      "Password": "MyPassword",
      "Streams": [
        { "Url": "rtsp://camera/Streaming/Channels/101", "Bitrate": 4000 },
        { "Url": "rtsp://camera/Streaming/Channels/102", "Bitrate": 600 }
      ]
    }
  ]
```
- A viewer starts on the best stream (or, if that one cannot be set up, the best one below it that can). Its bandwidth estimate starts as covering that stream, and falls only when its connection shows it does not take it: a queue building up, or packets lost.
- When the estimate falls below what the viewer's stream needs, it moves down to the best stream the estimate takes.
- A viewer that moved down is probed for the stream above 20 s later. The probe tops what it sends up to 1.3 times that stream's bitrate for a second, with copies of recent packets the browser drops. If the connection takes it, the viewer moves back up. If not, it is probed again later, each failed probe doubling the wait up to 160 s.
- A switch happens at the next key frame of the stream it goes to, so it waits up to one GOP of that stream. Keep the cameras' key frame interval short (1-2 s) for quick switches.
- A stream is pulled from the camera only while some viewer is sent it or is about to be.
- All streams of a camera must use the same video codec (any H264 profile will do) and the same audio codec. A stream of another codec is never switched to.
- Bandwidth estimation (transport-wide congestion control) is negotiated only for cameras of several streams. For a camera of one stream nothing could adapt, so it is left out, saving each viewer 20 feedback packets a second.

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
It is recommended to use a TURN server such as https://github.com/coturn/coturn when hosting this project on the Internet. 
To host this project on a public IP address without using a TURN server, you will have to configure port ranges (`StartPort`, `EndPort`) for each camera in `appsettings.json`. Then you have to configure port forwarding of all the ports in the configured port ranges to this server + port forwarding for the web application. Each viewer takes one UDP port of the range for each local address of the server, so make the range large enough for the viewers you expect. 
When the server is behind a NAT that maps each of its ports to the same port of a public address - a cloud VM, for instance - configure that address with `PublicIPv4` and `PublicIPv6` in `appsettings.json`: it is offered as an ICE candidate of each of the server's ports.
The signalling API has no authentication of its own, so put it behind your own (a reverse proxy, for instance) when it is reachable from the Internet. `MaxViewers` in `appsettings.json` (100 by default) caps the viewers at once: each holds ports, a DTLS key and the camera's bitrate of upload, and more are answered 503. Of those, `MaxPendingViewers` (32) may be being set up at once - from the offer until connected, or until it fails or times out: a viewer that does not answer its offer within `AnswerTimeoutSeconds` (20, of the offer made) is closed - and a viewer more waits `PendingWaitSeconds` (10) for a place, else is answered 503 with `Retry-After`; of one client's address, at most `MaxPendingViewersPerAddress` (8), and more are answered 429 at once. A burst of viewers is so set up a few dozen at a time, and one client cannot take every place. `OpusComplexity` (9, of 0 to 10) is that of the Opus the AAC is transcoded to: of less, less of a processor of each stream, and less of its sound. Behind a reverse proxy, the address is that of `X-Forwarded-For` of a proxy on the loopback; of a proxy elsewhere, add it to the `ForwardedHeadersOptions` of `Program.cs`, or every client is of the proxy's address and shares one limit.

### Metrics
Of .NET 10 and later, the proxy keeps the metrics of the meter `SharpRTSPtoWebRTC`, which `dotnet-counters monitor -n RTSPtoWebRTC.Server --counters SharpRTSPtoWebRTC` shows, as OpenTelemetry can export them: the packets of video and audio of the cameras (`rtsp.video.packets`, `rtsp.audio.packets`), those sent to the viewers and those their connections did not send (`webrtc.video.packets`, `webrtc.video.refused`, of audio the same), the AAC frames dropped of the transcoding behind, and of the viewers connected their number, the estimates of their paths and their round trips (the median and the tenth worst) and the packets of video their pacers hold. Of a camera's packets times its viewers against those sent, what was lost on the way is the server's.

## Credits
- SharpWebRTC - WebRTC peer connection, of SharpICE (ICE, STUN, TURN) and SharpSRTP (DTLS-SRTP) https://github.com/jimm98y/SharpWebRTC
- sipsorcery - WebRTC implementation in netstandard which this project was first built on https://github.com/sipsorcery-org/sipsorcery
- SharpRTSP - RTSP client https://github.com/ngraziano/SharpRTSP
- concentus - Opus codec implementation https://github.com/lostromb/concentus
