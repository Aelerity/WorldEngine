using System;

namespace WorldEngine.Core.Terrain
{
    public sealed class TerrainR16Encoding
    {
        private TerrainR16Encoding(double offset,double scale,double maxError,byte[] raw){OffsetMeters=offset;ScaleMeters=scale;MaximumQuantizationErrorMeters=maxError;RawLittleEndian=raw;}
        public double OffsetMeters{get;} public double ScaleMeters{get;} public double MaximumQuantizationErrorMeters{get;} public byte[] RawLittleEndian{get;}
        public static TerrainR16Encoding Encode(TerrainGrid grid)
        {
            if(grid==null)throw new ArgumentNullException(nameof(grid));TerrainGridStatistics s=grid.Statistics();double min=Math.Min(0d,s.MinimumMeters),max=Math.Max(0d,s.MaximumMeters),span=max-min,margin=Math.Max(0.25d,span*0.001d);double offset=min-margin,high=max+margin,scale=high-offset;if(!(scale>0)||double.IsInfinity(scale))throw new InvalidOperationException("Terrain vertical range cannot be encoded.");
            byte[] raw=new byte[checked(grid.Width*grid.Height*2)];double maxError=0;
            for(int row=0;row<grid.Height;row++)for(int col=0;col<grid.Width;col++)
            {
                double elevation=grid[row,col];double q=(elevation-offset)/scale*ushort.MaxValue;if(q< -1e-8||q>ushort.MaxValue+1e-8)throw new InvalidOperationException("R16 terrain clipping detected.");ushort value=(ushort)Math.Max(0,Math.Min(ushort.MaxValue,Math.Round(q,MidpointRounding.AwayFromZero)));double reconstructed=offset+value*scale/ushort.MaxValue;maxError=Math.Max(maxError,Math.Abs(reconstructed-elevation));
                int gameRow=grid.Height-1-row;int index=(gameRow*grid.Width+col)*2;raw[index]=(byte)value;raw[index+1]=(byte)(value>>8);
            }
            return new TerrainR16Encoding(offset,scale,maxError,raw);
        }
        public double OffsetForSourceZeroAt(double sourceZeroGameY)
        {
            if(double.IsNaN(sourceZeroGameY)||double.IsInfinity(sourceZeroGameY))throw new ArgumentOutOfRangeException(nameof(sourceZeroGameY),"Source-zero game Y must be finite.");
            double translated=OffsetMeters+sourceZeroGameY;if(double.IsNaN(translated)||double.IsInfinity(translated))throw new InvalidOperationException("Translated terrain offset is not finite.");return translated;
        }
        public double Decode(ushort raw)=>OffsetMeters+raw*ScaleMeters/ushort.MaxValue;
        public ushort RawAtGame(int width,int gameRow,int column){int i=(gameRow*width+column)*2;return (ushort)(RawLittleEndian[i]|RawLittleEndian[i+1]<<8);}
    }
}
