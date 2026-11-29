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
using WorldEngine.Core.Vegetation;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Providers.OSM
{
    public sealed class OsmVegetationRequestSlice
    {
        public OsmVegetationRequestSlice(int ordinal, double south, double west, double north, double east, string query, DownloadRequestSpec request)
        { Ordinal = ordinal; South = south; West = west; North = north; East = east; Query = query; Request = request; }
        public int Ordinal { get; }
        public double South { get; }
        public double West { get; }
        public double North { get; }
        public double East { get; }
        public string Query { get; }
        public DownloadRequestSpec Request { get; }
    }

    public sealed class OsmVegetationRequestPlan
    {
        public OsmVegetationRequestPlan(ProviderDescriptor descriptor, MapCoordinateContext context, IReadOnlyList<OsmVegetationRequestSlice> slices, string version, string epoch)
        { Descriptor = descriptor; Context = context; Slices = slices; QueryContractVersion = version; CacheEpoch = epoch; }
        public ProviderDescriptor Descriptor { get; }
        public MapCoordinateContext Context { get; }
        public IReadOnlyList<OsmVegetationRequestSlice> Slices { get; }
        public string QueryContractVersion { get; }
        public string CacheEpoch { get; }
    }

    /// <summary>
    /// OSM vegetation adapter reusing the same installed provider/cache/network
    /// architecture as transport and hydrology. It requests source polygons and
    /// multipolygons only; deterministic scattering remains a later Phase-9 step.
    /// </summary>
    public sealed class OpenStreetMapVegetationProvider : ILandCoverProvider
    {
        public const string DatasetVersion = "osm-api-0.6-live";
        public const string QueryContractVersion = "osm-vegetation-overpass-xml/1";
        public const string DefaultEndpoint = "https://overpass-api.de/api/interpreter";

        public OpenStreetMapVegetationProvider()
        {
            Descriptor = new ProviderDescriptor(
                new ProviderId("openstreetmap-vegetation"),
                new DatasetId("osm-landcover"),
                DatasetVersion,
                new[] { ProviderLayerKind.LandCover, ProviderLayerKind.Vegetation },
                ProviderCoverage.Global,
                null,
                ProviderAuthorityTier.Community,
                0,
                CredentialRequirement.None,
                new RateLimitPolicy(1, TimeSpan.FromSeconds(2), 5, TimeSpan.FromSeconds(180), 256L * 1024L * 1024L),
                new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors"),
                new Dictionary<string, string>
                {
                    { "format", "OSM XML 0.6" },
                    { "vegetationSemantics", "wood,forest,orchard,meadow,grass,grassland,scrub,wetland,farmland,park,multipolygon" },
                    { "credential", "none" },
                    { "queryContract", QueryContractVersion },
                    { "cacheSemantics", "caller-supplied-acquisition-epoch" }
                });
        }

        public ProviderDescriptor Descriptor { get; }

        public OsmVegetationRequestPlan Plan(MapCoordinateContext context, string cacheEpoch, string endpoint = DefaultEndpoint)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (string.IsNullOrWhiteSpace(cacheEpoch) || cacheEpoch.Trim().Length > 128 || cacheEpoch.Any(char.IsControl)) throw new ArgumentException("OSM vegetation cache epoch is invalid.", nameof(cacheEpoch));
            Uri[] endpoints = OverpassEndpointPool.Resolve(endpoint, DefaultEndpoint);
            List<OsmVegetationRequestSlice> slices = new List<OsmVegetationRequestSlice>();
            GeographicEnvelope envelope = context.ProviderQueryEnvelope;
            for (int i = 0; i < envelope.LongitudeIntervals.Count; i++)
            {
                LongitudeInterval lon = envelope.LongitudeIntervals[i];
                string query = BuildQuery(envelope.SouthDegrees, lon.WestDegrees, envelope.NorthDegrees, lon.EastDegrees);
                string stable = "overpass-vegetation-bbox/" + F(envelope.SouthDegrees) + "," + F(lon.WestDegrees) + "," + F(envelope.NorthDegrees) + "," + F(lon.EastDegrees);
                ProviderRequestIdentity identity = new ProviderRequestIdentity(Descriptor, "POST", stable, new Dictionary<string, string>
                {
                    { "format", "osm-xml-0.6" },
                    { "queryContract", QueryContractVersion },
                    { "querySha256", Hash(query) },
                    { "aoiAuthority", "checkpoint-10a-provider-envelope" },
                    { "cacheEpoch", cacheEpoch.Trim() }
                });
                slices.Add(new OsmVegetationRequestSlice(i, envelope.SouthDegrees, lon.WestDegrees, envelope.NorthDegrees, lon.EastDegrees, query, new DownloadRequestSpec(identity, endpoints, server => Http(server, query))));
            }
            return new OsmVegetationRequestPlan(Descriptor, context, slices, QueryContractVersion, cacheEpoch.Trim());
        }

        public string BuildQuery(double south, double west, double north, double east)
        {
            Validate(south, west, north, east);
            string box = "(" + F(south) + "," + F(west) + "," + F(north) + "," + F(east) + ")";
            StringBuilder b = new StringBuilder();
            b.Append("[out:xml][timeout:120];\n(");
            b.Append("\n  way[\"natural\"~\"^(wood|grassland|scrub|wetland)$\"]").Append(box).Append(';');
            b.Append("\n  way[\"landuse\"~\"^(forest|orchard|meadow|grass|farmland)$\"]").Append(box).Append(';');
            b.Append("\n  way[\"leisure\"=\"park\"]").Append(box).Append(';');
            b.Append("\n  rel[\"type\"=\"multipolygon\"][\"natural\"~\"^(wood|grassland|scrub|wetland)$\"]").Append(box).Append(';');
            b.Append("\n  rel[\"type\"=\"multipolygon\"][\"landuse\"~\"^(forest|orchard|meadow|grass|farmland)$\"]").Append(box).Append(';');
            b.Append("\n  rel[\"type\"=\"multipolygon\"][\"leisure\"=\"park\"]").Append(box).Append(';');
            b.Append("\n);\n(._;>;);\nout body;\n");
            return b.ToString();
        }

        private static HttpRequestMessage Http(Uri uri, string query)
        {
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.TryAddWithoutValidation("Accept", "application/xml");
            request.Headers.TryAddWithoutValidation("User-Agent", Networking.ClientIdentity.UserAgent);
            request.Content = new StringContent("data=" + Uri.EscapeDataString(query), Encoding.UTF8, "application/x-www-form-urlencoded");
            return request;
        }

        private static void Validate(double south, double west, double north, double east)
        {
            if (new[] { south, west, north, east }.Any(x => double.IsNaN(x) || double.IsInfinity(x)) || south < -90d || north > 90d || south >= north || west < -180d || east > 180d || west >= east) throw new ArgumentOutOfRangeException(nameof(south));
            if (east - west >= 180d) throw new NotSupportedException("OSM vegetation provider slice must not be near-global.");
        }

        private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string Hash(string value)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
                StringBuilder b = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) b.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
                return b.ToString();
            }
        }
    }

    public sealed class OsmVegetationAcquisitionResult
    {
        public OsmVegetationAcquisitionResult(VegetationModel model, IReadOnlyList<SourceProvenanceRecord> provenance, int hits, int misses, int attempts)
        { Model = model; Provenance = provenance; CacheHits = hits; CacheMisses = misses; TransportAttempts = attempts; }
        public VegetationModel Model { get; }
        public IReadOnlyList<SourceProvenanceRecord> Provenance { get; }
        public int CacheHits { get; }
        public int CacheMisses { get; }
        public int TransportAttempts { get; }
    }

    public sealed class OsmVegetationAcquirer
    {
        private readonly DownloadManager _downloads;
        private readonly OsmXmlVegetationParser _parser;
        public OsmVegetationAcquirer(DownloadManager downloads, OsmXmlVegetationParser? parser = null) { _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads)); _parser = parser ?? new OsmXmlVegetationParser(); }

        public async Task<OsmVegetationAcquisitionResult> AcquireAsync(OsmVegetationRequestPlan plan, CancellationToken token)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            List<VegetationModel> models = new List<VegetationModel>(); List<SourceProvenanceRecord> provenance = new List<SourceProvenanceRecord>(); int hits = 0, misses = 0, attempts = 0;
            foreach (OsmVegetationRequestSlice slice in plan.Slices)
            {
                token.ThrowIfCancellationRequested();
                AcquisitionResult result = await _downloads.AcquireAsync(slice.Request, token).ConfigureAwait(false);
                attempts += result.TransportAttempts;
                if (!result.Success || result.CacheEntry == null) throw new InvalidOperationException("OpenStreetMap vegetation acquisition failed for slice " + slice.Ordinal.ToString(CultureInfo.InvariantCulture) + ": " + (result.Failure?.Diagnostic ?? "unknown failure"));
                if (result.FromCache) hits++; else misses++;
                using (FileStream fs = new FileStream(result.CacheEntry.BlobPath, FileMode.Open, FileAccess.Read, FileShare.Read)) models.Add(_parser.Parse(fs, plan.Context, token));
                provenance.Add(result.ToProvenanceRecord(plan.QueryContractVersion + ";cacheEpoch=" + plan.CacheEpoch));
            }
            return new OsmVegetationAcquisitionResult(VegetationModel.Merge(plan.Context, models), provenance.OrderBy(x => x.StableResourceIdentity, StringComparer.Ordinal).ToArray(), hits, misses, attempts);
        }
    }
}
