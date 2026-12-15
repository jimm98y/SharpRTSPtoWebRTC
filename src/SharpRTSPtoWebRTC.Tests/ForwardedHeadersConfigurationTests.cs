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

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RTSPtoWebRTC.Server;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace SharpRTSPtoWebRTC.Tests
{
    /// <summary>
    /// The "ForwardedHeaders" section of appsettings.json: each key sets its property of ForwardedHeadersOptions, a missing
    /// one keeps the default, and a value that doesn't parse is ignored rather than failing the start.
    /// </summary>
    [TestClass]
    public class ForwardedHeadersConfigurationTests
    {
        private static ForwardedHeadersOptions Read(string json)
        {
            var configuration = new ConfigurationBuilder()
                .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
                .Build();
            return ForwardedHeadersConfiguration.Read(configuration.GetSection(ForwardedHeadersConfiguration.Section), NullLogger.Instance);
        }

        private static ForwardedHeadersOptions ReadEnvironment(Dictionary<string, string> values)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            return ForwardedHeadersConfiguration.Read(configuration.GetSection(ForwardedHeadersConfiguration.Section), NullLogger.Instance);
        }

        [TestMethod]
        public void NoSectionTrustsTheLoopbackForTheClientsAddressAlone()
        {
            var options = Read("{}");
            var defaults = new ForwardedHeadersOptions();

            Assert.AreEqual(ForwardedHeaders.XForwardedFor, options.ForwardedHeaders);
            Assert.AreEqual(defaults.ForwardLimit, options.ForwardLimit);
            CollectionAssert.AreEqual(defaults.KnownProxies.ToList(), options.KnownProxies.ToList());
            CollectionAssert.AreEqual(defaults.KnownIPNetworks.ToList(), options.KnownIPNetworks.ToList());
            Assert.AreEqual(0, options.AllowedHosts.Count);
            Assert.AreEqual(defaults.RequireHeaderSymmetry, options.RequireHeaderSymmetry);
            Assert.AreEqual("X-Forwarded-For", options.ForwardedForHeaderName);
        }

        [TestMethod]
        public void TheSectionOfAppSettingsJsonIsTheDefaults()
        {
            string json = File.ReadAllText(Path.Combine(FindSource(), "RTSPtoWebRTC.Server", "appsettings.json"));
            var options = Read(json);
            var defaults = Read("{}");

            Assert.AreEqual(defaults.ForwardedHeaders, options.ForwardedHeaders);
            Assert.AreEqual(defaults.ForwardLimit, options.ForwardLimit);
            CollectionAssert.AreEqual(defaults.KnownProxies.ToList(), options.KnownProxies.ToList());
            CollectionAssert.AreEqual(defaults.KnownIPNetworks.ToList(), options.KnownIPNetworks.ToList());
            Assert.AreEqual(defaults.RequireHeaderSymmetry, options.RequireHeaderSymmetry);
            Assert.AreEqual(defaults.ForwardedForHeaderName, options.ForwardedForHeaderName);
            Assert.AreEqual(defaults.ForwardedHostHeaderName, options.ForwardedHostHeaderName);
            Assert.AreEqual(defaults.ForwardedProtoHeaderName, options.ForwardedProtoHeaderName);
            Assert.AreEqual(defaults.ForwardedPrefixHeaderName, options.ForwardedPrefixHeaderName);
            Assert.AreEqual(defaults.OriginalForHeaderName, options.OriginalForHeaderName);
            Assert.AreEqual(defaults.OriginalHostHeaderName, options.OriginalHostHeaderName);
            Assert.AreEqual(defaults.OriginalProtoHeaderName, options.OriginalProtoHeaderName);
            Assert.AreEqual(defaults.OriginalPrefixHeaderName, options.OriginalPrefixHeaderName);
        }

        [TestMethod]
        public void EachKeySetsItsOption()
        {
            var options = Read(@"{ ""ForwardedHeaders"": {
                ""ForwardedHeaders"": ""XForwardedFor, XForwardedProto"",
                ""ForwardLimit"": 2,
                ""KnownProxies"": [ ""10.0.0.5"", ""fd00::5"" ],
                ""KnownIPNetworks"": [ ""172.16.0.0/12"" ],
                ""AllowedHosts"": [ ""cameras.example.com"" ],
                ""RequireHeaderSymmetry"": true,
                ""ForwardedForHeaderName"": ""X-Real-Client"",
                ""ForwardedHostHeaderName"": ""A"",
                ""ForwardedProtoHeaderName"": ""B"",
                ""ForwardedPrefixHeaderName"": ""C"",
                ""OriginalForHeaderName"": ""D"",
                ""OriginalHostHeaderName"": ""E"",
                ""OriginalProtoHeaderName"": ""F"",
                ""OriginalPrefixHeaderName"": ""G"" } }");

            Assert.AreEqual(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
            Assert.AreEqual(2, options.ForwardLimit);
            Assert.IsTrue(options.KnownProxies.Contains(IPAddress.Parse("10.0.0.5")));
            Assert.IsTrue(options.KnownProxies.Contains(IPAddress.Parse("fd00::5")));
            Assert.IsTrue(options.KnownProxies.Contains(IPAddress.IPv6Loopback));
            Assert.IsTrue(options.KnownIPNetworks.Contains(System.Net.IPNetwork.Parse("172.16.0.0/12")));
            CollectionAssert.AreEqual(new[] { "cameras.example.com" }, options.AllowedHosts.ToList());
            Assert.IsTrue(options.RequireHeaderSymmetry);
            Assert.AreEqual("X-Real-Client", options.ForwardedForHeaderName);
            Assert.AreEqual("A", options.ForwardedHostHeaderName);
            Assert.AreEqual("B", options.ForwardedProtoHeaderName);
            Assert.AreEqual("C", options.ForwardedPrefixHeaderName);
            Assert.AreEqual("D", options.OriginalForHeaderName);
            Assert.AreEqual("E", options.OriginalHostHeaderName);
            Assert.AreEqual("F", options.OriginalProtoHeaderName);
            Assert.AreEqual("G", options.OriginalPrefixHeaderName);
        }

        [TestMethod]
        public void AForwardLimitOfZeroIsNoLimit()
        {
            Assert.IsNull(Read(@"{ ""ForwardedHeaders"": { ""ForwardLimit"": 0 } }").ForwardLimit);
            // a JSON null is no value to the configuration: the default
            Assert.AreEqual(1, Read(@"{ ""ForwardedHeaders"": { ""ForwardLimit"": null } }").ForwardLimit);
        }

        [TestMethod]
        public void TheEnvironmentsKeysWork()
        {
            var options = ReadEnvironment(new Dictionary<string, string>
            {
                ["ForwardedHeaders:ForwardedHeaders"] = "All",
                ["ForwardedHeaders:KnownIPNetworks:0"] = "172.16.0.0/12",
                ["ForwardedHeaders:KnownProxies:0"] = "172.18.0.5",
            });

            Assert.AreEqual(ForwardedHeaders.All, options.ForwardedHeaders);
            Assert.IsTrue(options.KnownIPNetworks.Contains(System.Net.IPNetwork.Parse("172.16.0.0/12")));
            Assert.IsTrue(options.KnownProxies.Contains(IPAddress.Parse("172.18.0.5")));
        }

        [TestMethod]
        public void ValuesThatDontParseAreIgnored()
        {
            var options = Read(@"{ ""ForwardedHeaders"": {
                ""ForwardedHeaders"": ""XForwardedEverything"",
                ""ForwardLimit"": ""-3"",
                ""KnownProxies"": [ ""bogus"", ""10.0.0.0/8"" ],
                ""KnownIPNetworks"": [ ""10.0.0.5"", ""nope/8"" ],
                ""RequireHeaderSymmetry"": ""maybe"" } }");
            var defaults = Read("{}");

            Assert.AreEqual(ForwardedHeaders.XForwardedFor, options.ForwardedHeaders);
            Assert.AreEqual(defaults.ForwardLimit, options.ForwardLimit);
            CollectionAssert.AreEqual(defaults.KnownProxies.ToList(), options.KnownProxies.ToList());
            CollectionAssert.AreEqual(defaults.KnownIPNetworks.ToList(), options.KnownIPNetworks.ToList());
            Assert.AreEqual(defaults.RequireHeaderSymmetry, options.RequireHeaderSymmetry);
        }

        [TestMethod]
        public void ANumberIsNotTakenForTheHeaders()
        {
            Assert.AreEqual(ForwardedHeaders.XForwardedFor, Read(@"{ ""ForwardedHeaders"": { ""ForwardedHeaders"": ""15"" } }").ForwardedHeaders);
        }

        // the src folder, of the test's output folder under it
        private static string FindSource()
        {
            var directory = new DirectoryInfo(System.AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "SharpRTSPtoWebRTC.sln")))
                directory = directory.Parent;
            Assert.IsNotNull(directory, "The src folder of SharpRTSPtoWebRTC.sln");
            return directory.FullName;
        }
    }
}
