using System;
using System.Globalization;
using System.Numerics;
// transport-graph-v1-identity-portability/1. Decimal digits use exact integer arithmetic.
// Legacy parse branch follows MIT-licensed .NET CoreCLR v2.0 number.cpp;
// https://github.com/dotnet/coreclr/blob/v2.0.0/src/classlibnative/bcltype/number.cpp
// See LegacyGraphNumber.LICENSE.txt for the original license.
namespace WorldEngine.Core.Transport.Topology {
internal static class LegacyGraphNumber {
 static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
 public static string Format(double value) {
  if(double.IsNaN(value)||double.IsInfinity(value))throw new ArgumentOutOfRangeException();
  if(value==0)return "0";
  bool negative=value<0;ulong bits=unchecked((ulong)BitConverter.DoubleToInt64Bits(value))&0x7fffffffffffffffUL;
  int scale;string d=Digits(bits,15,out scale);int precision=15;
  if(Parse(d,scale)!=bits){d=Digits(bits,17,out scale);precision=17;}
  d=d.TrimEnd('0');string result;
  if(scale>precision||scale<=-4)result=d[0]+(d.Length>1?"."+d.Substring(1):"")+"E"+(scale-1>=0?"+":"-")+Math.Abs(scale-1).ToString("D2",Inv);
  else if(scale<=0)result="0."+new string('0',-scale)+d;
  else if(scale>=d.Length)result=d+new string('0',scale-d.Length);
  else result=d.Substring(0,scale)+"."+d.Substring(scale);
  return (negative?"-":"")+result;
 }
 static string Digits(ulong bits,int precision,out int scale) {
  int exp=(int)(bits>>52);ulong mant=bits&0xfffffffffffffUL;
  if(exp!=0)mant|=1UL<<52;else exp=1;
  int shift=exp-1023-52;BigInteger n=mant,d=BigInteger.One;
  if(shift>=0)n<<=shift;else d<<=-shift;
  scale=n.ToString(Inv).Length-d.ToString(Inv).Length;
  if(scale>=0){if(n<d*BigInteger.Pow(10,scale))scale--;}
  else if(n*BigInteger.Pow(10,-scale)<d)scale--;
  scale++;
  int adjust=precision-scale;if(adjust>=0)n*=BigInteger.Pow(10,adjust);else d*=BigInteger.Pow(10,-adjust);
  BigInteger rem;BigInteger q=BigInteger.DivRem(n,d,out rem);if(rem*2>=d)q++;
  string text=q.ToString(Inv);if(text.Length>precision){text=text.Substring(0,precision);scale++;}
  return text;
 }
 static ulong Mul(ulong a,ulong b,ref int exp) {
  ulong value=unchecked((a>>32)*(b>>32)+(((a>>32)*(uint)b)>>32)+(((ulong)(uint)a*(b>>32))>>32));
  if((value&0x8000000000000000UL)==0){value<<=1;exp--;}
  return value;
 }
 static ulong Parse(string digits,int scale) {
  ulong v=ulong.Parse(digits,Inv);int shift=scale-digits.Length,abs=Math.Abs(shift),exp=64;
  if(abs>=352)return shift>0?0x7ff0000000000000UL:0;
  while((v&0x8000000000000000UL)==0){v<<=1;exp--;}
  int idx=abs&15;if(idx!=0){exp+=shift<0?1-E1[idx-1]:E1[idx-1];v=Mul(v,P1[idx+(shift<0?15:0)-1],ref exp);}
  idx=abs>>4;if(idx!=0){exp+=shift<0?1-E16[idx-1]:E16[idx-1];v=Mul(v,P16[idx+(shift<0?21:0)-1],ref exp);}
  if((v&1024)!=0){ulong t=unchecked(v+1023+((v>>11)&1));if(t<v){t=(t>>1)|0x8000000000000000UL;exp++;}v=t;}
  exp+=0x3fe;
  if(exp<=0){if(exp==-52&&v>=0x8000000000000058UL)return 1;if(exp<=-52)return 0;return v>>(-exp+12);}
  if(exp>=0x7ff)return 0x7ff0000000000000UL;
  return ((ulong)exp<<52)+((v>>11)&0xfffffffffffffUL);
 }
 // Universal powers-of-ten tables, transcribed from the licensed reference, not graph data.
 static readonly ulong[] P1={0xa000000000000000UL,0xc800000000000000UL,0xfa00000000000000UL,0x9c40000000000000UL,0xc350000000000000UL,0xf424000000000000UL,0x9896800000000000UL,0xbebc200000000000UL,0xee6b280000000000UL,0x9502f90000000000UL,0xba43b74000000000UL,0xe8d4a51000000000UL,0x9184e72a00000000UL,0xb5e620f480000000UL,0xe35fa931a0000000UL,0xcccccccccccccccdUL,0xa3d70a3d70a3d70bUL,0x83126e978d4fdf3cUL,0xd1b71758e219652eUL,0xa7c5ac471b478425UL,0x8637bd05af6c69b7UL,0xd6bf94d5e57a42beUL,0xabcc77118461ceffUL,0x89705f4136b4a599UL,0xdbe6fecebdedd5c2UL,0xafebff0bcb24ab02UL,0x8cbccc096f5088cfUL,0xe12e13424bb40e18UL,0xb424dc35095cd813UL,0x901d7cf73ab0acdcUL};
static readonly int[] E1={4,7,10,14,17,20,24,27,30,34,37,40,44,47,50};
static readonly ulong[] P16={0x8e1bc9bf04000000UL,0x9dc5ada82b70b59eUL,0xaf298d050e4395d6UL,0xc2781f49ffcfa6d4UL,0xd7e77a8f87daf7faUL,0xefb3ab16c59b14a0UL,0x850fadc09923329cUL,0x93ba47c980e98cdeUL,0xa402b9c5a8d3a6e6UL,0xb616a12b7fe617a8UL,0xca28a291859bbf90UL,0xe070f78d39275566UL,0xf92e0c3537826140UL,0x8a5296ffe33cc92cUL,0x9991a6f3d6bf1762UL,0xaa7eebfb9df9de8aUL,0xbd49d14aa79dbc7eUL,0xd226fc195c6a2f88UL,0xe950df20247c83f8UL,0x81842f29f2cce373UL,0x8fcac257558ee4e2UL,0xe69594bec44de160UL,0xcfb11ead453994c3UL,0xbb127c53b17ec165UL,0xa87fea27a539e9b3UL,0x97c560ba6b0919b5UL,0x88b402f7fd7553abUL,0xf64335bcf065d3a0UL,0xddd0467c64bce4c4UL,0xc7caba6e7c5382edUL,0xb3f4e093db73a0b7UL,0xa21727db38cb0053UL,0x91ff83775423cc29UL,0x8380dea93da4bc82UL,0xece53cec4a314f00UL,0xd5605fcdcf32e217UL,0xc0314325637a1978UL,0xad1c8eab5ee43ba2UL,0x9becce62836ac5b0UL,0x8c71dcd9ba0b495cUL,0xfd00b89747823938UL,0xe3e27a444d8d991aUL};
static readonly int[] E16={54,107,160,213,266,319,373,426,479,532,585,638,691,745,798,851,904,957,1010,1064,1117};
}

}
