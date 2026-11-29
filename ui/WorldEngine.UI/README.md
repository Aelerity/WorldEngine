# WorldEngine.UI

The WorldEngine panel for the CS2 Map Editor: a toggle button that opens the panel with place search, coordinates, scale, Layers, the Import settings, Import and Cancel, progress, the Import report and the data credits.

`npm run build` writes `dist/WorldEngine.mjs` and `dist/WorldEngine.css` inside this folder; it does not touch the game. The Mod project's build copies them into the game's Mods folder, so only build the Mod for a milestone build (see `docs/DEVELOPING.md`). `npx tsc --noEmit` type-checks without building.