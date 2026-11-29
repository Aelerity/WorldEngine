# WorldEngine glossary

Terms used to describe what WorldEngine does for a player.

## Language

**Import**:
One run of WorldEngine that builds a real place on an empty Map Editor map
from a place name or coordinates. There is one kind of Import, and it is best
effort: a problem with one feature or Layer never stops the rest.
_Avoid_: evaluation import, strict import, acceptance run

**Layer**:
One kind of map content that an Import builds and that the player can switch
on or off, for example terrain, water, trees, natural resources, roads,
paths, rail, or road names.
_Avoid_: stage, phase, feature family

**Import report**:
The summary shown at the end of an Import and saved to a file. For each Layer
it counts the source features that were built, approximated, forced and
skipped, and gives a reason for each one that was not simply built.
_Avoid_: evidence record, acceptance result

**Detail level**:
The player's choice of how much of the real road network an Import includes:
Main roads, Streets (the default) or Everything. Roads left out by the Detail
level are counted in the Import report, not listed one by one.
_Avoid_: profile, road policy

**Scale**:
How many CS2 metres one real-world metre becomes, shown as a percentage; 1:1 (100%)
is the default. At 200% the place is enlarged and the map shows half the real-world
width; at 50% it is shrunk and the map shows twice the width. Real-world width is the
map size read from the game divided by the scale. Heights are never scaled, nor are road
widths and minimum piece lengths, so a larger scale fits more streets and a smaller one
fewer. The recommended scale is the smallest of 100-150% at which at most a tenth of the
street pieces between junctions are too short for the game.
_Avoid_: zoom, map size

**Source feature**:
One thing in the downloaded real-world data, such as a road, a lake or a
patch of tree cover, that an Import tries to build.

**Built**:
The outcome for a source feature that was placed in the map as it is in the
real world, within what CS2 can represent.

**Approximated**:
The outcome for a source feature that was placed in the map in a simplified
form, for example a stream carved as a dry channel. The Import report gives
the reason.

**Forced**:
The outcome for a road that CS2 would normally refuse to place, for example
because it is too steep, overlaps another road or its outline folds back on
itself (an "invalid shape"), and that was placed anyway.
The Import report lists each forced road so the player can check it.

**Skipped**:
The outcome for a source feature that was not placed in the map. The Import
report gives the reason.
