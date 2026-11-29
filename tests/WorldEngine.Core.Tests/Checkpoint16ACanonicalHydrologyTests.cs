using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Hydrology;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Caching;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Health;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Providers.Registry;

namespace WorldEngine.Core.Tests
{
internal static class Checkpoint16ACanonicalHydrologyTests
{
    private static int _passed,_total; private static readonly DateTimeOffset FixedCreated=new DateTimeOffset(2026,8,17,13,30,0,TimeSpan.Zero);
    public static int Run(){CanonicalModel();SourceSemantics();Multipolygons();LinearTopology();BoundaryAndCoastline();ProviderPlanning();Scope();Console.WriteLine("Checkpoint 16A canonical hydrology tests: PASS ("+_passed+"/"+_total+")");return _total;}

    private static void CanonicalModel()
    {
        Array classes=Enum.GetValues(typeof(HydrologyFeatureClass));
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.Ocean),"16A canonical model represents Ocean");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.Lake),"16A canonical model represents Lake");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.Reservoir),"16A canonical model represents Reservoir");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.River),"16A canonical model represents River");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.Stream),"16A canonical model represents Stream");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.Canal),"16A canonical model represents Canal");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.Coastline),"16A canonical model represents Coastline");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.RiverBoundaryInflow)&&classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.RiverBoundaryOutflow),"16A canonical model reserves explicit river boundary roles");
        C(classes.Cast<HydrologyFeatureClass>().Contains(HydrologyFeatureClass.SeaBoundary),"16A canonical model reserves SeaBoundary");
        HydrologyModel m=Parse(SemanticXml(false),Context());
        C(m.CoordinateContextFingerprint.Length==64&&m.CanonicalFingerprint.Length==64,"16A canonical context/model identities are SHA-256");
        C(m.Features.All(x=>x.FlowDirection==HydrologyFlowDirection.Unresolved),"16A source ingestion retains physical flow direction as UNRESOLVED");
        C(!m.ToCanonicalMetadata().Contains("Entity.Index",StringComparison.Ordinal)&&!m.ToCanonicalMetadata().Contains("WaterSourceData",StringComparison.Ordinal),"16A canonical identity contains no runtime ECS/water-source authority");
        C(m.Features.All(f=>f.Tag("water_level")==null&&f.Tag("worldengine:discharge")==null),"16A canonical model fabricates no level/depth/discharge fields");
        var old=CultureInfo.CurrentCulture;try{CultureInfo.CurrentCulture=new CultureInfo("de-DE");string a=Parse(SemanticXml(false),Context()).CanonicalFingerprint;CultureInfo.CurrentCulture=new CultureInfo("tr-TR");string b=Parse(SemanticXml(false),Context()).CanonicalFingerprint;C(a==b,"16A canonical hydrology identity is culture independent");}finally{CultureInfo.CurrentCulture=old;}
    }


    private static void SourceSemantics()
    {
        HydrologyModel m=Parse(SemanticXml(false),Context());
        C(m.Features.Any(x=>x.FeatureClass==HydrologyFeatureClass.River),"16A OSM waterway=river parses to River");
        C(m.Features.Any(x=>x.FeatureClass==HydrologyFeatureClass.Stream),"16A OSM waterway=stream parses to Stream");
        C(m.Features.Any(x=>x.FeatureClass==HydrologyFeatureClass.Canal),"16A OSM waterway=canal parses to Canal");
        C(m.Features.Any(x=>x.FeatureClass==HydrologyFeatureClass.Lake),"16A OSM natural=water water=lake parses to Lake");
        C(m.Features.Any(x=>x.FeatureClass==HydrologyFeatureClass.Reservoir),"16A OSM reservoir semantics parse to Reservoir");
        C(m.Features.Any(x=>x.FeatureClass==HydrologyFeatureClass.Coastline),"16A OSM natural=coastline parses to Coastline");
        HydrologyFeature river=m.Features.Single(x=>x.FeatureClass==HydrologyFeatureClass.River&&x.Tag("name")=="River Alpha");
        C(river.Ref=="R-1"&&river.Tag("intermittent")=="yes"&&river.Tag("tidal")=="no"&&river.Tag("covered")=="no"&&river.Tag("layer")=="0","16A source name/ref/intermittent/tidal/covered/layer metadata retained losslessly");
        C(m.Dispositions.Any(x=>x.ElementType==HydrologySourceElementType.Way&&x.SourceId==199&&x.Disposition==HydrologySourceDispositionKind.SkippedByPolicy),"16A unrelated OSM way is explicitly skipped/accounted");
        HydrologyModel reordered=Parse(SemanticXml(true),Context());
        C(m.CanonicalFingerprint==reordered.CanonicalFingerprint,"16A semantically irrelevant OSM record ordering canonicalizes identically");
        C(m.Features.Select(x=>x.StableId).SequenceEqual(m.Features.Select(x=>x.StableId).OrderBy(x=>x,StringComparer.Ordinal)),"16A canonical feature ordering is deterministic stable-ID order");
    }

    private static void Multipolygons()
    {
        HydrologyModel m=Parse(MultipolygonXml(false),Context());HydrologyFeature lake=m.Features.Single();
        C(lake.FeatureClass==HydrologyFeatureClass.Lake&&lake.GeometryKind==HydrologyGeometryKind.Polygon,"16A hydrology multipolygon compiles as standing-water polygon");
        C(lake.Rings.Count==2&&lake.Rings.Count(x=>x.Role==HydrologyRingRole.Outer)==1&&lake.Rings.Count(x=>x.Role==HydrologyRingRole.Inner)==1,"16A multipolygon preserves deterministic outer ring plus inner hole/island");
        C(lake.SourceLineage.Any(x=>x.Type==HydrologySourceElementType.Relation&&x.Id==500),"16A multipolygon retains positive source relation lineage");
        C(lake.Rings.SelectMany(r=>r.SourceLineage).Where(x=>x.Type==HydrologySourceElementType.Way).Select(x=>x.Id).Distinct().Count()==6,"16A multipolygon retains every source way ring member lineage");
        C(Parse(MultipolygonXml(true),Context()).CanonicalFingerprint==m.CanonicalFingerprint,"16A multipolygon member/document ordering does not change canonical identity");
        Throws<OsmHydrologyParseException>(()=>Parse(BrokenMultipolygonXml(),Context()),x=>x.Kind==OsmHydrologyParseFailureKind.BrokenMultipolygon,"16A uncloseable multipolygon ring fails closed");
        Throws<OsmHydrologyParseException>(()=>Parse(MultipolygonXml(false).Replace("role=\"inner\"","role=\"shore\""),Context()),x=>x.Kind==OsmHydrologyParseFailureKind.ContradictoryRole,"16A contradictory/unsupported multipolygon role fails closed");
        HydrologyModel equal=Parse(EqualNameWaterbodiesXml(),Context());
        C(equal.Features.Count==2&&equal.Features[0].StableId!=equal.Features[1].StableId&&equal.Features.All(x=>x.Name=="Twin Lake"),"16A separate equal-name waterbodies remain independent by source lineage");
    }

    private static void LinearTopology()
    {
        HydrologyModel m=Parse(TopologyXml(),Context());HydrologyFeature[] rivers=m.Features.Where(x=>x.FeatureClass==HydrologyFeatureClass.River).ToArray();
        C(rivers.Length==4,"16A synthetic topology fixture represents four independent river ways");
        var a=rivers.Single(x=>x.SourceLineage[0].Id==300);var b=rivers.Single(x=>x.SourceLineage[0].Id==301);
        C(a.Lines[0].Vertices.Any(v=>v.SourceNodeId==3)&&b.Lines[0].Vertices.Any(v=>v.SourceNodeId==3),"16A exact shared OSM node establishes shared hydro topology identity");
        var near=rivers.Single(x=>x.SourceLineage[0].Id==302);C(!near.Lines[0].Vertices.Any(v=>v.SourceNodeId==3),"16A near-miss/proximity does not create hydro connectivity");
        var cross=rivers.Single(x=>x.SourceLineage[0].Id==303);C(!cross.Lines[0].Vertices.Select(v=>v.SourceNodeId).Intersect(a.Lines[0].Vertices.Select(v=>v.SourceNodeId)).Where(x=>x.HasValue).Any(),"16A geometric crossing without shared source node remains disconnected");
        HydrologyModel coincident=Parse(CoincidentDistinctXml(),Context());C(coincident.Features[0].Lines[0].Vertices[0].SourceNodeId!=coincident.Features[1].Lines[0].Vertices[0].SourceNodeId&&coincident.Features[0].Lines[0].Vertices[0].Cs2==coincident.Features[1].Lines[0].Vertices[0].Cs2,"16A coincident source-distinct node IDs remain distinct identities");
        C(a.Lines[0].Vertices.Where(v=>v.SourceNodeId.HasValue).Select(v=>v.SourceNodeId!.Value).SequenceEqual(new long[]{1,3,4}),"16A linear waterway preserves exact source traversal order");
        Throws<InvalidOperationException>(()=>Parse(ConsecutiveDuplicateXml(),Context()),_=>true,"16A repeated consecutive source point creating zero-length geometry fails explicitly");
        Throws<OsmHydrologyParseException>(()=>Parse("<osm version=\"0.6\"><node id=\"1\" lat=\"nan\" lon=\"0\"/></osm>",Context()),x=>x.Kind==OsmHydrologyParseFailureKind.InvalidElement,"16A non-finite source coordinate fails closed");
    }

    private static void BoundaryAndCoastline()
    {
        MapCoordinateContext c=MapCoordinateContext.CreateSquare(new Wgs84Coordinate(0,0),1000);HydrologyModel west=Parse(LineAt(c,400,new[]{new Cs2HorizontalCoordinate(-700,0),new Cs2HorizontalCoordinate(0,0),new Cs2HorizontalCoordinate(700,0)},"river"),c);HydrologyLine wl=west.Features.Single().Lines.Single();
        C(wl.Vertices.First().BoundarySide==HydrologyBoundarySide.West&&Math.Abs(wl.Vertices.First().Cs2.X+500)<1e-6,"16A exact 10A west boundary clipping creates deterministic canonical boundary point");
        C(wl.Vertices.Last().BoundarySide==HydrologyBoundarySide.East&&Math.Abs(wl.Vertices.Last().Cs2.X-500)<1e-6,"16A exact 10A east boundary clipping creates deterministic canonical boundary point");
        C(wl.Vertices.Where(v=>v.IsSyntheticBoundary).All(v=>v.BoundaryRole==HydrologyBoundaryRole.Unresolved&&v.StableId.Contains("hydro-boundary",StringComparison.Ordinal)),"16A boundary identities are deterministic and physical flow role remains UNRESOLVED");
        HydrologyModel ns=Parse(LineAt(c,401,new[]{new Cs2HorizontalCoordinate(0,-700),new Cs2HorizontalCoordinate(0,700)},"stream"),c);C(ns.Features.Single().Lines.Single().Vertices.First().BoundarySide==HydrologyBoundarySide.South&&ns.Features.Single().Lines.Single().Vertices.Last().BoundarySide==HydrologyBoundarySide.North,"16A exact 10A south/north clipping is deterministic");
        HydrologyModel touch=Parse(LineAt(c,402,new[]{new Cs2HorizontalCoordinate(-700,500),new Cs2HorizontalCoordinate(-500,500)},"stream"),c);C(touch.Features.Count==0&&touch.Dispositions.Any(d=>d.SourceId==402&&d.Disposition==HydrologySourceDispositionKind.Unsupported),"16A boundary touch with no represented in-AOI length fabricates no hydrology feature");
        MapCoordinateContext anti=MapCoordinateContext.CreateSquare(new Wgs84Coordinate(0,179.99),5000);HydrologyModel am=Parse(LineAt(anti,403,new[]{new Cs2HorizontalCoordinate(-4000,0),new Cs2HorizontalCoordinate(4000,0)},"river"),anti);C(anti.AreaOfInterest.CrossesAntimeridian&&am.Features.Single().Lines.Single().Vertices.All(v=>!double.IsNaN(v.Wgs84.LongitudeDegrees)),"16A antimeridian-safe clipping remains local and finite");
        MapCoordinateContext high=MapCoordinateContext.CreateSquare(new Wgs84Coordinate(78,20),5000);HydrologyModel hm=Parse(LineAt(high,404,new[]{new Cs2HorizontalCoordinate(-4000,0),new Cs2HorizontalCoordinate(4000,0)},"river"),high);C(hm.Features.Single().Lines.Single().Vertices.All(v=>Math.Abs(v.Wgs84.LatitudeDegrees)<=90),"16A high-latitude boundary clipping remains finite");
        HydrologyModel coast=Parse(LineAt(c,405,new[]{new Cs2HorizontalCoordinate(-700,-100),new Cs2HorizontalCoordinate(0,50),new Cs2HorizontalCoordinate(700,100)},"coastline"),c);HydrologyFeature cf=coast.Features.Single();C(cf.FeatureClass==HydrologyFeatureClass.Coastline&&cf.GeometryKind==HydrologyGeometryKind.Line&&cf.Lines.Single().Vertices.First().Cs2!=cf.Lines.Single().Vertices.Last().Cs2,"16A bounded coastline remains open and is never fake-closed across AOI");
        C(cf.Lines.Single().Vertices.Count(v=>v.IsSyntheticBoundary)==2,"16A coastline preserves exact boundary intersections");
        C(cf.Lines.Single().SourceTraversalReversed==false,"16A coastline preserves source orientation metadata");
        HydrologyModel inland=Parse(ClosedAreaXml(c,406,"natural","water"),c);C(inland.Features.Single().FeatureClass!=HydrologyFeatureClass.Ocean,"16A inland natural=water polygon is not misclassified as ocean");
    }

    private static void ProviderPlanning()
    {
        OpenStreetMapHydrologyProvider p=new OpenStreetMapHydrologyProvider();C(p.Descriptor.Supports(WorldEngine.Core.Providers.Core.ProviderLayerKind.Hydrography)&&p.Descriptor.DatasetId.Value=="osm-hydrology","16A OSM provider exposes stable Hydrography capability");
        ProviderRegistry r=new ProviderRegistry();r.Register(new OpenStreetMapHydrologyProvider().Descriptor);C(r.Discover(WorldEngine.Core.Providers.Core.ProviderLayerKind.Hydrography).Count==1,"16A existing ProviderRegistry discovers hydrology provider");
        MapCoordinateContext c=Context();OsmHydrologyRequestPlan a=p.Plan(c,"2026-08-17", "https://one.example/overpass"),b=p.Plan(c,"2026-08-17","https://two.example/overpass");
        C(a.Slices.Count==1&&a.Slices[0].Request.Identity.RequestKey==b.Slices[0].Request.Identity.RequestKey,"16A hydrology raw request identity is endpoint-independent");
        C(a.Slices[0].Query.Contains("natural\"=\"water",StringComparison.Ordinal)&&a.Slices[0].Query.Contains("natural\"=\"coastline",StringComparison.Ordinal)&&a.Slices[0].Query.Contains("waterway",StringComparison.Ordinal)&&!a.Slices[0].Query.Contains("highway",StringComparison.Ordinal),"16A Overpass query requests hydrology without unrelated transport scope");
        C(a.Slices[0].South==c.ProviderQueryEnvelope.SouthDegrees&&a.Slices[0].North==c.ProviderQueryEnvelope.NorthDegrees,"16A hydrology provider uses exact 10A provider latitude envelope");
        MapCoordinateContext anti=MapCoordinateContext.CreateSquare(new Wgs84Coordinate(0,179.99),10000);OsmHydrologyRequestPlan ap=p.Plan(anti,"2026-08-17");C(anti.AreaOfInterest.CrossesAntimeridian&&ap.Slices.Count==2&&ap.Slices.All(s=>s.East-s.West<180),"16A antimeridian AOI splits into bounded hydrology request slices");
        C(!a.Slices[0].Request.Identity.CanonicalMetadata.Contains("one.example",StringComparison.Ordinal)&&!a.Slices[0].Request.Identity.CanonicalMetadata.Contains("credential",StringComparison.OrdinalIgnoreCase),"16A hydrology request identity contains no endpoint credential/secret material");
        C(a.QueryContractVersion==OpenStreetMapHydrologyProvider.QueryContractVersion&&a.CacheEpoch=="2026-08-17","16A hydrology request contract/cache epoch are explicit");
    }



    private static void Scope()
    {
        C(!References(typeof(HydrologyModel).Assembly,"Game")&&!References(typeof(HydrologyModel).Assembly,"Unity"),"16A GeoCore hydrology remains Game/Unity-free");
        C(!References(typeof(OpenStreetMapHydrologyProvider).Assembly,"Game")&&!References(typeof(OpenStreetMapHydrologyProvider).Assembly,"Unity"),"16A hydrology provider remains Game/Unity-free");
        C(typeof(HydrologyFeature).GetProperties().All(p=>p.Name!="WaterSourceData"&&p.Name!="SeaLevel"&&p.Name!="Depth"&&p.Name!="Discharge"),"16A canonical hydrology is not modeled around CS2 WaterSourceData/SeaLevel or fabricated depth/discharge");
        C(typeof(IHydrographyProvider).GetProperty("Descriptor")!=null,"16A neutral IHydrographyProvider contract exists without CS2 realization");
        C(HydrologyModel.SchemaVersion=="canonical-hydrology/1","16A canonical model is explicitly versioned");
        C(OpenStreetMapHydrologyProvider.QueryContractVersion=="osm-hydrology-overpass-xml/1","16A deterministic OSM hydrology query contract is explicitly versioned");
        C(!typeof(OpenStreetMapHydrologyProvider).Assembly.GetTypes().Any(t=>t.FullName!=null&&(t.FullName.Contains("Phase8",StringComparison.Ordinal)||t.FullName.Contains("WaterSourceData",StringComparison.Ordinal))),"16A introduces no Phase-8 or functional CS2 water realization types");
    }

    private static bool References(Assembly a,string prefix)=>a.GetReferencedAssemblies().Any(x=>x.Name!=null&&x.Name.StartsWith(prefix,StringComparison.Ordinal));
    private static MapCoordinateContext Context()=>MapCoordinateContext.CreateSquare(new Wgs84Coordinate(0,0),20000);
    private static HydrologyModel Parse(string xml,MapCoordinateContext c){using(MemoryStream s=new MemoryStream(Encoding.UTF8.GetBytes(xml),false))return new OsmXmlHydrologyParser().Parse(s,c,CancellationToken.None);}
    private static string SemanticXml(bool reordered){List<string> nodes=new List<string>();for(int i=1;i<=30;i++)nodes.Add(Node(i,(i%5)*0.001-0.002,(i/5)*0.001-0.002));List<string> ways=new List<string>{Way(100,new[]{1L,2L,3L},"<tag k=\"waterway\" v=\"river\"/><tag k=\"name\" v=\"River Alpha\"/><tag k=\"ref\" v=\"R-1\"/><tag k=\"intermittent\" v=\"yes\"/><tag k=\"tidal\" v=\"no\"/><tag k=\"covered\" v=\"no\"/><tag k=\"layer\" v=\"0\"/>"),Way(101,new[]{4L,5L},"<tag k=\"waterway\" v=\"stream\"/>"),Way(102,new[]{6L,7L},"<tag k=\"waterway\" v=\"canal\"/>"),Way(103,new[]{8L,9L,10L,11L,8L},"<tag k=\"natural\" v=\"water\"/><tag k=\"water\" v=\"lake\"/>"),Way(104,new[]{12L,13L,14L,15L,12L},"<tag k=\"landuse\" v=\"reservoir\"/>"),Way(105,new[]{16L,17L,18L},"<tag k=\"natural\" v=\"coastline\"/>"),Way(199,new[]{19L,20L},"<tag k=\"highway\" v=\"residential\"/>")};IEnumerable<string> body=reordered?ways.AsEnumerable().Reverse().Concat(nodes.AsEnumerable().Reverse()):nodes.Concat(ways);return "<osm version=\"0.6\">"+string.Concat(body)+"</osm>";}
    private static string MultipolygonXml(bool reordered){string[] n={Node(1,-.003,-.003),Node(2,-.003,.003),Node(3,.003,.003),Node(4,.003,-.003),Node(5,-.001,-.001),Node(6,-.001,.001),Node(7,.001,.001),Node(8,.001,-.001)};string[] w={Way(10,new[]{1L,2L},""),Way(11,new[]{2L,3L},""),Way(12,new[]{3L,4L,1L},""),Way(20,new[]{5L,6L},""),Way(21,new[]{6L,7L},""),Way(22,new[]{7L,8L,5L},"")};string rel="<relation id=\"500\"><member type=\"way\" ref=\"12\" role=\"outer\"/><member type=\"way\" ref=\"10\" role=\"outer\"/><member type=\"way\" ref=\"11\" role=\"outer\"/><member type=\"way\" ref=\"21\" role=\"inner\"/><member type=\"way\" ref=\"22\" role=\"inner\"/><member type=\"way\" ref=\"20\" role=\"inner\"/><tag k=\"type\" v=\"multipolygon\"/><tag k=\"natural\" v=\"water\"/><tag k=\"water\" v=\"lake\"/><tag k=\"name\" v=\"Relation Lake\"/></relation>";IEnumerable<string> body=reordered?new[]{rel}.Concat(w.Reverse()).Concat(n.Reverse()):n.Concat(w).Concat(new[]{rel});return "<osm version=\"0.6\">"+string.Concat(body)+"</osm>";}
    private static string BrokenMultipolygonXml()=>"<osm version=\"0.6\">"+Node(1,0,0)+Node(2,0,.001)+Node(3,.001,.002)+Way(10,new[]{1L,2L},"")+Way(11,new[]{2L,3L},"")+"<relation id=\"500\"><member type=\"way\" ref=\"10\" role=\"outer\"/><member type=\"way\" ref=\"11\" role=\"outer\"/><tag k=\"type\" v=\"multipolygon\"/><tag k=\"natural\" v=\"water\"/></relation></osm>";
    private static string EqualNameWaterbodiesXml()=>"<osm version=\"0.6\">"+Node(1,-.003,-.003)+Node(2,-.003,-.002)+Node(3,-.002,-.002)+Node(4,-.002,-.003)+Node(5,.002,.002)+Node(6,.002,.003)+Node(7,.003,.003)+Node(8,.003,.002)+Way(10,new[]{1L,2L,3L,4L,1L},"<tag k=\"natural\" v=\"water\"/><tag k=\"water\" v=\"lake\"/><tag k=\"name\" v=\"Twin Lake\"/>")+Way(11,new[]{5L,6L,7L,8L,5L},"<tag k=\"natural\" v=\"water\"/><tag k=\"water\" v=\"lake\"/><tag k=\"name\" v=\"Twin Lake\"/>")+"</osm>";
    private static string TopologyXml()=>"<osm version=\"0.6\">"+Node(1,-.002,-.002)+Node(2,-.001,-.002)+Node(3,0,0)+Node(4,.002,.002)+Node(5,-.002,.002)+Node(6,-.00001,.00001)+Node(7,.002,-.002)+Node(8,-.002,0)+Node(9,.002,0)+Node(10,0,-.002)+Node(11,0,.002)+Way(300,new[]{1L,3L,4L},"<tag k=\"waterway\" v=\"river\"/>")+Way(301,new[]{5L,3L,7L},"<tag k=\"waterway\" v=\"river\"/>")+Way(302,new[]{6L,4L},"<tag k=\"waterway\" v=\"river\"/>")+Way(303,new[]{8L,9L},"<tag k=\"waterway\" v=\"river\"/>")+"</osm>";
    private static string CoincidentDistinctXml()=>"<osm version=\"0.6\">"+Node(1,0,0)+Node(2,.001,.001)+Node(3,0,0)+Node(4,.001,-.001)+Way(310,new[]{1L,2L},"<tag k=\"waterway\" v=\"river\"/>")+Way(311,new[]{3L,4L},"<tag k=\"waterway\" v=\"river\"/>")+"</osm>";
    private static string ConsecutiveDuplicateXml()=>"<osm version=\"0.6\">"+Node(1,0,0)+Node(2,.001,.001)+Way(320,new[]{1L,1L,2L},"<tag k=\"waterway\" v=\"river\"/>")+"</osm>";
    private static string LineAt(MapCoordinateContext c,long wayId,IReadOnlyList<Cs2HorizontalCoordinate> pts,string type){StringBuilder b=new StringBuilder("<osm version=\"0.6\">");for(int i=0;i<pts.Count;i++){Wgs84Coordinate w=c.CS2ToReal(pts[i]);b.Append(Node(i+1,w.LatitudeDegrees,w.LongitudeDegrees));}string tags=type=="coastline"?"<tag k=\"natural\" v=\"coastline\"/>":"<tag k=\"waterway\" v=\""+type+"\"/>";b.Append(Way(wayId,Enumerable.Range(1,pts.Count).Select(x=>(long)x),tags)).Append("</osm>");return b.ToString();}
    private static string ClosedAreaXml(MapCoordinateContext c,long wayId,string k,string v){Cs2HorizontalCoordinate[] p={new Cs2HorizontalCoordinate(-100,-100),new Cs2HorizontalCoordinate(100,-100),new Cs2HorizontalCoordinate(100,100),new Cs2HorizontalCoordinate(-100,100),new Cs2HorizontalCoordinate(-100,-100)};StringBuilder b=new StringBuilder("<osm version=\"0.6\">");for(int i=0;i<4;i++){Wgs84Coordinate w=c.CS2ToReal(p[i]);b.Append(Node(i+1,w.LatitudeDegrees,w.LongitudeDegrees));}b.Append(Way(wayId,new[]{1L,2L,3L,4L,1L},"<tag k=\""+k+"\" v=\""+v+"\"/>")).Append("</osm>");return b.ToString();}
    private static string Node(long id,double lat,double lon)=>"<node id=\""+id.ToString(CultureInfo.InvariantCulture)+"\" lat=\""+lat.ToString("R",CultureInfo.InvariantCulture)+"\" lon=\""+lon.ToString("R",CultureInfo.InvariantCulture)+"\"/>";private static string Way(long id,IEnumerable<long> refs,string tags)=>"<way id=\""+id.ToString(CultureInfo.InvariantCulture)+"\">"+string.Concat(refs.Select(x=>"<nd ref=\""+x.ToString(CultureInfo.InvariantCulture)+"\"/>"))+tags+"</way>";
    private static SourceProvenanceRecord Source()=>new SourceProvenanceRecord("openstreetmap-hydrology","osm-hydrology",OpenStreetMapHydrologyProvider.DatasetVersion,"overpass-hydrology-bbox/test",new string('1',64),new string('A',64),new LicenseDescriptor("ODbL-1.0",LicenseClass.ShareAlike,"https://www.openstreetmap.org/copyright","© OpenStreetMap contributors"),OpenStreetMapHydrologyProvider.QueryContractVersion);
    private static string Sha(byte[] b){using(var h=System.Security.Cryptography.SHA256.Create())return string.Concat(h.ComputeHash(b).Select(x=>x.ToString("X2",CultureInfo.InvariantCulture)));}
    private static string Temp(string label){string p=Path.Combine(Path.GetTempPath(),"WorldEngine-"+label+"-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}private static void Del(string p){try{if(Directory.Exists(p))Directory.Delete(p,true);}catch{}}
    private static void C(bool ok,string name){_total++;if(!ok)throw new InvalidOperationException("FAIL  "+name);_passed++;Console.WriteLine("PASS  "+name);}private static void Throws<T>(Action a,Func<T,bool> p,string n)where T:Exception{_total++;try{a();}catch(T x){if(!p(x))throw new InvalidOperationException("FAIL  "+n+" wrong exception",x);_passed++;Console.WriteLine("PASS  "+n);return;}throw new InvalidOperationException("FAIL  "+n+" no exception");}
    private sealed class FixedClock:IClock{public DateTimeOffset UtcNow=>FixedCreated;}private sealed class ImmediateDelay:IDelayScheduler{public Task DelayAsync(TimeSpan d,CancellationToken c){c.ThrowIfCancellationRequested();return Task.CompletedTask;}}
    private sealed class CapturingHandler:HttpMessageHandler{private readonly string _body;private int _count;public CapturingHandler(string body){_body=body;}public int Count=>Volatile.Read(ref _count);public string? LastBody{get;private set;}protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken){Interlocked.Increment(ref _count);LastBody=request.Content==null?null:await request.Content.ReadAsStringAsync();return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Encoding.UTF8.GetBytes(_body))};}}
}
}
