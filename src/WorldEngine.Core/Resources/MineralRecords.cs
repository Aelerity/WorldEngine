using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Resources
{
    /// <summary>One deposit record of the USGS Mineral Resources Data System.</summary>
    public sealed class MineralRecord
    {
        public MineralRecord(string depositId, string name, string status, IReadOnlyList<string> codes, double latitude, double longitude, bool inUsa)
        {
            DepositId = depositId; Name = name; Status = status; Codes = codes; Latitude = latitude; Longitude = longitude; InUsa = inUsa;
        }

        public string DepositId { get; }
        public string Name { get; }

        /// <summary>Development status as recorded: Producer, Past Producer, Prospect, Occurrence, Unknown, ...</summary>
        public string Status { get; }

        /// <summary>Commodity codes, for example SDG (sand and gravel), AU (gold), OIL_SA (oil-impregnated sandstone).</summary>
        public IReadOnlyList<string> Codes { get; }
        public double Latitude { get; }
        public double Longitude { get; }

        /// <summary>Whether the record carries a US county code.</summary>
        public bool InUsa { get; }

        /// <summary>Oil-bearing: a commodity code of the OIL family (oil, oil sand, oil-impregnated rock).</summary>
        public bool HasOil => Codes.Any(c => c.StartsWith("OIL", StringComparison.Ordinal));

        /// <summary>Any mineral other than oil: metals, coal, stone, sand and gravel, which the game mines as ore.</summary>
        public bool HasOre => Codes.Any(c => !c.StartsWith("OIL", StringComparison.Ordinal));

        /// <summary>Mined at some time (Producer, Past Producer), rather than only found.</summary>
        public bool WasMined => Status.IndexOf("Producer", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// Reads the USGS Mineral Resources Data System (MRDS) through its public WFS service: the
    /// deposit records within the map. Used only where the place is in the USA, where the records
    /// are the national reference; elsewhere there is no free worldwide source. Public domain (USGS).
    /// </summary>
    public static class MineralRecords
    {
        public const string ProviderName = "usgs-mrds";
        private const string Endpoint = "https://mrdata.usgs.gov/services/wfs/mrds?service=WFS&version=1.0.0&request=GetFeature&typeName=mrds&bbox=";
        private const string UserAgent = Providers.Networking.ClientIdentity.UserAgent;

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId(ProviderName), new DatasetId("usgs-mrds"), "wfs-1.0.0",
            new[] { ProviderLayerKind.Geology }, ProviderCoverage.Global, null, ProviderAuthorityTier.NationalAuthoritative, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 2, TimeSpan.FromSeconds(120), 64L * 1024L * 1024L),
            new LicenseDescriptor("usgs-public-domain", LicenseClass.PublicDomain, "https://www.usgs.gov/information-policies-and-instructions/copyrights-and-credits",
                "U.S. Geological Survey, Mineral Resources Data System (MRDS)"));

        private static readonly XNamespace Gml = "http://www.opengis.net/gml";
        private static readonly XNamespace Ms = "http://mapserver.gis.umn.edu/mapserver";

        /// <summary>
        /// Whether a point is in the USA, by the bounding boxes of the contiguous states, Alaska,
        /// Hawaii and Puerto Rico. The boxes also take in border land of Canada and Mexico; records
        /// there carry no US county code and are left out.
        /// </summary>
        public static bool InUsa(double latitude, double longitude) =>
            In(latitude, longitude, 24.3, 49.5, -125.0, -66.8)
            || In(latitude, longitude, 51.0, 71.6, -180.0, -129.9)
            || In(latitude, longitude, 18.8, 22.4, -160.4, -154.7)
            || In(latitude, longitude, 17.6, 18.6, -67.4, -64.5);

        private static bool In(double lat, double lon, double south, double north, double west, double east) =>
            lat >= south && lat <= north && lon >= west && lon <= east;

        /// <summary>The records within the map's real-world square. Throws when the download fails.</summary>
        public static async Task<IReadOnlyList<MineralRecord>> ReadAsync(MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            double half = context.GeometryProfile.Cs2WidthMeters / 2;
            var corners = new[] { (-half, -half), (-half, half), (half, -half), (half, half) }
                .Select(p => context.CS2ToReal(new Cs2HorizontalCoordinate(p.Item1, p.Item2))).ToArray();
            // Rounded outward to 4 decimals (about 10 m), so the same map asks the same question.
            double west = Math.Floor(corners.Min(c => c.LongitudeDegrees) * 1e4) / 1e4, east = Math.Ceiling(corners.Max(c => c.LongitudeDegrees) * 1e4) / 1e4;
            double south = Math.Floor(corners.Min(c => c.LatitudeDegrees) * 1e4) / 1e4, north = Math.Ceiling(corners.Max(c => c.LatitudeDegrees) * 1e4) / 1e4;
            string bbox = string.Join(",", new[] { west, south, east, north }.Select(v => v.ToString("0.####", CultureInfo.InvariantCulture)));
            var identity = new ProviderRequestIdentity(Descriptor, "GET", "mrds-wfs-getfeature", new Dictionary<string, string> { { "bbox", bbox } });
            SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, _ =>
            {
                var message = new HttpRequestMessage(HttpMethod.Get, Endpoint + bbox);
                message.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                return message;
            }), token).ConfigureAwait(false);
            if (!response.Succeeded) throw new IOException("USGS mineral records: " + response.Failure);
            using (Stream stream = response.OpenRead())
                return Parse(stream);
        }

        public static IReadOnlyList<MineralRecord> Parse(Stream stream)
        {
            XDocument document = XDocument.Load(stream);
            if (document.Root == null || document.Root.Name.LocalName != "FeatureCollection")
                throw new InvalidDataException("USGS mineral records: not a WFS feature collection (" + (document.Root?.Name.LocalName ?? "empty") + ")");
            var records = new List<MineralRecord>();
            foreach (XElement deposit in document.Root.Descendants(Ms + "mrds"))
            {
                string? coordinates = deposit.Element(Ms + "geometry")?.Descendants(Gml + "coordinates").FirstOrDefault()?.Value;
                string[] parts = (coordinates ?? string.Empty).Trim().Split(',');
                if (parts.Length < 2
                    || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)) continue;
                string Text(string name) => (deposit.Element(Ms + name)?.Value ?? string.Empty).Trim();
                string[] codes = Text("code_list").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                records.Add(new MineralRecord(Text("dep_id"), Text("site_name"), Text("dev_stat"), codes, lat, lon, Text("fips_code").Length > 0));
            }
            return records;
        }
    }
}
