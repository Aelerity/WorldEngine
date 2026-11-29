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
using WorldEngine.Core.Hydrology;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Providers.OSM
{
    public sealed class OsmHydrologyRequestSlice { public OsmHydrologyRequestSlice(int ordinal,double south,double west,double north,double east,string query,DownloadRequestSpec request){Ordinal=ordinal;South=south;West=west;North=north;East=east;Query=query;Request=request;}public int Ordinal{get;}public double South{get;}public double West{get;}public double North{get;}public double East{get;}public string Query{get;}public DownloadRequestSpec Request{get;} }
    public sealed class OsmHydrologyRequestPlan { public OsmHydrologyRequestPlan(ProviderDescriptor descriptor,MapCoordinateContext context,IReadOnlyList<OsmHydrologyRequestSlice>slices,string version,string epoch){Descriptor=descriptor;Context=context;Slices=slices;QueryContractVersion=version;CacheEpoch=epoch;}public ProviderDescriptor Descriptor{get;}public MapCoordinateContext Context{get;}public IReadOnlyList<OsmHydrologyRequestSlice> Slices{get;}public string QueryContractVersion{get;}public string CacheEpoch{get;} }

    public sealed class OpenStreetMapHydrologyProvider:IHydrographyProvider
    {
        public const string DatasetVersion="osm-api-0.6-live"; public const string QueryContractVersion="osm-hydrology-overpass-xml/1"; public const string DefaultEndpoint="https://overpass-api.de/api/interpreter";
        public OpenStreetMapHydrologyProvider(){Descriptor=new ProviderDescriptor(new ProviderId("openstreetmap-hydrology"),new DatasetId("osm-hydrology"),DatasetVersion,new[]{ProviderLayerKind.Hydrography},ProviderCoverage.Global,null,ProviderAuthorityTier.Community,0,CredentialRequirement.None,new RateLimitPolicy(1, TimeSpan.FromSeconds(2), 5, TimeSpan.FromSeconds(180), 256L * 1024L * 1024L),new LicenseDescriptor("ODbL-1.0",LicenseClass.ShareAlike,"https://www.openstreetmap.org/copyright","© OpenStreetMap contributors"),new Dictionary<string,string>{{"format","OSM XML 0.6"},{"hydrologySemantics","water,waterway,coastline,multipolygon"},{"credential","none"},{"queryContract",QueryContractVersion},{"cacheSemantics","caller-supplied-acquisition-epoch"}});}
        public ProviderDescriptor Descriptor{get;}
        public OsmHydrologyRequestPlan Plan(MapCoordinateContext context,string cacheEpoch,string endpoint=DefaultEndpoint){if(context==null)throw new ArgumentNullException(nameof(context));if(string.IsNullOrWhiteSpace(cacheEpoch)||cacheEpoch.Trim().Length>128||cacheEpoch.Any(char.IsControl))throw new ArgumentException("OSM hydrology cache epoch is invalid.",nameof(cacheEpoch));Uri[] endpoints=OverpassEndpointPool.Resolve(endpoint,DefaultEndpoint);List<OsmHydrologyRequestSlice>slices=new List<OsmHydrologyRequestSlice>();GeographicEnvelope env=context.ProviderQueryEnvelope;for(int i=0;i<env.LongitudeIntervals.Count;i++){LongitudeInterval lon=env.LongitudeIntervals[i];string q=BuildQuery(env.SouthDegrees,lon.WestDegrees,env.NorthDegrees,lon.EastDegrees);string stable="overpass-hydrology-bbox/"+F(env.SouthDegrees)+","+F(lon.WestDegrees)+","+F(env.NorthDegrees)+","+F(lon.EastDegrees);ProviderRequestIdentity identity=new ProviderRequestIdentity(Descriptor,"POST",stable,new Dictionary<string,string>{{"format","osm-xml-0.6"},{"queryContract",QueryContractVersion},{"querySha256",Hash(q)},{"aoiAuthority","checkpoint-10a-provider-envelope"},{"cacheEpoch",cacheEpoch.Trim()}});slices.Add(new OsmHydrologyRequestSlice(i,env.SouthDegrees,lon.WestDegrees,env.NorthDegrees,lon.EastDegrees,q,new DownloadRequestSpec(identity,endpoints,server=>Http(server,q))));}return new OsmHydrologyRequestPlan(Descriptor,context,slices,QueryContractVersion,cacheEpoch.Trim());}
        public string BuildQuery(double south,double west,double north,double east){Validate(south,west,north,east);string box="("+F(south)+","+F(west)+","+F(north)+","+F(east)+")";StringBuilder b=new StringBuilder();b.Append("[out:xml][timeout:120];\n(");b.Append("\n  way[\"natural\"=\"water\"]").Append(box).Append(';');b.Append("\n  way[\"natural\"=\"coastline\"]").Append(box).Append(';');b.Append("\n  way[\"water\"]").Append(box).Append(';');b.Append("\n  way[\"landuse\"=\"reservoir\"]").Append(box).Append(';');b.Append("\n  way[\"waterway\"~\"^(river|stream|canal|riverbank)$\"]").Append(box).Append(';');b.Append("\n  rel[\"type\"=\"multipolygon\"][\"natural\"=\"water\"]").Append(box).Append(';');b.Append("\n  rel[\"type\"=\"multipolygon\"][\"water\"]").Append(box).Append(';');b.Append("\n  rel[\"type\"=\"multipolygon\"][\"landuse\"=\"reservoir\"]").Append(box).Append(';');b.Append("\n  rel[\"type\"=\"multipolygon\"][\"waterway\"=\"riverbank\"]").Append(box).Append(';');b.Append("\n);\n(._;>;);\nout body;\n");return b.ToString();}
        private static HttpRequestMessage Http(Uri uri,string q){HttpRequestMessage r=new HttpRequestMessage(HttpMethod.Post,uri);r.Headers.TryAddWithoutValidation("Accept","application/xml");r.Headers.TryAddWithoutValidation("User-Agent",Networking.ClientIdentity.UserAgent);r.Content=new StringContent("data="+Uri.EscapeDataString(q),Encoding.UTF8,"application/x-www-form-urlencoded");return r;}
        private static void Validate(double s,double w,double n,double e){if(new[]{s,w,n,e}.Any(x=>double.IsNaN(x)||double.IsInfinity(x))||s< -90||n>90||s>=n||w< -180||e>180||w>=e)throw new ArgumentOutOfRangeException(nameof(s));if(e-w>=180)throw new NotSupportedException("OSM hydrology provider slice must not be near-global.");}
        private static string F(double v)=>v.ToString("R",CultureInfo.InvariantCulture);private static string Hash(string s){using(SHA256 h=SHA256.Create()){byte[] x=h.ComputeHash(Encoding.UTF8.GetBytes(s));StringBuilder b=new StringBuilder(64);foreach(byte c in x)b.Append(c.ToString("X2",CultureInfo.InvariantCulture));return b.ToString();}}
    }

    public sealed class OsmHydrologyAcquisitionResult { public OsmHydrologyAcquisitionResult(HydrologyModel model,IReadOnlyList<SourceProvenanceRecord> provenance,int hits,int misses,int attempts){Model=model;Provenance=provenance;CacheHits=hits;CacheMisses=misses;TransportAttempts=attempts;}public HydrologyModel Model{get;}public IReadOnlyList<SourceProvenanceRecord> Provenance{get;}public int CacheHits{get;}public int CacheMisses{get;}public int TransportAttempts{get;} }
    public sealed class OsmHydrologyAcquirer
    {
        private readonly DownloadManager _downloads;private readonly OsmXmlHydrologyParser _parser;public OsmHydrologyAcquirer(DownloadManager downloads,OsmXmlHydrologyParser? parser=null){_downloads=downloads??throw new ArgumentNullException(nameof(downloads));_parser=parser??new OsmXmlHydrologyParser();}
        public async Task<OsmHydrologyAcquisitionResult> AcquireAsync(OsmHydrologyRequestPlan plan,CancellationToken token){if(plan==null)throw new ArgumentNullException(nameof(plan));List<HydrologyModel> models=new List<HydrologyModel>();List<SourceProvenanceRecord> provenance=new List<SourceProvenanceRecord>();int hits=0,misses=0,attempts=0;foreach(OsmHydrologyRequestSlice slice in plan.Slices){token.ThrowIfCancellationRequested();AcquisitionResult r=await _downloads.AcquireAsync(slice.Request,token).ConfigureAwait(false);attempts+=r.TransportAttempts;if(!r.Success||r.CacheEntry==null)throw new InvalidOperationException("OpenStreetMap hydrology acquisition failed for slice "+slice.Ordinal.ToString(CultureInfo.InvariantCulture)+": "+(r.Failure?.Diagnostic??"unknown failure"));if(r.FromCache)hits++;else misses++;using(FileStream fs=new FileStream(r.CacheEntry.BlobPath,FileMode.Open,FileAccess.Read,FileShare.Read))models.Add(_parser.Parse(fs,plan.Context,token));provenance.Add(r.ToProvenanceRecord(plan.QueryContractVersion+";cacheEpoch="+plan.CacheEpoch));}return new OsmHydrologyAcquisitionResult(HydrologyModel.Merge(plan.Context,models),provenance.OrderBy(x=>x.StableResourceIdentity,StringComparer.Ordinal).ToArray(),hits,misses,attempts);}
    }
}
