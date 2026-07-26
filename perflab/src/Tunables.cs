using UnityEngine;

namespace FootholdPerfLab;

internal enum Mode
{
    Toggle,
    FadeAway,
    Trigger,
    Continuous
}

internal enum StandableColor
{
    White,
    Green
}

internal enum NonStandableColor
{
    Red,
    Magenta
}

/// <summary>
/// Which mesh a single foothold indicator is drawn with. Triangle counts are per instance;
/// at a few thousand instances this is the difference between millions and tens of thousands
/// of triangles per frame.
/// </summary>
internal enum MeshKind
{
    Sphere768,   // Unity builtin UV sphere - what the original mod uses
    Ico80,       // once-subdivided icosahedron
    Ico20,       // icosahedron
    Cube12,      // flat-shaded cube
    Octa8,       // octahedron
    Tetra4,      // tetrahedron (the shape the GitHub issue asked about)
    Billboard6,  // camera-facing octagon - always a perfect circle, cheapest that still looks round
}

internal enum Preset
{
    Baseline,
    CpuOnly,
    CpuAndGpu,
    Everything,
    Custom,
}

/// <summary>
/// Every value the in-game menu can change at runtime. The BepInEx config seeds these at
/// startup and can be re-written from them on demand, but the running mod only ever reads
/// from here - so a slider drag takes effect on the next frame without touching config I/O.
/// </summary>
internal static class Tunables
{
    // ---- core behaviour (mirrors the original mod's config) ----
    public static Mode mode = Mode.FadeAway;
    public static KeyCode activationKey = KeyCode.Mouse3;
    public static float detectionRange = 10f;
    public static float gridSpacing = 0.5f;
    public static int maxPointsPerFrame = 50;
    public static bool detectConcave = true;
    public static float scalePercent = 100f;
    public static float alphaPercent = 100f;
    public static StandableColor standableColor = StandableColor.White;
    public static NonStandableColor nonStandableColor = NonStandableColor.Red;

    // ---- optimization flags ----
    // All default OFF so the mod boots byte-for-byte equivalent to upstream 1.6.2.

    /// <summary>Indicator mesh. Sphere768 is what upstream ships.</summary>
    public static MeshKind meshKind = MeshKind.Sphere768;

    /// <summary>
    /// Explicitly disable shadow casting, shadow receiving, light probe blending and
    /// reflection probes on the RenderParams. Upstream leaves these at their defaults
    /// (shadows On, probes BlendProbes), which costs per-instance CPU work in the
    /// render loop even though the material already disables the SHADOWCASTER pass.
    /// </summary>
    public static bool optRenderParams = false;

    /// <summary>
    /// When the indicators are fully opaque, render them through an opaque, z-writing
    /// path instead of the transparent queue. Upstream forces RenderQueue.Transparent
    /// with _ZWrite=0 unconditionally, so at 100% opacity you still pay full alpha-blend
    /// overdraw across thousands of overlapping instances and lose early-Z entirely.
    /// </summary>
    public static bool optOpaque = false;

    /// <summary>
    /// Use an Unlit shader found in the running game instead of the bundle's URP Lit
    /// shader. The indicators are flat single colours, so per-pixel lighting, GI,
    /// reflection and shadow sampling buy nothing.
    /// </summary>
    public static bool optUnlit = false;

    /// <summary>
    /// Pass the real fill level to RenderMeshInstanced instead of always submitting the
    /// full batch array. Upstream submits all 500 entries of the trailing partial batch,
    /// including Matrix4x4.zero padding (w=0 in clip space - undefined on some drivers).
    /// </summary>
    public static bool optExactCount = false;

    /// <summary>Use 1023-instance batches instead of 500, halving draw call count.</summary>
    public static bool optBigBatch = false;

    /// <summary>
    /// Reuse depth-indexed scratch buffers in the recursive concave raycast instead of
    /// allocating a fresh Vector3[100] (1.2 KB) per column per recursion level.
    /// </summary>
    public static bool optNoAlloc = false;

    /// <summary>
    /// Assorted per-hit micro-optimizations: compare normal.y against cos thresholds
    /// instead of running acos via Vector3.Angle, cache Camera.main and the terrain
    /// layer mask, quantize the hit Y once instead of twice, and skip the Matrix4x4.TRS
    /// in PositionKey.GetNew that PlaceBall immediately recomputes.
    /// </summary>
    public static bool optMicro = false;

    /// <summary>
    /// Cast a taller vertical band per column (+/-3x range instead of +/-1.5x), trading
    /// longer rays for far fewer cache invalidations while climbing.
    /// </summary>
    public static bool optWideCast = false;

    /// <summary>
    /// Honour the per-frame raycast budget during a full rescan. Upstream shadows the static
    /// counter with a local that is never incremented, so the budget check never fires and the
    /// entire grid is scanned in one frame - a large hitch every time Toggle, Trigger or
    /// FadeAway activates. Only affects those three modes; Continuous already budgets properly.
    /// </summary>
    public static bool optFrameBudget = false;

    /// <summary>Batched RaycastCommand across worker threads. Phase 2 - not implemented yet.</summary>
    public static bool optBatchedRays = false;

    // ---- dev tool keys ----
    public static KeyCode menuKey = KeyCode.F6;
    public static KeyCode hudKey = KeyCode.F7;
    public static KeyCode benchKey = KeyCode.F10;

    /// <summary>
    /// Multiplier for the IMGUI overlay and menu. 0 means auto: IMGUI draws in raw pixels and
    /// ignores DPI entirely, so on a 4K display the default font is physically unreadable.
    /// </summary>
    public static float uiScale = 0f;

    public static float EffectiveUiScale =>
        uiScale > 0.05f ? uiScale : Mathf.Clamp(Screen.height / 1080f, 1f, 4f);

    // ---- benchmark settings ----
    public static float benchWarmupSeconds = 3f;
    public static float benchSampleSeconds = 15f;

    public static bool BatchedRaysAvailable => false;

    public static int BatchSize => optBigBatch ? 1023 : 500;

    public static Preset CurrentPreset()
    {
        var now = Capture();
        if (now.Equals(PresetFlags(Preset.Baseline))) return Preset.Baseline;
        if (now.Equals(PresetFlags(Preset.CpuOnly))) return Preset.CpuOnly;
        if (now.Equals(PresetFlags(Preset.CpuAndGpu))) return Preset.CpuAndGpu;
        if (now.Equals(PresetFlags(Preset.Everything))) return Preset.Everything;
        return Preset.Custom;
    }

    public struct FlagSet
    {
        public MeshKind mesh;
        public bool renderParams, opaque, unlit, exactCount, bigBatch, noAlloc, micro, frameBudget, wideCast, batchedRays;

        public bool Equals(FlagSet o) =>
            mesh == o.mesh && renderParams == o.renderParams && opaque == o.opaque &&
            unlit == o.unlit && exactCount == o.exactCount && bigBatch == o.bigBatch &&
            noAlloc == o.noAlloc && micro == o.micro && frameBudget == o.frameBudget &&
            wideCast == o.wideCast && batchedRays == o.batchedRays;
    }

    public static FlagSet Capture() => new FlagSet
    {
        mesh = meshKind,
        renderParams = optRenderParams,
        opaque = optOpaque,
        unlit = optUnlit,
        exactCount = optExactCount,
        bigBatch = optBigBatch,
        noAlloc = optNoAlloc,
        micro = optMicro,
        frameBudget = optFrameBudget,
        wideCast = optWideCast,
        batchedRays = optBatchedRays,
    };

    public static void Restore(FlagSet f)
    {
        meshKind = f.mesh;
        optRenderParams = f.renderParams;
        optOpaque = f.opaque;
        optUnlit = f.unlit;
        optExactCount = f.exactCount;
        optBigBatch = f.bigBatch;
        optNoAlloc = f.noAlloc;
        optMicro = f.micro;
        optFrameBudget = f.frameBudget;
        optWideCast = f.wideCast;
        optBatchedRays = f.batchedRays;
    }

    public static FlagSet PresetFlags(Preset p)
    {
        switch (p)
        {
            case Preset.CpuOnly:
                // Pixel-identical to Baseline. Isolates the CPU-side wins.
                return new FlagSet
                {
                    mesh = MeshKind.Sphere768,
                    renderParams = true, opaque = false, unlit = false,
                    exactCount = true, bigBatch = true, noAlloc = true,
                    micro = true, frameBudget = true, wideCast = false, batchedRays = false,
                };

            case Preset.CpuAndGpu:
                // Adds the geometry + shading + overdraw wins. Indicators become faceted
                // (imperceptible at default scale) and unlit.
                return new FlagSet
                {
                    mesh = MeshKind.Ico20,
                    renderParams = true, opaque = true, unlit = true,
                    exactCount = true, bigBatch = true, noAlloc = true,
                    micro = true, frameBudget = true, wideCast = false, batchedRays = false,
                };

            case Preset.Everything:
                return new FlagSet
                {
                    mesh = MeshKind.Billboard6,
                    renderParams = true, opaque = true, unlit = true,
                    exactCount = true, bigBatch = true, noAlloc = true,
                    micro = true, frameBudget = true, wideCast = true, batchedRays = BatchedRaysAvailable,
                };

            default: // Baseline / Custom
                return new FlagSet { mesh = MeshKind.Sphere768 };
        }
    }

    /// <summary>Sets every optimization flag to a named preset. Does not touch core params.</summary>
    public static void Apply(Preset p)
    {
        if (p == Preset.Custom) return;
        Restore(PresetFlags(p));
    }

    public static string FlagsCsv() =>
        $"{meshKind},{optRenderParams},{optOpaque},{optUnlit},{optExactCount},{optBigBatch}," +
        $"{optNoAlloc},{optMicro},{optFrameBudget},{optWideCast},{optBatchedRays}";

    public const string FlagsCsvHeader =
        "mesh,optRenderParams,optOpaque,optUnlit,optExactCount,optBigBatch," +
        "optNoAlloc,optMicro,optFrameBudget,optWideCast,optBatchedRays";
}
