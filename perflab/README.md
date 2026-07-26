# Foothold PerfLab

> **Results are in — see [FINDINGS.md](FINDINGS.md).** Raw measurement data is in
> [`results/`](results/). This README documents the harness itself.

An instrumented, side-by-side fork of Foothold **1.6.2** (upstream's `vibes` branch — the version
actually shipped on Thunderstore, not the 1.6.0 on `main`).

It exists to answer one question honestly: **which of the proposed optimizations actually matter,
and do any of them cost accuracy?**

Rather than shipping opaque "v2 / v3" variants, every candidate optimization is an independently
toggleable flag. With all flags off the mod is meant to behave exactly like upstream, so
"Baseline" really is the thing being measured against — and each flag can be A/B'd on its own
instead of guessing which half of a bundle did the work.

---

## Install / build

The plugin uses its own GUID (`Foothold.PerfLab`), its own config file
(`BepInEx/config/Foothold.PerfLab.cfg`) and its own plugin folder, so it cannot clobber the
original mod.

```bash
dotnet build perflab/FootholdPerfLab.csproj -c Release
```

The build locates `PEAK_Data/Managed` automatically across the usual Steam library drives
(override with `-p:PeakManagedDir=<path>`), and post-build copies the DLL into
`BepInEx/plugins/Local-FootholdPerfLab/` (override with `-p:PerfLabDeployDir=<path>`).

`foothold.assetbundle` must sit next to the DLL. If it is missing, the mod falls back to a URP
Lit shader found in the running game and logs a warning.

> **Disable the original Foothold while testing.** Unity refuses to load two asset bundles built
> from the same files, so whichever mod loads second would fail to get its material. PerfLab
> handles this by reusing an already-loaded bundle, but the original does not — it would log an
> error and disable itself. Run one or the other.

## Keys

| Key | |
|---|---|
| `F8` | tuning menu (unlocks the cursor while open) |
| `F9` | performance overlay |
| `F10` | start/stop a timed benchmark capture |
| `Mouse3` | the mod's own activation key (PerfLab defaults to Mouse3 + FadeAway) |

## Presets

| Preset | What it is |
|---|---|
| **Baseline** | Upstream 1.6.2, unmodified. |
| **CpuOnly** | Every CPU-side fix. **Pixel-identical to Baseline** — same mesh, same shading, same transparency. |
| **CpuAndGpu** | CpuOnly + 20-triangle icosahedron, opaque path, unlit shading. |
| **Everything** | CpuAndGpu + camera-facing billboards + wide vertical cast. |

## Flags

| Flag | What it changes |
|---|---|
| `RenderParams` | Explicitly disables shadow casting/receiving and light/reflection probe usage. Upstream leaves the defaults (shadows On, `BlendProbes`) even though the material already disables the SHADOWCASTER pass. |
| `ExactCount` | Submits only the filled part of the trailing instancing batch. Upstream always ships the whole array, so a partial batch sends up to 500 `Matrix4x4.zero` instances — degenerate geometry with `w=0` in clip space. |
| `BigBatch` | 1023-instance batches instead of 500, halving draw calls. |
| `NoAlloc` | Reuses depth-indexed scratch buffers in the recursive concave scan. Upstream allocates a fresh `Vector3[100]` (1.2 KB) per column per recursion level — megabytes of garbage per full scan, felt as stutter rather than as lower average FPS. |
| `Micro` | Compares `normal.y` against `cos(30°)`/`cos(50°)` instead of running `acos` via `Vector3.Angle`; caches `Camera.main` and the terrain layer mask; quantizes the hit Y once instead of twice; drops the `Matrix4x4.TRS` in `PositionKey.GetNew` that `PlaceBall` immediately overwrites. |
| `FrameBudget` | **Fixes a real upstream bug.** `RenderVisualizationCoroutine` declares `int totalCalls = 0;`, shadowing the static field that `DoRaycastRecursive` actually increments. The local never moves, so the per-frame budget check never fires and a full rescan runs the *entire* grid in one frame. This affects Toggle, Trigger and FadeAway — Continuous budgets correctly. |
| `Opaque` | Uses a real opaque, z-writing path when the indicators are fully opaque. Upstream forces `RenderQueue.Transparent` with `_ZWrite=0` unconditionally, so at 100% opacity you pay full alpha-blend overdraw across thousands of overlapping instances and lose early-Z for nothing. |
| `Unlit` | Swaps to an Unlit shader found in the running game. The indicators are flat single colours; per-pixel lighting, GI, shadow and reflection sampling buy nothing. Greyed out if no URP Unlit shader is present. |
| `WideCast` | Casts a ±3×range vertical band per column instead of ±1.5×. Upstream invalidates a column once the player is within 1×range of either end, so roughly half a range of vertical travel re-casts the whole column — and PEAK is a climbing game. |
| `BatchedRays` | Phase 2, not implemented. Batched `RaycastCommand` on Burst worker threads. |

## Meshes

| | Triangles | Note |
|---|---|---|
| `Sphere768` | 768 | Unity's builtin UV sphere — what upstream ships |
| `Ico80` | 80 | once-subdivided icosahedron |
| `Ico20` | 20 | icosahedron; smooth normals make it read as round at indicator scale |
| `Cube12` | 12 | |
| `Octa8` | 8 | |
| `Tetra4` | 4 | the shape [issue #17](https://github.com/Tzebruh/Foothold/issues/17) asked about |
| `Billboard6` | 6 | camera-facing octagon — a perfect circle from any angle, but all live matrices are rebuilt whenever the camera turns |

All non-sphere meshes are generated procedurally at runtime, so changing geometry needs no asset
bundle rebuild. Each carries a size-compensation factor so it occupies the same apparent volume as
the sphere it replaces — otherwise an octahedron would look smaller and the comparison would be
unfair.

## Measuring

Output goes to `BepInEx/FootholdPerfLab/bench.csv` and `accuracy.csv`.

**Performance.** Set mode to `Continuous`, stand still facing a dense cliff face, close the menu
(IMGUI costs frames), and press `Sweep all presets`. Each preset gets a warmup window (cache
dropped and rebuilt from cold, then discarded) followed by a sample window. One CSV row per
preset, recording every parameter alongside avg FPS, 1% low, 0.1% low, frame-time percentiles,
ball counts, raycast counts and GC pressure. The row also logs how far you drifted during the
sample — anything over a metre and the run is not comparable.

**Accuracy.** Under Baseline, let the scan settle, press `Snapshot A`. Switch preset, let it
settle, press `Compare current to A`. Positions are already quantized to a tenth of a metre by the
scanner, so a behaviour-preserving optimization must report **0 missing / 0 extra / 0 flipped**.
Anything else is a real regression. `WideCast` is expected to differ (it deliberately caches a
taller band); the CPU-side flags are not.

## Read the numbers before optimizing further

The `Total Raycasts Last Render` and ball-count fields exist to settle the actual question:

- **ball count in the low thousands, raycast count modest** → the GPU items dominate (mesh,
  `Opaque`, `Unlit`, `RenderParams`), and batched raycasts would be wasted effort.
- **raycast count huge** → the CPU items dominate (`NoAlloc`, `Micro`, `WideCast`), and the
  phase-2 `RaycastCommand` rewrite is where the ceiling is.

Guessing wrong here means optimizing the wrong half of the mod.
