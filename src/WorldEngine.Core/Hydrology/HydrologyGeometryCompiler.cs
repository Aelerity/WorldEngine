using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Hydrology
{
    public sealed class HydrologySourcePoint
    {
        public HydrologySourcePoint(long nodeId,Wgs84Coordinate coordinate){if(nodeId<=0)throw new ArgumentOutOfRangeException(nameof(nodeId));NodeId=nodeId;Coordinate=coordinate;} public long NodeId{get;} public Wgs84Coordinate Coordinate{get;}
    }

    public static class HydrologyGeometryCompiler
    {
        private const double Epsilon=1e-8;
        public static IReadOnlyList<HydrologyLine> ClipLine(MapCoordinateContext context,long sourceWayId,IReadOnlyList<HydrologySourcePoint> points)
        {
            if(context==null)throw new ArgumentNullException(nameof(context));if(sourceWayId<=0)throw new ArgumentOutOfRangeException(nameof(sourceWayId));if(points==null||points.Count<2)throw new ArgumentException("Line requires at least two source points.",nameof(points));
            Projected[] p=points.Select(x=>Project(context,x)).ToArray();for(int i=1;i<p.Length;i++)if(p[i-1].Cs2.X==p[i].Cs2.X&&p[i-1].Cs2.Z==p[i].Cs2.Z)throw new InvalidOperationException("Zero-length hydrology source segment is invalid.");
            double hx=context.GeometryProfile.Cs2WidthMeters/2d,hz=context.GeometryProfile.Cs2HeightMeters/2d;List<List<HydrologyVertex>> runs=new List<List<HydrologyVertex>>();List<HydrologyVertex>? current=null;int boundaryOrdinal=0;
            for(int i=0;i<p.Length-1;i++){
                if(!Clip(p[i].Cs2,p[i+1].Cs2,-hx,hx,-hz,hz,out double t0,out double t1)) { current=null; continue; }
                if(t1-t0<=Epsilon){current=null;continue;}
                HydrologyVertex a=VertexAt(context,sourceWayId,i,p[i],p[i+1],t0,ref boundaryOrdinal);HydrologyVertex b=VertexAt(context,sourceWayId,i,p[i],p[i+1],t1,ref boundaryOrdinal);
                if(current==null||!Same(current[current.Count-1],a)){current=new List<HydrologyVertex>();runs.Add(current);current.Add(a);} if(!Same(current[current.Count-1],b))current.Add(b);
                if(t1<1d-Epsilon)current=null;
            }
            List<HydrologyLine> result=new List<HydrologyLine>();int part=0;foreach(var run in runs.Where(x=>x.Count>=2)){result.Add(new HydrologyLine("osm:way:"+sourceWayId.ToString(CultureInfo.InvariantCulture)+":hydro-line:"+(part++).ToString("D6",CultureInfo.InvariantCulture),new[]{new HydrologySourceReference(HydrologySourceElementType.Way,sourceWayId)},run));}return result;
        }

        public static IReadOnlyList<HydrologyRing> ClipClosedRing(MapCoordinateContext context,IReadOnlyList<long> sourceWayIds,IReadOnlyList<HydrologySourcePoint> points,HydrologyRingRole role,string ringId,IReadOnlyList<bool>? sourceTraversalReversed=null)
        {
            if(context==null)throw new ArgumentNullException(nameof(context));if(points==null||points.Count<4||points[0].NodeId!=points[points.Count-1].NodeId)throw new InvalidOperationException("Standing-water source ring must be exactly closed by source topology before clipping.");
            List<PolyVertex> poly=points.Take(points.Count-1).Select(x=>new PolyVertex(Project(context,x),false,HydrologyBoundarySide.None)).ToList();double hx=context.GeometryProfile.Cs2WidthMeters/2d,hz=context.GeometryProfile.Cs2HeightMeters/2d;
            poly=ClipPolygon(context,poly,HydrologyBoundarySide.West,-hx,true);poly=ClipPolygon(context,poly,HydrologyBoundarySide.East,hx,false);poly=ClipPolygon(context,poly,HydrologyBoundarySide.South,-hz,true);poly=ClipPolygon(context,poly,HydrologyBoundarySide.North,hz,false);if(poly.Count<3)return Array.Empty<HydrologyRing>();
            List<HydrologyVertex> verts=new List<HydrologyVertex>();int synthetic=0;foreach(var v in poly){if(v.Synthetic){Cs2HorizontalCoordinate c=v.Projected.Cs2;LocalCoordinate l=context.CS2ToLocal(c);Wgs84Coordinate w=context.LocalToReal(l);verts.Add(new HydrologyVertex(ringId+":boundary:"+(synthetic++).ToString("D6",CultureInfo.InvariantCulture),null,w,l,c,true,v.Side));}else verts.Add(ToSourceVertex(v.Projected));}verts.Add(verts[0]);return new[]{new HydrologyRing(ringId,role,sourceWayIds.Select(x=>new HydrologySourceReference(HydrologySourceElementType.Way,x)),verts,sourceTraversalReversed)};
        }

        public static HydrologyVertex ProjectSourceVertex(MapCoordinateContext context,long nodeId,Wgs84Coordinate c)=>ToSourceVertex(Project(context,new HydrologySourcePoint(nodeId,c)));
        private static Projected Project(MapCoordinateContext context,HydrologySourcePoint p){LocalCoordinate l=context.RealToLocal(p.Coordinate);return new Projected(p.NodeId,p.Coordinate,l,context.LocalToCS2(l));}
        private static HydrologyVertex ToSourceVertex(Projected p)=>new HydrologyVertex("osm:node:"+p.NodeId.ToString(CultureInfo.InvariantCulture),p.NodeId,p.Wgs84,p.Local,p.Cs2,false);
        private static HydrologyVertex VertexAt(MapCoordinateContext context,long way,int segment,Projected a,Projected b,double t,ref int boundaryOrdinal){if(t<=Epsilon)return ToSourceVertex(a);if(t>=1d-Epsilon)return ToSourceVertex(b);double x=a.Cs2.X+(b.Cs2.X-a.Cs2.X)*t,z=a.Cs2.Z+(b.Cs2.Z-a.Cs2.Z)*t;Cs2HorizontalCoordinate c=new Cs2HorizontalCoordinate(x,z);LocalCoordinate l=context.CS2ToLocal(c);Wgs84Coordinate w=context.LocalToReal(l);HydrologyBoundarySide side=BoundarySide(context,c);string id="osm:way:"+way.ToString(CultureInfo.InvariantCulture)+":hydro-boundary:segment:"+segment.ToString("D6",CultureInfo.InvariantCulture)+":"+side.ToString().ToLowerInvariant()+":"+(boundaryOrdinal++).ToString("D4",CultureInfo.InvariantCulture);return new HydrologyVertex(id,null,w,l,c,true,side,HydrologyBoundaryRole.Unresolved);}
        private static HydrologyBoundarySide BoundarySide(MapCoordinateContext c,Cs2HorizontalCoordinate p){double hx=c.GeometryProfile.Cs2WidthMeters/2d,hz=c.GeometryProfile.Cs2HeightMeters/2d;double dw=Math.Abs(p.X+hx),de=Math.Abs(p.X-hx),ds=Math.Abs(p.Z+hz),dn=Math.Abs(p.Z-hz);double m=Math.Min(Math.Min(dw,de),Math.Min(ds,dn));if(m>1e-4)throw new InvalidOperationException("Synthetic clipped point is not on canonical map boundary.");if(dw==m)return HydrologyBoundarySide.West;if(de==m)return HydrologyBoundarySide.East;if(ds==m)return HydrologyBoundarySide.South;return HydrologyBoundarySide.North;}
        private static bool Same(HydrologyVertex a,HydrologyVertex b)=>Math.Abs(a.Cs2.X-b.Cs2.X)<Epsilon&&Math.Abs(a.Cs2.Z-b.Cs2.Z)<Epsilon;
        private static bool Clip(Cs2HorizontalCoordinate a,Cs2HorizontalCoordinate b,double xmin,double xmax,double zmin,double zmax,out double t0,out double t1){double dx=b.X-a.X,dz=b.Z-a.Z;t0=0;t1=1;return Test(-dx,a.X-xmin,ref t0,ref t1)&&Test(dx,xmax-a.X,ref t0,ref t1)&&Test(-dz,a.Z-zmin,ref t0,ref t1)&&Test(dz,zmax-a.Z,ref t0,ref t1);}
        private static bool Test(double p,double q,ref double a,ref double b){if(Math.Abs(p)<1e-15)return q>=0;double r=q/p;if(p<0){if(r>b)return false;if(r>a)a=r;}else{if(r<a)return false;if(r<b)b=r;}return true;}
        private static List<PolyVertex> ClipPolygon(MapCoordinateContext context,List<PolyVertex> input,HydrologyBoundarySide side,double boundary,bool keepGreater){if(input.Count==0)return input;List<PolyVertex> output=new List<PolyVertex>();PolyVertex s=input[input.Count-1];bool sin=Inside(s.Projected.Cs2,side,boundary,keepGreater);foreach(PolyVertex e in input){bool ein=Inside(e.Projected.Cs2,side,boundary,keepGreater);if(ein){if(!sin)output.Add(Intersect(context,s,e,side,boundary));output.Add(e);}else if(sin)output.Add(Intersect(context,s,e,side,boundary));s=e;sin=ein;}return output;}
        private static bool Inside(Cs2HorizontalCoordinate p,HydrologyBoundarySide side,double b,bool greater){double v=(side==HydrologyBoundarySide.West||side==HydrologyBoundarySide.East)?p.X:p.Z;return greater?v>=b-Epsilon:v<=b+Epsilon;}
        private static PolyVertex Intersect(MapCoordinateContext context,PolyVertex a,PolyVertex b,HydrologyBoundarySide side,double boundary){double av=(side==HydrologyBoundarySide.West||side==HydrologyBoundarySide.East)?a.Projected.Cs2.X:a.Projected.Cs2.Z;double bv=(side==HydrologyBoundarySide.West||side==HydrologyBoundarySide.East)?b.Projected.Cs2.X:b.Projected.Cs2.Z;double t=(boundary-av)/(bv-av);double x=a.Projected.Cs2.X+(b.Projected.Cs2.X-a.Projected.Cs2.X)*t,z=a.Projected.Cs2.Z+(b.Projected.Cs2.Z-a.Projected.Cs2.Z)*t;Cs2HorizontalCoordinate c=new Cs2HorizontalCoordinate(x,z);LocalCoordinate l=context.CS2ToLocal(c);Wgs84Coordinate w=context.LocalToReal(l);return new PolyVertex(new Projected(0,w,l,c),true,side);}
        private readonly struct Projected{public Projected(long n,Wgs84Coordinate w,LocalCoordinate l,Cs2HorizontalCoordinate c){NodeId=n;Wgs84=w;Local=l;Cs2=c;}public long NodeId{get;}public Wgs84Coordinate Wgs84{get;}public LocalCoordinate Local{get;}public Cs2HorizontalCoordinate Cs2{get;}}
        private readonly struct PolyVertex{public PolyVertex(Projected p,bool synthetic,HydrologyBoundarySide side){Projected=p;Synthetic=synthetic;Side=side;}public Projected Projected{get;}public bool Synthetic{get;}public HydrologyBoundarySide Side{get;}}
    }
}
