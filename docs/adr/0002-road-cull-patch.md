# 0002. Patch the game's road-cull list sizing at runtime

Date: 2026-11-11. Decided by the owner (fix A).

## Context

The first in-game Davis Import at "Streets" crashed the game about 113 s into
the Roads Layer (CS2 1.6.4f1). The minidump shows a write past the end of
`TerrainSystem.m_LaneCullList` from five workers of the game's own Burst job
`TerrainSystem.CullRoadsJob`, at index 65,564 of a list with room for 65,536.

The cause is in the game: `TerrainSystem.CullForCascades` sizes the list for
6 lane sections per road entity
(`m_RoadsGroup.CalculateEntityCountWithoutFiltering() * 6`, grown only when
that exceeds the capacity), while `CullRoadsJob` adds up to 30 per edge (two
edge segments and up to four per end node, each up to three sections) through
`NativeList.ParallelWriter.AddNoResize`, which neither grows nor checks. A
network whose edges average more than 6 sections overruns the list. An
imported network does: it hands the game one course per geometry span, so most
edges end at joints that are not tangent-continuous and carry node geometry.
CS2-NetworkTools documents the same overrun and works around it in its tests
(`Tests/Utils/LaneCullRoom.cs`, MIT).

## Alternatives

- **B. Enlarge the list from the Mod** through the public
  `TerrainSystem.GetRoads()` before each batch. No new dependency, but the list
  is also read by `GenerateClipDataJob` and the per-cascade cull jobs, which
  `GetRoads()` does not complete; resizing while one of them runs frees memory
  under it.
- **C. Fewer, smoother pieces.** Join spans between junctions into one course
  where the shape allows. Lowers the sections per road; does not remove the bug,
  so a large or dense place could still crash.

## Decision

A. A Harmony transpiler on `TerrainSystem.CullForCascades` turns the `6` into
`30`, patched once for the game session when the mod loads and removed when it
is disposed (`src/WorldEngine.Mod/Bridge/RoadCullPatch.cs`). It is the mod's
one patch of game code.

- It patches only when the method's code holds the sizing
  (`call CalculateEntityCountWithoutFiltering; ldc 6; mul`) exactly once, as
  checked on game 1.6.4f1 (1097.158a). Otherwise it logs
  `road-cull patch not applied: game code changed` and leaves the game as is.
- When the code already multiplies by 30 (another mod, such as Network Tools,
  patched it), it does nothing.
- Independently, the Roads Layer reads the list's length and capacity through
  `GetRoads()` before every batch and logs them. Without an active patch it
  stops at 80% of the capacity and reports the remaining roads skipped with the
  reason; if the list cannot even be read, the Roads Layer does not run.
- Harmony comes from the `Lib.Harmony` 2.2.2 package, as in the reference mods;
  `0Harmony.dll` is deployed beside `WorldEngine.dll`.

## Consequences

- The deployment set gains `0Harmony.dll`; the change needs the milestone build.
- The list takes about 30 x 156 bytes per road entity (about 56 MB for 12,000
  road entities) instead of 6 x 156.
- After every game update the pattern must be re-checked. If the game fixes or
  changes the sizing, the patch stays off, the log says so, and roads stop at
  the guard rather than crash; then remove or rewrite the patch.
- Fix C remains worth doing for build speed and the "invalid shape" refusals,
  but no longer for the crash.
