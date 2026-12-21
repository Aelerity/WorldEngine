using System;
using System.Globalization;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Providers.OSM
{
    public enum OverpassServer { PrivateCoffee, NorthAmerica, Main }

    internal static class OverpassEndpointPool
    {
        // Even retries stay with the chosen operator. Tools that pass an explicit endpoint
        // to a provider keep it, and requests without an Overpass address are untouched.
        internal static Uri[] Resolve(string endpoint, string defaultEndpoint)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? primary) || primary.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("Production Overpass endpoint must be absolute HTTPS.", nameof(endpoint));
            // Keep provider defaults equivalent even if their URL has a trailing slash.
            if (primary.AbsoluteUri.TrimEnd('/') == defaultEndpoint.TrimEnd('/'))
                primary = new Uri(OpenStreetMapTransportProvider.DefaultEndpoint);
            return new[] { primary };
        }

        internal static DownloadRequestSpec Select(DownloadRequestSpec request, OverpassServer server)
        {
            if (request.Servers.Count != 1 || request.Servers[0].AbsoluteUri != OpenStreetMapTransportProvider.DefaultEndpoint)
                return request;
            switch (server)
            {
                case OverpassServer.Main: return request;
                case OverpassServer.PrivateCoffee:
                    return request.WithServer(new Uri("https://overpass.private.coffee/api/interpreter"));
                case OverpassServer.NorthAmerica:
                    return request.WithServer(new Uri("https://ovp.dresel.systems/api-na/interpreter"));
                default: throw new ArgumentOutOfRangeException(nameof(server));
            }
        }

        // An out-of-region query can get an empty but valid response. Don't cache that as
        // a worldwide answer. Use the same conservative bounds as the old fence importer.
        internal static bool OutsideRegion(DownloadRequestSpec request, OverpassServer server)
        {
            if (server != OverpassServer.NorthAmerica || request.Servers.Count != 1 ||
                request.Servers[0].AbsoluteUri != OpenStreetMapTransportProvider.DefaultEndpoint) return false;
            string key = request.Identity.StableResourceIdentity;
            string[] bounds = key.Substring(key.LastIndexOf('/') + 1).Split(',');
            bool Read(int i, out double value) =>
                double.TryParse(bounds[i], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            return !(bounds.Length == 4 && Read(0, out double south) && south >= 24 &&
                Read(1, out double west) && west >= -126 && Read(2, out double north) && north <= 50 &&
                Read(3, out double east) && east <= -65);
        }
    }
}
