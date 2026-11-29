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
using WorldEngine.Core.Transport.Topology;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.OSM;

namespace WorldEngine.Core.Tests
{
internal static class Checkpoint13ATopologyTests
{
    private static int _passed, _total;
    private static readonly DateTimeOffset FixedCreated = new DateTimeOffset(2026, 8, 16, 8, 30, 0, TimeSpan.Zero);

    public static int Run()
    {
        CoreGraphTests();
        IntersectionTests();
        GradeSeparationTests();
        DualRampRoundaboutTests();
        MultimodalAndProtectionTests();
        BoundaryTests();
        RelationTests();
        ValidationTests();

        Console.WriteLine("Checkpoint 13A grade-aware topology tests: PASS (" + _passed + "/" + _total + ")");
        return _total;
    }

    private static void CoreGraphTests()
    {
        MapCoordinateContext context = Context();
        TransportDataset source = Dataset(
            new[] { N(context,1,-100,0), N(context,2,0,20), N(context,3,100,0) },
            new[] { W(100,new long[]{1,2,3},"highway","residential","name","Main Street","ref","R1") });
        CanonicalTransportGraph graph = Compile(source, context);
        C(graph.Edges.Count == 1, "13A simple residential way compiles to one unsimplified topology edge");
        C(graph.Nodes.Count == 2, "13A only protected source endpoints become graph nodes on a simple way");
        C(graph.Nodes.Any(x => x.SourceNodeId == 1) && graph.Nodes.Any(x => x.SourceNodeId == 3), "13A source endpoint identity is preserved");
        C(graph.Edges[0].SourceWayId == 100 && graph.Edges[0].StableId == "osm:way:100:part:000000", "13A source way lineage and deterministic edge identity are preserved");
        C(graph.Edges[0].Shape.Count == 3 && graph.Edges[0].Shape[1].SourceNodeId == 2, "13A ordered full-resolution interior source shape is preserved");
        C(graph.Edges[0].Shape.Select(x => x.SourceNodeId).SequenceEqual(new long?[]{1,2,3}), "13A no shape simplification occurs");
        C(graph.Nodes.All(x => x.StableId.StartsWith("osm:node:",StringComparison.Ordinal)), "13A deterministic source graph-node IDs are human-debuggable");
        C(graph.Report.WayOutcomes.Single(x=>x.SourceWayId==100).Outcome == TransportGraphCompilationOutcomeKind.Represented, "13A represented source way receives explicit compilation outcome");
        C(graph.Report.SourceLengthMeters > 0 && graph.Report.RepresentedLengthMeters > 0, "13A source and represented length metrics are populated");
        C(Math.Abs(graph.Report.SourceLengthMeters-graph.Report.RepresentedLengthMeters) < 1e-5, "13A fully in-bounds source length is fully represented");

        TransportDataset reordered = Dataset(
            new[] { N(context,3,100,0), N(context,2,0,20), N(context,1,-100,0) },
            new[] { W(100,new long[]{1,2,3},"ref","R1","name","Main Street","highway","residential") });
        CanonicalTransportGraph graph2 = Compile(reordered, context);
        C(graph.ToCanonicalMetadata() == graph2.ToCanonicalMetadata(), "13A semantically irrelevant source record/tag order yields identical graph");
        C(graph.Nodes.Select(x=>x.StableId).SequenceEqual(graph2.Nodes.Select(x=>x.StableId)), "13A deterministic graph node ordering is ordinal stable");
        C(graph.Edges.Select(x=>x.StableId).SequenceEqual(graph2.Edges.Select(x=>x.StableId)), "13A deterministic graph edge ordering is ordinal stable");

        CultureInfo old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            CanonicalTransportGraph cultureGraph = Compile(reordered, context);
            C(cultureGraph.ToCanonicalMetadata() == graph.ToCanonicalMetadata(), "13A graph compilation is locale independent");
        }
        finally { CultureInfo.CurrentCulture = old; }

        MapCoordinateContext rotated = Context(rotation:27);
        TransportDataset rotatedSource = Dataset(
            new[] { N(rotated,1,-100,0), N(rotated,2,100,0) },
            new[] { W(200,new long[]{1,2},"highway","primary") });
        CanonicalTransportGraph rotatedGraph = Compile(rotatedSource, rotated);
        LocalCoordinate expected = rotated.RealToLocal(rotatedSource.GetNode(1).Coordinate);
        C(Distance(rotatedGraph.GetNode("osm:node:1:family:road").Coordinate, expected) < 1e-6, "13A non-zero map rotation uses exact MapCoordinateContext projection authority");
        C(rotatedGraph.CoordinateContextMetadata == rotated.ToCanonicalMetadata(), "13A graph records exact canonical coordinate-context metadata");

        TransportDataset reverseSource = Dataset(
            new[] { N(context,10,-80,-80), N(context,11,80,-80) },
            new[] { W(201,new long[]{10,11},"highway","secondary","oneway","-1") });
        CanonicalTransportGraph reverseGraph = Compile(reverseSource, context);
        C(reverseGraph.Edges[0].Oneway==TransportOnewayDirection.Reverse, "13A oneway=-1 remains explicit reverse routing semantics");
        C(reverseGraph.Edges[0].Shape.Select(x=>x.SourceNodeId).SequenceEqual(new long?[]{10,11}), "13A oneway=-1 does not rewrite source geometry order");

        TransportDataset repeated = Dataset(
            new[] { N(context,20,-80,-120), N(context,21,0,-120), N(context,22,80,-120) },
            new[] { W(202,new long[]{20,21,21,22},"highway","residential") });
        CanonicalTransportGraph repeatedGraph = Compile(repeated, context);
        C(repeatedGraph.Edges.Count==1&&repeatedGraph.Report.WayOutcomes.Single().Outcome==TransportGraphCompilationOutcomeKind.Represented, "13A repeated consecutive OSM node reference is handled without fabricating zero-length topology edge");
        C(repeatedGraph.Report.Diagnostics.Any(x=>x.Code=="repeated-source-node-reference-normalized"), "13A repeated consecutive source-node normalization is explicitly diagnosed rather than silently dropping a source occurrence");

        TransportDataset distinctCoincidentInWay=Dataset(
            new[]{N(context,25,-100,0),N(context,26,-100,0),N(context,27,100,0)},
            new[]{W(106,new long[]{25,26,27},"highway","residential")});
        Throws<TransportTopologyCompilationException>(()=>Compile(distinctCoincidentInWay,context),x=>x.FailureKind==TransportTopologyCompilationFailureKind.InvalidSourceGeometry,"13A distinct OSM node identities at one coordinate fail explicitly instead of being silently merged or discarded");

        TransportDataset closed = Dataset(
            new[] { N(context,30,-40,-160), N(context,31,0,-120), N(context,32,40,-160) },
            new[] { W(203,new long[]{30,31,32,30},"highway","service") });
        CanonicalTransportGraph closedGraph = Compile(closed, context);
        C(closedGraph.Edges.Count==1&&closedGraph.Edges[0].FromNodeId==closedGraph.Edges[0].ToNodeId, "13A closed source way remains a nonzero loop edge when no interior topology split is required");

        TransportDataset degenerate = Dataset(
            new[] { N(context,40,0,-200) },
            new[] { W(204,new long[]{40,40},"highway","residential") });
        Throws<TransportTopologyCompilationException>(()=>Compile(degenerate,context),x=>x.FailureKind==TransportTopologyCompilationFailureKind.InvalidSourceGeometry,"13A way with only one distinct projected point fails explicitly");

        TransportDataset invalidLayer = Dataset(
            new[] { N(context,50,-50,-220), N(context,51,50,-220) },
            new[] { W(205,new long[]{50,51},"highway","primary","layer","not-a-number") });
        Throws<TransportTopologyCompilationException>(()=>Compile(invalidLayer,context),x=>x.FailureKind==TransportTopologyCompilationFailureKind.InvalidSourceGeometry,"13A nonnumeric layer semantics fail closed instead of silently becoming layer zero");

        TransportDataset normalizedLayers = Dataset(
            new[] { N(context,52,-50,-240), N(context,53,0,-240), N(context,54,50,-240) },
            new[] { W(206,new long[]{52,53},"highway","service","tunnel","yes","layer","−3"), W(207,new long[]{53,54},"highway","footway","layer","0.5") });
        CanonicalTransportGraph normalizedLayerGraph = Compile(normalizedLayers, context);
        C(normalizedLayers.GetWay(206).Semantics.LayerRaw=="−3"&&normalizedLayers.GetWay(206).Semantics.Layer==-3&&normalizedLayers.GetWay(207).Semantics.LayerRaw=="0.5"&&normalizedLayers.GetWay(207).Semantics.Layer==1&&normalizedLayerGraph.Edges.Count==2,"13A Unicode-minus layers remain exact and finite fractional OSM layers receive a deterministic nonzero grade bucket while raw evidence is preserved");
    }

    private static void IntersectionTests()
    {
        MapCoordinateContext c = Context();
        TransportDataset t = Dataset(
            new[]{N(c,1,-100,0),N(c,2,0,0),N(c,3,100,0),N(c,4,0,-100)},
            new[]{W(100,new long[]{1,2,3},"highway","primary"),W(101,new long[]{4,2},"highway","residential")});
        CanonicalTransportGraph tg = Compile(t,c);
        TransportGraphNode junction = tg.GetNode("osm:node:2:family:road");
        C((junction.ProtectedReasons & ProtectedNodeReason.SharedSourceNode)!=0, "13A shared OSM road node is protected as source topology");
        C((junction.ProtectedReasons & ProtectedNodeReason.Intersection)!=0, "13A shared OSM road node creates a real topology intersection");
        C(Degree(tg,junction.StableId)==3, "13A T-junction graph degree is preserved");
        C(tg.GetEdgesForSourceWay(100).Count==2 && tg.GetEdgesForSourceWay(101).Count==1, "13A source ways split only at topology-significant shared node");

        TransportDataset four = Dataset(
            new[]{N(c,1,-100,0),N(c,2,0,0),N(c,3,100,0),N(c,4,0,-100),N(c,5,0,100)},
            new[]{W(110,new long[]{1,2,3},"highway","primary"),W(111,new long[]{4,2,5},"highway","secondary")});
        CanonicalTransportGraph fg=Compile(four,c);
        C(Degree(fg,"osm:node:2:family:road")==4, "13A four-way shared-node intersection degree is preserved");

        TransportDataset crossing = Dataset(
            new[]{N(c,10,-100,0),N(c,11,100,0),N(c,12,0,-100),N(c,13,0,100)},
            new[]{W(120,new long[]{10,11},"highway","primary"),W(121,new long[]{12,13},"highway","primary")});
        CanonicalTransportGraph cg=Compile(crossing,c);
        C(cg.Report.ConnectedComponentCount==2, "13A geometrically crossing roads with distinct OSM nodes remain disconnected");
        C(!cg.Nodes.Select(x=>x.SourceNodeId).Where(x=>x.HasValue).GroupBy(x=>x.GetValueOrDefault()).Any(g=>g.Count()>1), "13A geometric crossing does not fabricate a shared source node");
        C(cg.Report.PotentialUnresolvedCrossingCount>=1, "13A disconnected same-grade geometric crossing is surfaced diagnostically rather than auto-connected");

        TransportDataset near = Dataset(
            new[]{N(c,20,-20,0),N(c,21,0,0),N(c,22,0.25,0),N(c,23,20,0)},
            new[]{W(130,new long[]{20,21},"highway","residential"),W(131,new long[]{22,23},"highway","residential")});
        CanonicalTransportGraph ng=Compile(near,c);
        C(ng.Report.ConnectedComponentCount==2, "13A near-miss endpoints remain disconnected without proximity snap");
        C(ng.Nodes.Any(x=>x.SourceNodeId==21)&&ng.Nodes.Any(x=>x.SourceNodeId==22), "13A nearby distinct OSM endpoint identities remain distinct");

        TransportDataset coincident = Dataset(
            new[]{N(c,30,-10,0),N(c,31,10,0),N(c,32,-10,0),N(c,33,10,0)},
            new[]{W(140,new long[]{30,31},"highway","residential"),W(141,new long[]{32,33},"highway","residential")});
        CanonicalTransportGraph co=Compile(coincident,c);
        C(co.Report.ConnectedComponentCount==2, "13A coincident-but-distinct OSM chains remain topologically separate");
        C(co.Nodes.Count==4, "13A identical coordinates never collapse different OSM node IDs");


        TransportDataset selfJunction=Dataset(
            new[]{N(c,40,-100,0),N(c,41,0,0),N(c,42,0,50),N(c,43,100,0)},
            new[]{W(142,new long[]{40,41,42,41,43},"highway","residential")});
        CanonicalTransportGraph sj=Compile(selfJunction,c);
        C((sj.GetNode("osm:node:41:family:road").ProtectedReasons&ProtectedNodeReason.Intersection)!=0, "13A nonconsecutive repeated source node within one way is protected as a self-junction");
        C(Degree(sj,"osm:node:41:family:road")==4, "13A self-junction repeated-node topology preserves four incident source traversals without geometry snapping");
    }

    private static void GradeSeparationTests()
    {
        MapCoordinateContext c=Context();
        TransportDataset bridgeCross=Dataset(
            new[]{N(c,1,-100,0),N(c,2,100,0),N(c,3,0,-100),N(c,4,0,100)},
            new[]{W(200,new long[]{1,2},"highway","primary","bridge","yes","layer","1"),W(201,new long[]{3,4},"highway","secondary")});
        CanonicalTransportGraph bg=Compile(bridgeCross,c);
        C(bg.Report.ConnectedComponentCount==2, "13A bridge over surface road remains disconnected without shared source topology");
        C(bg.Report.GradeSeparatedCrossingCount>=1, "13A bridge/surface geometric crossing is counted as grade separated");
        C(bg.GetEdgesForSourceWay(200)[0].IsBridge && bg.GetEdgesForSourceWay(200)[0].Layer==1, "13A bridge and positive-layer semantics survive graph compilation");

        TransportDataset tunnelCross=Dataset(
            new[]{N(c,11,-100,0),N(c,12,100,0),N(c,13,0,-100),N(c,14,0,100)},
            new[]{W(210,new long[]{11,12},"highway","primary","tunnel","yes","layer","-1"),W(211,new long[]{13,14},"highway","secondary")});
        CanonicalTransportGraph tug=Compile(tunnelCross,c);
        C(tug.Report.ConnectedComponentCount==2, "13A tunnel under surface road remains disconnected");
        C(tug.GetEdgesForSourceWay(210)[0].IsTunnel && tug.GetEdgesForSourceWay(210)[0].Layer==-1, "13A tunnel and negative-layer semantics survive graph compilation");

        TransportDataset layerCross=Dataset(
            new[]{N(c,21,-100,0),N(c,22,100,0),N(c,23,0,-100),N(c,24,0,100)},
            new[]{W(220,new long[]{21,22},"highway","primary","layer","2"),W(221,new long[]{23,24},"highway","secondary","layer","-2")});
        CanonicalTransportGraph lg=Compile(layerCross,c);
        C(lg.Report.ConnectedComponentCount==2, "13A same-XZ source ways at different layers remain distinct");
        C(lg.Report.GradeSeparatedCrossingCount>=1, "13A explicit different-layer crossing is detected as grade separated");

        TransportDataset bridgeTransition=Dataset(
            new[]{N(c,31,-100,0),N(c,32,0,0),N(c,33,100,0)},
            new[]{W(230,new long[]{31,32},"highway","primary","bridge","yes","layer","1"),W(231,new long[]{32,33},"highway","primary")});
        CanonicalTransportGraph bt=Compile(bridgeTransition,c);
        TransportGraphNode transition=bt.GetNode("osm:node:32:family:road");
        C((transition.ProtectedReasons&ProtectedNodeReason.BridgeTransition)!=0, "13A bridge portal/source transition is explicitly protected");
        C((transition.ProtectedReasons&ProtectedNodeReason.LayerTransition)!=0, "13A bridge layer transition is explicitly protected");
        TransportDataset bridgeTunnelEndpoint=Dataset(
            new[]{N(c,35,-100,0),N(c,36,0,0),N(c,37,100,0)},
            new[]{W(232,new long[]{35,36},"highway","motorway","tunnel","yes","layer","-1"),W(233,new long[]{36,37},"highway","motorway","bridge","yes","layer","2")});
        CanonicalTransportGraph bte=Compile(bridgeTunnelEndpoint,c);
        TransportDataset bridgeInteriorAccess=Dataset(
            new[]{N(c,38,-100,0),N(c,39,0,0),N(c,40,100,0),N(c,44,0,100)},
            new[]{W(234,new long[]{38,39,40},"highway","footway","bridge","yes","layer","2"),W(235,new long[]{39,44},"highway","steps","level","2;0")});
        CanonicalTransportGraph bia=Compile(bridgeInteriorAccess,c);
        TransportDataset boardwalkInteriorJunction=Dataset(
            new[]{N(c,45,-100,0),N(c,46,0,0),N(c,47,100,0),N(c,48,0,-100),N(c,49,0,100)},
            new[]{W(236,new long[]{45,46,47},"highway","footway","bridge","boardwalk"),W(237,new long[]{48,46,49},"highway","footway")});
        CanonicalTransportGraph bij=Compile(boardwalkInteriorJunction,c);
        C(bt.Report.ConnectedComponentCount==1 && bte.Report.ConnectedComponentCount==1
            && (bte.GetNode("osm:node:36:family:road").ProtectedReasons&(ProtectedNodeReason.BridgeTransition|ProtectedNodeReason.TunnelTransition))==(ProtectedNodeReason.BridgeTransition|ProtectedNodeReason.TunnelTransition)
            && bia.Report.ConnectedComponentCount==1
            && (bia.GetNode("osm:node:39:family:path").ProtectedReasons&ProtectedNodeReason.BridgeTransition)!=0
            && bij.Report.ConnectedComponentCount==1
            && (bij.GetNode("osm:node:46:family:path").ProtectedReasons&ProtectedNodeReason.BridgeTransition)!=0,
            "13A valid endpoint, bridge/tunnel, and same-class structural access transitions remain connected and protected");

        TransportDataset tunnelTransition=Dataset(
            new[]{N(c,41,-100,0),N(c,42,0,0),N(c,43,100,0)},
            new[]{W(240,new long[]{41,42},"highway","primary","tunnel","yes","layer","-1"),W(241,new long[]{42,43},"highway","primary")});
        CanonicalTransportGraph tt=Compile(tunnelTransition,c);
        C((tt.GetNode("osm:node:42:family:road").ProtectedReasons&ProtectedNodeReason.TunnelTransition)!=0, "13A tunnel portal/source transition is explicitly protected");

        TransportDataset layerTransition=Dataset(
            new[]{N(c,51,-100,0),N(c,52,0,0),N(c,53,100,0)},
            new[]{W(250,new long[]{51,52},"highway","primary","layer","1"),W(251,new long[]{52,53},"highway","primary","layer","0")});
        CanonicalTransportGraph lt=Compile(layerTransition,c);
        TransportDataset unknownInteriorLayer=Dataset(
            new[]{N(c,75,-100,0),N(c,76,0,0),N(c,77,100,0),N(c,78,0,-100),N(c,79,0,100)},
            new[]{W(266,new long[]{75,76,77},"highway","cycleway","layer","1"),W(267,new long[]{78,76,79},"highway","footway")});
        CanonicalTransportGraph uil=Compile(unknownInteriorLayer,c);
        TransportDataset tunnelInteriorLayerJunction=Dataset(
            new[]{N(c,86,-100,0),N(c,87,0,0),N(c,88,100,0),N(c,89,0,-100),N(c,90,0,100)},
            new[]{W(268,new long[]{86,87,88},"highway","footway","tunnel","yes","layer","-2"),W(269,new long[]{89,87,90},"highway","footway","tunnel","yes","layer","-1")});
        CanonicalTransportGraph til=Compile(tunnelInteriorLayerJunction,c);
        C((lt.GetNode("osm:node:52:family:road").ProtectedReasons&ProtectedNodeReason.LayerTransition)!=0
            && (uil.GetNode("osm:node:76:family:path").ProtectedReasons&ProtectedNodeReason.LayerTransition)!=0
            && til.Report.ConnectedComponentCount==1
            && (til.GetNode("osm:node:87:family:path").ProtectedReasons&ProtectedNodeReason.LayerTransition)!=0,
            "13A explicit layer transitions are protected, omitted layers remain unknown, and exact shared interior tunnel junctions may transition between underground layers");

        TransportDataset semanticTransition=Dataset(
            new[]{N(c,54,-100,0),N(c,55,0,0),N(c,56,100,0)},
            new[]{W(252,new long[]{54,55},"highway","primary","covered","yes","location","underground"),W(253,new long[]{55,56},"highway","primary","location","surface")});
        CanonicalTransportGraph st=Compile(semanticTransition,c);
        C((st.GetNode("osm:node:55:family:road").ProtectedReasons&ProtectedNodeReason.GradeSemanticTransition)!=0, "13A covered/location endpoint grade-semantic transition is explicitly protected");
        TransportDataset explicitFalseCovered=Dataset(
            new[]{N(c,70,-100,0),N(c,71,0,0),N(c,72,100,0),N(c,73,0,-100),N(c,74,0,100)},
            new[]{W(264,new long[]{70,71,72},"highway","residential"),W(265,new long[]{73,71,74},"highway","primary","covered","no","location","surface")});
        CanonicalTransportGraph ef=Compile(explicitFalseCovered,c);
        TransportDataset coveredInteriorAccess=Dataset(
            new[]{N(c,75,-100,0),N(c,76,0,0),N(c,77,100,0),N(c,78,0,-100),N(c,79,0,100)},
            new[]{W(266,new long[]{75,76,77},"highway","footway","covered","yes"),W(267,new long[]{78,76,79},"highway","footway")});
        CanonicalTransportGraph cia=Compile(coveredInteriorAccess,c);
        C(st.Report.ConnectedComponentCount==1 && ef.Report.ConnectedComponentCount==1 && cia.Report.ConnectedComponentCount==1
            && (cia.GetNode("osm:node:76:family:path").ProtectedReasons&ProtectedNodeReason.GradeSemanticTransition)!=0,
            "13A valid endpoint transitions remain connected, surface false forms normalize, and covered-only shared access remains connected and protected");

        TransportDataset coveredCross=Dataset(
            new[]{N(c,57,-100,0),N(c,58,100,0),N(c,59,0,-100),N(c,60,0,100)},
            new[]{W(254,new long[]{57,58},"highway","primary","covered","yes"),W(255,new long[]{59,60},"highway","secondary")});
        CanonicalTransportGraph cg=Compile(coveredCross,c);
        C(cg.Report.GradeSeparatedCrossingCount>=1, "13A covered/location grade semantics classify a source-disconnected geometric crossing as grade separated");

        MapCoordinateContext large=Context(width:114688);
        TransportDataset longCross=Dataset(
            new[]{N(large,91,-50000,-50000),N(large,92,50000,50000),N(large,93,-50000,50000),N(large,94,50000,-50000)},
            new[]{W(256,new long[]{91,92},"highway","primary","bridge","yes"),W(257,new long[]{93,94},"highway","secondary")});
        CanonicalTransportGraph longGraph=Compile(longCross,large);
        C(longGraph.Report.GradeSeparatedCrossingCount>=1, "13A deterministic spatial crossing index covers long large-map segments without O(N^2) bounding-box expansion or skipped diagnostics");

        TransportDataset conflict=Dataset(
            new[]{N(c,61,-100,0),N(c,62,0,0),N(c,63,100,0),N(c,64,0,-100),N(c,65,0,100)},
            new[]{W(260,new long[]{61,62,63},"highway","primary","bridge","yes","layer","1"),W(261,new long[]{64,62,65},"highway","secondary")});
        Throws<TransportTopologyCompilationException>(()=>Compile(conflict,c),x=>x.FailureKind==TransportTopologyCompilationFailureKind.ContradictoryGradeTopology,"13A contradictory interior shared-node grade semantics fail explicitly instead of guessing");

        TransportDataset coveredConflict=Dataset(
            new[]{N(c,81,-100,0),N(c,82,0,0),N(c,83,100,0),N(c,84,0,-100),N(c,85,0,100)},
            new[]{W(262,new long[]{81,82,83},"highway","primary","covered","yes","location","underground"),W(263,new long[]{84,82,85},"highway","secondary","location","surface")});
        Throws<TransportTopologyCompilationException>(()=>Compile(coveredConflict,c),x=>x.FailureKind==TransportTopologyCompilationFailureKind.ContradictoryGradeTopology,"13A contradictory interior covered/location topology fails explicitly instead of guessing");
    }

    private static void DualRampRoundaboutTests()
    {
        MapCoordinateContext c=Context();
        TransportDataset dual=Dataset(
            new[]{N(c,1,-100,-5),N(c,2,100,-5),N(c,3,-100,5),N(c,4,100,5)},
            new[]{W(300,new long[]{1,2},"highway","primary","oneway","yes"),W(301,new long[]{3,4},"highway","primary","oneway","yes")});
        CanonicalTransportGraph dg=Compile(dual,c);
        C(dg.Report.ConnectedComponentCount==2, "13A parallel one-way dual carriageways stay separate");
        C(dg.GetEdgesForSourceWay(300)[0].Oneway==TransportOnewayDirection.Forward && dg.GetEdgesForSourceWay(301)[0].Oneway==TransportOnewayDirection.Forward, "13A dual-carriageway direction semantics are retained");
        C(dg.GetEdgesForSourceWay(300)[0].SourceWayId!=dg.GetEdgesForSourceWay(301)[0].SourceWayId, "13A dual-carriageway source lineage never collapses");

        TransportDataset dualCoincident=Dataset(
            new[]{N(c,11,-100,0),N(c,12,100,0),N(c,13,-100,0),N(c,14,100,0)},
            new[]{W(310,new long[]{11,12},"highway","primary","oneway","yes"),W(311,new long[]{13,14},"highway","primary","oneway","yes")});
        CanonicalTransportGraph dc=Compile(dualCoincident,c);
        C(dc.Report.ConnectedComponentCount==2 && dc.Nodes.Count==4, "13A coincident dual-carriageway geometry does not collapse source identities");

        TransportDataset ramp=Dataset(
            new[]{N(c,21,-100,0),N(c,22,0,0),N(c,23,100,0),N(c,24,-20,-80)},
            new[]{W(320,new long[]{21,22,23},"highway","motorway","oneway","yes"),W(321,new long[]{24,22},"highway","motorway_link","oneway","yes")});
        CanonicalTransportGraph rg=Compile(ramp,c);
        C(rg.GetEdgesForSourceWay(321).Single().Classification=="highway:motorway_link", "13A motorway_link remains a first-class graph edge");
        C(Degree(rg,"osm:node:22:family:road")==3, "13A ramp connectivity derives from exact shared OSM node topology");

        TransportDataset nearRamp=Dataset(
            new[]{N(c,31,-100,0),N(c,32,100,0),N(c,33,-20,-80),N(c,34,0.25,0)},
            new[]{W(330,new long[]{31,32},"highway","motorway"),W(331,new long[]{33,34},"highway","motorway_link")});
        CanonicalTransportGraph nr=Compile(nearRamp,c);
        C(nr.Report.ConnectedComponentCount==2, "13A ramp near a mainline is not connected without source topology");

        TransportDataset roundabout=Dataset(
            new[]{N(c,41,-40,0),N(c,42,0,40),N(c,43,40,0),N(c,44,0,-40),N(c,45,0,100)},
            new[]{W(340,new long[]{41,42,43,44,41},"highway","tertiary","junction","roundabout"),W(341,new long[]{45,42},"highway","secondary")});
        CanonicalTransportGraph ro=Compile(roundabout,c);
        C(ro.GetEdgesForSourceWay(340).Count==2, "13A roundabout remains a loop split only at protected connector/source endpoint");
        C(ro.GetEdgesForSourceWay(340).All(x=>x.Oneway==TransportOnewayDirection.Forward), "13A roundabout one-way direction is retained");
        C((ro.GetNode("osm:node:42:family:road").ProtectedReasons&ProtectedNodeReason.RoundaboutConnector)!=0, "13A roundabout connector is protected");
        C(Degree(ro,"osm:node:42:family:road")==3, "13A approach road connects to the correct roundabout connector node");
        C(ro.GetEdgesForSourceWay(340).Any(x=>x.FromNodeId=="osm:node:41:family:road"&&x.ToNodeId=="osm:node:42:family:road")
          && ro.GetEdgesForSourceWay(340).Any(x=>x.FromNodeId=="osm:node:42:family:road"&&x.ToNodeId=="osm:node:41:family:road"), "13A roundabout is not collapsed to a generic center junction");
    }

    private static void MultimodalAndProtectionTests()
    {
        MapCoordinateContext c=Context();
        TransportDataset modes=Dataset(
            new[]{N(c,1,-100,-100),N(c,2,100,-100),N(c,3,-100,-50),N(c,4,100,-50),N(c,5,-100,0),N(c,6,100,0),N(c,7,-100,50),N(c,8,100,50)},
            new[]{W(400,new long[]{1,2},"railway","rail"),W(401,new long[]{3,4},"railway","tram"),W(402,new long[]{5,6},"highway","cycleway"),W(403,new long[]{7,8},"highway","footway")});
        CanonicalTransportGraph mg=Compile(modes,c);
        C(mg.GetEdgesForSourceWay(400)[0].NetworkFamily==TransportGraphNetworkFamily.Rail, "13A heavy railway source compiles to rail family");
        C(mg.GetEdgesForSourceWay(401)[0].NetworkFamily==TransportGraphNetworkFamily.Tram, "13A tram source compiles to tram family");
        C(mg.GetEdgesForSourceWay(402)[0].NetworkFamily==TransportGraphNetworkFamily.Path, "13A cycleway source compiles to path family without losing bicycle mode");
        C((mg.GetEdgesForSourceWay(402)[0].Modes&TransportModeClass.Bicycle)!=0, "13A bicycle mode identity survives graph compilation");
        C((mg.GetEdgesForSourceWay(403)[0].Modes&TransportModeClass.Pedestrian)!=0, "13A foot/path pedestrian mode identity survives graph compilation");

        TransportDataset mixedRoadTram=Dataset(
            new[]{N(c,9,-100,80),N(c,10,100,80)},
            new[]{W(404,new long[]{9,10},"highway","primary","railway","tram")});
        TransportGraphEdge mixedEdge=Compile(mixedRoadTram,c).GetEdgesForSourceWay(404)[0];
        C(mixedEdge.NetworkFamily==TransportGraphNetworkFamily.Road&&(mixedEdge.Modes&TransportModeClass.Tram)!=0, "13A mixed road/tram source way remains one road-family physical corridor while preserving explicit tram routing mode for later realization");

        TransportDataset roadRailCross=Dataset(
            new[]{N(c,11,-100,0),N(c,12,100,0),N(c,13,0,-100),N(c,14,0,100)},
            new[]{W(410,new long[]{11,12},"highway","primary"),W(411,new long[]{13,14},"railway","rail")});
        CanonicalTransportGraph rrc=Compile(roadRailCross,c);
        C(rrc.Report.ConnectedComponentCount==2, "13A road/rail geometric crossing without source topology remains disconnected");
        C(rrc.Nodes.All(x=>!x.PhysicalNodeId.Contains("fabricated",StringComparison.Ordinal)), "13A road/rail geometric crossing fabricates no physical junction");

        TransportDataset level=Dataset(
            new[]{N(c,21,-100,0),N(c,22,0,0,"railway","level_crossing"),N(c,23,100,0),N(c,24,0,-100),N(c,25,0,100)},
            new[]{W(420,new long[]{21,22,23},"highway","secondary"),W(421,new long[]{24,22,25},"railway","rail")});
        CanonicalTransportGraph lv=Compile(level,c);
        TransportGraphNode roadPort=lv.GetNode("osm:node:22:family:road");
        TransportGraphNode railPort=lv.GetNode("osm:node:22:family:rail");
        C(roadPort.PhysicalNodeId==railPort.PhysicalNodeId, "13A road/rail level crossing preserves shared physical OSM junction identity");
        C(roadPort.StableId!=railPort.StableId, "13A physical crossing uses family-specific routing nodes instead of universal modal connectivity");
        C((roadPort.ProtectedReasons&ProtectedNodeReason.RailwayCrossing)!=0 && (railPort.ProtectedReasons&ProtectedNodeReason.RailwayCrossing)!=0, "13A railway level-crossing node is protected for both routing families");
        C(lv.Report.ConnectedComponentCount==2, "13A modal routing connectivity is not accidentally made universal at a physical level crossing");

        TransportDataset protectedTransitions=Dataset(
            new[]{N(c,31,-100,0),N(c,32,0,0),N(c,33,100,0),N(c,34,0,-100)},
            new[]{W(430,new long[]{31,32},"highway","primary","name","Alpha"),W(431,new long[]{32,33},"highway","secondary","name","Beta"),W(432,new long[]{34,32},"highway","primary","name","Alpha")});
        CanonicalTransportGraph pg=Compile(protectedTransitions,c);
        ProtectedNodeReason pr=pg.GetNode("osm:node:32:family:road").ProtectedReasons;
        C((pr&ProtectedNodeReason.WayEndpoint)!=0, "13A way endpoint is protected");
        C((pr&ProtectedNodeReason.Intersection)!=0, "13A shared intersection is protected");
        C((pr&ProtectedNodeReason.ClassificationTransition)!=0, "13A road classification transition is protected");
        C((pr&ProtectedNodeReason.NameOrRefTransition)!=0, "13A meaningful name/ref transition is protected");
        C(pg.Nodes.All(x=>x.IsProtected), "13A protected topology nodes are never downgraded into removable shape-only vertices");

        TransportDataset control=Dataset(
            new[]{N(c,41,-100,0),N(c,42,0,0,"highway","traffic_signals"),N(c,43,100,0)},
            new[]{W(440,new long[]{41,42,43},"highway","primary")});
        CanonicalTransportGraph ctrl=Compile(control,c);
        C((ctrl.GetNode("osm:node:42:family:road").ProtectedReasons&ProtectedNodeReason.SourceControl)!=0, "13A source traffic-control node is explicitly protected");
    }

    private static void BoundaryTests()
    {
        MapCoordinateContext c=Context(width:1000);
        CanonicalTransportGraph west=Compile(Dataset(new[]{N(c,1,-600,0),N(c,2,0,0)},new[]{W(500,new long[]{1,2},"highway","primary")}),c);
        TransportGraphNode wn=west.Nodes.Single(x=>x.BoundarySide==TransportGraphBoundarySide.West);
        C(wn.IsBoundary && wn.BoundaryDirection==TransportGraphBoundaryDirection.Entering, "13A west boundary crossing is split at an entering synthetic node");
        C(wn.StableId=="osm:way:500:boundary:segment:000000:west:family:road", "13A synthetic west boundary-node ID is deterministic");
        C(OnBoundary(c,wn), "13A west synthetic node lies on exact canonical map boundary");

        CanonicalTransportGraph east=Compile(Dataset(new[]{N(c,11,0,0),N(c,12,600,0)},new[]{W(501,new long[]{11,12},"highway","primary")}),c);
        TransportGraphNode en=east.Nodes.Single(x=>x.BoundarySide==TransportGraphBoundarySide.East);
        C(en.BoundaryDirection==TransportGraphBoundaryDirection.Exiting, "13A east boundary crossing is split as exiting");
        C(OnBoundary(c,en), "13A east synthetic node lies on exact boundary");

        CanonicalTransportGraph north=Compile(Dataset(new[]{N(c,21,0,0),N(c,22,0,600)},new[]{W(502,new long[]{21,22},"highway","primary")}),c);
        C(north.Nodes.Single(x=>x.BoundarySide==TransportGraphBoundarySide.North).BoundaryDirection==TransportGraphBoundaryDirection.Exiting, "13A north boundary crossing is split");

        CanonicalTransportGraph south=Compile(Dataset(new[]{N(c,31,0,-600),N(c,32,0,0)},new[]{W(503,new long[]{31,32},"highway","primary")}),c);
        C(south.Nodes.Single(x=>x.BoundarySide==TransportGraphBoundarySide.South).BoundaryDirection==TransportGraphBoundaryDirection.Entering, "13A south boundary crossing is split");

        TransportDataset multiSource=Dataset(
            new[]{N(c,41,-600,0),N(c,42,0,0),N(c,43,600,0),N(c,44,0,100),N(c,45,-600,100)},
            new[]{W(504,new long[]{41,42,43,44,45},"highway","primary")});
        CanonicalTransportGraph multi=Compile(multiSource,c);
        C(multi.Nodes.Count(x=>x.IsBoundary)>=3, "13A one source way can leave and re-enter AOI with deterministic multiple boundary nodes");
        C(multi.GetEdgesForSourceWay(504).Count>=2, "13A boundary clipping preserves multiple in-AOI source runs");
        TransportGraphWayOutcome mo=multi.Report.WayOutcomes.Single(x=>x.SourceWayId==504);
        C(mo.ClippedOutsideLengthMeters>0 && mo.RepresentedLengthMeters<mo.SourceLengthMeters, "13A outside source length is explicitly accounted rather than clamped");
        C(multi.GetEdgesForSourceWay(504).All(x=>x.SourceWayId==504), "13A clipped graph edges retain exact source-way lineage");
        C(multi.GetEdgesForSourceWay(504).SelectMany(x=>x.Shape).All(x=>Math.Abs(MapX(c,x.Coordinate))<=500.00001 && Math.Abs(MapZ(c,x.Coordinate))<=500.00001), "13A clipping never clamps outside source vertices onto arbitrary border positions");

        MapCoordinateContext rotated=Context(width:1000,rotation:31);
        CanonicalTransportGraph rot=Compile(Dataset(new[]{N(rotated,51,-600,0),N(rotated,52,0,0)},new[]{W(505,new long[]{51,52},"highway","primary")}),rotated);
        C(rot.Nodes.Any(x=>x.BoundarySide==TransportGraphBoundarySide.West&&OnBoundary(rotated,x)), "13A rotated-map boundary clipping uses exact MapCoordinateContext footprint");

        MapCoordinateContext anti=Context(width:10000,center:new Wgs84Coordinate(0,179.99));
        CanonicalTransportGraph ag=Compile(Dataset(new[]{N(anti,61,-6000,0),N(anti,62,0,0),N(anti,63,6000,0)},new[]{W(506,new long[]{61,62,63},"highway","primary")}),anti);
        C(anti.AreaOfInterest.CrossesAntimeridian, "13A antimeridian test uses a genuinely wrapped canonical AOI");
        C(ag.Nodes.All(x=>Finite(x.Coordinate.X)&&Finite(x.Coordinate.Z)), "13A antimeridian topology coordinates remain finite");
        C(ag.Nodes.Count(x=>x.IsBoundary)==2, "13A antimeridian context clips locally instead of creating a near-global rectangle");

        MapCoordinateContext high=Context(width:10000,center:new Wgs84Coordinate(80,20));
        CanonicalTransportGraph hg=Compile(Dataset(new[]{N(high,71,-6000,0),N(high,72,0,0)},new[]{W(507,new long[]{71,72},"highway","primary")}),high);
        C(hg.Nodes.Any(x=>x.IsBoundary)&&hg.Nodes.All(x=>Finite(x.Coordinate.X)&&Finite(x.Coordinate.Z)), "13A high-latitude boundary clipping remains finite and deterministic");

        CanonicalTransportGraph exact=Compile(Dataset(new[]{N(c,81,-500,0),N(c,82,0,0)},new[]{W(508,new long[]{81,82},"highway","primary")}),c);
        TransportGraphNode exactNode=exact.GetNode("osm:node:81:family:road");
        C(exactNode.BoundarySide==TransportGraphBoundarySide.West&&!exactNode.StableId.Contains("boundary:segment",StringComparison.Ordinal), "13A source node exactly on boundary keeps source identity rather than synthetic duplicate");

        CanonicalTransportGraph tangent=Compile(Dataset(new[]{N(c,91,-600,500),N(c,92,-500,500)},new[]{W(509,new long[]{91,92},"highway","primary")}),c);
        C(tangent.Edges.Count==0, "13A boundary tangent/touch without in-AOI length does not fabricate an edge");


        CanonicalTransportGraph corner=Compile(Dataset(new[]{N(c,93,-600,-600),N(c,94,0,0)},new[]{W(510,new long[]{93,94},"highway","primary")}),c);
        TransportGraphNode cornerNode=corner.Nodes.Single(x=>x.IsBoundary);
        C(Math.Abs(MapX(c,cornerNode.Coordinate)+500d)<=1e-6&&Math.Abs(MapZ(c,cornerNode.Coordinate)+500d)<=1e-6, "13A exact map-corner crossing produces one deterministic synthetic boundary point without clamp or duplicate noise");
    }

    private static void RelationTests()
    {
        MapCoordinateContext c=Context();
        TransportRelation restriction=new TransportRelation(600,new[]{
            new TransportRelationMember(TransportRelationMemberType.Way,6000,"from"),
            new TransportRelationMember(TransportRelationMemberType.Node,2,"via"),
            new TransportRelationMember(TransportRelationMemberType.Way,6001,"to")},
            Tags("type","restriction","restriction","no_left_turn"));
        TransportDataset source=Dataset(
            new[]{N(c,1,-100,0),N(c,2,0,0),N(c,3,100,0),N(c,4,0,100)},
            new[]{W(6000,new long[]{1,2,3},"highway","primary"),W(6001,new long[]{2,4},"highway","secondary")},
            new[]{restriction});
        CanonicalTransportGraph graph=Compile(source,c);
        TransportGraphRelationMapping rm=graph.Relations.Single(x=>x.SourceRelationId==600);
        C((graph.GetNode("osm:node:2:family:road").ProtectedReasons&ProtectedNodeReason.RestrictionVia)!=0, "13A turn-restriction via-node is protected");
        C(rm.OrderedMembers[0].GraphEdgeIds.Count==2, "13A restriction from-way maps to deterministic split graph-edge lineage");
        C(rm.OrderedMembers[2].GraphEdgeIds.Count==1, "13A restriction to-way graph lineage is preserved");
        C(rm.OrderedMembers[1].GraphNodeIds.Contains("osm:node:2:family:road",StringComparer.Ordinal), "13A restriction via-node maps to canonical graph-node identity");
        C(rm.OrderedMembers.Select(x=>x.Role).SequenceEqual(new[]{"from","via","to"}), "13A restriction member order and roles remain exact");

        TransportRelation viaWay=new TransportRelation(601,new[]{
            new TransportRelationMember(TransportRelationMemberType.Way,6010,"from"),
            new TransportRelationMember(TransportRelationMemberType.Way,6011,"via"),
            new TransportRelationMember(TransportRelationMemberType.Way,6012,"to")},
            Tags("type","restriction","restriction","no_u_turn"));
        TransportDataset viaSource=Dataset(
            new[]{N(c,11,-150,0),N(c,12,-50,0),N(c,13,50,0),N(c,14,150,0)},
            new[]{W(6010,new long[]{11,12},"highway","primary"),W(6011,new long[]{12,13},"highway","primary"),W(6012,new long[]{13,14},"highway","primary")},
            new[]{viaWay});
        CanonicalTransportGraph vg=Compile(viaSource,c);
        C((vg.GetNode("osm:node:12:family:road").ProtectedReasons&ProtectedNodeReason.RestrictionVia)!=0
          && (vg.GetNode("osm:node:13:family:road").ProtectedReasons&ProtectedNodeReason.RestrictionVia)!=0, "13A restriction via-way endpoints are protected");
        C(vg.Relations.Single().OrderedMembers[1].GraphEdgeIds.Count==1, "13A via-way retains deterministic graph-edge mapping");

        TransportRelation route=new TransportRelation(602,new[]{
            new TransportRelationMember(TransportRelationMemberType.Way,6020,""),
            new TransportRelationMember(TransportRelationMemberType.Way,999999,"")},
            Tags("type","route","route","bus","ref","B1"));
        TransportDataset routeSource=Dataset(
            new[]{N(c,21,-100,0),N(c,22,100,0)},
            new[]{W(6020,new long[]{21,22},"highway","primary")},
            new[]{route});
        CanonicalTransportGraph routeGraph=Compile(routeSource,c);
        TransportGraphRelationMapping routeMap=routeGraph.Relations.Single();
        C(routeMap.OrderedMembers[0].LocallyResolved&&routeMap.OrderedMembers[0].GraphEdgeIds.Count==1, "13A local route member source-way lineage is preserved");
        C(!routeMap.OrderedMembers[1].LocallyResolved&&routeMap.OrderedMembers[1].GraphEdgeIds.Count==0, "13A external route member remains metadata without fabricated geometry");

        TransportRelation unresolved=new TransportRelation(603,new[]{
            new TransportRelationMember(TransportRelationMemberType.Way,6020,"from"),
            new TransportRelationMember(TransportRelationMemberType.Node,888888,"via"),
            new TransportRelationMember(TransportRelationMemberType.Way,6020,"to")},
            Tags("type","restriction","restriction","no_entry"));
        TransportDataset bad=Dataset(
            new[]{N(c,21,-100,0),N(c,22,100,0)},
            new[]{W(6020,new long[]{21,22},"highway","primary")},
            new[]{unresolved});
        Throws<TransportTopologyCompilationException>(()=>Compile(bad,c),x=>x.FailureKind==TransportTopologyCompilationFailureKind.UnresolvedCriticalRestriction,"13A locally critical unresolved restriction fails explicitly rather than disappearing");
    }

    private static void ValidationTests()
    {
        MapCoordinateContext c=Context();
        CanonicalTransportGraph valid=Compile(Dataset(new[]{N(c,1,-100,0),N(c,2,100,0)},new[]{W(700,new long[]{1,2},"highway","primary")}),c);
        TransportGraphEdge edge=valid.Edges[0];

        TransportGraphEdge missing=CloneEdge(edge,toNodeId:"missing-node");
        CanonicalTransportGraph missingGraph=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes,new[]{missing},valid.Relations,valid.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(missingGraph,c),x=>x.FailureKind==TransportGraphValidationFailureKind.MissingEndpoint,"13A validator rejects graph edge with missing endpoint");

        CanonicalTransportGraph duplicateNode=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes.Concat(new[]{valid.Nodes[0]}),valid.Edges,valid.Relations,valid.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(duplicateNode,c),x=>x.FailureKind==TransportGraphValidationFailureKind.DuplicateNodeId,"13A validator rejects duplicate graph-node identity");

        CanonicalTransportGraph duplicateEdge=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes,valid.Edges.Concat(new[]{valid.Edges[0]}),valid.Relations,valid.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(duplicateEdge,c),x=>x.FailureKind==TransportGraphValidationFailureKind.DuplicateEdgeId,"13A validator rejects duplicate graph-edge identity");

        Throws<ArgumentOutOfRangeException>(()=>new LocalCoordinate(double.NaN,0),_=>true,"13A non-finite projected coordinate is rejected at canonical coordinate boundary");

        TransportGraphNode n=valid.Nodes[0];
        TransportGraphShapePoint zp1=new TransportGraphShapePoint(n.Coordinate,n.SourceNodeId,0,0,false);
        TransportGraphShapePoint zp2=new TransportGraphShapePoint(n.Coordinate,n.SourceNodeId,0,1,false);
        TransportGraphEdge zero=new TransportGraphEdge("zero",n.StableId,n.StableId,new[]{zp1,zp2},700,0,0,1,TransportGraphNetworkFamily.Road,TransportModeClass.MotorRoad,TransportOnewayDirection.Bidirectional,"highway:primary",false,false,null,false,"","","","",false);
        CanonicalTransportGraph zeroGraph=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes,new[]{zero},valid.Relations,valid.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(zeroGraph,c),x=>x.FailureKind==TransportGraphValidationFailureKind.ZeroLengthEdge,"13A validator rejects zero-length graph edge");

        TransportGraphShapePoint shifted=new TransportGraphShapePoint(new LocalCoordinate(edge.Shape[0].Coordinate.X+10,edge.Shape[0].Coordinate.Z),edge.Shape[0].SourceNodeId,edge.Shape[0].SourceSegmentIndex,edge.Shape[0].SourceSegmentFraction,edge.Shape[0].IsSyntheticBoundary);
        TransportGraphEdge mismatch=CloneEdge(edge,shape:new[]{shifted,edge.Shape[edge.Shape.Count-1]});
        CanonicalTransportGraph mismatchGraph=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes,new[]{mismatch},valid.Relations,valid.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(mismatchGraph,c),x=>x.FailureKind==TransportGraphValidationFailureKind.EndpointGeometryMismatch,"13A validator rejects edge geometry/endpoint mismatch");

        TransportDataset transitionSource=Dataset(new[]{N(c,11,-100,0),N(c,12,0,0),N(c,13,100,0)},new[]{W(710,new long[]{11,12},"highway","primary","bridge","yes"),W(711,new long[]{12,13},"highway","primary")});
        CanonicalTransportGraph transition=Compile(transitionSource,c);
        TransportGraphNode shared=transition.GetNode("osm:node:12:family:road");
        TransportGraphNode weakened=CloneNode(shared,reasons:shared.ProtectedReasons&~ProtectedNodeReason.BridgeTransition);
        CanonicalTransportGraph gradeCorrupt=new CanonicalTransportGraph(transition.CoordinateContextMetadata,transition.Nodes.Select(x=>x.StableId==shared.StableId?weakened:x),transition.Edges,transition.Relations,transition.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(gradeCorrupt,c),x=>x.FailureKind==TransportGraphValidationFailureKind.GradeMerge,"13A validator catches accidental unmarked bridge/surface grade merge");

        TransportGraphNode wrongPhysical=CloneNode(valid.Nodes[0],physicalId:"osm:node:999999");
        CanonicalTransportGraph topoCorrupt=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes.Select(x=>x.StableId==wrongPhysical.StableId?wrongPhysical:x),valid.Edges,valid.Relations,valid.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(topoCorrupt,c),x=>x.FailureKind==TransportGraphValidationFailureKind.TopologyMerge,"13A validator catches corrupted source physical-node identity");

        TransportGraphNode unprotected=CloneNode(valid.Nodes[0],reasons:ProtectedNodeReason.None);
        CanonicalTransportGraph unprotectedGraph=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes.Select(x=>x.StableId==unprotected.StableId?unprotected:x),valid.Edges,valid.Relations,valid.Report);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(unprotectedGraph,c),x=>x.FailureKind==TransportGraphValidationFailureKind.MissingProtectedNode,"13A validator rejects graph node lacking topology-protection reason");

        Throws<ArgumentOutOfRangeException>(()=>new TransportGraphEdge("bad","a","b",edge.Shape,0,0,0,1,TransportGraphNetworkFamily.Road,TransportModeClass.MotorRoad,TransportOnewayDirection.Bidirectional,"",false,false,null,false,"","","","",false),_=>true,"13A graph edge cannot be constructed without positive source-way lineage");

        TransportGraphCompilationReport wrongComponentsReport=new TransportGraphCompilationReport(
            valid.Report.WayOutcomes,valid.Report.Diagnostics,valid.Report.ClassMetrics,valid.Report.NodeDegrees,
            valid.Report.ConnectedComponentCount+1,valid.Report.BoundaryCrossingCount,valid.Report.ProtectedNodeCount,valid.Report.GradeSeparatedCrossingCount,valid.Report.PotentialUnresolvedCrossingCount);
        CanonicalTransportGraph wrongComponentsGraph=new CanonicalTransportGraph(valid.CoordinateContextMetadata,valid.Nodes,valid.Edges,valid.Relations,wrongComponentsReport);
        Throws<TransportGraphValidationException>(()=>TransportTopologyValidator.Validate(wrongComponentsGraph,c),x=>x.FailureKind==TransportGraphValidationFailureKind.MetricMismatch,"13A independent validator rejects corrupted connected-component report metrics");

        C(valid.Report.ConnectedComponentCount==1, "13A connected-component metric is deterministic");
        C(valid.Report.NodeDegrees.Select(x=>x.Degree).SequenceEqual(new[]{1,1}), "13A node-degree metrics are deterministic");
        C(valid.Report.ClassMetrics.Single().RepresentedLengthMeters>0, "13A represented-length metric by source class is emitted");
        C(valid.Report.ClassMetrics.Single().RepresentedPercent>99.999, "13A represented-percent metric is correct for fully represented source way");
        C(valid.Report.WayOutcomes.All(x=>!string.IsNullOrWhiteSpace(x.Reason)), "13A every source-way compilation outcome carries an explicit reason");

        TransportDataset skipped=Dataset(new[]{N(c,21,-10,0),N(c,22,10,0)},new[]{W(720,new long[]{21,22},"highway","residential")},skippedWayIds:new long[]{7999});
        CanonicalTransportGraph sg=Compile(skipped,c);
        C(sg.Report.WayOutcomes.Any(x=>x.SourceWayId==7999&&x.Outcome==TransportGraphCompilationOutcomeKind.SkippedBySourcePolicy), "13A source-policy skipped feature retains explicit compilation accounting");
    }


    private static CanonicalTransportGraph Compile(TransportDataset source,MapCoordinateContext context)=>new TransportTopologyCompiler().Compile(source,context);

    private static MapCoordinateContext Context(double width=1000,double rotation=0,Wgs84Coordinate? center=null)
        =>MapCoordinateContext.CreateSquare(center??new Wgs84Coordinate(37.7749,-122.4194),width,rotation,1);

    private static TransportNode N(MapCoordinateContext c,long id,double mapX,double mapZ,params string[] tags)
    {
        Wgs84Coordinate coordinate=c.CS2ToReal(new Cs2HorizontalCoordinate(mapX*c.HorizontalScale,mapZ*c.HorizontalScale));
        return new TransportNode(id,coordinate,Tags(tags));
    }

    private static TransportWay W(long id,IEnumerable<long> nodes,params string[] tags)=>new TransportWay(id,nodes,Tags(tags));

    private static TransportTag[] Tags(params string[] values)
    {
        if(values.Length%2!=0)throw new ArgumentException("Tags require key/value pairs.");
        List<TransportTag> result=new List<TransportTag>();
        for(int i=0;i<values.Length;i+=2)result.Add(new TransportTag(values[i],values[i+1]));
        return result.ToArray();
    }

    private static TransportDataset Dataset(
        IEnumerable<TransportNode> nodes,
        IEnumerable<TransportWay> ways,
        IEnumerable<TransportRelation>? relations=null,
        IEnumerable<long>? skippedWayIds=null)
    {
        TransportNode[] n=nodes.ToArray();TransportWay[] w=ways.ToArray();TransportRelation[] r=(relations??Array.Empty<TransportRelation>()).ToArray();
        List<TransportSourceDisposition> d=new List<TransportSourceDisposition>();
        d.AddRange(n.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Node,x.OsmNodeId,TransportSourceDispositionKind.Represented,"represented-canonical-transport-node")));
        d.AddRange(w.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Way,x.OsmWayId,TransportSourceDispositionKind.Represented,"represented-canonical-transport-way")));
        d.AddRange(r.Select(x=>new TransportSourceDisposition(TransportSourceElementType.Relation,x.OsmRelationId,TransportSourceDispositionKind.Represented,"represented-canonical-transport-relation")));
        d.AddRange((skippedWayIds??Array.Empty<long>()).Select(x=>new TransportSourceDisposition(TransportSourceElementType.Way,x,TransportSourceDispositionKind.SkippedByPolicy,"synthetic-skipped-by-policy")));
        return new TransportDataset(n,w,r,d);
    }

    private static int Degree(CanonicalTransportGraph graph,string nodeId)=>graph.Report.NodeDegrees.Single(x=>x.NodeId==nodeId).Degree;

    private static bool OnBoundary(MapCoordinateContext c,TransportGraphNode node)
    {
        double x=MapX(c,node.Coordinate),z=MapZ(c,node.Coordinate),hw=c.RealWorldWidthMeters*.5,hh=c.RealWorldHeightMeters*.5;
        return node.BoundarySide==TransportGraphBoundarySide.West?Math.Abs(x+hw)<1e-5
            :node.BoundarySide==TransportGraphBoundarySide.East?Math.Abs(x-hw)<1e-5
            :node.BoundarySide==TransportGraphBoundarySide.South?Math.Abs(z+hh)<1e-5
            :node.BoundarySide==TransportGraphBoundarySide.North&&Math.Abs(z-hh)<1e-5;
    }

    private static double MapX(MapCoordinateContext c,LocalCoordinate p)=>c.LocalToCS2(p).X/c.HorizontalScale;
    private static double MapZ(MapCoordinateContext c,LocalCoordinate p)=>c.LocalToCS2(p).Z/c.HorizontalScale;
    private static double Distance(LocalCoordinate a,LocalCoordinate b){double dx=a.X-b.X,dz=a.Z-b.Z;return Math.Sqrt(dx*dx+dz*dz);}
    private static bool Finite(double x)=>!double.IsNaN(x)&&!double.IsInfinity(x);

    private static TransportGraphNode CloneNode(TransportGraphNode n,string? physicalId=null,ProtectedNodeReason? reasons=null)
        =>new TransportGraphNode(n.StableId,physicalId??n.PhysicalNodeId,n.Coordinate,n.NetworkFamily,n.RoutingModes,reasons??n.ProtectedReasons,n.SourceNodeId,n.BoundarySide,n.BoundaryDirection,n.SourceWayIds);

    private static TransportGraphEdge CloneEdge(TransportGraphEdge e,string? fromNodeId=null,string? toNodeId=null,IEnumerable<TransportGraphShapePoint>? shape=null)
        =>new TransportGraphEdge(e.StableId,fromNodeId??e.FromNodeId,toNodeId??e.ToNodeId,shape??e.Shape,e.SourceWayId,e.SplitOrdinal,e.SourceStartNodeOrdinal,e.SourceEndNodeOrdinal,e.NetworkFamily,e.Modes,e.Oneway,e.Classification,e.IsBridge,e.IsTunnel,e.Layer,e.LayerExplicit,e.Covered,e.Location,e.PrimaryName,e.Reference,e.BoundaryClipped,e.SourceRelationIds);

    private static SourceProvenanceRecord Source()
    {
        LicenseDescriptor license=new LicenseDescriptor("ODbL-1.0",LicenseClass.ShareAlike,"https://www.openstreetmap.org/copyright","© OpenStreetMap contributors");
        return new SourceProvenanceRecord("openstreetmap","osm-transport",OpenStreetMapTransportProvider.DatasetVersion,"overpass-bbox/13a",new string('1',64),new string('A',64),license,OpenStreetMapTransportProvider.QueryContractVersion);
    }





    private static string Temp(string label){string p=Path.Combine(Path.GetTempPath(),"WorldEngine-"+label+"-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}
    private static void Del(string p){try{if(Directory.Exists(p))Directory.Delete(p,true);}catch{}}

    private static void C(bool ok,string name){_total++;if(!ok)throw new InvalidOperationException("FAIL  "+name);_passed++;Console.WriteLine("PASS  "+name);}
    private static void Throws<T>(Action action,Func<T,bool> predicate,string name) where T:Exception
    {
        _total++;
        try{action();}
        catch(T ex){if(!predicate(ex))throw new InvalidOperationException("FAIL  "+name+" (wrong exception detail)",ex);_passed++;Console.WriteLine("PASS  "+name);return;}
        throw new InvalidOperationException("FAIL  "+name+" (no exception)");
    }
}
}
