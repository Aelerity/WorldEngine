using System;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Providers.OSM
{
    public enum OverpassServer { Automatic, Main, PrivateCoffee, NorthAmerica }

    // Providers build the normal retry pool. Restrict it only when the player pins an
    // operator, after regional mirrors have been added and before any network attempt.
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

        internal static DownloadRequestSpec Select(DownloadRequestSpec request, OverpassServer server)
        {
            if (request.Servers.Count == 0 || request.Servers[0].AbsoluteUri != OpenStreetMapTransportProvider.DefaultEndpoint)
                return request;
            switch (server)
            {
                case OverpassServer.Automatic: return request;
                case OverpassServer.Main: return request.WithServer(request.Servers[0]);
                case OverpassServer.PrivateCoffee:
                    return request.WithServer(new Uri("https://overpass.private.coffee/api/interpreter"));
                case OverpassServer.NorthAmerica:
                    return request.WithServer(new Uri("https://ovp.dresel.systems/api-na/interpreter"));
                default: throw new ArgumentOutOfRangeException(nameof(server));
            }
        }

        // An out-of-region query can get an empty but valid response. Don't cache that as
        // a worldwide answer.
        internal static bool OutsideRegion(DownloadRequestSpec request, OverpassServer server)
        {
            if (server != OverpassServer.NorthAmerica || request.Servers.Count == 0 ||
                request.Servers[0].AbsoluteUri != OpenStreetMapTransportProvider.DefaultEndpoint) return false;
            string key = request.Identity.StableResourceIdentity;
            string[] bounds = key.Substring(key.LastIndexOf('/') + 1).Split(',');
            bool Read(int i, out double value) =>
                double.TryParse(bounds[i], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            return !(bounds.Length == 4 && Read(0, out double south) && Read(1, out double west) &&
                Read(2, out double north) && Read(3, out double east) && CoveredByNorthAmerica(south, west, north, east));
        }

        internal static bool CoveredByNorthAmerica(double south, double west, double north, double east)
        {
            if (!(south >= 24 && south <= north && north <= 50 && west >= -126 && west <= east && east <= -65))
                return false;

            // Conservative boxes inside https://download.geofabrik.de/north-america.poly.
            // Below 28.045 N the extract cuts between Florida and the Bahamas, then
            // follows the Keys. Require the whole query to fit, including its edges.
            return south >= 28.05 || east <= -87 ||
                (south >= 24.55 && east <= -79.85) ||
                (south >= 24.35 && west >= -85 && east <= -81);
        }
    }
}
