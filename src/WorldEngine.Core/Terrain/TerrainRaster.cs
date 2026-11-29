using System;

namespace WorldEngine.Core.Terrain
{
    public enum TerrainSourceCrs { Epsg3857=3857, Epsg4326=4326 }

    public sealed class TerrainSourceMetadata
    {
        public TerrainSourceMetadata(string providerId,string datasetId,string datasetVersion,TerrainSourceCrs crs,string verticalReference,string units,double nominalResolutionMeters,string georeferencingSource)
        {
            ProviderId=Req(providerId,nameof(providerId));DatasetId=Req(datasetId,nameof(datasetId));DatasetVersion=Req(datasetVersion,nameof(datasetVersion));Crs=crs;VerticalReference=Req(verticalReference,nameof(verticalReference));Units=Req(units,nameof(units));
            if(!Finite(nominalResolutionMeters)||nominalResolutionMeters<=0)throw new ArgumentOutOfRangeException(nameof(nominalResolutionMeters));NominalResolutionMeters=nominalResolutionMeters;GeoreferencingSource=Req(georeferencingSource,nameof(georeferencingSource));
        }
        public string ProviderId{get;} public string DatasetId{get;} public string DatasetVersion{get;} public TerrainSourceCrs Crs{get;} public string VerticalReference{get;} public string Units{get;} public double NominalResolutionMeters{get;} public string GeoreferencingSource{get;}
        private static string Req(string v,string n){if(string.IsNullOrWhiteSpace(v))throw new ArgumentException("Value required.",n);return v.Trim();} private static bool Finite(double v)=>!double.IsNaN(v)&&!double.IsInfinity(v);
    }

    public sealed class TerrainRaster
    {
        private readonly float[] _values;
        public TerrainRaster(int width,int height,double west,double south,double east,double north,float[] values,TerrainSourceMetadata metadata)
            : this(width,height,west,south,east,north,values,metadata,true)
        {
        }
        private TerrainRaster(int width,int height,double west,double south,double east,double north,float[] values,TerrainSourceMetadata metadata,bool cloneValues)
        {
            if(width<2||height<2)throw new ArgumentOutOfRangeException(nameof(width));if(!Finite(west)||!Finite(south)||!Finite(east)||!Finite(north)||east<=west||north<=south)throw new ArgumentOutOfRangeException(nameof(west));
            if(values==null||values.Length!=checked(width*height))throw new ArgumentException("Raster sample count mismatch.",nameof(values));Width=width;Height=height;West=west;South=south;East=east;North=north;Metadata=metadata??throw new ArgumentNullException(nameof(metadata));_values=cloneValues?(float[])values.Clone():values;
        }
        public static TerrainRaster AdoptOwnedBuffer(int width,int height,double west,double south,double east,double north,float[] ownedValues,TerrainSourceMetadata metadata)
        {
            return new TerrainRaster(width,height,west,south,east,north,ownedValues,metadata,false);
        }
        public int Width{get;} public int Height{get;} public double West{get;} public double South{get;} public double East{get;} public double North{get;} public TerrainSourceMetadata Metadata{get;}
        public double PixelWidth=>(East-West)/Width; public double PixelHeight=>(North-South)/Height;
        public float this[int row,int column]=>_values[checked(row*Width+column)];
        public int NoDataCount{get{int n=0;for(int i=0;i<_values.Length;i++)if(float.IsNaN(_values[i]))n++;return n;}}
        public float SampleBilinear(double x,double y)
        {
            double col=(x-West)/PixelWidth-0.5d,row=(North-y)/PixelHeight-0.5d;
            if(col< -0.5d||row< -0.5d||col>Width-0.5d||row>Height-0.5d)return float.NaN;
            if(col<0)col=0;if(row<0)row=0;if(col>Width-1)col=Width-1;if(row>Height-1)row=Height-1;
            int x0=(int)Math.Floor(col),y0=(int)Math.Floor(row),x1=Math.Min(x0+1,Width-1),y1=Math.Min(y0+1,Height-1);double tx=col-x0,ty=row-y0;
            float a=this[y0,x0],b=this[y0,x1],c=this[y1,x0],d=this[y1,x1];if(float.IsNaN(a)||float.IsNaN(b)||float.IsNaN(c)||float.IsNaN(d))return float.NaN;
            double top=a+(b-a)*tx,bottom=c+(d-c)*tx;return (float)(top+(bottom-top)*ty);
        }

        public float SampleBoundedCatmullRom(double x,double y)
        {
            double col=(x-West)/PixelWidth-0.5d,row=(North-y)/PixelHeight-0.5d;
            if(col< -0.5d||row< -0.5d||col>Width-0.5d||row>Height-0.5d)return float.NaN;
            if(col<0d||row<0d||col>Width-1d||row>Height-1d)return SampleBilinear(x,y);
            int cx=(int)Math.Floor(col),cy=(int)Math.Floor(row);
            if(cx<1||cy<1||cx>Width-3||cy>Height-3)return SampleBilinear(x,y);
            double tx=col-cx,ty=row-cy,min=double.PositiveInfinity,max=double.NegativeInfinity;
            double r0=RowCatmull(cy-1,cx,tx,ref min,ref max);if(double.IsNaN(r0))return SampleBilinear(x,y);
            double r1=RowCatmull(cy,cx,tx,ref min,ref max);if(double.IsNaN(r1))return SampleBilinear(x,y);
            double r2=RowCatmull(cy+1,cx,tx,ref min,ref max);if(double.IsNaN(r2))return SampleBilinear(x,y);
            double r3=RowCatmull(cy+2,cx,tx,ref min,ref max);if(double.IsNaN(r3))return SampleBilinear(x,y);
            double value=CatmullRom(r0,r1,r2,r3,ty);
            if(value<min)value=min;else if(value>max)value=max;
            return (float)value;
        }

        private double RowCatmull(int row,int centerColumn,double t,ref double min,ref double max)
        {
            float p0=this[row,centerColumn-1],p1=this[row,centerColumn],p2=this[row,centerColumn+1],p3=this[row,centerColumn+2];
            if(float.IsNaN(p0)||float.IsNaN(p1)||float.IsNaN(p2)||float.IsNaN(p3))return double.NaN;
            min=Math.Min(min,Math.Min(Math.Min(p0,p1),Math.Min(p2,p3)));
            max=Math.Max(max,Math.Max(Math.Max(p0,p1),Math.Max(p2,p3)));
            return CatmullRom(p0,p1,p2,p3,t);
        }

        private static double CatmullRom(double p0,double p1,double p2,double p3,double t)
        {
            double t2=t*t,t3=t2*t;
            return 0.5d*(2d*p1+(-p0+p2)*t+(2d*p0-5d*p1+4d*p2-p3)*t2+(-p0+3d*p1-3d*p2+p3)*t3);
        }
        private static bool Finite(double v)=>!double.IsNaN(v)&&!double.IsInfinity(v);
    }
}
