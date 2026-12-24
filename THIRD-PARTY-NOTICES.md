# Third-Party Notices & Licenses — Rev Weather

**Rev Weather** incorporates adapted components from the following open-source project. All original copyright notices and license terms are preserved below.

---

## 1. Space Engineers Aurora Borealis (`viktor-ferenczi/se-aurora`)

- **Author:** Viktor Ferenczi
- **Source:** `https://github.com/viktor-ferenczi/se-aurora`
- **License:** MIT License
- **Adapted in Rev Weather:**
  - `ClientPlugin/shaders/Aurora.hlsl` (adapted from `AuroraBorealis.hlsl` for `RevRenderBus` `AfterAtmosphere` Order 5 composition behind `VolumetricCloudPass`, adding shelter/roof/cockpit RoomMask gating and `OpaqueDepthTex` water-surface gating)
  - `ClientPlugin/shaders/SkyCloudOcta.hlsl` (16-step octahedral reflection adaptation sharing `AuroraPassCB` and `PerlinTex`/`ColorRamp` so companion water plugins reflect live aurora curtains across 3D waves)
  - `ClientPlugin/src/Core/AuroraCore.cs` (adapted from `AuroraRenderer.AuroraConstants`, geographic pole anchoring)
  - `ClientPlugin/src/Core/AuroraNoiseGenerator.cs` (adapted from `AuroraTextures.CreateRamp` and seamless periodic gradient noise generation)

> **Why integrated rather than separate:** Integrating the adapted pass into `Rev Weather`'s `RevRenderBus` pipeline allows 3D volumetric clouds to physically silhouette in front of aurora curtains, bakes live aurora into the shared `SkyCloudOcta` (`t100`) environment map for 3D wave reflections in **Tidewright**, and reuses `Rev Weather`'s shelter/cockpit/pre-water depth gates so aurora ground bounce never bleeds into sealed ship interiors or turns lakes transparent. If Viktor's standalone `se-aurora` plugin is detected loaded in Pulsar, `Rev Weather` automatically yields its built-in aurora pass to prevent double rendering.

### MIT License

```text
MIT License

Copyright (c) 2026

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## 2. Original Clean-Room Audio Assets (`ClientPlugin/assets/Audio/SonicBoom_*.wav`)

All eight `SonicBoom_*.wav` audio files (`SonicBoom_Onboard.wav`, `SonicBoom_Close.wav`, `SonicBoom_Far.wav`, `SonicBoom_VeryFar.wav`, `SonicBoom_Large_Onset.wav`, `SonicBoom_Large_Close.wav`, `SonicBoom_Large_Far.wav`, `SonicBoom_Large_VeryFar.wav`) are original clean-room procedural DSP syntheses (N-wave shock pressure profiles with atmospheric dispersion and filtered rumble) authored by **Revale** specifically for Rev Weather, mastered to 44100 Hz 16-bit mono PCM, and released under this repository's MIT License (and CC0 1.0 Public Domain for standalone audio reuse).
