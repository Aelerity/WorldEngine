using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Geometry;
using WorldEngine.Core.Transport.Roads;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Tests
{
internal static class RoadRequirementTests
{
    private static int passed,total;

    public static int Run()
    {
        passed=total=0;
        RequirementNormalization();
        Console.WriteLine($"Checkpoint 14A road requirement tests: PASS ({passed}/{total})");
        return total;
    }

    private static void RequirementNormalization()
    {
        Fixture residential=F("highway","residential","lanes","2","lanes:forward","1","lanes:backward","1","width","16","maxspeed","50","sidewalk","both","cycleway:right","lane","parking:lane:right","parallel","shoulder","no","median","no","surface","asphalt","name","Example Street","ref","R-7");
        RoadRequirement r=residential.Requirements.Requirements.Single();
        C(r.HighwayClass=="residential","14A residential source way maps to deterministic requirement");
        C(r.GraphEdgeId==residential.Graph.Edges.Single().StableId,"14A graph-edge identity preserved");
        C(r.SourceWayId==residential.Source.Ways.Single().OsmWayId,"14A source-way identity preserved");
        C(residential.Geometry.GetEdge(r.GraphEdgeId).GraphEdgeId==r.GraphEdgeId,"14A geometry-edge identity linkage preserved");
        C(r.Oneway==TransportOnewayDirection.Unspecified&&r.OnewayEvidence==RoadRequirementEvidenceKind.Unknown,"14A absent oneway remains unknown rather than fabricated");
        C(r.TotalLanes==2&&r.TotalLanesEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A explicit total lanes preserved");
        C(r.ForwardLanes==1&&r.ForwardLanesEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A directional forward lanes preserved independently");
        C(r.BackwardLanes==1&&r.BackwardLanesEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A directional backward lanes preserved independently");
        C(r.WidthMeters.HasValue&&Math.Abs(r.WidthMeters.Value-16d)<1e-9&&r.WidthEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A explicit width preserved in metres");
        C(r.MaxSpeedKph.HasValue&&Math.Abs(r.MaxSpeedKph.Value-50d)<1e-9&&r.MaxSpeedEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A maxspeed km/h parses deterministically");
        C(r.Sidewalks==RoadFeatureRequirement.Present,"14A sidewalk semantics preserved");
        C(r.BicycleInfrastructure==RoadFeatureRequirement.Present&&r.BicycleModeEvidence,"14A cycleway semantics and bicycle mode evidence preserved");
        C(r.Parking==RoadFeatureRequirement.Present,"14A parking semantics preserved");
        C(r.Shoulder==RoadFeatureRequirement.Absent,"14A shoulder semantics preserved");
        C(r.MedianOrSeparated==RoadFeatureRequirement.Absent,"14A median/separation semantics preserved");
        C(r.Surface=="asphalt","14A surface semantics preserved");
        C(r.PrimaryName=="Example Street"&&r.Reference=="R-7","14A source name/ref retained as metadata");
        C(!r.ToCanonicalMetadata(false).Contains("name=",StringComparison.Ordinal)&&!r.ToCanonicalMetadata(false).Contains("ref=",StringComparison.Ordinal),"14A source name/ref does not participate in prefab-selection identity");
        C(r.ZoningPreferred,"14A ordinary urban road deterministically prefers zoning capability");
        C(r.GeometryDisposition==GeometryDispositionKind.Prepared&&r.GeometrySpanCount>0,"14A prepared 13B geometry disposition/span summary retained");

        Fixture forward=F("highway","primary","oneway","yes","lanes","2");
        C(forward.Requirements.Requirements.Single().Oneway==TransportOnewayDirection.Forward&&forward.Requirements.Requirements.Single().OnewayEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A explicit one-way forward preserved with source evidence");
        Fixture reverse=F("highway","primary","oneway","-1","lanes","2");
        C(reverse.Requirements.Requirements.Single().Oneway==TransportOnewayDirection.Reverse,"14A oneway=-1 preserved without reversing canonical source identity");
        C(reverse.Requirements.Requirements.Single().GraphEdgeId==reverse.Graph.Edges.Single().StableId,"14A reverse oneway does not rewrite graph edge identity");
        Fixture absent=F("highway","residential");
        RoadRequirement a=absent.Requirements.Requirements.Single();
        C(!a.TotalLanes.HasValue&&a.TotalLanesEvidence==RoadRequirementEvidenceKind.Unknown,"14A absent lane count remains unknown");
        C(!a.WidthMeters.HasValue&&a.WidthEvidence==RoadRequirementEvidenceKind.Unknown,"14A absent width remains unknown");
        C(!a.MaxSpeedKph.HasValue&&a.MaxSpeedEvidence==RoadRequirementEvidenceKind.Unknown,"14A absent maxspeed remains unknown");
        RoadRequirement partialSides=F("highway","residential","cycleway:left","no","parking:lane:left","no").Requirements.Requirements.Single();
        C(partialSides.BicycleInfrastructure==RoadFeatureRequirement.Unknown&&!partialSides.BicycleModeEvidence,"14A one explicitly absent cycleway side does not fabricate global bicycle absence or positive bicycle evidence");
        C(partialSides.Parking==RoadFeatureRequirement.Unknown,"14A one explicitly absent parking side does not fabricate global parking absence");
        RoadRequirement bothSidesAbsent=F("highway","residential","cycleway:left","no","cycleway:right","no","parking:lane:both","no").Requirements.Requirements.Single();
        C(bothSidesAbsent.BicycleInfrastructure==RoadFeatureRequirement.Absent&&bothSidesAbsent.Parking==RoadFeatureRequirement.Absent,"14A complete directional absence evidence is represented explicitly");

        RoadRequirementCompiler.ParseSpeedKph("35 mph",out double? mph,out RoadRequirementEvidenceKind mphEvidence);
        C(mph.HasValue&&Math.Abs(mph.Value-56.32704d)<1e-9&&mphEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A maxspeed mph normalizes deterministically");
        RoadRequirementCompiler.ParseSpeedKph("signals",out double? badSpeed,out RoadRequirementEvidenceKind badSpeedEvidence);
        C(!badSpeed.HasValue&&badSpeedEvidence==RoadRequirementEvidenceKind.UnparsedSource,"14A unsupported maxspeed remains explicit unparsed source evidence");
        RoadRequirementCompiler.ParseDistanceMeters("12 ft",out double? feet,out RoadRequirementEvidenceKind feetEvidence);
        C(feet.HasValue&&Math.Abs(feet.Value-3.6576d)<1e-9&&feetEvidence==RoadRequirementEvidenceKind.ExplicitSource,"14A source width feet normalize deterministically without losing raw evidence");
        RoadRequirementCompiler.ParseDistanceMeters("narrow",out double? badWidth,out RoadRequirementEvidenceKind badWidthEvidence);
        C(!badWidth.HasValue&&badWidthEvidence==RoadRequirementEvidenceKind.UnparsedSource,"14A unsupported source width remains explicit unparsed evidence");

        Fixture ramp=F("highway","motorway_link","oneway","yes","lanes","1","service","driveway");
        RoadRequirement rr=ramp.Requirements.Requirements.Single();
        C(rr.IsRamp&&rr.HighwayClass=="motorway_link","14A motorway_link remains first-class ramp/link requirement");
        C(rr.ServiceSubtype=="driveway","14A service subtype preserved independently from highway class");
        Fixture roundabout=F("highway","secondary","junction","roundabout");
        RoadRequirement round=roundabout.Requirements.Requirements.Single();
        C(round.IsRoundabout&&round.Oneway==TransportOnewayDirection.Forward&&round.OnewayEvidence==RoadRequirementEvidenceKind.Derived,"14A roundabout inferred one-way semantics retained as derived evidence");
        Fixture bridge=F("highway","primary","bridge","viaduct","layer","1","covered","yes","location","overground");
        RoadRequirement br=bridge.Requirements.Requirements.Single();
        C(br.IsBridge&&!br.IsTunnel&&br.Layer==1&&br.Covered=="yes","14A bridge/layer/covered semantics retained");
        Fixture tunnel=F("highway","primary","tunnel","yes","layer","-1","location","underground");
        RoadRequirement tr=tunnel.Requirements.Requirements.Single();
        C(tr.IsTunnel&&tr.Layer==-1&&tr.Location=="underground","14A tunnel/layer/location semantics retained");

        MapCoordinateContext bc=Context(1000);
        TransportDataset boundarySource=Dataset(new[]{N(bc,1,-600,0),N(bc,2,0,0)},new[]{W(101,new long[]{1,2},"highway","primary")});
        CanonicalTransportGraph boundaryGraph=new TransportTopologyCompiler().Compile(boundarySource,bc);
        TransportGeometryPlan boundaryGeometry=new TransportGeometryPreparer().Prepare(boundaryGraph);
        RoadRequirement boundaryRequirement=new RoadRequirementCompiler().Compile(boundarySource,boundaryGraph,boundaryGeometry).Requirements.Single();
        C(boundaryRequirement.BoundaryClipped,"14A boundary-clipped flag retained from accepted graph/geometry lineage");

        string graphBefore=residential.Graph.ToCanonicalMetadata(),geometryBefore=residential.Geometry.ToCanonicalMetadata();
        _=new RoadRequirementCompiler().Compile(residential.Source,residential.Graph,residential.Geometry);
        C(residential.Graph.ToCanonicalMetadata()==graphBefore,"14A requirement normalization does not mutate 13A graph");
        C(residential.Geometry.ToCanonicalMetadata()==geometryBefore,"14A requirement normalization does not mutate 13B geometry");

        TransportDataset sourceWithoutWay=Dataset(residential.Source.Nodes,Array.Empty<TransportWay>());
        Throws<RoadRequirementCompilationException>(()=>new RoadRequirementCompiler().Compile(sourceWithoutWay,residential.Graph,residential.Geometry),x=>x.Message.Contains("Missing 12A source way",StringComparison.Ordinal),"14A missing source-way lineage fails closed");
        TransportGeometryPlan wrongIdentity=new TransportGeometryPlan(residential.Geometry.CoordinateContextMetadata,new string('A',64),residential.Geometry.Policy,residential.Geometry.Edges,residential.Geometry.Report);
        Throws<RoadRequirementCompilationException>(()=>new RoadRequirementCompiler().Compile(residential.Source,residential.Graph,wrongIdentity),x=>x.Message.Contains("source graph identity",StringComparison.OrdinalIgnoreCase),"14A source/graph/geometry identity mismatch fails closed");
        Throws<InvalidOperationException>(()=>new RoadRequirementSet(new[]{r,r}),x=>x.Message.Contains("Duplicate road requirement ID",StringComparison.Ordinal),"14A duplicate requirement ID fails closed");

        CultureInfo old=CultureInfo.CurrentCulture; CultureInfo oldUi=CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture=new CultureInfo("de-DE"); CultureInfo.CurrentUICulture=new CultureInfo("de-DE"); string de=new RoadRequirementCompiler().Compile(residential.Source,residential.Graph,residential.Geometry).ToCanonicalMetadata();
            CultureInfo.CurrentCulture=new CultureInfo("en-US"); CultureInfo.CurrentUICulture=new CultureInfo("en-US"); string en=new RoadRequirementCompiler().Compile(residential.Source,residential.Graph,residential.Geometry).ToCanonicalMetadata();
            C(de==en,"14A requirement normalization is locale independent");
        }
        finally { CultureInfo.CurrentCulture=old; CultureInfo.CurrentUICulture=oldUi; }
    }

    private sealed class Fixture
    {
        public Fixture(TransportDataset source,CanonicalTransportGraph graph,TransportGeometryPlan geometry,RoadRequirementSet requirements){Source=source;Graph=graph;Geometry=geometry;Requirements=requirements;}
        public TransportDataset Source {get;} public CanonicalTransportGraph Graph {get;} public TransportGeometryPlan Geometry {get;} public RoadRequirementSet Requirements {get;}
    }

    private static Fixture F(params string[] tags)
    {
        MapCoordinateContext c=Context(); TransportDataset source=Dataset(new[]{N(c,1,-100,0),N(c,2,0,12),N(c,3,100,0)},new[]{W(100,new long[]{1,2,3},tags)});
        CanonicalTransportGraph graph=new TransportTopologyCompiler().Compile(source,c); TransportGeometryPlan geometry=new TransportGeometryPreparer().Prepare(graph); RoadRequirementSet requirements=new RoadRequirementCompiler().Compile(source,graph,geometry); return new Fixture(source,graph,geometry,requirements);
    }


    private static MapCoordinateContext Context(double width=2000)=>MapCoordinateContext.CreateSquare(new Wgs84Coordinate(37.7749,-122.4194),width,0,1);
    private static TransportNode N(MapCoordinateContext c,long id,double x,double z)=>new TransportNode(id,c.CS2ToReal(new Cs2HorizontalCoordinate(x,z)),Array.Empty<TransportTag>());
    private static TransportWay W(long id,IEnumerable<long> nodes,params string[] tags)=>new TransportWay(id,nodes,Tags(tags));
    private static TransportTag[] Tags(params string[] values){if(values.Length%2!=0)throw new ArgumentException("tag pairs");List<TransportTag> r=new List<TransportTag>();for(int i=0;i<values.Length;i+=2)r.Add(new TransportTag(values[i],values[i+1]));return r.ToArray();}
    private static TransportDataset Dataset(IEnumerable<TransportNode> nodes,IEnumerable<TransportWay> ways)
    {
        TransportNode[] n=nodes.ToArray();TransportWay[] w=ways.ToArray();List<TransportSourceDisposition>d=new List<TransportSourceDisposition>();
        d.AddRange(n.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Node,x.OsmNodeId,TransportSourceDispositionKind.Represented,"represented")));
        d.AddRange(w.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Way,x.OsmWayId,TransportSourceDispositionKind.Represented,"represented")));
        return new TransportDataset(n,w,Array.Empty<TransportRelation>(),d);
    }
    private static void C(bool ok,string name){total++;if(!ok)throw new InvalidOperationException("FAIL  "+name);passed++;Console.WriteLine("PASS  "+name);}
    private static void Throws<T>(Action action,Func<T,bool> predicate,string name) where T:Exception{total++;try{action();throw new InvalidOperationException("FAIL  "+name+" (no exception)");}catch(T ex){if(!predicate(ex))throw new InvalidOperationException("FAIL  "+name+" (wrong exception detail)",ex);passed++;Console.WriteLine("PASS  "+name);}}
}
}
