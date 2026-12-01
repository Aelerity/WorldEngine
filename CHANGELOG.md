# Change log

## 0.9.0-beta.2

- Steep shores meet the water as a smooth line; the jagged steps along cliff
  coasts such as Monaco's are gone. A path at the very foot of a cliff can
  stand higher over the ground than before.
- Generating is faster: frames are no longer held back during an Import, and
  joining roads and paths to roads already built takes far less time on large
  maps.
- The time left follows the pace of the current step, and the estimate before
  you press Generate uses separate rates for small, city-sized and large maps.
- The log of an Import is kept when a file could not be written.

## 0.9.0-beta.1

First public beta, for Cities: Skylines II 1.6.4f1.

- Generate a real place on a new empty map in the Map Editor from a place name
  or coordinates: terrain, the sea, lakes and rivers, roads with bridges, some
  tunnels and street names, traffic lights and signs, roundabouts and turning
  circles, bike lanes, street trees and medians where they are mapped,
  footpaths and cycle paths, surface rail and tram tracks, trees, ground paint,
  natural resources, outside connections and the regional climate.
- A first screen with the place search, three Road Detail choices (Main roads,
  Streets, Everything), the Scale with the real-world width and a suggested
  Scale, a time estimate and the Generate button. Everything else is under
  Advanced, with a tooltip on every option.
- While generating: the current step, step N of M, a progress bar, the time
  elapsed and the time left, and a small bar that stays on screen when the
  panel is closed. Cancel asks first.
- When finished: a short summary per layer of what was built, what is rough and
  what is missing; how many road pieces cannot be changed in a city without the
  Anarchy mod; what to do next; the full Import report; a Go to box for streets,
  landmarks and coordinates; and the known limits of the beta.
- Report a problem: one button makes a zip with the report, the log, the
  settings and the versions, with your Windows user name taken out, and opens a
  pre-filled GitHub issue. Nothing is uploaded by the mod.
- Road Builder is optional. With it installed you can choose its road types;
  such a map then needs Road Builder and World Engine to load.
- Road Detail and the Advanced options are remembered between sessions, and the
  time estimate learns from your own computer.

See [KNOWN_ISSUES.md](KNOWN_ISSUES.md) for the limits of this beta.
