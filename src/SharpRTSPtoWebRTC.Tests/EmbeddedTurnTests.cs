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

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SharpRTSPtoWebRTC.WebRTCProxy;
using SharpSTUN;
using SharpTURN;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace SharpRTSPtoWebRTC.Tests
{
    /// <summary>
    /// The gateway's TURN server of "Turn": off of none, and of no "UdpPort"; of one, its URIs of the host asked of - or of
    /// "Host" - of credentials of each, which it takes.
    /// </summary>
    [TestClass]
    public class EmbeddedTurnTests
    {
        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static RTSPtoWebRTCProxyService Service(Dictionary<string, string> settings)
            => new RTSPtoWebRTCProxyService(NullLoggerFactory.Instance, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        [TestMethod]
        public void OfNoTurnOrNoUdpPortNoneIsToldOf()
        {
            Assert.AreEqual(0, Service(new Dictionary<string, string>()).TurnServersFor("gateway.example").Count);
            Assert.AreEqual(0, Service(new Dictionary<string, string> { ["Turn:Enabled"] = "true", ["Turn:Port"] = FreePort().ToString() }).TurnServersFor("gateway.example").Count,
                "of no UdpPort: its relays are of the mux's alone");
        }

        [TestMethod]
        public async Task ItsServersAreOfTheHostAskedOfAndOfCredentialsItTakes()
        {
            int port = FreePort();
            var service = Service(new Dictionary<string, string>
            {
                ["UdpPort"] = FreePort().ToString(),
                ["Turn:Enabled"] = "true",
                ["Turn:Port"] = port.ToString(),
                ["Turn:Secret"] = "s3cret",
            });

            var servers = service.TurnServersFor("127.0.0.1");
            CollectionAssert.AreEqual(new[] { $"turn:127.0.0.1:{port}?transport=udp", $"turn:127.0.0.1:{port}?transport=tcp" }, servers.Select(s => s.Uri).ToArray());
            Assert.AreEqual(servers[0].Password, TurnRestCredentials.Password("s3cret", servers[0].Username));
            Assert.AreNotEqual(servers[0].Username, service.TurnServersFor("127.0.0.1")[0].Username, "of each response, its own");

            foreach (var server in servers)
            {
                using var client = new TurnClient(new StunClientOptions { Username = server.Username, Password = server.Password });
                await client.ConnectAsync(server.Uri);
                await client.AllocateAsync();
                Assert.IsNotNull(client.RelayedEndPoint);
            }
        }

        [TestMethod]
        public void HostOfTheSettingsIsToldOfInPlaceOfTheOneAskedOf()
        {
            var service = Service(new Dictionary<string, string>
            {
                ["UdpPort"] = FreePort().ToString(),
                ["Turn:Enabled"] = "true",
                ["Turn:Port"] = FreePort().ToString(),
                ["Turn:Host"] = "turn.example.com",
            });
            Assert.IsTrue(service.TurnServersFor("10.0.0.1").All(s => s.Uri.StartsWith("turn:turn.example.com:")));
        }
    }
}
