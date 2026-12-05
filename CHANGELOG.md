# Change log

## 0.9.0-beta.4

- Fixed: with port content installed, whole towns were built with harbour
  gate roads instead of streets. Roads that belong to a building are never
  used as streets.
- A steep mountain torrent is carved as a dry bed instead of holding water
  that stood metres deep on the slope and flooded the valley below
  (Lauterbrunnen, Hanalei, Taesch).
- Tight bends are eased, within 10 m of the mapped line, instead of leaving
  a gap in the road; the two ends of a hairpin become one junction.
- The water takes its look from the place: turquoise in the tropics, deep
  blue on hot-summer Mediterranean coasts, murky on maps that are mostly a
  big river, milky in glacier valleys, the fjord look on polar coasts.
  Everywhere else it is unchanged.
- The map theme follows the continent: North American in the Americas,
  European elsewhere.
- The code is now under the GNU General Public License, version 3. Earlier
  versions were released under the MIT licence.

## 0.9.0-beta.3

- Works with Cities: Skylines II 1.7.0. Earlier versions of the mod do not
  load on it.
- Very large maps keep their streets: the game now sizes its own road list,
  so a map such as Surrey, British Columbia at 50% with Everything builds its
  roads across the whole map.
- Doubled roads are made one: the two sides of a divided street whose ends
  were merged, and a service road drawn on top of a street, are built as one
  road. A merged wide street keeps its width; only stretches too short for
  it are narrower.
- Fixed: a railway also mapped as a footpath took the place of the paths
  around it (Volos); it is built as the railway only.
- Fixed: a river with no way out of the map flooded the town below it
  (Victoria, Seychelles). A steep mountain torrent squeezed between roads
  for a long way is left dry instead of flooding the village (Taesch,
  Zermatt).
- Fixed: the terrain around the playable area was left flat on some coasts
  (Newcastle, New South Wales) and on maps well below 100% scale.
- Trial: trees and ground colours follow the climate more closely and use
  the plants added in 1.7.0. Mountain places get the alpine terrain textures
  and places around the Mediterranean Sea the Mediterranean ones.
- Fixed: generating with the game paused. The roads came out far rougher,
  because the game then judged them against stale water, and the Import
  waited without end on its last step, the water check. An Import now sets a
  paused game running, and the water check has a ten second limit.
- Fixed: opening Photo Mode while the mod built roads stalled the Import for
  good. It now carries on, with Photo Mode open or closed.
- New under Advanced, Roads: "Road classes". Build all the roads in Road
  Detail, or any mix of Highways, Arterials, Collectors and Local roads, and
  fill in the rest yourself.
- Much faster: roads, paths and rail are now handed to the game in one step
  instead of piece by piece through its road tool. Building San Francisco's
  roads took most of 23 minutes and now takes seconds; the whole city takes
  about 6 minutes. Every planned piece is built, so none are left out as
  refused; about the same share as before cannot be changed in a city
  without Anarchy.
- The report is more honest about tunnels and bridges: a mapped tunnel that
  comes out as an open cut or at ground level says so, a bridge end left
  raised at a dead end is listed, and a forced road keeps that label.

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
