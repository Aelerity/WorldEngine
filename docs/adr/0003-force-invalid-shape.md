# 0003. Force roads the game calls an invalid shape

Date: 2026-11-12. Decided by the owner (design session after the Davis run of build
4550dc0d).

## Context

In the Davis Streets Import of build 4550dc0d (CS2 1.6.4f1) every road refusal
the game gave a reason for was "invalid shape" (215 roads); 203 planned pieces
were not built and 201 road ends were left open, among them the short pieces
joining the Mace Boulevard bridge over I-80 to the ground. Three rounds of
offline shape fixes (tighter curve fits, narrower types, raised ends turned
apart) did not lower the open-ends count (155, 163, 199, 201).

The game raises InvalidShape when a road's outline, seen from above, folds back
on itself on the edge or on a junction's node geometry
(`ValidationHelpers.CheckSegmentShape`); height never causes it. Many of these
folds come from real topology: carriageways and slip roads meeting a junction
at a few degrees. Anarchy (MIT) switches InvalidShape off by default for its
players, so the game can build such pieces.

## Decision

Placement order is: the planned road type, then a narrower type, then forcing
as the last fallback, with every forced road listed in the Import report.

- The first pass of the ground roads and of the bridges is unchanged: the
  game's InvalidShape error stays on, so well-formed pieces are built clean.
- The second pass (the set-aside pieces, handed over again as their retry
  parts) switches InvalidShape off as well as the four errors switched off for
  every road (ShortDistance, OverlapExisting, SteepSlope, TightCurve), through
  `PlacementErrorSwitch`, and restores it exactly when the pass ends, on cancel,
  failure, unload and shutdown. The bridges' first pass runs with it on again.
- A part built in that pass whose piece the game had flagged as an invalid
  shape (on the piece or on a junction it meets) is reported Forced: "built
  although the game flagged its outline as folding back on itself".
- Roads shorter than CS2 can physically build are never forced: a part under
  its minimum length is not handed over (`RoadsRetry`) and is reported with
  the reason.

## What is given up

- Forced pieces can have ugly or self-overlapping junction geometry: road
  surfaces drawn over each other, kinked kerbs, odd lane markings.
- Folded geometry could in the worst case upset game systems that assume a
  well-formed outline. The road-cull capacity guard and per-batch logging stay
  as they are, and the log gives the road edge count and the road-cull list's
  length and capacity after each forced pass.
- A piece set aside for an invalid shape on a junction it shares may be
  reported forced although its own outline was fine; the report errs towards
  listing a road for the player to check.

## How to turn it off

Clear "Force roads the game calls an invalid shape" in the WorldEngine panel
before pressing Import (`ImportRequest.ForceInvalidShape`, on by default). The
second pass then runs with InvalidShape on, and those pieces are refused with
the game's reason as before.
