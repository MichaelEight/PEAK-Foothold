# Foothold performance investigation — findings

Measured against **Foothold 1.6.2** (upstream `vibes` branch — the version shipped on
Thunderstore; `main` is still 1.6.0). All numbers from a single machine, PEAK on Unity
6000.3.15, scene `Level_28`, 4K display, roughly 66 fps unloaded.

Raw data: [`results/bench-guided-run.csv`](results/bench-guided-run.csv) (the run everything below
is drawn from) and [`results/bench-early-presets.csv`](results/bench-early-presets.csv) (an earlier,
invalidated run — kept because it is a useful example of a measurement that looks fine and means
nothing; see *Measurement mistakes* at the bottom).

Prompted by [issue #17](https://github.com/Tzebruh/Foothold/issues/17) — "could the sphere be
replaced with a triangular pyramid to improve performance?" — which turned out to be a real but
secondary effect.

---

## Summary

Three findings, in order of how much they matter:

1. **A ~370 ms freeze every time the indicator is triggered in Toggle / Trigger / FadeAway mode.**
   Caused by a shadowed local variable that makes the per-frame raycast budget dead code. Four-line
   fix. Worth more than every other optimization here combined.
2. **~46 ms GC spikes at high density**, caused by a 1.2 KB array allocated per grid column per
   recursion level. Removing it improved the 1% low by 76% at ~13k indicators.
3. **The sphere mesh is 768 triangles and only matters at high density.** Swapping it for a
   20-triangle icosahedron gained ~6.6% average FPS at ~13k indicators, and nothing at all at
   default settings.

And one negative result that matters just as much:

4. **At the mod's default settings (detection range 10, grid spacing 0.5) the entire mod costs
   0.25 ms per frame** — about 1.5% of a frame. No amount of rendering optimization is worth
   anything there. Only finding #1 applies, because it does not scale with density.

---

## 1. The trigger freeze (`optFrameBudget`)

`RenderVisualizationCoroutine` opens with:

```csharp
int totalCalls = 0;
```

which shadows the static `totalCalls` field that `DoRaycastRecursive` actually increments. The
local therefore stays at zero forever, so this check never fires:

```csharp
if (totalCalls >= maximumRaysPerFrame)
{
    totalCalls = 0;
    yield return null;   // never reached
}
```

The coroutine's whole reason to exist — spreading the scan across frames — does not happen. The
entire grid is scanned in a single frame.

Measured at range 20 / spacing 0.26, triggering the indicator every 1.5 s:

| | avg FPS | 1% low | worst frame | mod CPU peak |
|---|---|---|---|---|
| as shipped | 39.0 | **3.0** | **367 ms** | 357.7 ms |
| budget honoured | 57.3 | 20.2 | 66 ms | 44.6 ms |

A 1% low of 3.0 fps means roughly a third of a second where the game stops dead.

`Continuous` mode is unaffected — it uses `RenderChangedVisualizationCoroutine`, which budgets
correctly. That is very likely why this survived: the mode most likely to be profiled is the one
mode without the bug.

**Fix:** delete the shadowing local, or rename it. Nothing else changes.

---

## 2. Allocation churn in the concave scan (`optNoAlloc`)

`DoRaycastRecursive` begins with:

```csharp
Vector3[] extraRaycastsNeeded = new Vector3[100];
```

1.2 KB, allocated per grid column, per recursion level. A dense scan touches tens of thousands of
columns. Because the function recurses, a single shared static buffer will not do — but a
depth-indexed array of buffers works, since each depth is only ever active once at a time.

At ~13k indicators, matched indicator counts:

| | avg FPS | 1% low | mod CPU avg | mod CPU **peak** |
|---|---|---|---|---|
| as shipped | 55.5 | 19.4 | 4.74 ms | **46.3 ms** |
| + CPU fixes | 57.8 | **34.2** | 3.91 ms | **6.8 ms** |

Average frame rate barely moves. Peak frame cost collapses by 85% and the 1% low improves 76% —
this is a smoothness fix, not a throughput fix, and average FPS is the wrong instrument for
noticing it.

Bundled into the same measurement (all individually harmless, none visually observable):

- `Vector3.Angle(Vector3.up, hit.normal)` runs an `acos` per hit. The normal is unit length, so
  comparing `normal.y` against `cos(30°)` / `cos(50°)` is exactly equivalent.
- `Vector3.Distance(from, to)` computes a square root for a distance already known analytically.
- `Mathf.Round(hit.point.y * 10f)` is computed twice per hit.
- `PositionKey.GetNew` builds a `Matrix4x4.TRS` that `PlaceBall` immediately recomputes and
  overwrites.
- `HelperFunctions.GetMask(...)` is called per raycast; the answer never changes.
- `Camera.main` — a tagged-object lookup — is called every frame.

---

## 3. Mesh geometry (the issue #17 question)

`Resources.GetBuiltinResource<Mesh>("Sphere.fbx")` is Unity's UV sphere: 515 vertices, **768
triangles**, for a shape that occupies a handful of pixels.

| mesh | triangles | note |
|---|---|---|
| Sphere (shipped) | 768 | |
| Icosahedron | 20 | smooth normals; indistinguishable at 10 cm scale |
| Octahedron | 8 | slightly faceted up close |
| Tetrahedron | 4 | what the issue asked for — reads as a spike from some angles |
| Billboarded octagon | 6 | a perfect circle from every angle |

At ~13k indicators the swap from 768 → 20 triangles took 9.8 M triangles/frame down to 0.27 M,
worth **+6.6% average FPS**.

**A tetrahedron is the wrong answer** even though it is the cheapest: fixed orientation and visible
flat faces make it read as a spike rather than a dot. An icosahedron is 5× the triangles of a
tetrahedron and still 38× cheaper than the sphere, while looking identical to what ships today. If
geometry is going to change at all, that is the shape to pick.

Billboards are cheaper still and always perfectly round, but every live transform has to be rebuilt
whenever the camera turns, so the saving is partly given back on the CPU.

---

## 4. Where the cost actually is

| density | mod CPU / frame | FPS spread across all configurations |
|---|---|---|
| range 10, spacing 0.50 (**the shipped default**) | 0.25 ms | 64.8 – 66.2 |
| range 15, spacing 0.35 | 0.9 ms | 63.0 – 65.0 |
| range 20, spacing 0.26 | 3.9 ms | 55.5 – 63.9 |

At default settings the whole mod costs a quarter of a millisecond. Every rendering optimization
here is real and every one of them is irrelevant at that density — the numbers only separate once
detection range roughly doubles and spacing roughly halves.

The trigger freeze is the exception: it is proportional to total grid size and happens in one
frame regardless of density, so it hurts at default settings too.

### On batched raycasts

At high density the mod burns **3.9 ms of a ~16 ms frame — about 24%, on the CPU, dominated by
35–49k raycasts per second.** `Physics.RaycastCommand` + `ScheduleBatch` would move that onto Burst
worker threads, and the grid-of-downward-rays pattern is exactly what that API is designed for.

That is worth doing *for players who raise the density*. It would optimize 0.25 ms for everyone
else. It was scoped for this project and deliberately not built, because the measurement had to
come first — and the measurement says it is not where the ordinary user's cost is.

---

## 5. Smaller items, measured but not individually significant

- `RenderParams` is constructed with defaults, meaning `shadowCastingMode = On` and
  `lightProbeUsage = BlendProbes`. The bundle material already disables the `SHADOWCASTER` and
  `DepthOnly` passes, so the shadow claim is largely already handled — but per-instance probe
  blending is not free. Setting these explicitly costs nothing.
- `Graphics.RenderMeshInstanced` is always handed the full 500-entry array, so the trailing partial
  batch submits up to 500 `Matrix4x4.zero` instances — degenerate geometry with `w = 0` in clip
  space, which is undefined behaviour territory on some drivers. There is an overload taking an
  instance count.
- Batch size 500 is conservative; 1023 halves the draw call count. Measured draw calls per frame
  dropped from ~26 to ~14 at high density.
- The material is forced onto `RenderQueue.Transparent` with `_ZWrite = 0` unconditionally, so at
  100% opacity (the default) you pay full alpha-blend overdraw across thousands of overlapping
  instances and lose early-Z for no visual benefit.
- `maximumRaysPerFrame = configMaximumPointsPerFrame.Value * 10` silently multiplies the
  user-facing setting by ten, so the config description is wrong by an order of magnitude. The
  counter is also incremented per *hit*, not per *ray*, so it does not count what its name claims.

---

## Unresolved

**The unlit shader path.** The indicators are flat single colours, so URP Lit's per-pixel lighting,
GI, shadow and reflection sampling buy nothing. Swapping to `Shader.Find("Universal Render
Pipeline/Unlit")` measured +3 fps — but during testing the indicators were reported as invisible
under configurations that had it enabled, and this was never conclusively isolated.

The likely explanation: Unity strips shader variants at build time. If nothing in PEAK draws
URP/Unlit with GPU instancing, the `INSTANCING_ON` variant was never compiled into the game, and
rendering instanced with it produces nothing **and throws nothing**. That would also explain why
the mod ships a custom "Lit Instanced" shader in an asset bundle rather than using a built-in one.

If so, an unlit path needs an *Unlit Instanced* shader added to the asset bundle, which requires
the Unity project — not a runtime lookup. Worth doing only for high-density users.

---

## Measurement mistakes worth not repeating

Recorded because each one produced a plausible-looking result that meant nothing.

**Too light a load reads as "no difference".** The first run compared a 768-triangle sphere against
a 6-triangle billboard and got 62.0 vs 62.4 fps. That was not evidence the mesh does not matter — it
was ~1270 indicators, under a million triangles, nothing for a modern GPU. The workload had to be
5–10× heavier before anything separated.

**Average FPS is too blunt.** At moderate load the mod's cost is buried under everything else the
game does. Timing the mod's own work with a `Stopwatch` exposed a 46 ms → 6.8 ms difference in peak
cost that barely moved average FPS at all. Without that instrument, finding #2 would have been
invisible.

**Player-driven motion is not a controlled variable.** Asking a human to "turn slowly" produced a
different amount of movement in every sample, and on a slope the character slid downhill during it —
one sample logged 2.4 m of drift. Driving the scan centre along a fixed synthetic path made the
load identical across samples and let the player stand still throughout.

**Fixed warmup windows silently compare different amounts of work.** A 1.5 s warmup left the scan
cache still filling at high density, so two rows meant to be compared held 7802 and 12354
indicators. Waiting for the indicator count to level off before sampling fixed it. Any row in the
early CSV should be read with this in mind.

**The mode you profile determines what you find.** Every optimization above was measured in
`Continuous`, which is the natural benchmarking mode — and `Continuous` is the one mode that does
not contain the largest bug in the codebase. It only appeared once the harness was made to trigger
the other code path deliberately.

---

## Recommended, in priority order

1. Fix the shadowed `totalCalls` in `RenderVisualizationCoroutine`. Four lines. Removes a ~370 ms
   freeze from three of the four activation modes.
2. Reuse the concave-scan scratch buffers. Removes ~46 ms GC spikes at high density.
3. The micro-optimizations in §2 — free, invisible, strictly better.
4. Exact instance counts and 1023-instance batches — also free and invisible.
5. Default to a 20-triangle icosahedron. Only matters at high density, but costs nothing and looks
   the same.
6. An opaque render path when opacity is 100%. Meaningful only at high density.
7. `RaycastCommand` batching — the real ceiling, but only for players who raise the density.
