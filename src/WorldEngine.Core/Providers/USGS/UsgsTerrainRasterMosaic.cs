using System;
using System.Collections;
using System.Collections.Generic;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Providers.USGS
{
    public sealed class UsgsTerrainRasterMosaicBuilder
    {
        private readonly Usgs3DepTerrainRequestPlan _plan;
        private readonly TerrainSourceMetadata _metadata;
        private float[]? _values;
        private BitArray? _covered;
        private int _coveredCount;
        private readonly double _globalPixelWidth;
        private readonly double _globalPixelHeight;

        public UsgsTerrainRasterMosaicBuilder(Usgs3DepTerrainRequestPlan plan,TerrainSourceMetadata metadata)
        {
            _plan=plan??throw new ArgumentNullException(nameof(plan));_metadata=metadata??throw new ArgumentNullException(nameof(metadata));
            _values=new float[checked(plan.Width*plan.Height)];_covered=new BitArray(_values.Length);_globalPixelWidth=(plan.East-plan.West)/plan.Width;_globalPixelHeight=(plan.North-plan.South)/plan.Height;
        }

        public void Add(Usgs3DepTerrainTilePlan tilePlan,TerrainRaster tile)
        {
            if(_values==null||_covered==null)throw new InvalidOperationException("USGS terrain mosaic builder is already finalized.");if(tilePlan==null)throw new ArgumentNullException(nameof(tilePlan));if(tile==null)throw new ArgumentNullException(nameof(tile));
            if(tile.Width!=tilePlan.Width||tile.Height!=tilePlan.Height)throw new InvalidOperationException("USGS tile dimensions do not match the request plan for tile "+tilePlan.Index+".");
            if(tile.Metadata.Crs!=_metadata.Crs)throw new InvalidOperationException("USGS tile CRS mismatch for tile "+tilePlan.Index+".");
            double tolerance=Math.Max(_globalPixelWidth,_globalPixelHeight)*0.05d+1e-6;
            if(Math.Abs(tile.West-tilePlan.West)>tolerance||Math.Abs(tile.East-tilePlan.East)>tolerance||Math.Abs(tile.South-tilePlan.South)>tolerance||Math.Abs(tile.North-tilePlan.North)>tolerance)throw new InvalidOperationException("USGS tile georeferencing does not match the deterministic request grid for tile "+tilePlan.Index+".");
            for(int row=0;row<tile.Height;row++)for(int column=0;column<tile.Width;column++)
            {
                int globalRow=tilePlan.PixelRow+row,globalColumn=tilePlan.PixelColumn+column,index=checked(globalRow*_plan.Width+globalColumn);if(globalRow<0||globalRow>=_plan.Height||globalColumn<0||globalColumn>=_plan.Width)throw new InvalidOperationException("USGS tile mosaic write is outside the planned composite.");if(_covered[index])throw new InvalidOperationException("USGS tile mosaic overlap detected at output sample "+index+".");_values[index]=tile[row,column];_covered[index]=true;_coveredCount++;
            }
        }

        public TerrainRaster Build()
        {
            if(_values==null||_covered==null)throw new InvalidOperationException("USGS terrain mosaic builder is already finalized.");if(_coveredCount!=_values.Length)throw new InvalidOperationException("USGS tile mosaic gap detected: covered "+_coveredCount+" of "+_values.Length+" samples.");
            var actual=new TerrainSourceMetadata(_metadata.ProviderId,_metadata.DatasetId,_metadata.DatasetVersion,_metadata.Crs,_metadata.VerticalReference,_metadata.Units,_metadata.NominalResolutionMeters,"USGS deterministic tiled exportImage mosaic");float[] owned=_values;_values=null;_covered=null;return TerrainRaster.AdoptOwnedBuffer(_plan.Width,_plan.Height,_plan.West,_plan.South,_plan.East,_plan.North,owned,actual);
        }
    }

    public static class UsgsTerrainRasterMosaic
    {
        public static TerrainRaster Stitch(Usgs3DepTerrainRequestPlan plan,IReadOnlyList<TerrainRaster> tiles,TerrainSourceMetadata metadata)
        {
            if(plan==null)throw new ArgumentNullException(nameof(plan));if(tiles==null)throw new ArgumentNullException(nameof(tiles));if(metadata==null)throw new ArgumentNullException(nameof(metadata));if(tiles.Count!=plan.ElevationTiles.Count)throw new ArgumentException("USGS tile raster count does not match the deterministic request plan.",nameof(tiles));
            var builder=new UsgsTerrainRasterMosaicBuilder(plan,metadata);for(int i=0;i<tiles.Count;i++)builder.Add(plan.ElevationTiles[i],tiles[i]);return builder.Build();
        }
    }
}
