using System;
using System.Linq;

namespace WorldEngine.Core.Providers.OSM
{
    /// <summary>
    /// The public Overpass servers an OpenStreetMap download tries in turn: each retry goes to the
    /// next server, so one busy or broken server does not cost the download; the downloader asks the
    /// server that last answered first and the ones that failed last. Requests to them share
    /// one rate limiter per provider (one request at a time, at the provider's pace, plus any
    /// Retry-After a server asks for) and carry only a generic client name.
    /// </summary>
    internal static class OverpassEndpointPool
    {
        /// <summary>Public mirrors tried after the main server, from the OpenStreetMap wiki's list of public Overpass instances.</summary>
        internal static readonly string[] Mirrors =
        {
            "https://overpass.private.coffee/api/interpreter",
            "https://overpass.kumi.systems/api/interpreter",
            "https://maps.mail.ru/osm/tools/overpass/api/interpreter"
        };

        internal static Uri[] Resolve(string endpoint, string defaultEndpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? primary) || primary == null || !StringComparer.OrdinalIgnoreCase.Equals(primary.Scheme, Uri.UriSchemeHttps))
                throw new ArgumentException("Production Overpass endpoint must be absolute HTTPS.", nameof(endpoint));
            return StringComparer.OrdinalIgnoreCase.Equals(primary.AbsoluteUri.TrimEnd('/'), defaultEndpoint.TrimEnd('/'))
                ? new[] { primary }.Concat(Mirrors.Select(m => new Uri(m, UriKind.Absolute))).ToArray()
                : new[] { primary };
        }
    }
}
