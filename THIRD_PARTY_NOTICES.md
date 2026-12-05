# Third-party notices

World Engine reuses code or techniques from the projects listed below. Each
entry gives the project's name and link, the files in World Engine that
contain or adapt its code, its licence, and that licence's copyright notice
and full text exactly as the project publishes them. The data the mod ships
or downloads is listed after them, with its licence.

World Engine itself is under the GNU General Public License, version 3 (see
LICENSE). Code under the MIT licence listed below is included under the terms
of its own licence, which the GPL allows.

## Parking Lot Tool and Placemaker (technique only)

- Parking Lot Tool, Paradox Mods 161156, and Placemaker, Paradox Mods 163638;
  both GPL-3.0.
- Used in: `src/WorldEngine.Mod/Bridge/ParkingLotWriter.cs` follows the
  arrangement these mods use to make a parking space usable (the paved area
  owns the stall markings through a carrier entity, and the aisle roads are
  the area's sub-nets). The code is written independently; none of theirs is
  included.

## Real World Maps: Overlay & Builder (cs2-map-overlay)

- Link: https://github.com/carlosfloresortiz/cs2-map-overlay
- Used in:
  - `src/WorldEngine.Core/Search/PlaceSearch.cs` adapts the Nominatim
    search request (`format=jsonv2`, limited result count, identifying
    User-Agent, at most one request per second) and the reading of
    `display_name`, `lat` and `lon` from `MapOverlay/Geocoder.cs`.
  - `src/WorldEngine.Core/Terrain/TerrainSmoothing.cs` adapts the
    detail-preserving smoothing and the separable box blur from
    `MapOverlay/TerrainSmoothing.cs`.
  - `src/WorldEngine.Core/Import/SurroundingsLayer.cs` takes the rule that
    lowers sea outside the playable area (heights under 0.5 m to at most
    -4 m) from `MapOverlay/TerrainBuilder.cs`.
  - `src/WorldEngine.Mod/Bridge/TerrainHeightmapWriter.cs` writes the world
    heightmap with `TerrainSystem.ReplaceWorldHeightmap` after the playable
    heightmap, as `MapOverlay/TerrainBuilder.cs` does.
  - `src/WorldEngine.Core/Water/VectorTileWater.cs` adapts the
    OpenFreeMap vector-tile water reading from `MapOverlay/OsmWater.cs`: the
    Mapbox Vector Tile protobuf decoding of the `water` layer, the class
    mapping (ocean, river and dock, lake and pond; tunnels and intermittent
    water left out) and the even-odd scanline fill onto a cell grid.
    `src/WorldEngine.Core/Import/WaterLayer.cs` adapts the tile-zoom choice
    (highest zoom up to 14 within a tile budget) from the same file.
    `src/WorldEngine.Core/Water/SeaShaping.cs` adapts the sea shaping from
    `MapOverlay/Lakes.cs`: low river areas joining the ocean by flood fill,
    a sea floor deepening with chamfer distance from the shore (2 m at the
    shore, 0.05 m per metre, at most 25 m) and low coastal land squeezed to
    1-2 m. `src/WorldEngine.Mod/Bridge/SeaWriter.cs` follows the water reset
    and sea refill order of `MapOverlay/TerrainBuilder.cs`.
  - `src/WorldEngine.Core/Water/VectorTileWater.cs` also adapts the
    `waterway` layer reading and line clipping from `MapOverlay/OsmWater.cs`.
    `src/WorldEngine.Core/Water/InlandWater.cs` adapts the lake planning from
    `MapOverlay/Lakes.cs` (lake surface from the shoreline ground, carved bed
    deepening from the shore, raised banks, several capped sources per lake,
    small ponds left out) and the river planning from `MapOverlay/Rivers.cs`
    (pieces stitched into runs, path and profile smoothing, one network
    levelled so no river runs uphill, minimum channel width, sources spaced
    along the run, banks and carving). The priority-flood levelling, the
    narrow-canal handling and the report accounting are World Engine's own.
    `src/WorldEngine.Mod/Bridge/WaterSourceWriter.cs` follows the water source
    replacement, the direct water seeding and the faster settling of
    `MapOverlay/TerrainBuilder.cs`.
  - `src/WorldEngine.Core/Trees/WorldCover.cs` adapts the ESA WorldCover
    reading from `MapOverlay/CoverReader.cs`: the 3-degree file naming, the
    HTTP range requests for the header and the internal tiles covering the
    map, the minimal tiled-TIFF header parsing and the zlib inflation.
    `src/WorldEngine.Core/Trees/TreeScatter.cs` follows the jittered grid,
    the per-density spacing (24, 16 and 11 m) and the share of spots left
    empty from `MapOverlay/Trees.cs`; `src/WorldEngine.Core/Import/TreesPlan.cs`
    follows the dominant species per 300 m patch with a minority mixed in,
    and the rotation and age drawn from a per-tree seed, from
    `MapOverlay/TerrainBuilder.cs`. `src/WorldEngine.Mod/Bridge/TreeWriter.cs`
    follows the tree prefab listing (placeholders, dead trees, stumps and
    palms left out) and the tree creation from the prefab archetype with
    Transform, PrefabRef and tree state of `MapOverlay/TerrainBuilder.cs`,
    and `src/WorldEngine.Mod/Import/ImportSystem.Trees.cs` its 4000 trees
    per frame. The capped even thinning, the park and orchard trees and the
    keep-clear areas are World Engine's own.
- Licence: MIT

```
MIT License

Copyright (c) 2026 Carlos Flores

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Anarchy

- Link: https://github.com/yenyang/Anarchy
- Used in: `src/WorldEngine.Mod/Bridge/PlacementErrorSwitch.cs` adapts the
  technique of `Anarchy/Systems/ErrorChecks/DisableToolErrorsSystem.cs` and
  `EnableToolErrorsSystem.cs`: setting `ToolErrorFlags.DisableInGame` and
  `ToolErrorFlags.DisableInEditor` on the tool error prefabs (`ToolErrorData`
  with `NotificationIconData`) of chosen error types so the game's validation
  ignores them, and clearing them afterwards. World Engine records each
  prefab's original flags and restores them exactly.
- Licence: MIT

```
MIT License

Copyright (c) 2024 yenyang

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Network Tools (CS2-NetworkTools)

- Link: https://github.com/lucarager/CS2-NetworkTools
- Used in: `src/WorldEngine.Mod/Bridge/RoadSubmissionSystem.cs` adapts the
  shape of the network creation definition (`CreationDefinition` + `Updated` +
  `NetCourse` with two `CoursePos`) from
  `NetworkTools.Mod/Systems/Tools/Utils/NetCourseEmitter.cs`, and the
  technique of joining courses at a shared node by giving them the same
  position within one batch (`Generate/Generators/GridGenerator.cs`).
  `src/WorldEngine.Core/Import/RoadsCleanup.cs` uses the minimum edge length
  rule from `Systems/Tools/Utils/EdgeUtils.cs` (larger of half the road width
  and the minimum edge length, plus 0.16 m, doubled at a connected end).
  `src/WorldEngine.Mod/Bridge/RoadCullPatch.cs` adapts the Harmony
  transpiler of `NetworkTools.Mod/Tests/Utils/LaneCullRoom.cs`: finding the
  `CalculateEntityCountWithoutFiltering(); ldc.i4.6; mul` sizing in
  `TerrainSystem.CullForCascades`, requiring it exactly once, and replacing
  the 6 with 30 in place. The detection of an existing patch, the runtime
  guard and the reporting are World Engine's own.
- Licence: MIT

```
MIT License

Copyright (c) 2024 yenyang

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Harmony (Lib.Harmony 2.2.2)

- Link: https://github.com/pardeike/Harmony
- Used in: `src/WorldEngine.Mod/Bridge/RoadCullPatch.cs` patches the game with it;
  `0Harmony.dll` from the `Lib.Harmony` package is deployed unchanged beside
  `WorldEngine.dll`.
- Licence: MIT

```
MIT License

Copyright (c) 2017 Andreas Pardeike

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Köppen-Geiger climate classification maps (Beck et al. 2023)

- Link: https://doi.org/10.6084/m9.figshare.21789074 (file `koppen_geiger_tif.zip`,
  member `1991_2020/koppen_geiger_0p1.tif`)
- Citation: Beck, H. E., T. R. McVicar, N. Vergopolan, A. Berg, N. J. Lutsko,
  A. Dufour, Z. Zeng, X. Jiang, A. I. J. M. van Dijk and D. G. Miralles.
  High-resolution (1 km) Köppen-Geiger maps for 1901-2099 based on constrained
  CMIP6 projections. Scientific Data 10, 724 (2023).
- Used in: `src/WorldEngine.Core/Trees/koppen-geiger-0p1.bin` is the
  1991-2020 map at 0.1 degree, unchanged in its values but stored as
  gzip-compressed run-length rows by `tools/koppen/make_koppen_grid.py`;
  `src/WorldEngine.Core/Trees/KoppenGeiger.cs` reads it to choose the tree
  species weights (`TreeClimate.cs`). The data credits in the panel name it.
- Licence: Creative Commons Attribution 4.0 International (CC BY 4.0),
  https://creativecommons.org/licenses/by/4.0/. Changes: format only (GeoTIFF
  to run-length rows); no values were changed.

## USGS Mineral Resources Data System (MRDS)

- Link: https://mrdata.usgs.gov/mrds/ (WFS service
  `https://mrdata.usgs.gov/services/wfs/mrds`, which states no fees and no
  access constraints)
- Used in: `src/WorldEngine.Core/Resources/MineralRecords.cs` downloads the
  deposit records within the map at Import time, for places in the United
  States, and `src/WorldEngine.Core/Import/NaturalResourcesLayer.cs` turns
  them into ore and oil cells. No data or code is shipped with the mod. The
  data credits in the panel name it.
- Licence: U.S. Geological Survey data, public domain in the United States
  (https://www.usgs.gov/information-policies-and-instructions/copyrights-and-credits);
  credited as "U.S. Geological Survey, Mineral Resources Data System (MRDS)".

## Map data downloaded while generating

None of this data is shipped with the mod; it is downloaded for the map's area
when the player presses Generate, kept in the mod's cache folder on the
player's computer, and credited in the panel's data credits
(`src/WorldEngine.Core/Panel/PanelTexts.cs`, `Credits`).

### OpenStreetMap (Overpass API and Nominatim)

- Link: https://www.openstreetmap.org/copyright
- Downloaded by: `src/WorldEngine.Core/Providers/OSM/OpenStreetMapTransportProvider.cs`
  (roads, paths, rail and what is mapped on them) and
  `src/WorldEngine.Core/Import/StreetTrees.cs` (mapped street trees), from the
  public Overpass API servers listed in
  `src/WorldEngine.Core/Providers/OSM/OverpassEndpointPool.cs`
  (overpass-api.de first); `src/WorldEngine.Core/Search/PlaceSearch.cs`
  (place search, Nominatim, https://nominatim.openstreetmap.org/, at most one
  request per second, with an identifying User-Agent).
- Licence: Open Data Commons Open Database License (ODbL) 1.0,
  https://opendatacommons.org/licenses/odbl/1-0/; credited as
  "© OpenStreetMap contributors".

### OpenFreeMap vector tiles (OpenMapTiles schema)

- Link: https://openfreemap.org/ (tiles from https://tiles.openfreemap.org/planet)
- Downloaded by: `src/WorldEngine.Core/Import/WaterLayer.cs` (water, and the
  land use, parks and orchards read by the Ground and Trees Layers; roads when
  the Overpass servers are unavailable).
- Licence: the data is OpenStreetMap data under the ODbL 1.0; credited as
  "OpenFreeMap, © OpenMapTiles, data © OpenStreetMap contributors"
  (https://openmaptiles.org/).

### ESA WorldCover 2021 (v200)

- Link: https://esa-worldcover.org/en/data-access (files from
  https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/)
- Downloaded by: `src/WorldEngine.Core/Trees/WorldCover.cs` (tree cover,
  ground paint and fertile land).
- Licence: Creative Commons Attribution 4.0 International (CC BY 4.0),
  https://creativecommons.org/licenses/by/4.0/; credited as "© ESA WorldCover
  project 2021 / Contains modified Copernicus Sentinel data (2021) processed
  by ESA WorldCover consortium".

### Copernicus DEM GLO-30 and GLO-90

- Link: https://dataspace.copernicus.eu/explore-data/data-collections/copernicus-contributing-missions/collections-description/COP-DEM
  (files from the public mirrors https://copernicus-dem-30m.s3.amazonaws.com
  and https://copernicus-dem-90m.s3.amazonaws.com)
- Downloaded by: `src/WorldEngine.Core/Providers/Copernicus/CopernicusDemTerrainProvider.cs`
  (elevation outside the United States and around the map).
- Licence: the Copernicus DEM licence (free of charge, with attribution);
  credited as "produced using Copernicus WorldDEM-30 and WorldDEM-90 © DLR e.V.
  2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under
  COPERNICUS by the European Union and ESA; all rights reserved".

### USGS 3D Elevation Program (3DEP)

- Link: https://www.usgs.gov/3d-elevation-program/about-3dep-products-services
  (service https://elevation.nationalmap.gov/arcgis/rest/services/3DEPElevation/ImageServer)
- Downloaded by: `src/WorldEngine.Core/Providers/USGS/Usgs3DepTerrainProvider.cs`
  (elevation in the United States).
- Licence: U.S. Geological Survey data, public domain in the United States;
  credited as "USGS 3D Elevation Program (3DEP)".

### NASA POWER

- Link: https://power.larc.nasa.gov/ (API
  https://power.larc.nasa.gov/api/temporal/monthly/point; terms in the registry
  entry https://registry.opendata.aws/nasa-power/)
- Downloaded by: `src/WorldEngine.Core/Import/ClimateLayer.cs` (monthly
  temperature and rainfall normals 1991-2020).
- Licence: NASA open data, free to use without restrictions; credited as
  "NASA Langley Research Center Prediction Of Worldwide Energy Resources
  (POWER) project".

The USGS Mineral Resources Data System is listed above.
