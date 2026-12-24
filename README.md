# Rev Weather

**Author:** Revale  
**Version:** 0.5.29  
**Target:** Space Engineers 1 (1.211+) — Pulsar Client Plugin & Torch Dedicated Server Plugin

> [!WARNING]
> **First Draft / Early Public Release:** This is an initial public draft release. Expect rough edges, untested hardware or mod-list combinations, occasional bugs, and breaking config/API changes as the suite matures. Always back up your saves before testing, and please report issues with your `SpaceEngineers_*.log` and Pulsar `info.log`.

---

## Purpose

**Rev Weather** is a comprehensive visual, audio, and atmospheric weather overhaul for Space Engineers 1 — delivering realistic planetary meteorology without hurting frame rates:

- **Pre-Lighting PBR Surface Coatings:** Dynamic rain wetness, puddles, raindrop ripples, slow meandering downhill wall rivulets, snow accumulation, dust, and volcanic ash applied directly in the deferred G-Buffer before lighting — plus storm-independent shoreline wetness across oceans and multi-elevation lakes.
- **Volumetric Sky, Clouds & Aurora:** Crisp multi-octave spherical volumetric cloud decks (~175 m cauliflower detail, 18–38 km horizon detail, cool Rayleigh sky-blue undersides, RGB-only CAS composite), 4-mip `SkyCloudOcta` water reflections, HDR sun/godrays, and pole-locked Aurora Borealis (adapted from Viktor Ferenczi's MIT-licensed `se-aurora`).
- **Cloud-Preserving Atmospheric Fog & Clear-Sky Aerial Perspective:** Daytime clear-sky Rayleigh mountain aerial perspective and marine horizon veil; hyperbolic precipitation optical-depth compression so distant clouds and weather lighting remain visible through translucent rain/thunderstorm/hail/snow mist while `FogHeavy`/`Blizzard`/`Dust`/`Sandstorm` stay opaque; smooth exponential `ApproachExp` AUTO fog transitions with zero one-frame sky pops.
- **Storms, Precipitation & Visor Drops:** Two-tier GPU precipitation, water-surface-clamped forked HDR lightning, 3D glass & helmet visor raindrops, speed-of-sound thunder, shadowed volumetric ship spotlights, and synoptic weather forecasting.
- **Optional Survival Temperature Model (OFF by default):** `EnableRealisticTemperature` in `RevWeather.cfg` (defaults to `false`) lowers outdoor temperatures for altitude, latitude, water proximity, and nearby snow/ice. Because this changes survival simulation temperatures — and can expose outdoor vanilla farm plots to `ExtremeFreeze` and increase suit battery drain — it is strictly opt-in.
- **Shelter-Aware Everything:** Airtight rooms, moving-ship roof lock, cockpits, overhangs, and caves keep rain, fog, coatings, and aurora ground bounce strictly outside. Camera-gated `PreGlassWeatherSplit` renders cockpit/sheltered glass cleanly over fog while keeping open-outdoors rendering deterministic at `AfterTransparent` with zero yaw-dependent pop-in.

---

## Standalone or Paired?

**Requires `Rev RenderBus`** (automatically enabled by Pulsar via `<DependencyIds>`). Runs independently of all other plugins on both singleplayer/Pulsar and dedicated Torch servers.

### Recommended Full-Suite Pairings
Automatically detects and elevates every other plugin in the 6-plugin suite via intern-locked `AppDomain` / `RenderBus` contracts (zero hard assembly dependencies; `SetData`/`GetData` pairs are guarded under `lock (string.Intern(key))` so no concurrent plugin unload can clear a live successor's delegate):

| Companion Plugin | What Pairing Adds |
|---|---|
| **Rev RenderBus** *(recommended when pairing graphics plugins)* | Hosts the single shared `VRage.Render11` hook & pass pipeline across `Rev Weather`, `Rev RenderEngine`, and `Tidewright`. |
| **Tidewright** *(highly recommended)* | Shares 4-mip `SkyCloudOcta` (clouds + aurora reflected on 3D waves), `WaterSurfaceMap` (prevents underwater rain/snow coatings across oceans and multi-elevation lakes), 20-bit swash-phase wet shorelines, and synchronized XAudio2 underwater weather sound muffling. |
| **Rev RenderEngine** | Composes weather coatings, clouds, aurora, fog, and visor glass cleanly with TAAU, XeGTAO, Hi-Z SSR, and orbital atmosphere polish. |
| **Rev EngineCore** *(recommended)* | Shares `GridEnclosureService` (`Rev.EngineCore.Enclosure.v1`) so weather shelter scanning skips redundant room flood-fills on large grids, and feeds live weather fronts (`Rev.Weather.Fronts.v1`) into the planetary atlas worker. |
| **Rev Acoustics** | Feeds live humidity/precipitation for ISO 9613-1 distance air-absorption LPF and pairs thunder, wind, and sonic booms with room-aware reverb and bulkhead occlusion. |

---

## Why Aurora Borealis Is Integrated (and Automatic Yield)

**Rev Weather** incorporates an adapted port of **Viktor Ferenczi's** MIT-licensed **`se-aurora`** rather than requiring a separate aurora plugin for four direct rendering-pipeline reasons:

1. **Exact pass ordering behind 3D volumetric clouds:** `AuroraPass` runs at `AfterAtmosphere` Order `5` strictly *before* `VolumetricCloudPass` (Order `10`), so storm clouds physically silhouette in front of aurora curtains instead of aurora glowing through overcast skies.
2. **Live water reflections (`SkyCloudOcta` `t100`):** `SkyCloudOcta.hlsl` shares `AuroraPass`'s constant buffer and noise/ramp textures to bake the aurora shell into the `256×256` 4-mip sky environment map *before* cloud occlusion, letting **Tidewright** reflect aurora curtains across real 3D FFT ocean and lake waves.
3. **Shelter-aware & underwater-safe ground bounce:** Reuses `Rev Weather`'s live RoomMask/roof/cockpit shelter gates and `Rev RenderEngine`'s pre-water `OpaqueDepthTex` (`t101`) so aurora ground light never bleeds into sealed hangars/cockpits or turns deep lakes transparent over light seabeds.
4. **Zero `VRage.Render11` hook contention:** Shares `Rev Weather`'s single immediate-thread upload and `finally` register cleanup with zero extra render-target copies.

**Standalone compatibility:** If Viktor's standalone `se-aurora` plugin is detected loaded in Pulsar, **Rev Weather** automatically yields its built-in aurora pass on startup (logging the handoff) so players never get double auroras or conflicting hooks. It can also be toggled anytime via `/rw toggle aurora`.

---

## Architecture & Reviewer Guide (Pulsar PluginHub)

- **Source layout:**
  - `ClientPlugin/src/` — Pulsar `IPlugin` entry point (`LoadAssets(string folder)` for PluginHub from-source builds with local fallback), weather simulation & forecast engine, shelter scanner (`Shelter/`), DX11 weather passes (including camera-gated `PreGlassWeatherSplit` with `MyCommonStage` cache synchronization and fail-safe OIT target restoration), XAudio2 thunder/wind/sonic-boom audio controller, and `/rw` chat commands.
  - `ClientPlugin/src/RenderBus/` — Lightweight, Harmony-free client attachment layer (`RenderBus.cs`, `RenderBusTypes.cs`, `Render11Handles.cs`) connecting to the standalone **Rev RenderBus** plugin declared in `<DependencyIds>`.
  - `ClientPlugin/shaders/` — Plain-text HLSL/HLSLI shaders for coatings, clouds, aurora, fog, precipitation, lightning, and glass raindrops.
  - `ClientPlugin/assets/` — Precomputed atmospheric `.bin` LUTs and 8 clean-room procedurally synthesized sonic-boom `.wav` clips (authored by Revale; see `THIRD-PARTY-NOTICES.md`).
  - `TorchPlugin/` — Lightweight headless Torch server companion syncing authoritative synoptic weather states to connected clients.
- **Local files (respects `-appdata` via `MyFileSystem.UserDataPath`):**
  - Pulsar client: `<UserDataPath>\RevWeather\RevWeather.cfg`, `RevWeather.log`, `ForecastSchedule.xml` (per-world scoped), `Forecasts\`, and `ShaderCache\` (`EnableGpuSafetyCutoff=false` and `EnableRealisticTemperature=false` by default).
  - Torch server config: `<InstancePath>\Storage\RevWeather\RevWeather.cfg`.
- **Safety & Privacy Guarantees:**
  - **Zero network / HTTP calls and zero `Process.Start`.** Multiplayer weather sync uses strictly Space Engineers' built-in multiplayer messaging.
  - **Zero obfuscation.**
  - **Use of `unsafe` (`ClientPlugin/src/Rendering/LutPayload.cs` only):** Two narrowly scoped pointer methods over the unmanaged `AllocHGlobal` RGBA8 volume. `FillVolumeMips` box-filters 3D LUT mip levels in place; `FillProceduralVolume` writes the procedural fallback when a volume `.bin` is missing. Disk bytes are streamed with `Marshal.Copy` in 64 KiB blocks (`ReadInto`), not `Buffer.MemoryCopy`.
  - **Clean teardown:** Unregisters all RenderBus passes, disposes DX11 textures/shaders & XAudio2 voices, and unpatches Harmony hooks in `Dispose()`.

---

## Installation & Commands

- **Pulsar (Client):** Install from PluginHub (when listed) or extract `RevWeather-Pulsar-v0.5.29.zip` into `%AppData%\Pulsar\Legacy\Local\RevWeather\` (alongside `RevRenderBus`) and enable **Rev Weather** in Pulsar.
- **Torch (Dedicated Server):** Drop `RevWeather-Torch-v0.5.29.zip` directly into Torch's `Plugins/` folder and restart Torch.
- **In-game chat:** `/rw help` | `/rw status` | `/rw forecast` | `/rw thunder` | `/rw toggle cutoff`
- **Torch admin:** `!rw status|forecast|schedule|toggle|optics|help`

## Building From Source

```powershell
dotnet build ClientPlugin\RevWeather.csproj -c Release
dotnet build TorchPlugin\RevWeatherTorch.csproj -c Release
.\scripts\package-release.ps1
```

---

## Credits & Third-Party Licenses

- **Aurora Borealis (`Aurora.hlsl`, `AuroraCore.cs`, `AuroraNoiseGenerator.cs`, and `SkyCloudOcta.hlsl` reflection pass):** Adapted from **Viktor Ferenczi's** `viktor-ferenczi/se-aurora` under the **MIT License**. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the full copyright notice and MIT license text.
