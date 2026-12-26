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
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Providers.OSM
{
    public sealed class OsmTransportRequestSlice
    {
        public OsmTransportRequestSlice(int index, double south, double west, double north, double east, string query, DownloadRequestSpec request)
        {
            Index = index;
            SouthDegrees = south;
            WestDegrees = west;
            NorthDegrees = north;
            EastDegrees = east;
            Query = query ?? throw new ArgumentNullException(nameof(query));
            Request = request ?? throw new ArgumentNullException(nameof(request));
        }

        public int Index { get; }
        public double SouthDegrees { get; }
        public double WestDegrees { get; }
        public double NorthDegrees { get; }
        public double EastDegrees { get; }
        public string Query { get; }
        public DownloadRequestSpec Request { get; }
        public double LongitudeSpanDegrees => EastDegrees - WestDegrees;
    }

    public sealed class OsmTransportRequestPlan
    {
        public OsmTransportRequestPlan(ProviderDescriptor descriptor, IReadOnlyList<OsmTransportRequestSlice> slices, string queryContractVersion, string cacheEpoch)
        {
            Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
            Slices = slices ?? throw new ArgumentNullException(nameof(slices));
            QueryContractVersion = queryContractVersion ?? throw new ArgumentNullException(nameof(queryContractVersion));
            if (string.IsNullOrWhiteSpace(cacheEpoch)) throw new ArgumentException("OSM cache epoch is required.", nameof(cacheEpoch));
            CacheEpoch = cacheEpoch.Trim();
        }

        public ProviderDescriptor Descriptor { get; }
        public IReadOnlyList<OsmTransportRequestSlice> Slices { get; }
        public string QueryContractVersion { get; }
        public string CacheEpoch { get; }
    }

    /// <summary>
    /// OpenStreetMap transport acquisition through Overpass XML. This class only
    /// plans raw provider requests; it never creates CS2 entities or projects the
    /// source geometry into a second transport-specific coordinate system.
    /// </summary>
    public sealed class OpenStreetMapTransportProvider
    {
        public const string DatasetVersion = "osm-api-0.6-live";
        public const string QueryContractVersion = "osm-transport-overpass-xml/3";
        public const string DefaultEndpoint = "https://overpass-api.de/api/interpreter";

        public OpenStreetMapTransportProvider()
        {
            Descriptor = new ProviderDescriptor(
                new ProviderId("openstreetmap"),
                new DatasetId("osm-transport"),
                DatasetVersion,
                new[] { ProviderLayerKind.Transportation },
                ProviderCoverage.Global,
                null,
                ProviderAuthorityTier.Community,
                0,
                CredentialRequirement.None,
                new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 3, TimeSpan.FromSeconds(180), 256L * 1024L * 1024L),
                new LicenseDescriptor(
                    "ODbL-1.0",
                    LicenseClass.ShareAlike,
                    "https://www.openstreetmap.org/copyright",
                    "© OpenStreetMap contributors"),
                new Dictionary<string, string>
                {
                    { "format", "OSM XML 0.6" },
                    { "transportSemantics", "highway,railway,path,cycleway,relations" },
                    { "relations", "restriction,route,route_master,public_transport" },
                    { "credential", "none" },
                    { "queryContract", QueryContractVersion },
                    { "cacheSemantics", "caller-supplied-acquisition-epoch" }
                });
        }

        public ProviderDescriptor Descriptor { get; }

        public OsmTransportRequestPlan Plan(MapCoordinateContext context, string cacheEpoch, string endpoint = DefaultEndpoint) =>
            Plan(context, cacheEpoch, endpoint, 1, null);

        // Split the provider envelope, never the ways. Overpass returns complete ways
        // and restriction members, including nodes outside each box.
        internal OsmTransportRequestPlan Plan(MapCoordinateContext context, string cacheEpoch, string endpoint, int divisions, string? highways)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (string.IsNullOrWhiteSpace(cacheEpoch)) throw new ArgumentException("OSM cache epoch is required so live OSM data cannot be cached indefinitely under one semantic request identity.", nameof(cacheEpoch));
            string canonicalEpoch = cacheEpoch.Trim();
            if (canonicalEpoch.Length > 128 || canonicalEpoch.Any(c => char.IsControl(c))) throw new ArgumentException("OSM cache epoch is invalid.", nameof(cacheEpoch));
            if (string.IsNullOrWhiteSpace(endpoint)) throw new ArgumentException("Overpass endpoint is required.", nameof(endpoint));
            Uri[] endpointUris = OverpassEndpointPool.Resolve(endpoint, DefaultEndpoint);
            if (!Descriptor.Coverage.Covers(context.AreaOfInterest)) throw new InvalidOperationException("OpenStreetMap coverage does not include the requested AOI.");

            if (divisions < 1 || divisions > 4) throw new ArgumentOutOfRangeException(nameof(divisions));
            GeographicEnvelope envelope = context.ProviderQueryEnvelope;
            var slices = new List<OsmTransportRequestSlice>();
            // Use exactly the same coordinate on both sides of a seam. Preserve the
            // original outer bounds even when subtraction and addition round differently.
            double Edge(double low, double high, int i) => i == divisions ? high : low + (high - low) * i / divisions;
            foreach (LongitudeInterval interval in envelope.LongitudeIntervals)
            for (int row = 0; row < divisions; row++)
            for (int column = 0; column < divisions; column++)
            {
                double south = Edge(envelope.SouthDegrees, envelope.NorthDegrees, row);
                double north = Edge(envelope.SouthDegrees, envelope.NorthDegrees, row + 1);
                double west = Edge(interval.WestDegrees, interval.EastDegrees, column);
                double east = Edge(interval.WestDegrees, interval.EastDegrees, column + 1);
                string query = BuildQuery(south, west, north, east, highways);
                string queryHash = Sha256(query);
                // SameAreaCache can reuse an entire containing bbox, even across
                // query versions. Sections must be exact, and never stand in for a full query.
                string prefix = highways != null ? "overpass-main-section/" : divisions > 1 ? "overpass-section/" : "overpass-bbox/";
                string stableResource = prefix + F(south) + "," + F(west) + "," + F(north) + "," + F(east);
                ProviderRequestIdentity identity = new ProviderRequestIdentity(
                    Descriptor,
                    "POST",
                    stableResource,
                    new Dictionary<string, string>
                    {
                        { "format", "osm-xml-0.6" },
                        { "queryContract", QueryContractVersion },
                        { "cacheSemantics", "caller-supplied-acquisition-epoch" },
                        { "querySha256", queryHash },
                        { "aoiAuthority", "checkpoint-10a-provider-envelope" },
                        { "cacheEpoch", canonicalEpoch }
                    });
                DownloadRequestSpec request = new DownloadRequestSpec(identity, endpointUris, server => BuildHttpRequest(server, query));
                slices.Add(new OsmTransportRequestSlice(slices.Count, south, west, north, east, query, request));
            }
            return new OsmTransportRequestPlan(Descriptor, slices, QueryContractVersion, canonicalEpoch);
        }

        public string BuildQuery(double south, double west, double north, double east) =>
            BuildQuery(south, west, north, east, null);

        private static string BuildQuery(double south, double west, double north, double east, string? highways)
        {
            ValidateBbox(south, west, north, east);
            string bbox = "(" + F(south) + "," + F(west) + "," + F(north) + "," + F(east) + ")";
            StringBuilder b = new StringBuilder(768);
            b.Append("[out:xml][timeout:120];\n(");
            if (highways == null)
            {
                b.Append("\n  way[\"highway\"]").Append(bbox).Append(';');
                b.Append("\n  way[\"railway\"]").Append(bbox).Append(';');
                b.Append("\n  way[\"route\"=\"ferry\"]").Append(bbox).Append(';');
            }
            else b.Append("\n  way[\"highway\"~\"^(").Append(highways).Append(")$\"]").Append(bbox).Append(';');
            b.Append("\n)->.transportWays;\n(");
            b.Append("\n  rel(bw.transportWays)[\"type\"=\"restriction\"];");
            b.Append("\n)->.restrictionRelations;\n(");
            b.Append("\n  rel(bw.transportWays)[\"type\"=\"route\"];");
            b.Append("\n  rel(bw.transportWays)[\"type\"=\"public_transport\"];");
            b.Append("\n)->.directTransportRelations;\n");
            b.Append("rel(br.directTransportRelations)[\"type\"=\"route_master\"]->.routeMasters;\n");
            b.Append("(.restrictionRelations;.directTransportRelations;.routeMasters;)->.transportRelations;\n");
            // Restriction relations are small and topology-critical, so acquire
            // their complete member geometry. Route relations retain membership
            // metadata only: recursively expanding them could pull remote geometry
            // across a country or continent.
            b.Append("(.transportWays;.transportWays >;.restrictionRelations >;.transportRelations;);\nout body;\n");
            return b.ToString();
        }

        private static HttpRequestMessage BuildHttpRequest(Uri endpoint, string query)
        {
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.TryAddWithoutValidation("Accept", "application/xml");
            request.Headers.TryAddWithoutValidation("User-Agent", Networking.ClientIdentity.UserAgent);
            request.Content = new StringContent("data=" + Uri.EscapeDataString(query), Encoding.UTF8, "application/x-www-form-urlencoded");
            return request;
        }

        private static void ValidateBbox(double south, double west, double north, double east)
        {
            if (!Finite(south) || !Finite(west) || !Finite(north) || !Finite(east)) throw new ArgumentOutOfRangeException(nameof(south), "OSM query bounds must be finite.");
            if (south < -90d || north > 90d || south >= north) throw new ArgumentOutOfRangeException(nameof(south), "OSM query latitude bounds are invalid.");
            if (west < -180d || east > 180d || west >= east) throw new ArgumentOutOfRangeException(nameof(west), "OSM query longitude bounds are invalid.");
            if (east - west >= 180d) throw new NotSupportedException("OSM provider slices must not become near-global longitude requests.");
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string Sha256(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                StringBuilder b = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) b.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
                return b.ToString();
            }
        }
    }

    public sealed class OsmTransportAcquisitionResult
    {
        public OsmTransportAcquisitionResult(TransportDataset dataset, IReadOnlyList<SourceProvenanceRecord> provenance, int cacheHits, int cacheMisses, int transportAttempts)
        {
            Dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
            Provenance = provenance ?? throw new ArgumentNullException(nameof(provenance));
            CacheHits = cacheHits;
            CacheMisses = cacheMisses;
            TransportAttempts = transportAttempts;
        }

        public TransportDataset Dataset { get; }
        public IReadOnlyList<SourceProvenanceRecord> Provenance { get; }
        public int CacheHits { get; }
        public int CacheMisses { get; }
        public int TransportAttempts { get; }
    }

    public sealed class OsmTransportAcquisitionException : InvalidOperationException
    {
        public OsmTransportAcquisitionException(string message) : base(message) { }
    }

    public sealed class OsmTransportAcquirer
    {
        private readonly DownloadManager _downloads;
        private readonly OsmXmlTransportParser _parser;

        public OsmTransportAcquirer(DownloadManager downloads, OsmXmlTransportParser? parser = null)
        {
            _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
            _parser = parser ?? new OsmXmlTransportParser();
        }

        public async Task<OsmTransportAcquisitionResult> AcquireAsync(OsmTransportRequestPlan plan, CancellationToken cancellationToken)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            List<TransportDataset> datasets = new List<TransportDataset>(plan.Slices.Count);
            List<SourceProvenanceRecord> provenance = new List<SourceProvenanceRecord>(plan.Slices.Count);
            int cacheHits = 0;
            int cacheMisses = 0;
            int transportAttempts = 0;

            for (int i = 0; i < plan.Slices.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AcquisitionResult result = await _downloads.AcquireAsync(plan.Slices[i].Request, cancellationToken).ConfigureAwait(false);
                transportAttempts += result.TransportAttempts;
                if (!result.Success || result.CacheEntry == null)
                {
                    string failure = result.Failure == null ? "unknown acquisition failure" : result.Failure.Kind + ": " + result.Failure.Diagnostic;
                    throw new OsmTransportAcquisitionException("OpenStreetMap transport acquisition failed for slice " + i.ToString(CultureInfo.InvariantCulture) + ": " + failure);
                }
                if (result.FromCache) cacheHits++; else cacheMisses++;
                using (FileStream stream = new FileStream(result.CacheEntry.BlobPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    datasets.Add(_parser.Parse(stream, cancellationToken));
                provenance.Add(result.ToProvenanceRecord(plan.QueryContractVersion + ";cacheEpoch=" + plan.CacheEpoch));
            }

            return new OsmTransportAcquisitionResult(
                TransportDataset.Merge(datasets),
                provenance.OrderBy(x => x.StableResourceIdentity, StringComparer.Ordinal).ToArray(),
                cacheHits,
                cacheMisses,
                transportAttempts);
        }
    }
}
