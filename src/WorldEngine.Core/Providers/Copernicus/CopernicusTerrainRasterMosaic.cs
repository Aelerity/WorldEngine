using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Providers.Copernicus
{
    /// <summary>
    /// Builds a bounded local EPSG:4326 raster around the AOI from the minimum
    /// set of decoded one-degree Copernicus COGs. Source tiles are sampled in
    /// their own georeferencing, so latitude-dependent longitude posting is
    /// preserved rather than assuming every source tile is 3600 columns wide.
    /// </summary>
    public static class CopernicusTerrainRasterMosaic
    {
        public static TerrainRaster Build(CopernicusDemRequestPlan plan,IReadOnlyList<TerrainRaster> tiles,AreaOfInterest area,TerrainSourceMetadata metadata,CancellationToken token)
        {
            if(plan==null)throw new ArgumentNullException(nameof(plan));if(tiles==null)throw new ArgumentNullException(nameof(tiles));if(area==null)throw new ArgumentNullException(nameof(area));if(metadata==null)throw new ArgumentNullException(nameof(metadata));if(tiles.Count!=plan.Tiles.Count)throw new InvalidOperationException("Copernicus decoded tile count does not match the acquisition plan.");if(area.ProviderQueryEnvelope.CrossesAntimeridian)throw new NotSupportedException("Checkpoint 11B Copernicus decoding enumerates antimeridian tiles safely but local EPSG:4326 mosaicking across the longitude discontinuity is not yet supported.");
            for(int i=0;i<tiles.Count;i++){TerrainRaster t=tiles[i];if(t.Metadata.Crs!=TerrainSourceCrs.Epsg4326)throw new InvalidDataException("Copernicus mosaic requires EPSG:4326 source tiles.");if(!StringComparer.Ordinal.Equals(t.Metadata.VerticalReference,metadata.VerticalReference))throw new InvalidDataException("Copernicus source tile vertical metadata mismatch.");}
            var interval=area.ProviderQueryEnvelope.LongitudeIntervals[0];double arcsec=plan.Variant==CopernicusDemVariant.Glo30?1d:3d;double latStep=arcsec/3600d;double lonStep=latStep*LongitudePostingMultiplier(area.CenterWgs84.LatitudeDegrees);double padLat=latStep*3d,padLon=lonStep*3d;double west=Math.Max(-180d,interval.WestDegrees-padLon),east=Math.Min(180d,interval.EastDegrees+padLon),south=Math.Max(-90d,area.ProviderQueryEnvelope.SouthDegrees-padLat),north=Math.Min(90d,area.ProviderQueryEnvelope.NorthDegrees+padLat);int width=Math.Max(2,(int)Math.Ceiling((east-west)/lonStep)),height=Math.Max(2,(int)Math.Ceiling((north-south)/latStep));if(width>8192||height>8192)throw new InvalidOperationException("Copernicus local mosaic exceeds the bounded 8192-pixel 11B source window.");east=west+width*lonStep;south=north-height*latStep;if(east>180d){double shift=east-180d;west-=shift;east-=shift;}if(south< -90d){double shift=-90d-south;north+=shift;south+=shift;}
            float[] values=new float[checked(width*height)];for(int row=0;row<height;row++){token.ThrowIfCancellationRequested();double lat=north-(row+0.5d)*latStep;for(int col=0;col<width;col++){double lon=west+(col+0.5d)*lonStep;float value=float.NaN;for(int i=0;i<tiles.Count;i++){TerrainRaster t=tiles[i];if(lon<t.West-1e-10||lon>t.East+1e-10||lat<t.South-1e-10||lat>t.North+1e-10)continue;value=t.SampleBilinear(lon,lat);if(!float.IsNaN(value))break;}values[row*width+col]=value;}}
            return new TerrainRaster(width,height,west,south,east,north,values,new TerrainSourceMetadata(metadata.ProviderId,metadata.DatasetId,metadata.DatasetVersion,TerrainSourceCrs.Epsg4326,metadata.VerticalReference,metadata.Units,metadata.NominalResolutionMeters,"Copernicus bounded local EPSG:4326 mosaic from provider-native PixelIsPoint COG tiles"));
        }

        public static double LongitudePostingMultiplier(double latitudeDegrees)
        {
            double a=Math.Abs(latitudeDegrees);if(a<50d)return 1d;if(a<60d)return 1.5d;if(a<70d)return 2d;if(a<80d)return 3d;if(a<85d)return 5d;return 10d;
        }
    }
}
