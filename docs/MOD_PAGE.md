# Paradox Mods page text

The text for the mod's page on Paradox Mods, version 0.9.0-beta.1. The short
description is also `ShortDescription` in
`src/WorldEngine.Mod/Properties/PublishConfiguration.xml`; its
`LongDescription` holds the longer description with the known limits and how
to report a problem.

## Short description

Builds a real place in the Map Editor from a place name or coordinates. Beta.

## Longer description

World Engine builds a real place on a new empty map in the Map Editor. Type a
place name or coordinates, choose the Road Detail and press Generate. The mod
downloads open map data for that place and builds its terrain, the sea, lakes
and rivers, roads with bridges and street names, paths, rail and tram tracks,
trees, ground paint and natural resources as well as the game allows.

How to use it:

1. Start the Map Editor with a new map and open the World Engine panel.
2. Search for a place and pick a result.
3. Choose Main roads, Streets or Everything, check the Scale and press Generate.
4. When it has finished: name the map, save it, and find it under New Game,
   Custom Maps.

The panel shows the step, the time left and, at the end, a short summary of
what was built, what is rough (built even though the game would normally
refuse the shape) and what is missing. Every other option is under Advanced.

No other mod is needed. Road Builder is optional: if you choose its road types,
the map needs Road Builder and World Engine to load.

Map data: © OpenStreetMap contributors (ODbL), OpenFreeMap and OpenMapTiles,
ESA WorldCover (CC BY 4.0), Copernicus DEM, USGS 3DEP and MRDS, NASA POWER, and
the Köppen-Geiger maps of Beck et al. (CC BY 4.0). The full credits are in the
panel and in the README. Code under the MIT licence. Built with AI assistance.

Source code: https://github.com/Aelerity/WorldEngine

## Known limits

- Generating cannot be undone; it needs a new empty map.
- About a tenth of the built road pieces cannot be changed in a city without a mod such as Anarchy (measured on San Francisco).
- Steep cities with stacked interchanges come out rough.
- Tunnels are partial, and rail is weak in dense cities.
- A large city takes 10 to 35 minutes.

The full list is in KNOWN_ISSUES.md: https://github.com/Aelerity/WorldEngine/blob/main/KNOWN_ISSUES.md

## Reporting a problem

Press Report a problem on the panel's finished screen. It makes a zip with the
Import report, the log, the settings and the versions, with your Windows user
name taken out, opens its folder and opens a new GitHub issue with the details
filled in. Describe what went wrong and attach the zip. You can also open an
issue yourself at https://github.com/Aelerity/WorldEngine/issues.
