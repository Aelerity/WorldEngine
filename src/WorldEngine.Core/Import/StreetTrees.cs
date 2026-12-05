using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The street trees OpenStreetMap maps: single trees (natural=tree) and tree rows
    /// (natural=tree_row), in CS2 metres. A kerb gets the game's street trees only where these
    /// stand along it (ticket #74): tree cover from above cannot tell street trees from garden trees.
    /// </summary>
    public sealed class StreetTrees
    {
        /// <summary>A mapped tree counts for a point of the kerb within this many metres of it.</summary>
        public const double ReachMetres = 8d;

        /// <summary>A kerb (or median) gets trees when at least this share of its sample points has a mapped tree within reach.</summary>
        public const double Share = 0.5d;

        /// <summary>The kerb is sampled about this far apart (CS2 metres).</summary>
        public const double SampleMetres = 8d;

        /// <summary>A tree row counts as one tree every this many metres along it.</summary>
        private const double RowSpacingMetres = 4d;

        private const double Cell = 16d;
        private readonly Dictionary<(int, int), List<RoadPoint>> _grid = new Dictionary<(int, int), List<RoadPoint>>();

        public StreetTrees(IEnumerable<RoadPoint> trees, IEnumerable<IReadOnlyList<RoadPoint>> rows)
        {
            if (trees == null) throw new ArgumentNullException(nameof(trees));
            if (rows == null) throw new ArgumentNullException(nameof(rows));
            foreach (RoadPoint t in trees) { Add(t); Trees++; }
            foreach (IReadOnlyList<RoadPoint> row in rows)
            {
                Rows++;
                for (int i = 0; i + 1 < row.Count; i++)
                {
                    double length = Distance(row[i], row[i + 1]);
                    int n = Math.Max(1, (int)Math.Ceiling(length / RowSpacingMetres));
                    for (int k = 0; k < n; k++)
                        Add(new RoadPoint(row[i].X + (row[i + 1].X - row[i].X) * k / n, row[i].Z + (row[i + 1].Z - row[i].Z) * k / n));
                }
                if (row.Count > 0) Add(row[row.Count - 1]);
            }
        }

        /// <summary>Mapped single trees.</summary>
        public int Trees { get; }

        /// <summary>Mapped tree rows.</summary>
        public int Rows { get; }

        /// <summary>
        /// Whether mapped trees line the kerb at <paramref name="offset"/> metres from the piece's
        /// centre line (right of its direction positive): at least <see cref="Share"/> of the kerb's
        /// sample points have a mapped tree on that side of the road within <see cref="ReachMetres"/>,
        /// from at least two trees.
        /// </summary>
        public bool AlongKerb(RoadSubmission piece, double offset) => Lined(piece, offset, ReachMetres, Math.Sign(offset));

        /// <summary>
        /// Whether mapped trees stand down the middle of a road <paramref name="halfWidth"/> metres
        /// either side of its centre line: within half the half-width (at most <see cref="ReachMetres"/>)
        /// of the centre line along at least <see cref="Share"/> of it.
        /// </summary>
        public bool AlongMedian(RoadSubmission piece, double halfWidth) => Lined(piece, 0d, Math.Min(ReachMetres, halfWidth / 2d), 0);

        private bool Lined(RoadSubmission s, double offset, double reach, int side)
        {
            if (s == null) throw new ArgumentNullException(nameof(s));
            if (_grid.Count == 0 || reach <= 0) return false;
            double hull = Distance(s.Start, s.Control1) + Distance(s.Control1, s.Control2) + Distance(s.Control2, s.End);
            int n = Math.Max(3, (int)Math.Ceiling(hull / SampleMetres));
            int hits = 0;
            var seen = new HashSet<RoadPoint>();
            for (int i = 0; i < n; i++)
            {
                double t = (i + 0.5) / n;
                RoadPoint p = RoadUpgradesLayer.At(s, t), d = RoadUpgradesLayer.Tangent(s, t);
                // Right of a direction (dx, dz) in x-east z-north coordinates is (dz, -dx).
                var q = new RoadPoint(p.X + d.Z * offset, p.Z - d.X * offset);
                bool hit = false;
                foreach (RoadPoint tree in Near(q, reach))
                {
                    if (side != 0 && Math.Sign((tree.X - p.X) * d.Z - (tree.Z - p.Z) * d.X) != side) continue;
                    hit = true;
                    seen.Add(tree);
                }
                if (hit) hits++;
            }
            return seen.Count >= 2 && hits >= Share * n;
        }

        private IEnumerable<RoadPoint> Near(RoadPoint q, double reach)
        {
            int x0 = (int)Math.Floor((q.X - reach) / Cell), x1 = (int)Math.Floor((q.X + reach) / Cell);
            int z0 = (int)Math.Floor((q.Z - reach) / Cell), z1 = (int)Math.Floor((q.Z + reach) / Cell);
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                    if (_grid.TryGetValue((x, z), out List<RoadPoint>? list))
                        foreach (RoadPoint t in list)
                            if (Distance(t, q) <= reach) yield return t;
        }

        private void Add(RoadPoint p)
        {
            var key = ((int)Math.Floor(p.X / Cell), (int)Math.Floor(p.Z / Cell));
            if (!_grid.TryGetValue(key, out List<RoadPoint>? list)) _grid.Add(key, list = new List<RoadPoint>());
            list.Add(p);
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        // ---- The OpenStreetMap download --------------------------------------------------------

        private const string QueryContractVersion = "osm-street-trees-overpass-xml/1";
        private const string CacheEpoch = "worldengine-street-trees/1";

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("openstreetmap"), new DatasetId("osm-street-trees"), OpenStreetMapTransportProvider.DatasetVersion,
            new[] { ProviderLayerKind.Vegetation }, ProviderCoverage.Global, null, ProviderAuthorityTier.Community, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 3, TimeSpan.FromSeconds(120), 64L * 1024L * 1024L),
            new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors"),
            new Dictionary<string, string> { { "format", "OSM XML 0.6" }, { "semantics", "natural=tree,natural=tree_row" }, { "queryContract", QueryContractVersion } });

        /// <summary>The mapped trees over the map from OpenStreetMap (Overpass); throws when the download fails.</summary>
        internal static async Task<StreetTrees> DownloadAsync(MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            Uri[] endpoints = OverpassEndpointPool.Resolve(OpenStreetMapTransportProvider.DefaultEndpoint, OpenStreetMapTransportProvider.DefaultEndpoint);
            GeographicEnvelope envelope = context.ProviderQueryEnvelope;
            var trees = new List<RoadPoint>();
            var rows = new List<IReadOnlyList<RoadPoint>>();
            RoadPoint Project(double lat, double lon)
            {
                Cs2HorizontalCoordinate c = context.RealToCS2(new Wgs84Coordinate(lat, lon));
                return new RoadPoint(c.X, c.Z);
            }
            foreach (LongitudeInterval interval in envelope.LongitudeIntervals)
            {
                string bbox = F(envelope.SouthDegrees) + "," + F(interval.WestDegrees) + "," + F(envelope.NorthDegrees) + "," + F(interval.EastDegrees);
                string query = "[out:xml][timeout:90];\n(\n  node[\"natural\"=\"tree\"](" + bbox + ");\n  way[\"natural\"=\"tree_row\"](" + bbox + ");\n);\n(._;>;);\nout body;\n";
                var identity = new ProviderRequestIdentity(Descriptor, "POST", "overpass-bbox/" + bbox, new Dictionary<string, string>
                {
                    { "format", "osm-xml-0.6" }, { "queryContract", QueryContractVersion }, { "querySha256", Sha256(query) }, { "cacheEpoch", CacheEpoch }
                });
                SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, endpoints, server => Post(server, query)), token).ConfigureAwait(false);
                if (!response.Succeeded) throw new IOException(response.Failure);
                using (Stream stream = response.OpenRead()) Read(stream, Project, trees, rows, token);
            }
            return new StreetTrees(trees, rows);
        }

        /// <summary>Reads the trees and tree rows of an OpenStreetMap XML answer.</summary>
        internal static void Read(Stream stream, Func<double, double, RoadPoint> project, List<RoadPoint> trees, List<IReadOnlyList<RoadPoint>> rows, CancellationToken token)
        {
            var nodes = new Dictionary<long, RoadPoint>();
            var treeIds = new List<long>();
            var rowRefs = new List<List<long>>();
            using (XmlReader x = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
            {
                long node = 0;
                List<long>? way = null;
                bool inNode = false, inWay = false;
                while (x.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (x.NodeType == XmlNodeType.EndElement)
                    {
                        if (x.Name == "node") inNode = false;
                        else if (x.Name == "way") { inWay = false; way = null; }
                        continue;
                    }
                    if (x.NodeType != XmlNodeType.Element) continue;
                    switch (x.Name)
                    {
                        case "node":
                            node = long.Parse(x.GetAttribute("id"), CultureInfo.InvariantCulture);
                            nodes[node] = project(double.Parse(x.GetAttribute("lat"), CultureInfo.InvariantCulture), double.Parse(x.GetAttribute("lon"), CultureInfo.InvariantCulture));
                            inNode = !x.IsEmptyElement;
                            break;
                        case "way":
                            way = new List<long>();
                            inWay = !x.IsEmptyElement;
                            break;
                        case "nd":
                            if (inWay && way != null) way.Add(long.Parse(x.GetAttribute("ref"), CultureInfo.InvariantCulture));
                            break;
                        case "tag":
                            if (x.GetAttribute("k") != "natural") break;
                            string v = x.GetAttribute("v");
                            if (inNode && v == "tree") treeIds.Add(node);
                            else if (inWay && way != null && v == "tree_row") rowRefs.Add(way);
                            break;
                    }
                }
            }
            foreach (long id in treeIds) trees.Add(nodes[id]);
            foreach (List<long> refs in rowRefs)
            {
                RoadPoint[] row = refs.Where(nodes.ContainsKey).Select(r => nodes[r]).ToArray();
                if (row.Length > 0) rows.Add(row);
            }
        }

        internal static HttpRequestMessage Post(Uri endpoint, string query)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.TryAddWithoutValidation("Accept", "application/xml");
            request.Headers.TryAddWithoutValidation("User-Agent", Providers.Networking.ClientIdentity.UserAgent);
            request.Content = new StringContent("data=" + Uri.EscapeDataString(query), Encoding.UTF8, "application/x-www-form-urlencoded");
            return request;
        }

        internal static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        internal static string Sha256(string text)
        {
            using (SHA256 sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
        }
    }
}
