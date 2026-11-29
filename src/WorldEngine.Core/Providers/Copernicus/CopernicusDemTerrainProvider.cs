using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Providers.Copernicus
{
    public enum CopernicusDemVariant { Glo30, Glo90 }

    public sealed class CopernicusDemTilePlan
    {
        public CopernicusDemTilePlan(int index,int southLatitudeDegrees,int westLongitudeDegrees,string tileId,string uri,DownloadRequestSpec request)
        {Index=index;SouthLatitudeDegrees=southLatitudeDegrees;WestLongitudeDegrees=westLongitudeDegrees;TileId=tileId;Uri=uri;Request=request;}
        public int Index{get;}public int SouthLatitudeDegrees{get;}public int WestLongitudeDegrees{get;}public int NorthLatitudeDegrees=>SouthLatitudeDegrees+1;public int EastLongitudeDegrees=>WestLongitudeDegrees+1;public string TileId{get;}public string Uri{get;}public DownloadRequestSpec Request{get;}
    }

    public sealed class CopernicusDemRequestPlan
    {
        public CopernicusDemRequestPlan(ProviderDescriptor descriptor,CopernicusDemVariant variant,IReadOnlyList<CopernicusDemTilePlan> tiles,double nativeResolutionMeters,double targetGridSpacingMeters,string resamplingPolicy)
        {Descriptor=descriptor;Variant=variant;Tiles=tiles;NativeResolutionMeters=nativeResolutionMeters;RequestedSourceResolutionMeters=nativeResolutionMeters;TargetGridSpacingMeters=targetGridSpacingMeters;ResamplingPolicy=resamplingPolicy;}
        public ProviderDescriptor Descriptor{get;}public CopernicusDemVariant Variant{get;}public IReadOnlyList<CopernicusDemTilePlan> Tiles{get;}public double NativeResolutionMeters{get;}public double RequestedSourceResolutionMeters{get;}public double TargetGridSpacingMeters{get;}public string ResamplingPolicy{get;}
    }

    /// <summary>
    /// Public no-credential Copernicus DEM COG access through the AWS Open Data
    /// mirror. The mirror is based on the 2021 Copernicus DEM release. GLO-30
    /// Public is preferred; GLO-90 is the whole-plan fallback when a required
    /// GLO-30 tile is unavailable.
    /// </summary>
    public sealed class CopernicusDemTerrainProvider
    {
        public const string DatasetVersion="aws-open-data-2021-cog";
        public const string Glo30Bucket="https://copernicus-dem-30m.s3.amazonaws.com";
        public const string Glo90Bucket="https://copernicus-dem-90m.s3.amazonaws.com";
        public const string SourceCrs="EPSG:4326";
        public const string VerticalReference="EGM2008 (EPSG:3855)";
        public const string ResamplingPolicy="provider-native-cog-bilinear-to-local-epsg4326-mosaic-then-10a-target/1";
        public const double Glo30NominalResolutionMeters=30.9d;
        public const double Glo90NominalResolutionMeters=92.8d;

        public CopernicusDemTerrainProvider(CopernicusDemVariant variant)
        {
            Variant=variant;bool fine=variant==CopernicusDemVariant.Glo30;string provider=fine?"copernicus-glo30":"copernicus-glo90",dataset=fine?"cop-dem-glo30-public":"cop-dem-glo90";double resolution=fine?Glo30NominalResolutionMeters:Glo90NominalResolutionMeters;int fallback=fine?0:1;
            string notice=fine?"produced using Copernicus WorldDEM-30 © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under COPERNICUS by the European Union and ESA; all rights reserved":"produced using Copernicus WorldDEM-90 © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under COPERNICUS by the European Union and ESA; all rights reserved";
            Descriptor=new ProviderDescriptor(new ProviderId(provider),new DatasetId(dataset),DatasetVersion,new[]{ProviderLayerKind.Elevation},ProviderCoverage.Global,resolution,ProviderAuthorityTier.GlobalReference,fallback,CredentialRequirement.None,new RateLimitPolicy(2,TimeSpan.FromMilliseconds(75),2,TimeSpan.FromSeconds(120),256L*1024L*1024L),new LicenseDescriptor("copernicus-dem-free-license",LicenseClass.AttributionRequired,"https://dataspace.copernicus.eu/explore-data/data-collections/copernicus-contributing-missions/collections-description/COP-DEM",notice),new Dictionary<string,string>{{"source","AWS Open Data public COG mirror"},{"upstreamDataset",fine?"COP-DEM_GLO-30-DGED":"COP-DEM_GLO-90-DGED"},{"release","2021"},{"format","Cloud Optimized GeoTIFF"},{"compression","DEFLATE"},{"predictor","3 floating point"},{"sampleType","Float32"},{"sourceCrs",SourceCrs},{"verticalReference",VerticalReference},{"gridRegistration","RasterPixelIsPoint"},{"credential","none"}});
        }
        public CopernicusDemVariant Variant{get;}public ProviderDescriptor Descriptor{get;}

        public CopernicusDemRequestPlan Plan(MapCoordinateContext context)
        {
            if(context==null)throw new ArgumentNullException(nameof(context));if(!Descriptor.Coverage.Covers(context.AreaOfInterest))throw new InvalidOperationException("Copernicus DEM coverage does not include the requested AOI.");double target=context.RealWorldWidthMeters/4095d;CopernicusDemTilePlan[] tiles=EnumerateTiles(context.AreaOfInterest.ProviderQueryEnvelope).ToArray();if(tiles.Length==0)throw new InvalidOperationException("Copernicus DEM tile enumeration produced no source tiles.");return new CopernicusDemRequestPlan(Descriptor,Variant,tiles,Descriptor.NominalResolutionMeters!.Value,target,ResamplingPolicy);
        }

        public IReadOnlyList<CopernicusDemTilePlan> EnumerateTiles(GeographicEnvelope envelope)
        {
            if(envelope==null)throw new ArgumentNullException(nameof(envelope));var cells=new List<Tuple<int,int>>();
            int south=Clamp((int)Math.Floor(envelope.SouthDegrees),-90,89);int northExclusive=Clamp((int)Math.Ceiling(envelope.NorthDegrees),-89,90);if(northExclusive<=south)northExclusive=south+1;
            for(int lat=south;lat<northExclusive;lat++)foreach(LongitudeInterval interval in envelope.LongitudeIntervals)
            {
                int west=(int)Math.Floor(interval.WestDegrees);int eastExclusive=(int)Math.Ceiling(interval.EastDegrees);if(interval.EastDegrees==Math.Floor(interval.EastDegrees))eastExclusive=(int)interval.EastDegrees;if(eastExclusive<=west)eastExclusive=west+1;
                for(int lon=west;lon<eastExclusive;lon++){int normalized=NormalizeCellLongitude(lon);if(!cells.Any(x=>x.Item1==lat&&x.Item2==normalized))cells.Add(Tuple.Create(lat,normalized));}
            }
            cells=cells.OrderByDescending(x=>x.Item1).ThenBy(x=>x.Item2).ToList();var result=new List<CopernicusDemTilePlan>(cells.Count);for(int i=0;i<cells.Count;i++){int lat=cells[i].Item1,lon=cells[i].Item2;string id=BuildTileId(lat,lon);string uri=Bucket+"/"+id+"/"+id+".tif";var options=new Dictionary<string,string>{{"variant",Variant.ToString()},{"tile",id},{"format","cog-geotiff"},{"compression","deflate"},{"predictor","3"},{"sampleType","float32"},{"crs","EPSG:4326"},{"vertical","EGM2008/EPSG:3855"}};var identity=new ProviderRequestIdentity(Descriptor,"GET",id,options);var request=new DownloadRequestSpec(identity,_=>new HttpRequestMessage(HttpMethod.Get,uri));result.Add(new CopernicusDemTilePlan(i,lat,lon,id,uri,request));}return result;
        }

        public string Bucket=>Variant==CopernicusDemVariant.Glo30?Glo30Bucket:Glo90Bucket;
        public int ArcSecondResolution=>Variant==CopernicusDemVariant.Glo30?1:3;
        public string ResolutionCode=>Variant==CopernicusDemVariant.Glo30?"10":"30";
        public string BuildTileId(int southLatitudeDegrees,int westLongitudeDegrees)
        {
            string ns=southLatitudeDegrees<0?"S":"N",ew=westLongitudeDegrees<0?"W":"E";return "Copernicus_DSM_COG_"+ResolutionCode+"_"+ns+Math.Abs(southLatitudeDegrees).ToString("00",CultureInfo.InvariantCulture)+"_00_"+ew+Math.Abs(westLongitudeDegrees).ToString("000",CultureInfo.InvariantCulture)+"_00_DEM";
        }
        private static int NormalizeCellLongitude(int lon){while(lon< -180)lon+=360;while(lon>=180)lon-=360;return lon;}private static int Clamp(int v,int lo,int hi)=>v<lo?lo:v>hi?hi:v;
    }
}
