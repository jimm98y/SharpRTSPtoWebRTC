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
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;

namespace RTSPtoWebRTC.Server
{
    /// <summary>
    /// The <see cref="ForwardedHeadersOptions"/> of the "ForwardedHeaders" section of appsettings.json, one key for each of
    /// its properties. A key that is missing keeps ASP.NET's default, except "ForwardedHeaders", which defaults to
    /// XForwardedFor. "ForwardLimit" 0 means no limit. The configuration binder can't do this itself, as it can't make IP addresses and networks of strings.
    /// </summary>
    public static class ForwardedHeadersConfiguration
    {
        public const string Section = "ForwardedHeaders";

        public static ForwardedHeadersOptions Read(IConfiguration section, ILogger logger)
        {
            // the client's address alone by default: the viewers being set up are limited per address
            var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };

            string headers = section[nameof(ForwardedHeadersOptions.ForwardedHeaders)];
            if (!string.IsNullOrWhiteSpace(headers))
            {
                // "XForwardedFor, XForwardedProto", "All" or "None"; names alone, not numbers
                if (Enum.TryParse(headers, ignoreCase: true, out ForwardedHeaders parsed) && !headers.Any(char.IsDigit))
                    options.ForwardedHeaders = parsed;
                else
                    Warn(logger, nameof(ForwardedHeadersOptions.ForwardedHeaders), headers, "is not a list of None, XForwardedFor, XForwardedHost, XForwardedProto, XForwardedPrefix or All");
            }

            // 0 for no limit (ForwardLimit null): the configuration keeps a JSON null as no value at all
            string limit = section[nameof(ForwardedHeadersOptions.ForwardLimit)];
            if (!string.IsNullOrWhiteSpace(limit))
            {
                if (int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out int forwardLimit))
                    options.ForwardLimit = forwardLimit == 0 ? null : forwardLimit;
                else
                    Warn(logger, nameof(ForwardedHeadersOptions.ForwardLimit), limit, "is not a number, or 0 for no limit");
            }

            // added to the loopback, which ASP.NET trusts by default
            foreach (string proxy in Values(section, nameof(ForwardedHeadersOptions.KnownProxies)))
            {
                if (IPAddress.TryParse(proxy, out var address))
                    options.KnownProxies.Add(address);
                else
                    Warn(logger, nameof(ForwardedHeadersOptions.KnownProxies), proxy, "is not an IP address");
            }

            foreach (string network in Values(section, nameof(ForwardedHeadersOptions.KnownIPNetworks)))
            {
                if (System.Net.IPNetwork.TryParse(network, out var parsed))
                    options.KnownIPNetworks.Add(parsed);
                else
                    Warn(logger, nameof(ForwardedHeadersOptions.KnownIPNetworks), network, "is not a network such as 172.16.0.0/12");
            }

            foreach (string host in Values(section, nameof(ForwardedHeadersOptions.AllowedHosts)))
                options.AllowedHosts.Add(host);

            string symmetry = section[nameof(ForwardedHeadersOptions.RequireHeaderSymmetry)];
            if (!string.IsNullOrWhiteSpace(symmetry))
            {
                if (bool.TryParse(symmetry, out bool requireHeaderSymmetry))
                    options.RequireHeaderSymmetry = requireHeaderSymmetry;
                else
                    Warn(logger, nameof(ForwardedHeadersOptions.RequireHeaderSymmetry), symmetry, "is not true or false");
            }

            options.ForwardedForHeaderName = Name(section, nameof(ForwardedHeadersOptions.ForwardedForHeaderName), options.ForwardedForHeaderName);
            options.ForwardedHostHeaderName = Name(section, nameof(ForwardedHeadersOptions.ForwardedHostHeaderName), options.ForwardedHostHeaderName);
            options.ForwardedProtoHeaderName = Name(section, nameof(ForwardedHeadersOptions.ForwardedProtoHeaderName), options.ForwardedProtoHeaderName);
            options.ForwardedPrefixHeaderName = Name(section, nameof(ForwardedHeadersOptions.ForwardedPrefixHeaderName), options.ForwardedPrefixHeaderName);
            options.OriginalForHeaderName = Name(section, nameof(ForwardedHeadersOptions.OriginalForHeaderName), options.OriginalForHeaderName);
            options.OriginalHostHeaderName = Name(section, nameof(ForwardedHeadersOptions.OriginalHostHeaderName), options.OriginalHostHeaderName);
            options.OriginalProtoHeaderName = Name(section, nameof(ForwardedHeadersOptions.OriginalProtoHeaderName), options.OriginalProtoHeaderName);
            options.OriginalPrefixHeaderName = Name(section, nameof(ForwardedHeadersOptions.OriginalPrefixHeaderName), options.OriginalPrefixHeaderName);

            logger.LogInformation($"Forwarded headers {options.ForwardedHeaders} trusted from " +
                string.Join(", ", options.KnownProxies.Select(p => p.ToString()).Concat(options.KnownIPNetworks.Select(n => n.ToString()))) + ".");

            if (options.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedHost) && options.AllowedHosts.Count == 0)
            {
                logger.LogWarning($"\"{Section}\": XForwardedHost without \"AllowedHosts\" accepts any host a trusted proxy forwards.");
            }

            return options;
        }

        private static IEnumerable<string> Values(IConfiguration section, string key)
        {
            return section.GetSection(key).GetChildren().Select(c => c.Value?.Trim()).Where(v => !string.IsNullOrEmpty(v));
        }

        private static string Name(IConfiguration section, string key, string defaultName)
        {
            string name = section[key];
            return string.IsNullOrWhiteSpace(name) ? defaultName : name.Trim();
        }

        private static void Warn(ILogger logger, string key, string value, string problem)
        {
            logger.LogWarning($"\"{Section}:{key}\": \"{value}\" {problem}, ignored.");
        }
    }
}
