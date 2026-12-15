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

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpRTSPtoWebRTC.WebRTCProxy;
using SharpWHIP;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RTSPtoWebRTC.Server.Controllers
{
    /// <summary>
    /// WHEP (draft-ietf-wish-whep) of each camera: POST an offer of "application/sdp" to "api/whep/{camera}", and of the 201,
    /// the answer and the session's Location, "sessions/{id}/{token}" - of the session's secret, as the token of the other
    /// API is - to which the candidates are PATCHed and which is DELETEd at the end.
    /// </summary>
    [Route("api/whep")]
    public class WhepController : ControllerBase, IHttpSignalingHandler
    {
        // the largest offer or fragment read: SharpWebRTC parses no SDP of more
        private const int MaxBody = SharpWebRTC.SDP.SessionDescription.MaxLength;

        private readonly ILogger<WhepController> _logger;
        private readonly IList<CameraConfiguration> _cameras;
        private readonly RTSPtoWebRTCProxyService _webRTCServer;
        // of a request to a session, its token, of its URL
        private string _token;

        public WhepController(ILogger<WhepController> logger, IOptions<List<CameraConfiguration>> cameras, RTSPtoWebRTCProxyService webRTCServer)
        {
            _logger = logger;
            _cameras = cameras.Value;
            _webRTCServer = webRTCServer;
        }

        [HttpPost("{camera}")]
        [HttpOptions("{camera}")]
        public Task<IActionResult> Camera(string camera) => HandleAsync(camera, null);

        [HttpPatch("sessions/{id}/{token}")]
        [HttpDelete("sessions/{id}/{token}")]
        [HttpOptions("sessions/{id}/{token}")]
        public Task<IActionResult> Session(string id, string token)
        {
            _token = token;
            return HandleAsync(null, id);
        }

        private async Task<IActionResult> HandleAsync(string camera, string session)
        {
            if (Request.ContentLength > MaxBody)
            {
                return StatusCode(413, $"The body is longer than {MaxBody} bytes.");
            }

            string body;
            using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
            {
                var text = new StringBuilder();
                var chunk = new char[4096];
                int read;
                while ((read = await reader.ReadAsync(chunk, 0, chunk.Length)) > 0)
                {
                    if (text.Length + read > MaxBody)
                    {
                        return StatusCode(413, $"The body is longer than {MaxBody} characters.");
                    }
                    text.Append(chunk, 0, read);
                }
                body = text.ToString();
            }

            // of the gateway's TURN server, its credentials made of each response that tells of it - of the endpoint's OPTIONS,
            //  before the viewer gathers, and of its 201 - of the name the viewer asked of
            var endpoint = new WhepEndpoint { TurnServersOf = () => _webRTCServer.TurnServersFor(Request.Host.Host) };
            var result = await endpoint.HandleAsync(new HttpSignalingRequest
            {
                Method = Request.Method,
                ContentType = Request.ContentType,
                IfMatch = Request.Headers.IfMatch.Count > 0 ? Request.Headers.IfMatch.ToString() : null,
                Body = body,
                Resource = camera,
                Session = session,
            }, this, HttpContext.RequestAborted);

            Response.StatusCode = result.StatusCode;
            foreach (var header in result.Headers)
            {
                Response.Headers.Append(header.Key, header.Value);
            }
            if (result.Body != null)
            {
                Response.ContentType = result.ContentType;
                await Response.WriteAsync(result.Body, HttpContext.RequestAborted);
            }
            return new EmptyResult();
        }

        async Task<HttpSignalingSession> IHttpSignalingHandler.CreateSessionAsync(string resource, string offer, CancellationToken cancellationToken)
        {
            var camera = _cameras.FirstOrDefault(x => x.Name == resource);
            if (camera == null)
            {
                _logger.LogError($"Camera {LogText.Of(resource)} does not exist.");
                throw new HttpSignalingException(404, $"Camera {resource} does not exist.");
            }

            // the session's id is the server's: of a client's, two of the same id were a 409 of no use to it
            string id = Guid.NewGuid().ToString("N");
            _logger.LogDebug($"WHEP offer of {id} of camera {LogText.Of(resource)}.");
            try
            {
                var answer = await _webRTCServer.GetAnswerAsync(
                    id,
                    offer,
                    camera.Url,
                    camera.UserName,
                    camera.Password,
                    camera.StartPort,
                    camera.EndPort,
                    camera.Transport,
                    camera.RtspStartPort,
                    camera.RtspEndPort,
                    User?.Identity?.Name,
                    HttpContext.Connection.RemoteIpAddress);
                // relative to "api/whep/{camera}": "api/whep/sessions/..."
                return new HttpSignalingSession { Location = $"sessions/{id}/{answer.Token}", Answer = answer.Sdp };
            }
            catch (ArgumentException ex)
            {
                _logger.LogWarning(LogText.Of(ex.Message));
                throw new HttpSignalingException(400, ex.Message);
            }
            catch (TooManySessionsException ex)
            {
                _logger.LogWarning(LogText.Of(ex.Message));
                throw new HttpSignalingException(503, ex.Message);
            }
            catch (TooManyPendingException ex)
            {
                // of this client: it has as many viewers being set up as it may have
                _logger.LogWarning(LogText.Of(ex.Message));
                throw new HttpSignalingException(429, ex.Message, TimeSpan.FromSeconds(1));
            }
            catch (ServerBusyException ex)
            {
                // of all: as many being set up as may be, for as long as the request waited
                _logger.LogWarning(LogText.Of(ex.Message));
                throw new HttpSignalingException(503, ex.Message, TimeSpan.FromSeconds(1));
            }
            catch (TimeoutException ex)
            {
                // the camera did not set up a session in time
                _logger.LogWarning(LogText.Of(ex.Message));
                throw new HttpSignalingException(504, ex.Message);
            }
        }

        async Task<TrickleIceFragment> IHttpSignalingHandler.TrickleAsync(string session, TrickleIceFragment fragment, string ifMatch, CancellationToken cancellationToken)
        {
            string user = User?.Identity?.Name;
            try
            {
                if (!_webRTCServer.AddIceCandidates(session, _token, user, fragment.Ufrag, fragment.Candidates))
                {
                    throw new HttpSignalingException(404, "No such session.");
                }
                return null;
            }
            catch (NotSupportedException ex)
            {
                // of other credentials than the session's: of If-Match "*" - or of none - an ICE restart (RFC 9725 4.3.2); of
                //  the ETag of before one, candidates gone stale, which a restart back to them would break
                if (ifMatch != null && ifMatch != "*")
                {
                    throw new HttpSignalingException(412, ex.Message);
                }
            }

            TrickleIceFragment restarted;
            try
            {
                restarted = await _webRTCServer.RestartIceAsync(session, _token, user, fragment);
            }
            catch (ArgumentException ex)
            {
                throw new HttpSignalingException(400, ex.Message);
            }
            if (restarted == null)
            {
                throw new HttpSignalingException(404, "No such session.");
            }
            // of the restart's credentials now: its candidates, if it had any
            _webRTCServer.AddIceCandidates(session, _token, user, fragment.Ufrag, fragment.Candidates);
            return restarted;
        }

        Task IHttpSignalingHandler.DeleteSessionAsync(string session, CancellationToken cancellationToken)
        {
            if (!_webRTCServer.Close(session, _token, User?.Identity?.Name))
            {
                throw new HttpSignalingException(404, "No such session.");
            }
            return Task.CompletedTask;
        }
    }
}
