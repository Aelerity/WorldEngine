using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Terrain;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Copernicus;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Health;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Ranking;
using WorldEngine.Core.Providers.USGS;

namespace WorldEngine.Core.Tests
{
internal static class Checkpoint11BTerrainTests
{
    private static int _passed,_total;

    public static int Run()
    {
        ProviderTests();TileTests();FallbackTests();GeoTiffCogTests();VerticalTests();MosaicTests();TerrainContractTests();
        Console.WriteLine("Checkpoint 11B global terrain tests: PASS ("+_passed+"/"+_total+")");
        return _total;
    }

    private static void ProviderTests()
    {
        var g30=new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo30);var g90=new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo90);
        C(g30.Descriptor.ProviderId.Value=="copernicus-glo30"&&g30.Descriptor.DatasetId.Value=="cop-dem-glo30-public","11B Copernicus GLO-30 stable provider/dataset identity");
        C(g90.Descriptor.ProviderId.Value=="copernicus-glo90"&&g90.Descriptor.DatasetId.Value=="cop-dem-glo90","11B Copernicus GLO-90 stable provider/dataset identity");
        C(g30.Descriptor.Supports(ProviderLayerKind.Elevation)&&g90.Descriptor.Supports(ProviderLayerKind.Elevation),"11B Copernicus descriptors support elevation");
        C(!g30.Descriptor.CredentialRequirement.Required&&!g90.Descriptor.CredentialRequirement.Required,"11B public AWS COG path requires no credentials");
        C(g30.Descriptor.License.LicenseClass==LicenseClass.AttributionRequired&&!string.IsNullOrWhiteSpace(g30.Descriptor.License.RequiredAttribution),"11B Copernicus licensing and attribution are explicit");
        C(g30.Descriptor.Coverage.IsGlobal&&g90.Descriptor.Coverage.IsGlobal,"11B Copernicus coverage is global");
        C(CopernicusDemTerrainProvider.SourceCrs=="EPSG:4326"&&CopernicusDemTerrainProvider.VerticalReference.Contains("EPSG:3855",StringComparison.Ordinal),"11B Copernicus source CRS and EGM2008 vertical reference explicit");
        C(g30.Descriptor.NominalResolutionMeters==CopernicusDemTerrainProvider.Glo30NominalResolutionMeters&&g90.Descriptor.NominalResolutionMeters==CopernicusDemTerrainProvider.Glo90NominalResolutionMeters,"11B GLO-30/GLO-90 nominal source resolutions explicit");

        var health=new ProviderHealthMonitor(SystemClock.Instance);var ranker=new ProviderRanker(health);var usgs=new Usgs3DepTerrainProvider();
        MapCoordinateContext sf=Ctx(37.7749,-122.4194,14336,0);ProviderRankResult sfRank=ranker.Rank(new[]{usgs.Descriptor,g30.Descriptor,g90.Descriptor},new ProviderRankRequest(ProviderLayerKind.Elevation,sf.AreaOfInterest,14336d/4095d,new CredentialAvailabilitySnapshot(null),32d));
        C(sfRank.HasCandidates&&sfRank.RankedCandidates[0].ProviderId.Value=="usgs","11B qualifying U.S. AOI still prefers authoritative USGS");
        MapCoordinateContext zurich=Ctx(47.3769,8.5417,14336,0);ProviderRankResult zRank=ranker.Rank(new[]{usgs.Descriptor,g30.Descriptor,g90.Descriptor},new ProviderRankRequest(ProviderLayerKind.Elevation,zurich.AreaOfInterest,14336d/4095d,new CredentialAvailabilitySnapshot(null),32d));
        C(zRank.HasCandidates&&zRank.RankedCandidates[0].ProviderId.Value=="copernicus-glo30","11B Zürich selects Copernicus GLO-30 global primary");
        C(zRank.RankedCandidates.Any(x=>x.ProviderId.Value=="copernicus-glo90"),"11B GLO-90 remains eligible as explicit coarse fallback");
    }

    private static void TileTests()
    {
        var g30=new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo30);MapCoordinateContext z=Ctx(47.3769,8.5417,14336,0);CopernicusDemRequestPlan plan=g30.Plan(z);
        C(plan.Tiles.Count==1&&plan.Tiles[0].SouthLatitudeDegrees==47&&plan.Tiles[0].WestLongitudeDegrees==8,"11B Zürich exact AOI enumerates N47 E008 source cell");
        C(plan.Tiles[0].TileId=="Copernicus_DSM_COG_10_N47_00_E008_00_DEM","11B GLO-30 tile naming uses documented resolution code 10");
        C(plan.Tiles[0].Uri==CopernicusDemTerrainProvider.Glo30Bucket+"/"+plan.Tiles[0].TileId+"/"+plan.Tiles[0].TileId+".tif","11B GLO-30 public COG URI is deterministic");
        C(plan.Tiles.Select(x=>x.Index).SequenceEqual(Enumerable.Range(0,plan.Tiles.Count)),"11B Copernicus tile ordering is deterministic");
        CopernicusDemRequestPlan repeat=g30.Plan(z);C(repeat.Tiles.Select(x=>x.Request.Identity.RequestKey).SequenceEqual(plan.Tiles.Select(x=>x.Request.Identity.RequestKey)),"11B Copernicus request identities are deterministic");
        C(!plan.Tiles[0].Request.Identity.CanonicalMetadata.Contains("token",StringComparison.OrdinalIgnoreCase)&&!plan.Tiles[0].Request.Identity.CanonicalMetadata.Contains("secret",StringComparison.OrdinalIgnoreCase),"11B Copernicus request identity contains no credential material");
        C(Math.Abs(plan.TargetGridSpacingMeters-14336d/4095d)<1e-12&&plan.NativeResolutionMeters>plan.TargetGridSpacingMeters,"11B source resolution is modeled independently from 4096 target spacing");
        C(plan.RequestedSourceResolutionMeters==plan.NativeResolutionMeters&&plan.ResamplingPolicy.Contains("provider-native",StringComparison.Ordinal),"11B acquisition plan preserves native-source and resampling policy metadata");

        var g90=new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo90);CopernicusDemRequestPlan p90=g90.Plan(z);C(p90.Tiles[0].TileId=="Copernicus_DSM_COG_30_N47_00_E008_00_DEM"&&p90.Tiles[0].Uri.StartsWith(CopernicusDemTerrainProvider.Glo90Bucket,StringComparison.Ordinal),"11B GLO-90 fallback uses resolution code 30 and separate bucket");

        MapCoordinateContext seam=Ctx(47.0,8.999,20000,0);IReadOnlyList<CopernicusDemTilePlan> seamTiles=g30.EnumerateTiles(seam.ProviderQueryEnvelope);C(seamTiles.Select(x=>x.WestLongitudeDegrees).Distinct().Count()>=2,"11B AOI crossing a one-degree boundary enumerates every required source tile");
        C(seamTiles.Select(x=>x.TileId).SequenceEqual(seamTiles.Select(x=>x.TileId).Distinct(StringComparer.Ordinal)),"11B source tile enumeration contains no duplicate geocells");
        C(seamTiles.Select(x=>x.TileId).SequenceEqual(seamTiles.OrderByDescending(x=>x.SouthLatitudeDegrees).ThenBy(x=>x.WestLongitudeDegrees).Select(x=>x.TileId)),"11B source tile enumeration uses deterministic north-to-south / west-to-east ordering");

        MapCoordinateContext anti=Ctx(0,179.95,30000,0);IReadOnlyList<CopernicusDemTilePlan> antiTiles=g30.EnumerateTiles(anti.ProviderQueryEnvelope);C(anti.ProviderQueryEnvelope.CrossesAntimeridian&&antiTiles.Any(x=>x.WestLongitudeDegrees==179)&&antiTiles.Any(x=>x.WestLongitudeDegrees== -180),"11B antimeridian-safe enumeration covers both longitude sides");
    }

    private static void FallbackTests()
    {
        var g30=new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo30);var plan=g30.Plan(Ctx(47.3769,8.5417,14336,0));ProviderRequestIdentity id=plan.Tiles[0].Request.Identity;
        C(CopernicusDemFallbackPolicy.ShouldFallbackWholePlanFromGlo30(AcquisitionResult.Failed(id,1,HttpStatusCode.NotFound,new AcquisitionFailure(AcquisitionFailureKind.PermanentHttp,"404"))),"11B GLO-30 404 selects whole-plan GLO-90 fallback");
        C(!CopernicusDemFallbackPolicy.ShouldFallbackWholePlanFromGlo30(AcquisitionResult.Failed(id,3,HttpStatusCode.ServiceUnavailable,new AcquisitionFailure(AcquisitionFailureKind.TransientNetwork,"503"))),"11B transient server failure does not masquerade as GLO-30 coverage absence");
        C(!CopernicusDemFallbackPolicy.ShouldFallbackWholePlanFromGlo30(AcquisitionResult.Failed(id,3,null,new AcquisitionFailure(AcquisitionFailureKind.Timeout,"timeout"))),"11B timeout does not trigger resolution downgrade");
        C(!CopernicusDemFallbackPolicy.ShouldFallbackWholePlanFromGlo30(AcquisitionResult.Failed(id,1,HttpStatusCode.Forbidden,new AcquisitionFailure(AcquisitionFailureKind.AuthenticationRejected,"403"))),"11B access rejection does not trigger resolution downgrade");
    }

    private static void GeoTiffCogTests()
    {
        float[] source={100.25f,101.5f,102.75f,104f,200.125f,201.25f,202.5f,203.75f,300f,301.125f,302.25f,303.5f};TerrainSourceMetadata meta=CopMeta();var decoder=new GeoTiffFloat32Decoder();
        byte[] cog=BuildTiledFloatCog(4,3,source,4326,3,8,3,true);TerrainRaster r;using(var ms=new MemoryStream(cog,false))r=decoder.Decode(ms,meta,7,46,9,48);
        C(r.Width==4&&r.Height==3,"11B Copernicus-format tiled Float32 GeoTIFF dimensions decode");
        C(r.Metadata.Crs==TerrainSourceCrs.Epsg4326,"11B Copernicus-format GeoTIFF EPSG4326 recognized");
        C(r.Metadata.GeoreferencingSource.Contains("PixelIsPoint",StringComparison.Ordinal),"11B RasterPixelIsPoint registration is preserved");
        C(Math.Abs(r.West-7.875)<1e-12&&Math.Abs(r.North-47.125)<1e-12&&Math.Abs(r.East-8.875)<1e-12&&Math.Abs(r.South-46.375)<1e-12,"11B PixelIsPoint half-cell georeferencing bounds are exact");
        C(r.NoDataCount==0,"11B Copernicus COG without GDAL_NODATA is accepted when all samples are finite");
        C(Math.Abs(r[0,0]-source[0])<1e-6&&Math.Abs(r[2,3]-source[11])<1e-6,"11B DEFLATE floating Predictor=3 reconstructs exact Float32 samples");
        C(r[0,0]<r[1,0]&&r[1,0]<r[2,0],"11B top-left row orientation remains north-to-south");
        Throws<NotSupportedException>(()=>Decode(BuildTiledFloatCog(4,3,source,4326,4,8,3,true),meta),"11B unsupported TIFF predictor fails closed");
        Throws<NotSupportedException>(()=>Decode(BuildTiledFloatCog(4,3,source,4326,3,32773,3,true),meta),"11B unsupported TIFF compression fails closed");
        Throws<NotSupportedException>(()=>Decode(BuildTiledFloatCog(4,3,source,4326,3,8,1,true),meta),"11B non-Float TIFF sample format fails closed");
        Throws<NotSupportedException>(()=>Decode(BuildTiledFloatCog(4,3,source,32632,3,8,3,true),meta),"11B unsupported projected/source CRS fails closed");
        Throws<InvalidDataException>(()=>Decode(BuildTiledFloatCog(4,3,source,3857,3,8,3,true),meta),"11B source CRS mismatch with provider metadata fails closed");
    }

    private static void VerticalTests()
    {
        VerticalReference navd=VerticalReference.ParseKnown("North American Vertical Datum of 1988 (NAVD 88)");VerticalReference egm=VerticalReference.ParseKnown("EGM2008 (EPSG:3855)");VerticalReference ellipsoid=VerticalReference.ParseKnown("WGS84 ellipsoid");
        C(navd.DatumKind==VerticalDatumKind.Navd88&&navd.Family==VerticalReferenceFamily.Orthometric,"11B NAVD88 vertical metadata parses as orthometric NAVD88");
        C(egm.DatumKind==VerticalDatumKind.Egm2008&&egm.EpsgCode==3855&&egm.Family==VerticalReferenceFamily.Orthometric,"11B Copernicus EGM2008 EPSG3855 vertical metadata parses explicitly");
        C(ellipsoid.Family==VerticalReferenceFamily.Ellipsoidal,"11B ellipsoidal heights remain distinguishable from orthometric heights");
        VerticalNormalizationResult en=VerticalReferenceNormalizer.NormalizeSingleSourceOrthometric("EGM2008 (EPSG:3855)");C(en.NumericOffsetMeters==0&&!en.NumericValuesChanged&&en.Source.DatumKind==VerticalDatumKind.Egm2008,"11B single-source EGM2008 normalization preserves numeric values and datum identity");
        VerticalNormalizationResult nn=VerticalReferenceNormalizer.NormalizeSingleSourceOrthometric("NAVD88");C(nn.NumericOffsetMeters==0&&!nn.NumericValuesChanged&&nn.Source.DatumKind==VerticalDatumKind.Navd88,"11B single-source NAVD88 normalization preserves numeric values and datum identity");
        C(en.CanonicalReference==VerticalReferenceNormalizer.PreservedOrthometricCanonical&&en.TransformId==VerticalReferenceNormalizer.PreservedOrthometricTransform,"11B canonical vertical policy explicitly records source-datum-preserved orthometric metres");
        Throws<InvalidOperationException>(()=>VerticalReferenceNormalizer.NormalizeSingleSourceOrthometric("unknown local datum"),"11B unknown vertical datum fails closed instead of guessing");
        Throws<InvalidOperationException>(()=>VerticalReferenceNormalizer.NormalizeSingleSourceOrthometric("WGS84 ellipsoid"),"11B unsupported ellipsoidal-to-orthometric transform fails closed");
        Throws<NotSupportedException>(()=>VerticalReferenceNormalizer.EnsureBlendCompatible(en,nn),"11B NAVD88 and EGM2008 cannot be silently blended");
        VerticalReferenceNormalizer.EnsureBlendCompatible(en,VerticalReferenceNormalizer.NormalizeSingleSourceOrthometric("EGM2008 EPSG:3855"));C(true,"11B same-datum orthometric sources are blend-compatible under current policy");
    }

    private static void MosaicTests()
    {
        var provider=new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo30);MapCoordinateContext context=Ctx(47.0,8.999,20000,0);CopernicusDemRequestPlan plan=provider.Plan(context);var tiles=new List<TerrainRaster>();TerrainSourceMetadata meta=CopMeta();
        foreach(CopernicusDemTilePlan p in plan.Tiles)tiles.Add(PlaneTile(p,meta,360,360));TerrainRaster mosaic=CopernicusTerrainRasterMosaic.Build(plan,tiles,context.AreaOfInterest,meta,CancellationToken.None);
        C(mosaic.Metadata.Crs==TerrainSourceCrs.Epsg4326&&mosaic.Width>2&&mosaic.Height>2,"11B bounded Copernicus mosaic preserves EPSG4326 georeferencing");
        C(mosaic.West<=context.ProviderQueryEnvelope.LongitudeIntervals[0].WestDegrees&&mosaic.East>=context.ProviderQueryEnvelope.LongitudeIntervals[0].EastDegrees,"11B bounded mosaic covers exact AOI longitude envelope");
        C(mosaic.South<=context.ProviderQueryEnvelope.SouthDegrees&&mosaic.North>=context.ProviderQueryEnvelope.NorthDegrees,"11B bounded mosaic covers exact AOI latitude envelope");
        double y=context.CenterWgs84.LatitudeDegrees;float left=mosaic.SampleBilinear(8.998,y),right=mosaic.SampleBilinear(9.002,y);C(!float.IsNaN(left)&&!float.IsNaN(right)&&Math.Abs((right-left)-4f)<3.0f,"11B bilinear source sampling remains continuous across a one-degree tile seam");
        C(mosaic.SampleBilinear(context.CenterWgs84.LongitudeDegrees,context.ProviderQueryEnvelope.NorthDegrees-0.01)>mosaic.SampleBilinear(context.CenterWgs84.LongitudeDegrees,context.ProviderQueryEnvelope.SouthDegrees+0.01),"11B Copernicus mosaic preserves north/south row orientation");
        C(CopernicusTerrainRasterMosaic.LongitudePostingMultiplier(47)==1&&CopernicusTerrainRasterMosaic.LongitudePostingMultiplier(55)==1.5&&CopernicusTerrainRasterMosaic.LongitudePostingMultiplier(65)==2&&CopernicusTerrainRasterMosaic.LongitudePostingMultiplier(75)==3&&CopernicusTerrainRasterMosaic.LongitudePostingMultiplier(82)==5&&CopernicusTerrainRasterMosaic.LongitudePostingMultiplier(86)==10,"11B Copernicus latitude posting multipliers match product grid zones");
        MapCoordinateContext anti=Ctx(0,179.95,30000,0);CopernicusDemRequestPlan antiPlan=provider.Plan(anti);var antiRasters=antiPlan.Tiles.Select(x=>PlaneTile(x,meta,8,8)).ToArray();Throws<NotSupportedException>(()=>CopernicusTerrainRasterMosaic.Build(antiPlan,antiRasters,anti.AreaOfInterest,meta,CancellationToken.None),"11B local EPSG4326 antimeridian mosaic fails closed rather than creating a discontinuous raster");
    }


    private static void TerrainContractTests()
    {
        C(TerrainSampler.ProductionSize==4096,"11B final terrain target remains exactly 4096x4096");MapCoordinateContext z=Ctx(47.3769,8.5417,14336,0);C(Math.Abs(z.RealWorldWidthMeters/(TerrainSampler.ProductionSize-1)-14336d/4095d)<1e-12,"11B Zürich target grid spacing derives from exact 10A map context");
        TerrainSourceMetadata meta=CopMeta();GeographicEnvelope e=z.ProviderQueryEnvelope;LongitudeInterval li=e.LongitudeIntervals[0];float[] plane=new float[64*64];for(int row=0;row<64;row++)for(int col=0;col<64;col++)plane[row*64+col]=(float)(500+row*0.25+col*0.5);TerrainRaster src=new TerrainRaster(64,64,li.WestDegrees-0.1,e.SouthDegrees-0.1,li.EastDegrees+0.1,e.NorthDegrees+0.1,plane,meta);TerrainSamplingResult sampled=new TerrainSampler().Sample(z,src,64,64,2,CancellationToken.None);C(sampled.Grid[0,0]<sampled.Grid[63,63]&&sampled.CoordinateTransformMethod=="exact-10A-per-sample","11B Zürich sampling orientation uses exact 10A coordinate authority");
        TerrainR16Encoding r16=TerrainR16Encoding.Encode(sampled.Grid);C(r16.MaximumQuantizationErrorMeters<=r16.ScaleMeters/65535d/2d+1e-9,"11B R16 reconstruction error remains bounded by half quantum");double sea=511.7,gameOffset=r16.OffsetForSourceZeroAt(sea);C(Math.Abs(gameOffset-(sea+r16.OffsetMeters))<1e-12,"11B CS2 vertical anchor formula remains SeaLevel plus source R16 offset");C(Math.Abs(sea-511.7)<1e-12,"11B vertical anchor contract does not mutate the supplied CS2 SeaLevel value");

        TerrainRaster zurichMeshSource=GeographicPlaneRaster(z,16,16,1d);TerrainSamplingResult zurichMesh=new TerrainSampler().Sample(z,zurichMeshSource,513,513,2,CancellationToken.None);C(zurichMesh.MaximumCoordinateTransformErrorMeters<=0.001d&&zurichMesh.CoordinateTransformMethod=="10A-129x129-validated-bilinear-transform-mesh","11B Zürich production transform mesh adaptively refines 65x65 to 129x129 below 1 mm");
        MapCoordinateContext highLatitude=Ctx(80d,8.5d,14336d,0d);TerrainRaster highLatitudeSource=GeographicPlaneRaster(highLatitude,16,16,1d);TerrainSamplingResult highLatitudeMesh=new TerrainSampler().Sample(highLatitude,highLatitudeSource,513,513,2,CancellationToken.None);C(highLatitudeMesh.MaximumCoordinateTransformErrorMeters<=0.001d&&highLatitudeMesh.CoordinateTransformMethod=="10A-257x257-validated-bilinear-transform-mesh","11B high-latitude vanilla terrain refines transform mesh again below 1 mm");
        C(zurichMesh.MaximumCoordinateTransformErrorMeters<0.00035d,"11B Zürich refined coordinate mesh retains sub-0.35 mm ellipsoidal ground error");
        C(BitConverter.DoubleToInt64Bits(zurichMesh.Grid.GridSpacingMeters)==BitConverter.DoubleToInt64Bits(14336d/512d),"11B 1:1 terrain grid spacing is unchanged by the CS2-footprint spacing rule");
        MapCoordinateContext scaled=Ctx(38.5449,-121.7405,4000d,0d);TerrainSamplingResult scaledMesh=new TerrainSampler().Sample(scaled,GeographicPlaneRaster(scaled,16,16,1d),513,513,2,CancellationToken.None);
        C(Math.Abs(scaledMesh.Grid.GridSpacingMeters-14336d/512d)<1e-12,"11B scaled-width terrain grid spacing is in CS2 metres (14336/512), not real-world metres (4000/512)");
        Throws<ArgumentException>(()=>new TerrainGrid(2,2,1,new[]{1f,float.NaN,2f,3f}),"11B canonical terrain grid rejects unresolved non-finite elevation samples");
    }

    private static TerrainRaster Decode(byte[] bytes,TerrainSourceMetadata meta){using var ms=new MemoryStream(bytes,false);return new GeoTiffFloat32Decoder().Decode(ms,meta,7,46,9,48);}
    private static TerrainSourceMetadata CopMeta()=>new TerrainSourceMetadata("copernicus-glo30","cop-dem-glo30-public",CopernicusDemTerrainProvider.DatasetVersion,TerrainSourceCrs.Epsg4326,CopernicusDemTerrainProvider.VerticalReference,"metres",CopernicusDemTerrainProvider.Glo30NominalResolutionMeters,"fixture");
    private static MapCoordinateContext Ctx(double lat,double lon,double width,double rotation)=>new MapCoordinateContext(new Wgs84Coordinate(lat,lon),new MapGeometryProfile(width,width,14336,14336),rotation);


    private static TerrainRaster GeographicPlaneRaster(MapCoordinateContext context,int width,int height,double paddingDegrees)
    {
        GeographicEnvelope envelope=context.ProviderQueryEnvelope;if(envelope.CrossesAntimeridian||envelope.LongitudeIntervals.Count!=1)throw new InvalidOperationException("Fixture requires one local longitude interval.");LongitudeInterval interval=envelope.LongitudeIntervals[0];float[] values=new float[width*height];for(int row=0;row<height;row++)for(int col=0;col<width;col++)values[row*width+col]=(float)(100d+row*0.5d+col*0.25d);return new TerrainRaster(width,height,interval.WestDegrees-paddingDegrees,envelope.SouthDegrees-paddingDegrees,interval.EastDegrees+paddingDegrees,envelope.NorthDegrees+paddingDegrees,values,CopMeta());
    }

    private static TerrainRaster PlaneTile(CopernicusDemTilePlan plan,TerrainSourceMetadata metadata,int width,int height)
    {
        float[] values=new float[width*height];double dx=1d/width,dy=1d/height;for(int row=0;row<height;row++)for(int col=0;col<width;col++){double lon=plan.WestLongitudeDegrees+(col+0.5d)*dx,lat=plan.NorthLatitudeDegrees-(row+0.5d)*dy;values[row*width+col]=(float)(lat*1000d+lon*1000d);}return new TerrainRaster(width,height,plan.WestLongitudeDegrees,plan.SouthLatitudeDegrees,plan.EastLongitudeDegrees,plan.NorthLatitudeDegrees,values,metadata);
    }

    private static byte[] BuildTiledFloatCog(int width,int height,float[] samples,int epsg,ushort predictor,ushort compression,ushort sampleFormat,bool pixelIsPoint)
    {
        if(samples==null||samples.Length!=width*height)throw new ArgumentException("sample count");byte[] predictorBytes=EncodeFloatingPredictor(samples,width,height);byte[] stored=compression==8||compression==32946?Zlib(predictorBytes):predictorBytes;
        const ushort entryCount=17;int ifdOffset=8,ifdBytes=2+entryCount*12+4,scaleOffset=ifdOffset+ifdBytes,tieOffset=scaleOffset+24;ushort[] keys={(ushort)1,(ushort)1,(ushort)0,(ushort)3,(ushort)1024,(ushort)0,(ushort)1,(ushort)2,(ushort)1025,(ushort)0,(ushort)1,(ushort)(pixelIsPoint?2:1),(ushort)2048,(ushort)0,(ushort)1,(ushort)epsg};int keyOffset=tieOffset+48,tileOffset=keyOffset+keys.Length*2;
        using var ms=new MemoryStream();using var bw=new BinaryWriter(ms,Encoding.ASCII,true);bw.Write((byte)'I');bw.Write((byte)'I');W16(bw,42);W32(bw,(uint)ifdOffset);ms.Position=ifdOffset;W16(bw,entryCount);
        ELong(bw,256,(uint)width);ELong(bw,257,(uint)height);EShort(bw,258,32);EShort(bw,259,compression);EShort(bw,262,1);EShort(bw,274,1);EShort(bw,277,1);EShort(bw,284,1);EShort(bw,317,predictor);ELong(bw,322,(uint)width);ELong(bw,323,(uint)height);ELong(bw,324,(uint)tileOffset);ELong(bw,325,(uint)stored.Length);EShort(bw,339,sampleFormat);EOffset(bw,33550,12,3,(uint)scaleOffset);EOffset(bw,33922,12,6,(uint)tieOffset);EOffset(bw,34735,3,(uint)keys.Length,(uint)keyOffset);W32(bw,0);
        ms.Position=scaleOffset;WD(bw,0.25);WD(bw,0.25);WD(bw,0);ms.Position=tieOffset;foreach(double x in new[]{0d,0d,0d,8d,47d,0d})WD(bw,x);ms.Position=keyOffset;foreach(ushort k in keys)W16(bw,k);ms.Position=tileOffset;bw.Write(stored);return ms.ToArray();
    }

    private static byte[] EncodeFloatingPredictor(float[] samples,int width,int height)
    {
        const int bps=4;int rowBytes=width*bps;byte[] encoded=new byte[rowBytes*height];for(int row=0;row<height;row++){byte[] shuffled=new byte[rowBytes];for(int sample=0;sample<width;sample++){byte[] raw=BitConverter.GetBytes(samples[row*width+sample]);if(!BitConverter.IsLittleEndian)Array.Reverse(raw);for(int b=0;b<bps;b++){int plane=bps-b-1;shuffled[plane*width+sample]=raw[b];}}for(int i=rowBytes-1;i>=1;i--)shuffled[i]=unchecked((byte)(shuffled[i]-shuffled[i-1]));Buffer.BlockCopy(shuffled,0,encoded,row*rowBytes,rowBytes);}return encoded;
    }
    private static byte[] Zlib(byte[] data){using var output=new MemoryStream();using(var zs=new ZLibStream(output,CompressionLevel.Optimal,true))zs.Write(data,0,data.Length);return output.ToArray();}
    private static void ELong(BinaryWriter w,ushort tag,uint value)=>EOffset(w,tag,4,1,value);private static void EShort(BinaryWriter w,ushort tag,ushort value){W16(w,tag);W16(w,3);W32(w,1);W16(w,value);W16(w,0);}private static void EOffset(BinaryWriter w,ushort tag,ushort type,uint count,uint value){W16(w,tag);W16(w,type);W32(w,count);W32(w,value);}private static void W16(BinaryWriter w,ushort v){w.Write((byte)v);w.Write((byte)(v>>8));}private static void W32(BinaryWriter w,uint v){w.Write((byte)v);w.Write((byte)(v>>8));w.Write((byte)(v>>16));w.Write((byte)(v>>24));}private static void WD(BinaryWriter w,double v){byte[] b=BitConverter.GetBytes(v);if(!BitConverter.IsLittleEndian)Array.Reverse(b);w.Write(b);}
    private static string Temp(){string p=Path.Combine(Path.GetTempPath(),"worldengine-11b-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}private static void Del(string p){try{if(Directory.Exists(p))Directory.Delete(p,true);}catch{}}
    private static void C(bool ok,string name){_total++;if(!ok)throw new Exception("FAIL  "+name);_passed++;Console.WriteLine("PASS  "+name);}private static void Throws<T>(Action a,string name)where T:Exception{_total++;try{a();throw new Exception("Expected "+typeof(T).Name+": "+name);}catch(T){_passed++;Console.WriteLine("PASS  "+name);}}
}
}
