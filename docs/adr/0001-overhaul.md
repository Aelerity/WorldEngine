# 0001. Overhaul WorldEngine into one best-effort Import

Date: 2026-11-11. Decided by the owner. Spec: GitHub issue
[#32](https://github.com/Aelerity/WorldEngine/issues/32).

## Context

WorldEngine was built around strict acceptance gates. The ordinary import
stopped at the first problem; only a side path ("Import for Evaluation")
carried on. Road planning replanned the whole network for every
simplification trial, so a city took 30 to 40 minutes to plan in the game,
and building never completed at city scale. Terrain, water and trees were
behind the reference mod (Real World Maps: Overlay & Builder). About 60% of
the source code was probes, evidence and acceptance machinery, the panel had
about 43 diagnostic buttons, and the repository tracked 1.6 GB of evidence
files. Every change cost days of process.

The old process was organised as a roadmap of phases and checkpoints
(MVP-A, B1 to B11, C1 to C4, and road milestones M4 to M6), with terms such
as "Accepted MVP", "M4 closure", "M5 production proof" and "B1-M4", an
"official gate" build record for every change, and a per-build review chain.

## Decision

Overhaul the mod on a new branch, `overhaul`, created from the last pushed
state. `main` and the existing branches are not changed and history is not
rewritten.

- There is one kind of Import, and it is best effort: a failed download or a
  failed Layer is skipped, the rest still runs, and the Import report says
  what happened to every source feature.
- All Import decisions are made in game-independent code and tested against
  saved downloads. The code that touches the game only applies the result.
- Each road is planned once and handed to the game once; roads the game
  would refuse are forced as a last resort and reported.
- The written process shrinks to a short AGENTS.md, a short roadmap, this
  record and a glossary. Each milestone gets tests, one build, one
  independent review and an in-game run by the owner.

### Optional Road Builder road types

On 2026-11-19 the owner approved an exception to the vanilla-road requirement in
issue #32. When Road Builder is active and the player checks **Use Road Builder
roads**, WorldEngine can build streets using a fixed set of Road Builder road
types. It uses vanilla types when the box is off or the provider is unavailable.
Road Builder owns the custom prefabs and their save data. The Import report
identifies the custom roads placed and tells the player that the map needs
Road Builder installed to load them.

## What was given up

- **Rollback and ownership tracking.** An Import runs on a fresh, empty map.
  Undo is "do not save".
- **Acceptance scoring.** The acceptance contracts, probes, evidence records
  and the build record chain are retired. The Import report replaces them.
- **The package file.** Data flows from the download cache through planning
  to the map; there is no intermediate package to export or import.
- **The old roadmap.** Its phases, checkpoints and milestones no longer
  apply. The old documents are deleted from the working tree; history keeps
  them.

## Consequences

- A player gets a usable map even when parts of the source data or the game
  refuse some features, and can see exactly what is missing and why.
- The code base and the process become small enough that a change takes
  hours, not days.
- Problems are found by tests on four places and by the owner's in-game runs, not
  by formal proof. A defect that only shows in the game may be found later
  than before.
- Importing onto an existing city is not possible without bringing back
  ownership tracking.
