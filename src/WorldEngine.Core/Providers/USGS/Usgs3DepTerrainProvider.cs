using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Terrain;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Providers.USGS
{
    public sealed class Usgs3DepTerrainTilePlan
    {
        public Usgs3DepTerrainTilePlan(int index,int row,int column,int pixelRow,int pixelColumn,int width,int height,double west,double south,double east,double north,string uri,DownloadRequestSpec request)
        {
            Index=index;Row=row;Column=column;PixelRow=pixelRow;PixelColumn=pixelColumn;Width=width;Height=height;West=west;South=south;East=east;North=north;Uri=uri;Request=request;
        }
        public int Index{get;} public int Row{get;} public int Column{get;} public int PixelRow{get;} public int PixelColumn{get;} public int Width{get;} public int Height{get;}
        public double West{get;} public double South{get;} public double East{get;} public double North{get;} public string Uri{get;} public DownloadRequestSpec Request{get;}
    }

    public sealed class Usgs3DepTerrainRequestPlan
    {
        public Usgs3DepTerrainRequestPlan(ProviderDescriptor provider,double west,double south,double east,double north,int width,int height,double targetSpacing,double requestedProjectedSpacing,double nominalGroundSpacing,string resolutionSelectionReason,IEnumerable<Usgs3DepTerrainTilePlan> elevationTiles,string catalogUri,DownloadRequestSpec catalog)
            : this(provider,west,south,east,north,width,height,targetSpacing,requestedProjectedSpacing,nominalGroundSpacing,resolutionSelectionReason,"target-grid-source/1",1d,"None","bilinear/1",elevationTiles,catalogUri,catalog)
        {
        }

        public Usgs3DepTerrainRequestPlan(ProviderDescriptor provider,double west,double south,double east,double north,int width,int height,double targetSpacing,double requestedProjectedSpacing,double nominalGroundSpacing,string resolutionSelectionReason,string fidelityProfile,double oversampleFactor,string exportCompression,string resamplingKernel,IEnumerable<Usgs3DepTerrainTilePlan> elevationTiles,string catalogUri,DownloadRequestSpec catalog)
        {
            Provider=provider;West=west;South=south;East=east;North=north;Width=width;Height=height;TargetOutputSpacingMeters=targetSpacing;RequestedProjectedPixelSpacingMeters=requestedProjectedSpacing;NominalGroundPixelSpacingMeters=nominalGroundSpacing;ResolutionSelectionReason=resolutionSelectionReason;FidelityProfile=fidelityProfile;OversampleFactor=oversampleFactor;ExportCompression=exportCompression;ResamplingKernel=resamplingKernel;
            ElevationTiles=elevationTiles.OrderBy(x=>x.Index).ToArray();if(ElevationTiles.Count==0)throw new ArgumentException("At least one elevation tile is required.",nameof(elevationTiles));CatalogUri=catalogUri;CatalogRequest=catalog;
        }
        public ProviderDescriptor Provider{get;} public double West{get;}public double South{get;}public double East{get;}public double North{get;}public int Width{get;}public int Height{get;}public double TargetOutputSpacingMeters{get;}public double RequestedProjectedPixelSpacingMeters{get;}public double NominalGroundPixelSpacingMeters{get;}public string ResolutionSelectionReason{get;}
        public string FidelityProfile{get;} public double OversampleFactor{get;} public string ExportCompression{get;} public string ResamplingKernel{get;}
        public IReadOnlyList<Usgs3DepTerrainTilePlan> ElevationTiles{get;} public string ElevationUri=>ElevationTiles[0].Uri; public DownloadRequestSpec ElevationRequest=>ElevationTiles[0].Request; public string CatalogUri{get;}public DownloadRequestSpec CatalogRequest{get;}
    }

    public sealed class Usgs3DepCatalogMetadata
    {
        public Usgs3DepCatalogMetadata(IEnumerable<string> verticalDatums,IEnumerable<double> resolutionValues,IEnumerable<string> datasetIds,IEnumerable<string> sources)
        {VerticalDatums=verticalDatums.Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray();SourceResolutionValues=resolutionValues.Where(x=>x>0&&!double.IsNaN(x)&&!double.IsInfinity(x)).Distinct().OrderBy(x=>x).ToArray();DatasetIds=datasetIds.Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray();Sources=sources.Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray();}
        public IReadOnlyList<string> VerticalDatums{get;}public IReadOnlyList<double> SourceResolutionValues{get;}public IReadOnlyList<string> DatasetIds{get;}public IReadOnlyList<string> Sources{get;}
        public string VerticalReferenceLabel=>VerticalDatums.Count==0?"3DEP_DYNAMIC_SOURCE_DEPENDENT":string.Join("+",VerticalDatums);
        public string CanonicalSummary=>"vertical="+VerticalReferenceLabel+";catalogResolutionValues="+string.Join(",",SourceResolutionValues.Select(x=>x.ToString("R",CultureInfo.InvariantCulture)))+";datasetIds="+string.Join(",",DatasetIds)+";sources="+string.Join(",",Sources);
    }

    public sealed class Usgs3DepTerrainProvider
    {
        public const string ServiceBase="https://elevation.nationalmap.gov/arcgis/rest/services/3DEPElevation/ImageServer";
        public const string DatasetVersion="service-published-2026-07-20";
        public const int ServiceMaximumExportDimension=8000;
        public const int ReliableTileDimension=2048;
        public const int MaximumCompositeDimension=4096;
        public const int HighFidelityMaximumCompositeDimension=8192;
        public const double HighFidelityOversampleFactor=2d;
        public const int FinalTerrainDimension=4096;
        public Usgs3DepTerrainProvider()
        {
            Descriptor=new ProviderDescriptor(new ProviderId("usgs"),new DatasetId("3dep-dynamic"),DatasetVersion,new[]{ProviderLayerKind.Elevation},
                ProviderCoverage.Regional(-15d,72d,new LongitudeInterval(-180d,-65d),new LongitudeInterval(140d,180d)),1d,ProviderAuthorityTier.NationalAuthoritative,0,CredentialRequirement.None,
                new RateLimitPolicy(2,TimeSpan.FromMilliseconds(100),4,TimeSpan.FromSeconds(90),512L*1024L*1024L),
                new LicenseDescriptor("usgs-public-domain",LicenseClass.PublicDomain,"https://www.usgs.gov/3d-elevation-program/about-3dep-products-services","USGS 3D Elevation Program (3DEP)"),
                new Dictionary<string,string>{{"service","3DEP Bare Earth DEM Dynamic ImageServer"},{"serviceCrs","EPSG:3857"},{"pixelType","F32"},{"serviceMaxImageDimension",ServiceMaximumExportDimension.ToString(CultureInfo.InvariantCulture)},{"reliableTileDimension",ReliableTileDimension.ToString(CultureInfo.InvariantCulture)}});
        }
        public ProviderDescriptor Descriptor{get;}

        public Usgs3DepTerrainRequestPlan Plan(MapCoordinateContext context)
        {
            return PlanCore(context,false);
        }

        public Usgs3DepTerrainRequestPlan PlanHighFidelity(MapCoordinateContext context)
        {
            return PlanCore(context,true);
        }

        private Usgs3DepTerrainRequestPlan PlanCore(MapCoordinateContext context,bool highFidelity)
        {
            if(context==null)throw new ArgumentNullException(nameof(context));
            if(!Descriptor.Coverage.Covers(context.AreaOfInterest))throw new InvalidOperationException("USGS 3DEP terrain policy coverage does not include the requested AOI.");
            if(context.ProviderQueryEnvelope.LongitudeIntervals.Count!=1)throw new NotSupportedException("USGS terrain acquisition does not support antimeridian AOIs.");
            LongitudeInterval lon=context.ProviderQueryEnvelope.LongitudeIntervals[0];
            ProjectedCoordinate sw=WebMercator.Forward(new Wgs84Coordinate(context.ProviderQueryEnvelope.SouthDegrees,lon.WestDegrees));
            ProjectedCoordinate ne=WebMercator.Forward(new Wgs84Coordinate(context.ProviderQueryEnvelope.NorthDegrees,lon.EastDegrees));
            double target=context.RealWorldWidthMeters/(FinalTerrainDimension-1);
            double scale=WebMercator.ScaleFactor(context.CenterWgs84.LatitudeDegrees);
            double oversample=highFidelity?HighFidelityOversampleFactor:1d;
            double projectedSpacing=Math.Max(1d,target*scale/oversample);
            double pad=2d*projectedSpacing;
            double west=sw.X-pad,south=sw.Y-pad,east=ne.X+pad,north=ne.Y+pad;
            int maxDimension=highFidelity?HighFidelityMaximumCompositeDimension:MaximumCompositeDimension;
            int width=Clamp((int)Math.Ceiling((east-west)/projectedSpacing),64,maxDimension);
            int height=Clamp((int)Math.Ceiling((north-south)/projectedSpacing),64,maxDimension);
            double px=Math.Max((east-west)/width,(north-south)/height),ground=px/scale;
            string fidelityProfile=highFidelity?"nyquist-2x-source/1":"target-grid-source/1";
            string compression=highFidelity?"LZ77":"None";
            string kernel=highFidelity?"bounded-catmull-rom/1":"bilinear/1";
            string resolutionReason=highFidelity
                ?"3DEP dynamic service sampled at approximately 2x the final terrain Nyquist rate (about half target-grid spacing), losslessly compressed per tile, then resampled with a bounded Catmull-Rom kernel into the fixed 4096 terrain grid"
                :"3DEP dynamic service output requested at target-grid spacing; export is partitioned into <=2048-pixel deterministic tiles to avoid large single-request server failures while preserving composite resolution";
            Usgs3DepTerrainTilePlan[] tiles=BuildTiles(west,south,east,north,width,height,compression,fidelityProfile);
            string bbox=F(west)+","+F(south)+","+F(east)+","+F(north);
            var qopts=new Dictionary<string,string>{{"where","1=1"},{"geometry",bbox},{"geometryType","esriGeometryEnvelope"},{"inSR","3857"},{"spatialRel","esriSpatialRelIntersects"},{"outFields","Dataset_ID,Source,VerticalDatum,Resolution_X,Resolution_Y"},{"returnGeometry","false"},{"f","json"}};
            var qid=new ProviderRequestIdentity(Descriptor,"GET","3dep-dynamic-catalog",qopts);
            string query=ServiceBase+"/query?where=1%3D1&geometry="+E(bbox)+"&geometryType=esriGeometryEnvelope&inSR=3857&spatialRel=esriSpatialRelIntersects&outFields=Dataset_ID%2CSource%2CVerticalDatum%2CResolution_X%2CResolution_Y&returnGeometry=false&f=json";
            var catalog=new DownloadRequestSpec(qid,_=>new HttpRequestMessage(HttpMethod.Get,query));
            return new Usgs3DepTerrainRequestPlan(Descriptor,west,south,east,north,width,height,target,px,ground,resolutionReason,fidelityProfile,oversample,compression,kernel,tiles,query,catalog);
        }

        private Usgs3DepTerrainTilePlan[] BuildTiles(double west,double south,double east,double north,int width,int height,string compression,string fidelityProfile)
        {
            int columns=(width+ReliableTileDimension-1)/ReliableTileDimension,rows=(height+ReliableTileDimension-1)/ReliableTileDimension,index=0;
            double pixelWidth=(east-west)/width,pixelHeight=(north-south)/height;
            var tiles=new List<Usgs3DepTerrainTilePlan>(rows*columns);
            for(int row=0;row<rows;row++)
            {
                int pixelRow=row*ReliableTileDimension,tileHeight=Math.Min(ReliableTileDimension,height-pixelRow);
                double tileNorth=north-pixelRow*pixelHeight,tileSouth=north-(pixelRow+tileHeight)*pixelHeight;
                for(int column=0;column<columns;column++)
                {
                    int pixelColumn=column*ReliableTileDimension,tileWidth=Math.Min(ReliableTileDimension,width-pixelColumn);
                    double tileWest=west+pixelColumn*pixelWidth,tileEast=west+(pixelColumn+tileWidth)*pixelWidth;
                    string bbox=F(tileWest)+","+F(tileSouth)+","+F(tileEast)+","+F(tileNorth),size=tileWidth.ToString(CultureInfo.InvariantCulture)+","+tileHeight.ToString(CultureInfo.InvariantCulture);
                    var opts=new Dictionary<string,string>{{"bbox",bbox},{"bboxSR","3857"},{"imageSR","3857"},{"size",size},{"format","tiff"},{"pixelType","F32"},{"compression",compression},{"interpolation","RSP_BilinearInterpolation"},{"adjustAspectRatio","false"},{"fidelityProfile",fidelityProfile},{"tileIndex",index.ToString(CultureInfo.InvariantCulture)},{"f","image"}};
                    var id=new ProviderRequestIdentity(Descriptor,"GET","3dep-dynamic-elevation-tile",opts);
                    string uri=ServiceBase+"/exportImage?bbox="+E(bbox)+"&bboxSR=3857&size="+E(size)+"&imageSR=3857&format=tiff&pixelType=F32&interpolation=RSP_BilinearInterpolation&compression="+E(compression)+"&adjustAspectRatio=false&f=image";
                    var request=new DownloadRequestSpec(id,_=>new HttpRequestMessage(HttpMethod.Get,uri));
                    tiles.Add(new Usgs3DepTerrainTilePlan(index,row,column,pixelRow,pixelColumn,tileWidth,tileHeight,tileWest,tileSouth,tileEast,tileNorth,uri,request));index++;
                }
            }
            return tiles.ToArray();
        }

        public static Usgs3DepCatalogMetadata ParseCatalog(Stream stream)
        {
            if(stream==null)throw new ArgumentNullException(nameof(stream));var serializer=new DataContractJsonSerializer(typeof(QueryResponse));QueryResponse? root=serializer.ReadObject(stream) as QueryResponse;if(root==null)throw new InvalidDataException("USGS catalog response was empty.");var vertical=new List<string>();var res=new List<double>();var ids=new List<string>();var sources=new List<string>();
            foreach(Feature f in root.Features??Array.Empty<Feature>()){Attributes a=f.Attributes??new Attributes();Add(vertical,a.VerticalDatum);Add(ids,a.DatasetId);Add(sources,a.Source);if(a.ResolutionY.HasValue&&a.ResolutionY.Value>0)res.Add(a.ResolutionY.Value);if(!string.IsNullOrWhiteSpace(a.ResolutionX)&&double.TryParse(a.ResolutionX,NumberStyles.Float,CultureInfo.InvariantCulture,out double x)&&x>0)res.Add(x);}return new Usgs3DepCatalogMetadata(vertical,res,ids,sources);
        }
        private static void Add(List<string> list,string? value){if(value!=null&&!string.IsNullOrWhiteSpace(value))list.Add(value.Trim());}
        private static string F(double v)=>v.ToString("R",CultureInfo.InvariantCulture);private static string E(string v)=>Uri.EscapeDataString(v);private static int Clamp(int v,int lo,int hi)=>v<lo?lo:v>hi?hi:v;
        [DataContract] private sealed class QueryResponse{[DataMember(Name="features")]public Feature[]? Features{get;set;}}
        [DataContract] private sealed class Feature{[DataMember(Name="attributes")]public Attributes? Attributes{get;set;}}
        [DataContract] private sealed class Attributes{[DataMember(Name="Dataset_ID")]public string? DatasetId{get;set;}[DataMember(Name="Source")]public string? Source{get;set;}[DataMember(Name="VerticalDatum")]public string? VerticalDatum{get;set;}[DataMember(Name="Resolution_X")]public string? ResolutionX{get;set;}[DataMember(Name="Resolution_Y")]public double? ResolutionY{get;set;}}
    }
}
