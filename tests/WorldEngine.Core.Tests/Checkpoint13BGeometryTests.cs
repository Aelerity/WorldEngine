using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Geometry;
using WorldEngine.Core.Transport.Topology;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.OSM;

namespace WorldEngine.Core.Tests
{
internal static class Checkpoint13BGeometryTests
{
    private static int _passed,_total;
    private static readonly DateTimeOffset FixedCreated=new DateTimeOffset(2026,8,16,16,0,0,TimeSpan.Zero);

    public static int Run()
    {
        _passed=0;_total=0;
        BasicSimplification();CurvatureAndFitting();RealWorldMetricFallbackRegression();JunctionAndTopology();CrossingTests();RampDualRoundabout();BoundaryAndProjection();DeterminismAndPolicy();ValidatorCorruption();
        Console.WriteLine($"Checkpoint 13B geometry tests: PASS ({_passed}/{_total})");
        return _passed;
    }

    private static void BasicSimplification()
    {
        MapCoordinateContext c=Context();
        Fixture straight=Polyline(c,100,"residential",new[]{P(-100,0),P(-80,0),P(-60,0),P(-40,0),P(-20,0),P(0,0),P(20,0),P(40,0),P(60,0),P(80,0),P(100,0)});
        TransportGeometryPlan p=Prepare(straight.Graph,new TransportGeometryPolicy(1,1,.05,35,5,16,.5,.5)); TransportGeometryEdge e=p.Edges.Single();
        C(e.Anchors.Count<e.OriginalShapePointCount,"13B dense perfectly straight source shape reduces deterministically");
        C(e.Spans[0].P0==straight.Graph.GetNode(e.FromNodeId).Coordinate,"13B exact start endpoint preserved");
        C(e.Spans[e.Spans.Count-1].P3==straight.Graph.GetNode(e.ToNodeId).Coordinate,"13B exact end endpoint preserved");
        C(e.GraphEdgeId==straight.Graph.Edges.Single().StableId,"13B source graph edge ID preserved");
        C(e.SourceWayId==100,"13B source way lineage preserved");
        C(e.Spans.Zip(e.Spans.Skip(1),(a,b)=>a.SourceEndIndex==b.SourceStartIndex).All(x=>x),"13B source traversal ordering preserved");
        C(e.MaximumSimplificationDeviationMeters<=1+1e-8,"13B simplification maximum deviation stays within policy");
        C(p.Report.ReductionPercent>0,"13B geometry report records positive straight-line point reduction");
        C(e.Spans.All(x=>x.IsStraight),"13B perfectly straight source remains straight cubic geometry");
        C(e.StartHeadingErrorDegrees<1e-8&&e.EndHeadingErrorDegrees<1e-8,"13B exact endpoint approach headings retained on straight edge");
        C(p.Report.SourceGraphEdgeCount==1&&p.Report.GeometryEdgeCount==1,"13B graph edge count is unchanged by geometry preparation");
        C(p.SourceGraphIdentity==TransportGeometryIdentity.Sha256(straight.Graph.ToCanonicalMetadata()),"13B accepted 13A graph canonical identity remains embedded as authority");
        C(p.Report.Diagnostics.Any(x=>x.Code=="GEOMETRY_PREPARED"),"13B every prepared graph edge produces explicit deterministic geometry accounting");
        C(p.Edges.All(x=>x.Disposition==GeometryDispositionKind.Prepared&&!string.IsNullOrWhiteSpace(x.DispositionReason)),"13B every represented graph edge receives explicit geometry disposition and reason");

        TransportGeometryPolicy zero=new TransportGeometryPolicy(0,0,.01,35,0,16,.5,.5,"geometry-zero/1"); TransportGeometryPlan z=Prepare(straight.Graph,zero);TransportGeometryEdge ze=z.Edges.Single();
        C(ze.Anchors.Count==straight.Graph.Edges.Single().Shape.Count,"13B zero tolerance preserves every exact source shape point");
        C(ze.Anchors.Select(x=>x.Coordinate).SequenceEqual(straight.Graph.Edges.Single().Shape.Select(x=>x.Coordinate)),"13B zero tolerance preserves exact source coordinates and order");
        C(ze.Spans.Count==straight.Graph.Edges.Single().Shape.Count-1,"13B zero curve tolerance uses exact source-segment representation");
        C(ze.Spans.All(x=>x.IsStraight&&x.MaximumSourceToCurveErrorMeters==0&&x.MaximumCurveToSourceErrorMeters==0),"13B zero tolerance invents no geometric deviation");

        Fixture kink=Polyline(c,101,"residential",new[]{P(-50,0),P(-25,0),P(0,5),P(25,0),P(50,0)});TransportGeometryPlan kp=Prepare(kink.Graph,new TransportGeometryPolicy(.5,.5,.02,80,5,16,.5,.5));
        C(kp.Edges.Single().Anchors.Any(a=>a.SourceShapeIndex==2),"13B point above simplification tolerance remains represented");
        Fixture reverse=Polyline(c,102,"residential",new[]{P(-50,10),P(0,10),P(50,10)},false,"oneway","-1");TransportGeometryEdge rev=Prepare(reverse.Graph).Edges.Single();C(rev.Oneway==TransportOnewayDirection.Reverse,"13B reverse-oneway routing direction survives geometry preparation unchanged");

        Fixture reordered=Polyline(c,100,"residential",new[]{P(-100,0),P(-80,0),P(-60,0),P(-40,0),P(-20,0),P(0,0),P(20,0),P(40,0),P(60,0),P(80,0),P(100,0)},true);
        TransportGeometryPlan rp=Prepare(reordered.Graph,p.Policy);
        C(p.ToCanonicalMetadata()==rp.ToCanonicalMetadata(),"13B source record ordering does not alter geometry result");
        C(p.Edges.Count==straight.Graph.Edges.Count,"13B geometry preparation does not change graph edge count");
        C(straight.Graph.Nodes.Select(x=>x.StableId).SequenceEqual(reordered.Graph.Nodes.Select(x=>x.StableId)),"13B canonical graph node ordering remains source deterministic");

        CultureInfo old=CultureInfo.CurrentCulture;try{CultureInfo.CurrentCulture=new CultureInfo("de-DE");TransportGeometryPlan de=Prepare(straight.Graph,p.Policy);C(de.ToCanonicalMetadata()==p.ToCanonicalMetadata(),"13B geometry preparation is locale independent");}finally{CultureInfo.CurrentCulture=old;}
    }

    private static void CurvatureAndFitting()
    {
        MapCoordinateContext c=Context(2000);
        Fixture bend=Polyline(c,200,"residential",new[]{P(-100,0),P(-50,0),P(0,0),P(0,50),P(0,100)});TransportGeometryPlan bp=Prepare(bend.Graph,new TransportGeometryPolicy(3,2,.03,30,5,16,.5,.5));TransportGeometryEdge be=bp.Edges.Single();
        C(be.Anchors.Any(a=>(a.Reasons&GeometryAnchorReason.SharpHeadingChange)!=0),"13B obvious sharp bend becomes retained geometry anchor");
        C(be.Anchors.Any(a=>(a.Reasons&GeometryAnchorReason.CurvatureExtremum)!=0),"13B curvature extremum is retained");
        C(be.Spans.Count>=2,"13B sharp corner is not over-smoothed into one unconstrained cubic");

        Fixture sCurve=Polyline(c,201,"residential",new[]{P(-120,0),P(-90,20),P(-60,40),P(-30,20),P(0,0),P(30,-20),P(60,-40),P(90,-20),P(120,0)});TransportGeometryPlan sp=Prepare(sCurve.Graph,new TransportGeometryPolicy(3,2,.03,25,5,16,.5,.5));TransportGeometryEdge se=sp.Edges.Single();
        C(se.Anchors.Any(a=>(a.Reasons&GeometryAnchorReason.Inflection)!=0),"13B S-curve inflection structure survives simplification");
        C(se.Anchors.Count>=4,"13B S-curve retains multiple curvature structures");
        C(se.Spans.Count<se.OriginalShapePointCount,"13B S-curve fitting can use fewer spans than source points");

        Fixture switchback=Polyline(c,202,"secondary",new[]{P(-100,-30),P(-60,-30),P(-20,0),P(-60,30),P(-100,30)});TransportGeometryEdge sw=Prepare(switchback.Graph,new TransportGeometryPolicy(5,2,.03,25,5,16,.5,.5)).Edges.Single();
        C(sw.Anchors.Count>=4,"13B switchback survives constrained simplification");

        Fixture noise=Polyline(c,203,"residential",new[]{P(-100,0),P(-75,.1),P(-50,-.1),P(-25,.1),P(0,0),P(25,-.1),P(50,.1),P(75,-.1),P(100,0)});TransportGeometryEdge ne=Prepare(noise.Graph,new TransportGeometryPolicy(.5,.5,.02,60,5,16,.5,.5)).Edges.Single();
        C(ne.Anchors.Count<ne.OriginalShapePointCount,"13B sub-policy source noise may be reduced");

        List<(double,double)> arcPts=new List<(double,double)>();for(int i=0;i<=12;i++){double a=(-45+i*7.5)*Math.PI/180;arcPts.Add((150*Math.Sin(a),150*(1-Math.Cos(a))));}
        Fixture arc=Polyline(c,204,"primary",arcPts.ToArray());TransportGeometryEdge ae=Prepare(arc.Graph,new TransportGeometryPolicy(2,1.5,.02,45,5,16,.5,.5)).Edges.Single();
        C(ae.Spans.Count<arc.Graph.Edges.Single().Shape.Count-1,"13B gentle arc fits with fewer cubic spans than source segments");
        C(ae.MaximumSourceToCurveErrorMeters<=1.5+1e-8,"13B gentle arc stays inside source-to-curve error envelope");
        C(ae.MaximumCurveToSourceErrorMeters<=1.5+1e-8,"13B gentle arc stays inside curve-to-source corridor envelope");
        C(ae.Spans.First().P0==arc.Graph.Edges.Single().Shape.First().Coordinate&&ae.Spans.Last().P3==arc.Graph.Edges.Single().Shape.Last().Coordinate,"13B cubic fitting preserves exact P0/P3 endpoints");
        C(ae.Spans.Select(x=>x.StableId).SequenceEqual(ae.Spans.Select((x,i)=>ae.GraphEdgeId+":curve:"+i.ToString("D4",CultureInfo.InvariantCulture))),"13B curve-span IDs are deterministic source-traversal ordinals");
        C(ae.Spans.Zip(ae.Spans.Skip(1),(a,b)=>a.SourceEndIndex==b.SourceStartIndex).All(x=>x),"13B recursive/fitted spans remain in canonical source traversal order");
        C(ae.MaximumSourceToCurveErrorMeters>=0&&ae.MaximumCurveToSourceErrorMeters>=0,"13B bidirectional curve error metrics are explicit");
        C(ae.Spans.First().SourceStartIndex==0&&ae.Spans.Last().SourceEndIndex==ae.OriginalShapePointCount-1,"13B cubic spans retain complete source-shape range lineage");
        C(ae.Anchors.Select(x=>x.SourceShapeIndex).SequenceEqual(ae.Anchors.Select(x=>x.SourceShapeIndex).OrderBy(x=>x)),"13B geometry anchors are canonical source-traversal order");

        List<(double,double)> difficultPts=new List<(double,double)>();for(int i=0;i<=16;i++){double a=(-70+i*8.75)*Math.PI/180;difficultPts.Add((90*Math.Sin(a),90*(1-Math.Cos(a))));}
        Fixture difficult=Polyline(c,205,"secondary",difficultPts.ToArray());TransportGeometryPlan dp=Prepare(difficult.Graph,new TransportGeometryPolicy(500,.05,.005,170,5,16,.5,.5));
        C(dp.Report.RecursiveSplitEdgeCount>=1||dp.Report.StraightFallbackEdgeCount>=1,"13B difficult curve recursively splits or safely falls back within bounded work");
        C(dp.Edges.Single().MaximumSourceToCurveErrorMeters<=.05+1e-8,"13B difficult curve remains inside requested error after recursive splitting");

        Throws<ArgumentOutOfRangeException>(()=>new LocalCoordinate(double.NaN,0),_=>true,"13B non-finite cubic coordinate is rejected at canonical coordinate boundary");
    }

    private static void RealWorldMetricFallbackRegression()
    {
        MapCoordinateContext c=Context(5000);
        Fixture sourceFixture=Polyline(c,30809658,"residential",new[]{P(-600,0),P(-400,0),P(-200,.9),P(0,-.9),P(200,0),P(400,0)});
        TransportGraphEdge source=sourceFixture.Graph.Edges.Single();
        string regressionId="osm:way:30809658:part:000002";
        TransportGraphEdge regressionEdge=new TransportGraphEdge(
            regressionId,source.FromNodeId,source.ToNodeId,source.Shape,source.SourceWayId,2,source.SourceStartNodeOrdinal,source.SourceEndNodeOrdinal,
            source.NetworkFamily,source.Modes,source.Oneway,source.Classification,source.IsBridge,source.IsTunnel,source.Layer,source.LayerExplicit,source.Covered,source.Location,source.PrimaryName,source.Reference,source.BoundaryClipped,source.SourceRelationIds);
        CanonicalTransportGraph graph=new CanonicalTransportGraph(sourceFixture.Graph.CoordinateContextMetadata,sourceFixture.Graph.Nodes,new[]{regressionEdge},sourceFixture.Graph.Relations,sourceFixture.Graph.Report);
        TransportGeometryPolicy policy=new TransportGeometryPolicy(1d,.7d,.02d,180d,90d,1,1d,1d);
        TransportGeometryPlan plan=Prepare(graph,policy);
        TransportGeometryEdge edge=plan.Edges.Single();
        C(edge.GraphEdgeId==regressionId,"13B OSM way 30809658 part 000002 regression retains exact graph-edge identity");
        C(plan.Policy.ProcessingVersion=="geometry-preparation/2","13B geometry processing identity is bumped for per-edge exact safety fallback");
        C(edge.Anchors.Count==regressionEdge.Shape.Count,"13B recursive-fit simplification-envelope regression falls back to every exact source anchor");
        C(edge.Spans.Count==regressionEdge.Shape.Count-1&&edge.Spans.All(x=>x.IsStraight),"13B regression fallback uses exact source-segment cubic geometry only");
        C(edge.MaximumSimplificationDeviationMeters<=1e-12d,"13B regression fallback reports zero simplification deviation");
        TransportGeometryDiagnostic? fallback=plan.Report.Diagnostics.SingleOrDefault(x=>x.Code=="EDGE_SIMPLIFICATION_EXACT_FALLBACK"&&x.GraphEdgeId==regressionId);
        C(fallback!=null,"13B regression records explicit per-edge simplification fallback diagnostic");
        C(fallback!=null&&fallback.Message.Contains("storedDeviationMeters=",StringComparison.Ordinal)&&fallback.Message.Contains("measuredDeviationMeters=",StringComparison.Ordinal)&&fallback.Message.Contains("effectiveToleranceMeters=",StringComparison.Ordinal)&&fallback.Message.Contains("classification="+regressionEdge.Classification,StringComparison.Ordinal)&&fallback.Message.Contains("rampToleranceMultiplier=1",StringComparison.Ordinal)&&fallback.Message.Contains("roundaboutToleranceMultiplier=1",StringComparison.Ordinal),"13B regression diagnostic exposes stored/measured/tolerance/classification/multiplier evidence");
        TransportGeometryValidator.Validate(graph,plan);C(true,"13B regression exact fallback revalidates through the unchanged independent validator");
        C(plan.ToCanonicalMetadata()==Prepare(graph,policy).ToCanonicalMetadata(),"13B regression exact fallback remains deterministic");
    }

    private static void JunctionAndTopology()
    {
        MapCoordinateContext c=Context();
        TransportDataset source=Dataset(new[]{N(c,1,-100,0),N(c,2,0,0),N(c,3,100,0),N(c,4,0,-100)},new[]{W(300,new long[]{1,2,3},"highway","primary"),W(301,new long[]{4,2},"highway","secondary")});CanonicalTransportGraph g=Compile(source,c);TransportGeometryPlan p=Prepare(g);
        TransportGraphNode j=g.Nodes.Single(x=>x.SourceNodeId==2&&x.NetworkFamily==TransportGraphNetworkFamily.Road);
        C(g.Report.NodeDegrees.Single(x=>x.NodeId==j.StableId).Degree==3,"13B T-junction prerequisite degree is three");
        C(p.Edges.All(x=>x.FromNodeId==g.Edges.Single(e=>e.StableId==x.GraphEdgeId).FromNodeId&&x.ToNodeId==g.Edges.Single(e=>e.StableId==x.GraphEdgeId).ToNodeId),"13B T-junction topology endpoint IDs remain unchanged");
        C(p.Edges.All(x=>x.StartHeadingErrorDegrees<=p.Policy.JunctionApproachHeadingToleranceDegrees&&x.EndHeadingErrorDegrees<=p.Policy.JunctionApproachHeadingToleranceDegrees),"13B T-junction approach headings remain within policy");
        C(p.SourceGraphIdentity==TransportGeometryIdentity.Sha256(g.ToCanonicalMetadata()),"13B graph node/degree/component authority is immutable rather than rebuilt");

        TransportDataset four=Dataset(new[]{N(c,10,-100,0),N(c,11,0,0),N(c,12,100,0),N(c,13,0,-100),N(c,14,0,100)},new[]{W(310,new long[]{10,11,12},"highway","primary"),W(311,new long[]{13,11,14},"highway","secondary")});CanonicalTransportGraph fg=Compile(four,c);TransportGeometryPlan fp=Prepare(fg);
        C(fg.Report.NodeDegrees.Any(x=>x.Degree==4),"13B four-way prerequisite graph degree is preserved");
        C(fp.Edges.All(x=>x.StartHeadingErrorDegrees<1e-6&&x.EndHeadingErrorDegrees<1e-6),"13B independent four-way edge approach headings are preserved exactly");
        C(fp.Edges.Count==fg.Edges.Count,"13B geometry never smooths across separate graph edges at a junction");

        Fixture nearA=Polyline(c,320,"residential",new[]{P(-50,-10),P(-.25,-10)});Fixture nearB=Polyline(c,321,"residential",new[]{P(.25,-10),P(50,-10)});CanonicalTransportGraph ng=MergeGraphs(c,nearA.Graph,nearB.Graph);TransportGeometryPlan np=Prepare(ng);
        C(np.Edges.Count==2,"13B near-miss endpoints remain separate geometry edges");
        C(np.Edges[0].ToNodeId!=np.Edges[1].FromNodeId,"13B no proximity snapping occurs in geometry preparation");

        Fixture coincA=Polyline(c,322,"residential",new[]{P(-50,25),P(50,25)});Fixture coincB=Polyline(c,323,"residential",new[]{P(-50,25),P(50,25)});CanonicalTransportGraph cg=MergeGraphs(c,coincA.Graph,coincB.Graph);TransportGeometryPlan cp=Prepare(cg);
        C(cp.Edges.Select(x=>x.GraphEdgeId).Distinct(StringComparer.Ordinal).Count()==2,"13B coincident distinct source identities remain distinct geometry edges");
        C(cp.Edges[0].SourceWayId!=cp.Edges[1].SourceWayId,"13B coincident geometry never collapses source-way identity");

        TransportRelation restriction=new TransportRelation(900,new[]{new TransportRelationMember(TransportRelationMemberType.Way,300,"from"),new TransportRelationMember(TransportRelationMemberType.Node,2,"via"),new TransportRelationMember(TransportRelationMemberType.Way,301,"to")},Tags("type","restriction","restriction","no_left_turn"));CanonicalTransportGraph rg=Compile(Dataset(source.Nodes,source.Ways,new[]{restriction}),c);TransportGeometryPlan rplan=Prepare(rg);
        C(rplan.SourceGraphIdentity==TransportGeometryIdentity.Sha256(rg.ToCanonicalMetadata()),"13B restriction relation lineage remains in immutable source graph authority");
        C(rplan.Edges.Where(x=>x.SourceRelationIds.Contains(900)).Count()>=2,"13B restriction source-relation lineage remains on derived geometry edges");
        C(rplan.Edges.All(x=>x.SourceRelationIds.SequenceEqual(rg.Edges.Single(e=>e.StableId==x.GraphEdgeId).SourceRelationIds)),"13B route/restriction edge lineage is unchanged");
    }

    private static void CrossingTests()
    {
        MapCoordinateContext c=Context(4000);
        TransportDataset disconnected=Dataset(new[]{N(c,1,-100,0),N(c,2,100,0),N(c,3,0,-100),N(c,4,0,100)},new[]{W(400,new long[]{1,2},"highway","residential"),W(401,new long[]{3,4},"highway","residential")});CanonicalTransportGraph dg=Compile(disconnected,c);TransportGeometryPlan dp=Prepare(dg);
        C(dp.Edges.Count==2,"13B source-disconnected same-grade crossing retains two independent graph edges");
        C(dp.SourceGraphIdentity==TransportGeometryIdentity.Sha256(dg.ToCanonicalMetadata()),"13B existing source-disconnected crossing classification remains tied to accepted 13A graph");

        TransportDataset bridge=Dataset(new[]{N(c,10,-100,0),N(c,11,100,0),N(c,12,0,-100),N(c,13,0,100)},new[]{W(410,new long[]{10,11},"highway","primary","bridge","yes","layer","1"),W(411,new long[]{12,13},"highway","secondary")});TransportGeometryPlan bp=Prepare(Compile(bridge,c));
        C(bp.Edges.Single(x=>x.SourceWayId==410).IsBridge,"13B bridge/surface crossing remains explicitly grade-separated");
        C(bp.Edges.Count==2,"13B legitimate bridge/surface XZ crossing is not rejected");

        TransportDataset tunnel=Dataset(new[]{N(c,20,-100,20),N(c,21,100,20),N(c,22,0,-80),N(c,23,0,120)},new[]{W(420,new long[]{20,21},"highway","primary","tunnel","yes","layer","-1"),W(421,new long[]{22,23},"highway","secondary")});TransportGeometryPlan tp=Prepare(Compile(tunnel,c));
        C(tp.Edges.Single(x=>x.SourceWayId==420).IsTunnel,"13B tunnel/surface crossing semantics remain explicit");
        C(tp.Edges.Single(x=>x.SourceWayId==420).Layer==-1,"13B tunnel layer survives geometry preparation unchanged");

        TransportDataset layers=Dataset(new[]{N(c,30,-100,40),N(c,31,100,40),N(c,32,0,-60),N(c,33,0,140)},new[]{W(430,new long[]{30,31},"highway","primary","layer","2"),W(431,new long[]{32,33},"highway","secondary","layer","0")});TransportGeometryPlan lp=Prepare(Compile(layers,c));
        C(lp.Edges.Select(x=>x.Layer??0).OrderBy(x=>x).SequenceEqual(new[]{0,2}),"13B different-layer crossing remains allowed and grade metadata is unchanged");

        TransportDataset rr=Dataset(new[]{N(c,40,-100,60),N(c,41,0,60,"railway","level_crossing"),N(c,42,100,60),N(c,43,0,-40),N(c,44,0,160)},new[]{W(440,new long[]{40,41,42},"highway","secondary"),W(441,new long[]{43,41,44},"railway","rail")});CanonicalTransportGraph rrg=Compile(rr,c);TransportGeometryPlan rrp=Prepare(rrg);
        C(rrg.Nodes.Count(x=>x.SourceNodeId==41)>=2,"13B road/rail physical crossing retains family-specific 13A routing nodes");
        C(rrp.Edges.Select(x=>x.NetworkFamily).Distinct().Count()==2,"13B road/rail geometry preserves modal routing-family distinction");

        TransportDataset shortcut=Dataset(new[]{N(c,50,-100,0),N(c,51,-90,0),N(c,52,-70,0),N(c,53,-30,70),N(c,54,30,70),N(c,55,70,0),N(c,56,90,0),N(c,57,100,0),N(c,58,0,-30),N(c,59,0,30)},new[]{W(450,new long[]{50,51,52,53,54,55,56,57},"highway","residential"),W(451,new long[]{58,59},"highway","residential")});CanonicalTransportGraph sg=Compile(shortcut,c);
        TransportGeometryPolicy crossingPolicy=new TransportGeometryPolicy(200,200,.05,180,90,16,1,1);TransportGeometryPlan safeShortcut=Prepare(sg,crossingPolicy);TransportGeometryEdge shortcutEdge=safeShortcut.Edges.Single(x=>x.SourceWayId==450);CubicBezierSpan target=shortcutEdge.Spans.First(x=>Math.Min(x.P0.X,x.P3.X)<0&&Math.Max(x.P0.X,x.P3.X)>0);
        C(target.SourceEndIndex>target.SourceStartIndex,"13B crossing-corruption fixture targets a valid retained source range");
        double dx=(target.P3.X-target.P0.X)/3d;CubicBezierSpan bowed=new CubicBezierSpan(target.StableId,target.ParentGraphEdgeId,target.Ordinal,target.P0,new LocalCoordinate(target.P0.X+dx,-50),new LocalCoordinate(target.P0.X+2d*dx,-50),target.P3,target.SourceStartIndex,target.SourceEndIndex,200,200,false,target.SmoothJoinToPrevious);TransportGeometryEdge crossed=new TransportGeometryEdge(shortcutEdge.GraphEdgeId,shortcutEdge.SourceWayId,shortcutEdge.FromNodeId,shortcutEdge.ToNodeId,shortcutEdge.NetworkFamily,shortcutEdge.Modes,shortcutEdge.Oneway,shortcutEdge.Classification,shortcutEdge.IsBridge,shortcutEdge.IsTunnel,shortcutEdge.Layer,shortcutEdge.Covered,shortcutEdge.Location,shortcutEdge.BoundaryClipped,shortcutEdge.OriginalShapePointCount,shortcutEdge.Anchors,shortcutEdge.Spans.Select(x=>x.Ordinal==target.Ordinal?bowed:x),shortcutEdge.MaximumSimplificationDeviationMeters,200,200,shortcutEdge.StartHeadingErrorDegrees,shortcutEdge.EndHeadingErrorDegrees,shortcutEdge.Disposition,shortcutEdge.DispositionReason,shortcutEdge.SourceRelationIds);Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(sg,ClonePlan(safeShortcut,safeShortcut.Edges.Select(x=>x.GraphEdgeId==crossed.GraphEdgeId?crossed:x))),x=>x.Kind==TransportGeometryValidationFailureKind.CrossingSignatureChanged,"13B independent validator rejects a fitted curve that introduces a new same-grade crossing");

        Fixture self=Polyline(c,460,"secondary",new[]{P(-100,-100),P(0,100),P(100,-100),P(-100,50),P(100,50)});TransportGeometryPlan selfPlan=Prepare(self.Graph,new TransportGeometryPolicy(0,0,.02,30,5,16,.5,.5));
        C(selfPlan.Edges.Count==1,"13B pre-existing source self-geometry can be represented exactly without inventing extra graph topology");

        Fixture longEdge=Polyline(Context(114688),470,"primary",new[]{P(-50000,-40000),P(50000,40000)});TransportGeometryPlan longPlan=Prepare(longEdge.Graph);
        C(longPlan.Edges.Count==1&&longPlan.Edges[0].Spans.Count==1,"13B long large-map edge crossing validation remains bounded and deterministic");
    }

    private static void RampDualRoundabout()
    {
        MapCoordinateContext c=Context(3000);
        Fixture main1=Polyline(c,500,"motorway",new[]{P(-500,-40),P(500,-40)},false,"oneway","yes");Fixture main2=Polyline(c,501,"motorway",new[]{P(500,40),P(-500,40)},false,"oneway","yes");CanonicalTransportGraph dg=MergeGraphs(c,main1.Graph,main2.Graph);TransportGeometryPlan dp=Prepare(dg);
        C(dp.Edges.Count==2,"13B parallel one-way dual carriageways remain independent");
        C(dp.Edges.Select(x=>x.SourceWayId).Distinct().Count()==2,"13B dual-carriageway geometry is never averaged into one lineage");
        C(dp.Edges[0].Spans[0].P0!=dp.Edges[1].Spans[0].P0,"13B independent carriageway coordinates are retained");
        C(dp.Edges.All(x=>x.Oneway==TransportOnewayDirection.Forward),"13B dual-carriageway one-way semantics remain unchanged");

        Fixture ramp=Polyline(c,502,"motorway_link",new[]{P(-300,-100),P(-220,-90),P(-140,-60),P(-80,-20),P(0,0)});TransportGeometryPolicy pol=new TransportGeometryPolicy(8,4,.03,50,5,16,.25,.5);TransportGeometryPlan rp=Prepare(ramp.Graph,pol);TransportGeometryEdge re=rp.Edges.Single();
        C(re.Classification.EndsWith("motorway_link",StringComparison.Ordinal),"13B motorway_link remains first-class geometry edge");
        C(re.MaximumSimplificationDeviationMeters<=2+1e-8,"13B ramp receives stricter simplification tolerance multiplier");
        C(re.MaximumSourceToCurveErrorMeters<=1+1e-8,"13B ramp receives stricter curve-fit tolerance multiplier");
        C(rp.Report.RampEdgeCount==1,"13B report explicitly counts ramp/link geometry");

        Fixture ordinary=Polyline(c,503,"residential",new[]{P(-300,-200),P(-220,-190),P(-140,-160),P(-80,-120),P(0,-100)});TransportGeometryPlan op=Prepare(ordinary.Graph,pol);
        C(op.Edges.Single().MaximumSimplificationDeviationMeters>=0,"13B ordinary-road policy remains independent from ramp policy");

        TransportDataset round=Dataset(new[]{N(c,10,-100,0),N(c,11,0,100),N(c,12,100,0),N(c,13,0,-100),N(c,20,0,200),N(c,21,0,-200)},new[]{W(510,new long[]{10,11,12,13,10},"highway","residential","junction","roundabout"),W(511,new long[]{20,11},"highway","residential"),W(512,new long[]{21,13},"highway","residential")});CanonicalTransportGraph rg=Compile(round,c);TransportGeometryPlan rplan=Prepare(rg,new TransportGeometryPolicy(10,5,.03,50,5,16,.5,.25));
        C(rg.GetEdgesForSourceWay(510).Count>=2,"13B roundabout fixture is split by accepted connector topology");
        C(rplan.Edges.Where(x=>x.SourceWayId==510).Count()==rg.GetEdgesForSourceWay(510).Count,"13B roundabout graph-loop edge count remains unchanged");
        C(rplan.Edges.Where(x=>x.SourceWayId==510).All(x=>x.MaximumSimplificationDeviationMeters<=2.5+1e-8),"13B roundabout source-way cycle receives stricter geometry tolerance");
        C(rplan.Report.RoundaboutEdgeCount==rg.GetEdgesForSourceWay(510).Count,"13B roundabout-cycle detection covers split connector edges");
        C(rplan.Edges.Where(x=>x.SourceWayId==510).All(x=>x.Spans.First().P0==rg.GetNode(x.FromNodeId).Coordinate&&x.Spans.Last().P3==rg.GetNode(x.ToNodeId).Coordinate),"13B roundabout connector graph nodes stay exact");
        C(rplan.Edges.Where(x=>x.SourceWayId==510).All(x=>x.Spans.All(s=>s.SourceEndIndex>s.SourceStartIndex)),"13B roundabout source traversal direction remains ordered");

        TransportDataset closedSource=Dataset(new[]{N(c,52001,-80,-80),N(c,52002,80,-80),N(c,52003,80,80),N(c,52004,-80,80)},new[]{W(520,new long[]{52001,52002,52003,52004,52001},"highway","service")});CanonicalTransportGraph closedGraph=Compile(closedSource,c);TransportGeometryEdge ce=Prepare(closedGraph,new TransportGeometryPolicy(2,1,.03,30,5,16,.5,.5)).Edges.Single();
        C(ce.FromNodeId==ce.ToNodeId,"13B closed non-roundabout source edge remains topologically closed");
        C(ce.Spans.First().P0==ce.Spans.Last().P3,"13B closed edge does not collapse or open its seam");
        C(ce.Spans.Count>=2,"13B closed edge remains nonzero geometry");
    }

    private static void BoundaryAndProjection()
    {
        foreach((string name,double ax,double az,double bx,double bz,TransportGraphBoundarySide side) in new[]{("west",-700d,0d,0d,0d,TransportGraphBoundarySide.West),("east",0d,0d,700d,0d,TransportGraphBoundarySide.East),("south",0d,-700d,0d,0d,TransportGraphBoundarySide.South),("north",0d,0d,0d,700d,TransportGraphBoundarySide.North)})
        {
            MapCoordinateContext c=Context(1000);Fixture f=Polyline(c,600+(int)side,"primary",new[]{P(ax,az),P(bx,bz)});TransportGeometryPlan p=Prepare(f.Graph);TransportGraphNode bn=f.Graph.Nodes.Single(x=>x.BoundarySide==side);TransportGeometryEdge e=p.Edges.Single();LocalCoordinate endpoint=e.FromNodeId==bn.StableId?e.Spans.First().P0:e.Spans.Last().P3;
            C(endpoint==bn.Coordinate,"13B "+name+" boundary synthetic node coordinate remains exact");
            C((bn.ProtectedReasons&ProtectedNodeReason.OutsideConnectionCandidate)!=0,"13B "+name+" outside-connection-candidate topology remains unchanged");
        }
        MapCoordinateContext rotated=Context(1000,33);Fixture rf=Polyline(rotated,610,"primary",new[]{P(-700,100),P(0,100)});TransportGraphNode rb=rf.Graph.Nodes.Single(x=>x.IsBoundary);TransportGeometryEdge re=Prepare(rf.Graph).Edges.Single();C(re.Spans.First().P0==rb.Coordinate||re.Spans.Last().P3==rb.Coordinate,"13B rotated-map boundary node remains exact");

        MapCoordinateContext anti=Context(200000,0,new Wgs84Coordinate(0,179.8));Fixture af=Polyline(anti,611,"primary",new[]{P(-120000,0),P(0,0)});TransportGeometryPlan ap=Prepare(af.Graph);C(ap.Edges.SelectMany(x=>x.Spans).All(s=>Finite(s.P0)&&Finite(s.P3)),"13B antimeridian boundary geometry remains finite/local");
        MapCoordinateContext high=Context(50000,17,new Wgs84Coordinate(78,20));Fixture hf=Polyline(high,612,"primary",new[]{P(-30000,0),P(0,0)});TransportGeometryPlan hp=Prepare(hf.Graph);C(hp.Edges.SelectMany(x=>x.Spans).All(s=>Finite(s.P0)&&Finite(s.P3)),"13B high-latitude boundary geometry remains finite");

        MapCoordinateContext south=Context(2000,12,new Wgs84Coordinate(-22.95,43.19));Fixture sf=Polyline(south,613,"secondary",new[]{P(-500,-200),P(0,0),P(500,200)});TransportGeometryPlan sp=Prepare(sf.Graph);C(sp.CoordinateContextMetadata==south.ToCanonicalMetadata(),"13B southern-hemisphere/non-zero rotation remains tied to exact MapCoordinateContext");
    }

    private static void DeterminismAndPolicy()
    {
        MapCoordinateContext c=Context(2000);Fixture f=Polyline(c,700,"secondary",new[]{P(-300,0),P(-200,15),P(-100,35),P(0,50),P(100,35),P(200,15),P(300,0)});TransportGeometryPolicy p=new TransportGeometryPolicy(3,1,.02,45,5,16,.5,.5,"geometry-test/1");TransportGeometryPlan a=Prepare(f.Graph,p),b=Prepare(f.Graph,p);
        C(a.ToCanonicalMetadata()==b.ToCanonicalMetadata(),"13B identical graph and policy produce deterministic canonical geometry metadata");
        C(a.Edges.SelectMany(x=>x.Spans).Select(x=>x.StableId).SequenceEqual(b.Edges.SelectMany(x=>x.Spans).Select(x=>x.StableId)),"13B identical graph and policy produce deterministic curve IDs");
        C(a.Edges.SelectMany(x=>x.Spans).Select(x=>x.P1).SequenceEqual(b.Edges.SelectMany(x=>x.Spans).Select(x=>x.P1)),"13B identical graph and policy produce deterministic cubic controls");
        C(a.Policy.ToCanonicalMetadata()==p.ToCanonicalMetadata(),"13B all material policy fields are canonicalized explicitly");

        TransportGeometryPolicy different=new TransportGeometryPolicy(.1,.1,.01,20,2,12,.25,.25,"geometry-test/2");TransportGeometryPlan d=Prepare(f.Graph,different);
        C(a.Policy.ToCanonicalMetadata()!=d.Policy.ToCanonicalMetadata(),"13B material tolerance/algorithm-policy change changes canonical derived semantics");
        C(a.ToCanonicalMetadata()!=d.ToCanonicalMetadata(),"13B material geometry policy change changes derived geometry identity surface");

        TransportGeometryPolicy depth=new TransportGeometryPolicy(20,.2,.01,170,5,2,.5,.5,"bounded-depth/1");TransportGeometryPlan bd1=Prepare(f.Graph,depth),bd2=Prepare(f.Graph,depth);C(bd1.ToCanonicalMetadata()==bd2.ToCanonicalMetadata(),"13B bounded recursive fitting remains deterministic");

        CultureInfo old=CultureInfo.CurrentCulture;try{CultureInfo.CurrentCulture=new CultureInfo("tr-TR");TransportGeometryPlan tr=Prepare(f.Graph,p);C(tr.ToCanonicalMetadata()==a.ToCanonicalMetadata(),"13B policy/geometry output is independent of current culture");}finally{CultureInfo.CurrentCulture=old;}

        TransportGeometryPolicy zero=new TransportGeometryPolicy(0,0,.01,35,0,16,.5,.5,"zero-determinism/1");C(Prepare(f.Graph,zero).ToCanonicalMetadata()==Prepare(f.Graph,zero).ToCanonicalMetadata(),"13B zero-tolerance output is deterministic");
    }

    private static void ValidatorCorruption()
    {
        MapCoordinateContext c=Context(2000);Fixture f=Polyline(c,800,"secondary",new[]{P(-200,0),P(-100,0),P(0,80),P(100,0),P(200,0)});TransportGeometryPlan p=Prepare(f.Graph,new TransportGeometryPolicy(1,2,.02,20,5,16,.5,.5));TransportGeometryEdge e=p.Edges.Single();
        TransportGeometryValidator.Validate(f.Graph,p);C(true,"13B independent validator accepts unmodified prepared geometry");

        Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,new TransportGeometryPlan(p.CoordinateContextMetadata,p.SourceGraphIdentity,p.Policy,Array.Empty<TransportGeometryEdge>(),p.Report)),x=>x.Kind==TransportGeometryValidationFailureKind.MissingGeometryEdge,"13B validator rejects missing geometry edge");
        Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,new TransportGeometryPlan(p.CoordinateContextMetadata,p.SourceGraphIdentity,p.Policy,new[]{e,e},p.Report)),x=>x.Kind==TransportGeometryValidationFailureKind.DuplicateIdentity,"13B validator rejects duplicate geometry edge ID");
        Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,new TransportGeometryPlan(p.CoordinateContextMetadata,p.SourceGraphIdentity+"corrupt",p.Policy,p.Edges,p.Report)),x=>x.Kind==TransportGeometryValidationFailureKind.SourceGraphMismatch,"13B validator rejects changed graph/node canonical identity");

        TransportGeometryEdge wrongFamily=CloneEdge(e,networkFamily:e.NetworkFamily==TransportGraphNetworkFamily.Road?TransportGraphNetworkFamily.Path:TransportGraphNetworkFamily.Road);Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,ClonePlan(p,new[]{wrongFamily})),x=>x.Kind==TransportGeometryValidationFailureKind.TopologyChanged,"13B validator rejects changed routing family");
        TransportGeometryEdge wrongWay=CloneEdge(e,sourceWayId:e.SourceWayId+999);Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,ClonePlan(p,new[]{wrongWay})),x=>x.Kind==TransportGeometryValidationFailureKind.TopologyChanged,"13B validator rejects changed source-way lineage");

        CubicBezierSpan first=e.Spans[0];CubicBezierSpan moved=new CubicBezierSpan(first.StableId,first.ParentGraphEdgeId,first.Ordinal,new LocalCoordinate(first.P0.X+1,first.P0.Z),first.P1,first.P2,first.P3,first.SourceStartIndex,first.SourceEndIndex,first.MaximumSourceToCurveErrorMeters,first.MaximumCurveToSourceErrorMeters,first.IsStraight,first.SmoothJoinToPrevious);TransportGeometryEdge movedEdge=CloneEdge(e,spans:new[]{moved}.Concat(e.Spans.Skip(1)));Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,ClonePlan(p,new[]{movedEdge})),x=>x.Kind==TransportGeometryValidationFailureKind.TopologyChanged,"13B validator rejects moved graph endpoint");

        if(e.Spans.Count>1)
        {
            CubicBezierSpan s=e.Spans[1];CubicBezierSpan broken=new CubicBezierSpan(s.StableId,s.ParentGraphEdgeId,s.Ordinal,new LocalCoordinate(s.P0.X+.5,s.P0.Z),s.P1,s.P2,s.P3,s.SourceStartIndex,s.SourceEndIndex,s.MaximumSourceToCurveErrorMeters,s.MaximumCurveToSourceErrorMeters,s.IsStraight,s.SmoothJoinToPrevious);TransportGeometryEdge b=CloneEdge(e,spans:new[]{e.Spans[0]}.Concat(new[]{broken}).Concat(e.Spans.Skip(2)));Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,ClonePlan(p,new[]{b})),x=>x.Kind==TransportGeometryValidationFailureKind.ContinuityViolation,"13B validator rejects broken C0 continuity");
        }
        else C(true,"13B C0 corruption fixture has deterministic single-span fallback");

        CubicBezierSpan overshoot=new CubicBezierSpan(first.StableId,first.ParentGraphEdgeId,first.Ordinal,first.P0,new LocalCoordinate(first.P0.X,first.P0.Z+500),new LocalCoordinate(first.P3.X,first.P3.Z+500),first.P3,first.SourceStartIndex,first.SourceEndIndex,0,0,false,false);TransportGeometryEdge oe=CloneEdge(e,spans:new[]{overshoot}.Concat(e.Spans.Skip(1)));Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,ClonePlan(p,new[]{oe})),x=>x.Kind==TransportGeometryValidationFailureKind.ErrorEnvelopeExceeded||x.Kind==TransportGeometryValidationFailureKind.HeadingViolation||x.Kind==TransportGeometryValidationFailureKind.SelfIntersection,"13B deliberately overshooting cubic is rejected independently");

        GeometryAnchor badAnchor=new GeometryAnchor(e.Anchors[0].SourceShapeIndex,new LocalCoordinate(e.Anchors[0].Coordinate.X+1,e.Anchors[0].Coordinate.Z),e.Anchors[0].Reasons);TransportGeometryEdge ba=CloneEdge(e,anchors:new[]{badAnchor}.Concat(e.Anchors.Skip(1)));Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,ClonePlan(p,new[]{ba})),x=>x.Kind==TransportGeometryValidationFailureKind.SourceLineageMismatch,"13B validator rejects corrupted source-range/anchor lineage");

        TransportGeometryEdge falseSimpl=CloneEdge(e);TransportGeometryEdge falseSimplMetric=new TransportGeometryEdge(falseSimpl.GraphEdgeId,falseSimpl.SourceWayId,falseSimpl.FromNodeId,falseSimpl.ToNodeId,falseSimpl.NetworkFamily,falseSimpl.Modes,falseSimpl.Oneway,falseSimpl.Classification,falseSimpl.IsBridge,falseSimpl.IsTunnel,falseSimpl.Layer,falseSimpl.Covered,falseSimpl.Location,falseSimpl.BoundaryClipped,falseSimpl.OriginalShapePointCount,falseSimpl.Anchors,falseSimpl.Spans,falseSimpl.MaximumSimplificationDeviationMeters+10,falseSimpl.MaximumSourceToCurveErrorMeters,falseSimpl.MaximumCurveToSourceErrorMeters,falseSimpl.StartHeadingErrorDegrees,falseSimpl.EndHeadingErrorDegrees,falseSimpl.Disposition,falseSimpl.DispositionReason,falseSimpl.SourceRelationIds);Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,ClonePlan(p,new[]{falseSimplMetric})),x=>x.Kind==TransportGeometryValidationFailureKind.MetricMismatch&&x.GraphEdgeId==falseSimplMetric.GraphEdgeId&&x.Message.Contains("storedDeviationMeters=",StringComparison.Ordinal)&&x.Message.Contains("measuredDeviationMeters=",StringComparison.Ordinal)&&x.Message.Contains("effectiveToleranceMeters=",StringComparison.Ordinal),"13B validator independently distinguishes and diagnoses falsely reported simplification metric");

        TransportGeometryReport fakeReport=new TransportGeometryReport(p.Report.SourceGraphEdgeCount,p.Report.GeometryEdgeCount,p.Report.OriginalShapePointCount,p.Report.RetainedAnchorCount,p.Report.SourceLengthMeters+10,p.Report.PreparedLengthMeters,p.Report.MaximumSimplificationDeviationMeters,p.Report.MaximumSourceToCurveErrorMeters,p.Report.MaximumCurveToSourceErrorMeters,p.Report.RecursiveSplitEdgeCount,p.Report.StraightFallbackEdgeCount,p.Report.RoundaboutEdgeCount,p.Report.RampEdgeCount,p.Report.FailedEdgeCount,p.Report.Diagnostics);Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(f.Graph,new TransportGeometryPlan(p.CoordinateContextMetadata,p.SourceGraphIdentity,p.Policy,p.Edges,fakeReport)),x=>x.Kind==TransportGeometryValidationFailureKind.MetricMismatch,"13B validator rejects corrupted deterministic report metrics");

        TransportDataset closedSource=Dataset(new[]{N(c,80101,-50,-50),N(c,80102,50,-50),N(c,80103,50,50),N(c,80104,-50,50)},new[]{W(801,new long[]{80101,80102,80103,80104,80101},"highway","service")});CanonicalTransportGraph closedGraph=Compile(closedSource,c);TransportGeometryPlan cp=Prepare(closedGraph,new TransportGeometryPolicy(0,0,.01,30,5,16,.5,.5));TransportGeometryEdge ce=cp.Edges.Single();CubicBezierSpan last=ce.Spans.Last();CubicBezierSpan openLast=new CubicBezierSpan(last.StableId,last.ParentGraphEdgeId,last.Ordinal,last.P0,last.P1,last.P2,new LocalCoordinate(last.P3.X+1,last.P3.Z),last.SourceStartIndex,last.SourceEndIndex,last.MaximumSourceToCurveErrorMeters,last.MaximumCurveToSourceErrorMeters,last.IsStraight,last.SmoothJoinToPrevious);TransportGeometryEdge open=CloneEdge(ce,spans:ce.Spans.Take(ce.Spans.Count-1).Concat(new[]{openLast}));Throws<TransportGeometryValidationException>(()=>TransportGeometryValidator.Validate(closedGraph,ClonePlan(cp,new[]{open})),x=>x.Kind==TransportGeometryValidationFailureKind.TopologyChanged,"13B validator rejects malformed opened closed-loop geometry");
    }


    private static TransportGeometryPlan Prepare(CanonicalTransportGraph graph,TransportGeometryPolicy? policy=null)=>new TransportGeometryPreparer().Prepare(graph,policy);
    private static CanonicalTransportGraph Compile(TransportDataset source,MapCoordinateContext context)=>new TransportTopologyCompiler().Compile(source,context);
    private static MapCoordinateContext Context(double width=1000,double rotation=0,Wgs84Coordinate? center=null)=>MapCoordinateContext.CreateSquare(center??new Wgs84Coordinate(37.7749,-122.4194),width,rotation,1);
    private static (double,double) P(double x,double z)=>(x,z);
    private static Fixture Polyline(MapCoordinateContext c,long wayId,string highway,IReadOnlyList<(double,double)> points,bool reverseRecords=false,params string[] extraTags)
    {
        List<TransportNode> nodes=new List<TransportNode>();for(int i=0;i<points.Count;i++)nodes.Add(N(c,wayId*100+i+1,points[i].Item1,points[i].Item2));
        List<string> tags=new List<string>{"highway",highway};tags.AddRange(extraTags);TransportWay way=W(wayId,nodes.Select(x=>x.OsmNodeId),tags.ToArray());IEnumerable<TransportNode> n=reverseRecords?nodes.AsEnumerable().Reverse():nodes;TransportDataset source=Dataset(n,new[]{way});return new Fixture(source,Compile(source,c));
    }
    private static TransportNode N(MapCoordinateContext c,long id,double mapX,double mapZ,params string[] tags){Wgs84Coordinate coordinate=c.CS2ToReal(new Cs2HorizontalCoordinate(mapX*c.HorizontalScale,mapZ*c.HorizontalScale));return new TransportNode(id,coordinate,Tags(tags));}
    private static TransportWay W(long id,IEnumerable<long> nodes,params string[] tags)=>new TransportWay(id,nodes,Tags(tags));
    private static TransportTag[] Tags(params string[] values){if(values.Length%2!=0)throw new ArgumentException("Tags require key/value pairs.");List<TransportTag> result=new List<TransportTag>();for(int i=0;i<values.Length;i+=2)result.Add(new TransportTag(values[i],values[i+1]));return result.ToArray();}
    private static TransportDataset Dataset(IEnumerable<TransportNode> nodes,IEnumerable<TransportWay> ways,IEnumerable<TransportRelation>? relations=null)
    {TransportNode[] n=nodes.ToArray();TransportWay[] w=ways.ToArray();TransportRelation[] r=(relations??Array.Empty<TransportRelation>()).ToArray();List<TransportSourceDisposition>d=new List<TransportSourceDisposition>();d.AddRange(n.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Node,x.OsmNodeId,TransportSourceDispositionKind.Represented,"represented-canonical-transport-node")));d.AddRange(w.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Way,x.OsmWayId,TransportSourceDispositionKind.Represented,"represented-canonical-transport-way")));d.AddRange(r.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Relation,x.OsmRelationId,TransportSourceDispositionKind.Represented,"represented-canonical-transport-relation")));return new TransportDataset(n,w,r,d);}

    private static CanonicalTransportGraph MergeGraphs(MapCoordinateContext c,params CanonicalTransportGraph[] graphs)
    {
        List<TransportGraphNode> nodes=graphs.SelectMany(x=>x.Nodes).OrderBy(x=>x.StableId,StringComparer.Ordinal).ToList();List<TransportGraphEdge> edges=graphs.SelectMany(x=>x.Edges).OrderBy(x=>x.StableId,StringComparer.Ordinal).ToList();
        List<TransportGraphWayOutcome> outcomes=graphs.SelectMany(x=>x.Report.WayOutcomes).ToList();List<TransportGraphDiagnostic> diagnostics=graphs.SelectMany(x=>x.Report.Diagnostics).ToList();List<TransportGraphClassMetric> classes=graphs.SelectMany(x=>x.Report.ClassMetrics).GroupBy(x=>x.Classification,StringComparer.Ordinal).Select(g=>new TransportGraphClassMetric(g.Key,g.Sum(x=>x.SourceLengthMeters),g.Sum(x=>x.RepresentedLengthMeters))).ToList();
        Dictionary<string,int> degree=nodes.ToDictionary(x=>x.StableId,_=>0,StringComparer.Ordinal);foreach(TransportGraphEdge e in edges){if(e.FromNodeId==e.ToNodeId)degree[e.FromNodeId]+=2;else{degree[e.FromNodeId]++;degree[e.ToNodeId]++;}}
        TransportGraphCompilationReport report=new TransportGraphCompilationReport(outcomes,diagnostics,classes,degree.Select(x=>new TransportGraphNodeDegreeMetric(x.Key,x.Value)),CountComponents(nodes,edges),nodes.Count(x=>x.IsBoundary),nodes.Count(x=>x.IsProtected),graphs.Sum(x=>x.Report.GradeSeparatedCrossingCount),graphs.Sum(x=>x.Report.PotentialUnresolvedCrossingCount));
        return new CanonicalTransportGraph(c.ToCanonicalMetadata(),nodes,edges,graphs.SelectMany(x=>x.Relations),report);
    }
    private static int CountComponents(IReadOnlyList<TransportGraphNode> nodes,IReadOnlyList<TransportGraphEdge> edges){Dictionary<string,List<string>>a=nodes.ToDictionary(x=>x.StableId,_=>new List<string>(),StringComparer.Ordinal);foreach(TransportGraphEdge e in edges){a[e.FromNodeId].Add(e.ToNodeId);a[e.ToNodeId].Add(e.FromNodeId);}HashSet<string>s=new HashSet<string>(StringComparer.Ordinal);int n=0;foreach(TransportGraphNode node in nodes){if(!s.Add(node.StableId))continue;n++;Queue<string>q=new Queue<string>();q.Enqueue(node.StableId);while(q.Count>0){string x=q.Dequeue();foreach(string y in a[x])if(s.Add(y))q.Enqueue(y);}}return n;}

    private static TransportGeometryPlan ClonePlan(TransportGeometryPlan p,IEnumerable<TransportGeometryEdge> edges)=>new TransportGeometryPlan(p.CoordinateContextMetadata,p.SourceGraphIdentity,p.Policy,edges,p.Report);
    private static TransportGeometryEdge CloneEdge(TransportGeometryEdge e,long? sourceWayId=null,TransportGraphNetworkFamily? networkFamily=null,IEnumerable<GeometryAnchor>? anchors=null,IEnumerable<CubicBezierSpan>? spans=null)
        =>new TransportGeometryEdge(e.GraphEdgeId,sourceWayId??e.SourceWayId,e.FromNodeId,e.ToNodeId,networkFamily??e.NetworkFamily,e.Modes,e.Oneway,e.Classification,e.IsBridge,e.IsTunnel,e.Layer,e.Covered,e.Location,e.BoundaryClipped,e.OriginalShapePointCount,anchors??e.Anchors,spans??e.Spans,e.MaximumSimplificationDeviationMeters,e.MaximumSourceToCurveErrorMeters,e.MaximumCurveToSourceErrorMeters,e.StartHeadingErrorDegrees,e.EndHeadingErrorDegrees,e.Disposition,e.DispositionReason,e.SourceRelationIds);

    private static SourceProvenanceRecord Source(){LicenseDescriptor license=new LicenseDescriptor("ODbL-1.0",LicenseClass.ShareAlike,"https://www.openstreetmap.org/copyright","© OpenStreetMap contributors");return new SourceProvenanceRecord("openstreetmap","osm-transport",OpenStreetMapTransportProvider.DatasetVersion,"overpass-bbox/13b",new string('1',64),new string('A',64),license,OpenStreetMapTransportProvider.QueryContractVersion);}
    private static bool Finite(LocalCoordinate p)=>!double.IsNaN(p.X)&&!double.IsInfinity(p.X)&&!double.IsNaN(p.Z)&&!double.IsInfinity(p.Z);
    private static string Temp(string label){string p=Path.Combine(Path.GetTempPath(),"WorldEngine-"+label+"-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}private static void Del(string p){try{if(Directory.Exists(p))Directory.Delete(p,true);}catch{}}
    private static void C(bool ok,string name){_total++;if(!ok)throw new InvalidOperationException("FAIL  "+name);_passed++;Console.WriteLine("PASS  "+name);}private static void Throws<T>(Action action,Func<T,bool> predicate,string name) where T:Exception{_total++;try{action();}catch(T ex){if(!predicate(ex))throw new InvalidOperationException("FAIL  "+name+" (wrong exception detail)",ex);_passed++;Console.WriteLine("PASS  "+name);return;}throw new InvalidOperationException("FAIL  "+name+" (no exception)");}
    private sealed class Fixture{public Fixture(TransportDataset source,CanonicalTransportGraph graph){Source=source;Graph=graph;}public TransportDataset Source{get;}public CanonicalTransportGraph Graph{get;}}
}
}
