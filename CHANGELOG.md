# Changelog — Rev Weather

- **Type:** Pulsar Client Plugin + Torch Server Plugin
- **Target:** Space Engineers 1.211 (Warfare 3)
- **Current Version:** `v0.5.29`
- **Slot / Bus Contract:** Thin Harmony-free `RenderBus` client facade (`<DependencyIds>revale08-svg/RevRenderBus</DependencyIds>`). Stage-scoped `PS b8..b11`, `PS t65..t98`, `PS s9..s11`. Publishes `Rev.Weather.Fronts.v1`; consumes `Rev.EngineCore.Enclosure.v1` (legacy fallback), `Tidewright/OceanShoreState`, and `Tidewright/WaterSurfaceMap` (legacy `RevaleTidewright/*` fallback). Aurora adapted from Viktor Ferenczi's MIT `se-aurora`; yields via type probe (`ClientPlugin.Aurora.AuroraRenderer`) if loaded.

---

## Complete Feature Inventory (as of v0.5.29)

`EnableGpuSafetyCutoff=false` is the locked default on every config copy. Safety cutoffs stay manual opt-in. `WeatherSharedCB` is `256 B` and `WeatherDynamicCB` is `928 B`.

### Core Systems

- Pre-lighting PBR surface coatings (`WeatherCoat.hlsl`, `SurfaceCoatingPass`): rain wetness, puddles, ripples, slow meandering wall rivulets, snow, dust, and ash. Shore wetness is independent of the storm footprint, including manifest lakes and 20-bit swash-phase gloss.
- Spherical volumetric clouds, HDR sun/godrays, and a 4-mip `SkyCloudOcta` environment map for Tidewright reflections. v0.5.26 adds a second ~175 m cauliflower octave, 18..38 km horizon detail, Rayleigh sky-blue undersides, and a sharpened zero-halftone composite.
- Shelter-aware atmospheric fog (`AtmosphericFog.hlsl`). v0.5.26 daytime clear-sky Rayleigh aerial perspective (above 350 m) and a marine horizon veil. v0.5.27 density-adaptive `heavyFogW` sky-zenith attenuation plus exponential `ApproachExp` AUTO fog fade (`FogFallTau` 1.5 s, `FogRiseTau` 0.5 s) so a one-frame `Clear` probe cannot pop the sky.
- Two-tier GPU precipitation, forked HDR lightning (water-surface clamped), 3D glass and helmet visor drops, speed-of-sound thunder, transonic vapor, and sonic booms.
- Pole-locked Aurora Borealis. If a standalone `se-aurora` assembly is already loaded, the built-in pass yields.
- Shelter scanning: airtight rooms, moving-ship roof lock (`v0.5.25`), overhangs, and caves. Underwater coatings, drops, and audio are gated, including multi-elevation lakes via `WaterSurfaceMap`.
- Synoptic scheduler, dual-clock forecasts, and an Aerodynamic Physics wind bridge. Headless Torch companion syncs authoritative weather without client GPU code.
- `LoadAssets(string folder)` is the PluginHub asset root, with a local `RevWeather` folder fallback.
- `LutPayload` streams `.bin` LUTs with `Marshal.Copy`. Its only `unsafe` blocks are in-place 3D mip box-filter and procedural volume fill. No `Buffer.MemoryCopy`.

### Commands & Configuration

- Client chat: `/rw help`, `/rw status`, `/rw forecast`, `/rw thunder`, archetype previews, and layer toggles including `/rw toggle cutoff` (default OFF).
- Torch: `!rw status|forecast|schedule|toggle|optics|help`. Storage is `Instance\Storage\RevWeather\`.
- Torch manifest Guid `b3d68e77-f411-4cd7-b4fb-4c30414881a9` matches the dev plugin identity.

### Engine / Vanilla Bug Fixes

- Vanilla weather particles, fog, lightning draw, and ambient audio are suppressed only while the matching Rev Weather pass is healthy and not manually cut off.
- Light-storm fog no longer paints an opaque grey zenith over volumetric clouds, and transient `Clear` reads no longer snap fog density to zero for one frame.
- Moving unpressurized grids keep their roof scan instead of scrolling the cover out the stern.
- Overcast cloud shadows no longer leave a direct-sun specular disc in rain puddles. Lightning ribbons stop at the water surface.

---

## Version History

All notable features, improvements, and bug fixes for this plugin are recorded here in reverse-chronological order.


## [Unreleased] — 2026-12-28

### Pulsar v2.5.0 Harmony V3 + Interim (`.NET 10`) support (2026-12-28)
- **Manifest (`PluginHub/RevWeather.xml`):** Updated `<Runtimes>` from `CLR` to `CLR;CoreCLR` so PluginHub lists Rev Weather on both Pulsar Legacy (`.NET Framework 4.8`) and Pulsar Interim (`.NET 10`).
- **Imprint suppression (`ClientPlugin/src/Imprints/ImprintSuppressionHooks.cs`):** Replaced the direct Harmony patch on `MyScreenDecals.PrepareMaterialBatches` (which threw `MissingMethodException` on `net48` Harmony `3.0.0-rc.11` due to `MyActor.get_WorldMatrix()` `modreq(InAttribute)`) with a stack-identical transpiler (`ScreenDecalRenderTranspiler`) on its sole zero-`modreq` caller `MyScreenDecals.Render`, invoking the original method via compiled Expression delegate followed by `ScreenDecalPrepareBatchesPostfix`.
- **Spotlight optics (`ClientPlugin/src/Rendering/LightOpticsRenderHooks.cs`):** Replaced the direct Harmony patch on `MyShadows.PrepareSpotlights` (`IMyActor.get_WorldMatrix()` `modreq(InAttribute)`) with a stack-identical transpiler (`PrepareQueriesTranspiler`) on its sole zero-`modreq` caller `MyShadows.PrepareQueries`, composing cleanly outside `RevEngineBoost`'s `SpotShadowCacheModule` when co-installed.
- **Verification:** Client + Torch Release `0w/0e`; live verified on both Pulsar v2.5.0 Legacy (`CLR`) and Interim (`.NET 10` `CoreCLR`) with `ScreenDecals batches=True`, `LightOptics 5/5`, and `0` errors.

### PR #530 re-review fixes (2026-12-27)

- Restored Distance slider sync and server-gated extended light-radius bounds; clear manual weather previews on unload; preserve vanilla storm fog on multiplayer clients below full density; scope schedule clears to the current world; fixed the release manifest copy path and mojibake text.


## [0.5.29] — 2026-12-26
### Added & Improved (Synced from Discoverse rc3–rc7 + Independent Review)
- **Volumetric clouds, sea reflection parity, and wet-surface gloss (`CloudCommon.hlsli`, `VolumetricClouds.hlsl`, `VolumetricCloudsComposite.hlsl`, `CloudWeatherMap.hlsl`, `SkyCloudOcta.hlsl`, `WeatherCoat.hlsl`):**
  - Upgraded cloud silhouettes (flat bases, domed billows read at two scales, scrap culling, `CloudStreetField` cumulus rows replacing stretched wind ribbons), crevice/relief shading, matched sea reflections in `CloudWeatherMap`/`SkyCloudOcta`, fold-shaped lightning glow, and `WeatherFilteredGloss` normal-spread sparkle filtering. `WorldGlassWeather.hlsli` untouched.
- **Steady shoreline wetness & race-free render-camera CB sync (`SharedGpuResources.cs`, `SurfaceCoatingPass.cs`, `WeatherSphereReader.cs`, `OceanShoreState.cs`, `Plugin.cs`):**
  - Replaced simulation-camera wet-sand drift with render-camera packing (`PackSharedCb` + value-type `PackedCameraBasis` synced at `BeforeLighting` order `5` ahead of all weather passes, eliminating ring-buffer snapshot mutation races and mid-frame camera splits).
  - Bridged transient single-frame sea/shore lookup misses with a 2 s phase-advancing shore-row hold and 5 s sea-level hold, with full cleanup in `WeatherSphereReader.Reset()` across session unloads.
  - Preserved all Wave 1 PluginHub remediations verbatim (`RevRenderBus` thin facade + `<DependencyIds>`, `LoadAssets`, `UserDataPath`, `EnableGpuSafetyCutoff=false`, `EnableRealisticTemperature=false`, MP fairness, and `se-aurora` detection).

### Changed
- **`EnableRealisticTemperature` now defaults to `false` (`WeatherConfig.cs`):** Prevents undisclosed survival temperature drops (which could freeze outdoor vanilla farm plots and increase suit drain); documented explicitly as an optional opt-in gameplay feature.
- **Thin `RevRenderBus` dependency (`<DependencyIds>revale08-svg/RevRenderBus</DependencyIds>`):** Removed the 11 duplicated `RenderBus` host/Harmony files and retained only the Harmony-free client facade (`RenderBus.cs`, `RenderBusTypes.cs`, `Render11Handles.cs`).
- **Attribution & Manifests:** Restored verbatim upstream `Copyright (c) 2026` in `THIRD-PARTY-NOTICES.md`, added MIT attribution header to `SkyCloudOcta.hlsl`, documented clean-room procedural synthesis origin of `SonicBoom_*.wav`, removed redundant `Lib.Harmony` NuGet reference (Harmony 3 safe), set `<Runtimes>CLR</Runtimes>`, and deleted duplicate root `RevWeather.xml`.

### Fixed
- **Multiplayer vanilla spotlight radius sync (`LightOpticsHooks.cs`):** On MP clients, replaces the vanilla Radius slider with the extended Distance slider only after the server confirms `MsgServerLimits` (`_hasServerOverride`), preserving vanilla server replication and persistence on vanilla servers.
- **Standalone `se-aurora` hub detection (`Plugin.cs`):** Replaced assembly-name matching (which missed Pulsar's `<FriendlyName>-<hash>_<random>` assembly names) with `asm.GetType("ClientPlugin.Aurora.AuroraRenderer", false) != null`.
- **Respect `-appdata` (`MyFileSystem.UserDataPath`):** Moved `RevWeather` config, log, schedule, and caches from hardcoded `%AppData%` to `Path.Combine(MyFileSystem.UserDataPath, "RevWeather")`.
- **Multiplayer storm fog fairness (`Plugin.cs`, `ChatCommands.cs`):** Disabled manual weather preview overrides for non-admin multiplayer clients and stopped suppressing vanilla storm fog when `FogDensityScale < 0.05f`.
- **Per-world `ForecastSchedule.xml` isolation (`ForecastSchedule.cs`, `SynopticWeatherScheduler.cs`):** Tagged scheduled events with a deterministic `WorldId` so switching worlds never fires or prunes another world's `sim+` schedule.
- **Aerodynamic Physics (`571920453`) MP wind gate (`SynopticWeatherScheduler.cs`):** MP clients only install the wind override when the server confirms `RevWeather` presence, avoiding client/server wind divergence.
- **Tidewright shared bus keys (`OceanShoreState.cs`, `WaterSurfaceMapContract.cs`):** Aligned primary keys to `"Tidewright/OceanShoreState"` and `"Tidewright/WaterSurfaceMap"` (with legacy `"RevaleTidewright/*"` fallback).

## [0.5.28] — 2026-12-21

### Fixed
- **Yaw-dependent outdoor light-rain fog & precipitation pop-in/pop-out (`PreGlassWeatherSplit.cs`, `Plugin.cs`, `ChatCommands.cs`):** Gated `PreGlassWeatherSplit` via `ShouldSplitForCamera` to cockpit/sheltered/glass-debug views so open-outdoors views no longer flip OIT split paths as distant transparent models cross the frustum edge, synchronized Keen's `MyCommonStage.m_srvs[0..1]` & `PrimitiveTopology` state caches, added fail-safe OIT target restoration on split faults, and surfaced `| splits=<N>` status telemetry.
- **Cloud-preserving rain-event global fog (`shaders/AtmosphericFog.hlsl`):** Applied C-infinity hyperbolic global optical depth compression (`precipTauCap`) for precipitation archetypes (`Rain`, `Thunderstorm`, `Hail`, `Snow`) so distant clouds and weather lighting stay clearly visible through translucent horizon mist (`alpha ~ 0.46`) while `Fog`, `Blizzard`, `Dust`, `Sandstorm`, `VolcanicAsh`, and heavy densities (`>= 0.006`) remain opaque; unified `beyondAtmo` distant-planet Rayleigh gating to prevent elevated daytime limb seams.

## [0.5.27] — 2026-12-20

### Added

- Publish tree now carries the dev `v0.5.24` 4-mip `SkyCloudOcta` chain and 20-bit swash-phase shore code, and the `v0.5.25` moving-ship roof lock plus meandering wall rivulets.

### Changed

- Version strings, root plugin XML, Torch manifest version, and README aligned to `0.5.27`.
- Torch `<Guid>` aligned to dev `b3d68e77-f411-4cd7-b4fb-4c30414881a9`.
- `ReadOceanShoreBus` copies `min(src, dst)` and clears any tail so a 7-float producer cannot leave a stale swash phase.

### Fixed

- **Light-thunderstorm sky pop:** `AtmosphericFog.hlsl` used a static `0.55` zenith floor, so `ThunderstormLight` buried overhead clouds. Density-adaptive `heavyFogW` (`smoothstep(0.0022, 0.0060, effGlobalDens)`) keeps the horizon and heavy fog opaque and opens the upward sky in light precipitation.
- **AUTO fog flap:** `WeatherDriver` snapped fog density `0.0015 -> 0 -> 0.0015` on a one-frame `Clear` probe. Exponential `ApproachExp` latches fade-out (`FogFallTau` 1.5 s) and recovery (`FogRiseTau` 0.5 s). `HasActiveWeatherFogAtCamera` stays true while `FogDensity > 1e-5`, so vanilla fog does not flap back in during the decay.

### Verification

- Recorded after the `v0.5.27` compliance build in this change (see handback). `EnableGpuSafetyCutoff=false` held. Publish `LoadAssets(string folder)`, se-aurora yield, and public bus keys were not replaced by the dev copies.

## [0.5.26] — 2026-12-18

### Added

- Daytime clear-sky Rayleigh aerial perspective above 350 m and a grazing marine horizon veil. Both are zero indoors, at night, in space, and underwater.

### Changed

- Crisp multi-octave clouds: 18..38 km detail fade, a second ~175 m cauliflower octave, Rayleigh sky-blue undersides, and a sharpened `0.22/0.56/0.22` composite with RGB-only CAS.

### Fixed

- Muddy daytime cloud undersides and the hard sea-to-sky horizon seam on clear days.

### Verification

- Prior public package `RevWeather v0.5.26` (dev tests `257/257`, WARP `128/128`). This tree's shader copies of those cloud changes were already present before the `v0.5.27` sync.

## [0.5.25] — 2026-12-17

### Fixed

- **Moving-ship cover loss:** world-fixed roof cells scrolled off a cruising unpressurized cabin. Pass 1 now probes the camera cell every tick and keeps the inner 15 m grid heights ship-relative while riding a moving grid.
- Cliff roof-sample offset is limited to steep terrain, so grid floors are not biased into the ceiling.

### Changed

- Wall rain is slow meandering rivulets (`WeatherSampleNoTileRivulet`) with a cylindrical cross-section normal, replacing ruler-straight `1.90 m/s` streaks.

### Verification

- Dev `RevaleWeatherTests` `257/257` and WARP `127/127` at the original `v0.5.25` staging. Ported into this tree in `v0.5.27` without changing publish storage paths.

## [0.5.24] — 2026-12-17

### Added

- `SkyCloudOcta` hardware mip chain (`MipLevels = 4`, `256->32`) for roughness-filtered reflections.
- 7-float and 9-float ocean-shore bus read. `ws_planetCtr.w` shore code extended to 20 bits so wet-sand gloss can phase-lock to Tidewright swash. 7-float producers stay valid.

### Verification

- Dev tests `256/256` and WARP `127/127` at the original staging. Ported into this tree in `v0.5.27`.

## [0.5.23] — 2026-12-15

### Added

- Standalone Rev Weather release: coatings, clouds, aurora, shelter-aware fog, precipitation, lightning, glass and visor drops, thunder, vapor, sonic booms, spotlights, and synoptic scheduling.
- PluginHub `LoadAssets(string folder)`, embedded RenderBus, and automatic yield to standalone `se-aurora`.

### Fixed

- Manifest-lake shore wetness on clear days, cliff faces no longer self-shelter, and standalone underwater weather-audio muffling that yields to Tidewright's filter heartbeat.

### Verification

- Prior standalone package baseline before the `v0.5.24`..`v0.5.27` source sync.
