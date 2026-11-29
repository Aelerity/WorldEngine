using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace WorldEngine.Core.Terrain
{
    public sealed class TerrainGrid
    {
        private readonly float[] _values;
        public TerrainGrid(int width,int height,double gridSpacingMeters,float[] values)
        {
            if(width<2||height<2)throw new ArgumentOutOfRangeException(nameof(width));if(double.IsNaN(gridSpacingMeters)||double.IsInfinity(gridSpacingMeters)||gridSpacingMeters<=0)throw new ArgumentOutOfRangeException(nameof(gridSpacingMeters));
            if(values==null||values.Length!=checked(width*height))throw new ArgumentException("Terrain grid sample count mismatch.",nameof(values));_values=(float[])values.Clone();Width=width;Height=height;GridSpacingMeters=gridSpacingMeters;ValidateFinite();
        }
        public int Width{get;} public int Height{get;} public double GridSpacingMeters{get;} public long ByteLength=>checked((long)_values.Length*4L);
        public float this[int row,int column]=>_values[checked(row*Width+column)];
        internal float[] CloneValues()=>(float[])_values.Clone();
        public void CopyLittleEndianBytes(long byteOffset,byte[] destination,int destinationOffset,int count)
        {
            if(byteOffset<0||byteOffset+count>ByteLength)throw new ArgumentOutOfRangeException(nameof(byteOffset));if(destination==null)throw new ArgumentNullException(nameof(destination));if(destinationOffset<0||count<0||destinationOffset+count>destination.Length)throw new ArgumentOutOfRangeException(nameof(destinationOffset));
            if(BitConverter.IsLittleEndian){Buffer.BlockCopy(_values,checked((int)byteOffset),destination,destinationOffset,count);return;}
            for(int i=0;i<count;i++){long absolute=byteOffset+i;int sample=(int)(absolute/4),within=(int)(absolute%4);byte[] bytes=BitConverter.GetBytes(_values[sample]);destination[destinationOffset+i]=bytes[3-within];}
        }
        public string ContentSha256()
        {
            using(SHA256 sha=SHA256.Create()){byte[] buffer=new byte[65536];long pos=0;while(pos<ByteLength){int n=(int)Math.Min(buffer.Length,ByteLength-pos);CopyLittleEndianBytes(pos,buffer,0,n);sha.TransformBlock(buffer,0,n,null,0);pos+=n;}sha.TransformFinalBlock(Array.Empty<byte>(),0,0);return Hex(sha.Hash!);}
        }
        public static TerrainGrid FromLittleEndian(int width,int height,double spacing,byte[] bytes)
        {
            if(bytes==null||bytes.Length!=checked(width*height*4))throw new ArgumentException("Terrain byte length mismatch.",nameof(bytes));float[] values=new float[width*height];
            if(BitConverter.IsLittleEndian)Buffer.BlockCopy(bytes,0,values,0,bytes.Length);else for(int i=0;i<values.Length;i++){byte[] b={bytes[i*4+3],bytes[i*4+2],bytes[i*4+1],bytes[i*4]};values[i]=BitConverter.ToSingle(b,0);}return new TerrainGrid(width,height,spacing,values);
        }
        public TerrainGridStatistics Statistics(){double sum=0;float min=float.PositiveInfinity,max=float.NegativeInfinity;for(int i=0;i<_values.Length;i++){float v=_values[i];if(v<min)min=v;if(v>max)max=v;sum+=v;}return new TerrainGridStatistics(min,max,sum/_values.Length);}
        private void ValidateFinite(){for(int i=0;i<_values.Length;i++)if(float.IsNaN(_values[i])||float.IsInfinity(_values[i]))throw new ArgumentException("Canonical terrain grid cannot contain non-finite elevations.");}
        private static string Hex(byte[] b){const string h="0123456789ABCDEF";char[] c=new char[b.Length*2];for(int i=0;i<b.Length;i++){c[i*2]=h[b[i]>>4];c[i*2+1]=h[b[i]&15];}return new string(c);}
    }
    public readonly struct TerrainGridStatistics{public TerrainGridStatistics(float min,float max,double mean){MinimumMeters=min;MaximumMeters=max;MeanMeters=mean;}public float MinimumMeters{get;}public float MaximumMeters{get;}public double MeanMeters{get;}}
}
