using System;
using System.Collections.Generic;
using UnityEngine;

namespace FootholdPerfLab;

public partial class PerfLabPlugin
{
    internal static bool menuVisible = false;
    internal static bool hudVisible = true;

    private static Rect menuRect = new(20, 60, 460, 720);
    private static Vector2 menuScroll;
    private static CursorLockMode savedLockState = CursorLockMode.Locked;
    private static bool savedCursorVisible = false;

    private static float lastHudBuildTime = -1f;
    private static readonly List<string> hudLines = new(16);

    private static readonly List<Preset> sweepPresets = new()
    {
        Preset.Baseline, Preset.CpuOnly, Preset.CpuAndGpu, Preset.Everything,
    };

    // ------------------------------------------------------------------ hotkeys

    private void CheckDevHotkeys()
    {
        if (Input.GetKeyDown(Tunables.menuKey)) SetMenuVisible(!menuVisible);
        if (Input.GetKeyDown(Tunables.hudKey)) hudVisible = !hudVisible;
        if (Input.GetKeyDown(Tunables.benchKey)) Bench.ToggleSingleRun();

        if (menuVisible)
        {
            // PEAK re-locks the cursor every frame, so keep overriding it while the menu is up.
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }

    private static void SetMenuVisible(bool visible)
    {
        if (visible == menuVisible) return;
        menuVisible = visible;

        if (visible)
        {
            savedLockState = Cursor.lockState;
            savedCursorVisible = Cursor.visible;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
        else
        {
            Cursor.lockState = savedLockState;
            Cursor.visible = savedCursorVisible;
        }
    }

    // ------------------------------------------------------------------ IMGUI

    private void OnGUI()
    {
        if (hudVisible) DrawHud();
        if (menuVisible) menuRect = GUILayout.Window(0x5F00D, menuRect, DrawMenuWindow, "Foothold PerfLab");
    }

    private static void DrawHud()
    {
        // Unity calls OnGUI several times per frame, so rebuild the strings on a timer rather
        // than per event - otherwise the overlay measurably taxes what it is trying to measure.
        if (Time.unscaledTime - lastHudBuildTime >= 0.2f)
        {
            lastHudBuildTime = Time.unscaledTime;
            hudLines.Clear();
            hudLines.Add($"FPS {Bench.SmoothedFps:F0}   avg {Bench.RingAvgFps:F1}   1% low {Bench.RingLow1Fps:F1}");
            hudLines.Add($"preset {Tunables.CurrentPreset()}   mesh {Tunables.meshKind} ({MeshFactory.TriangleCount(Tunables.meshKind)} tris)");
            hudLines.Add($"mode {Tunables.mode}   range {Tunables.detectionRange:F0}   spacing {Tunables.gridSpacing:F2}   ppf {Tunables.maxPointsPerFrame}");
            hudLines.Add($"balls {VisibleBallCount} (standable {StandableBallCount})   columns {CachedColumnCount}   points {CachedPointCount}");
            hudLines.Add($"raycasts last scan {RaycastsLastRender}   scan {LastScanMs:F1} ms   {(ScanSettled ? "settled" : "scanning")}");
            hudLines.Add($"alpha {alpha:F2}   opaque {(Tunables.optOpaque && alpha >= 0.999f)}   shader {(Tunables.optUnlit && unlitShaderName != "(none found)" ? unlitShaderName : materialSourceName)}");

            if (Bench.state != Bench.State.Idle)
            {
                string sweep = Bench.sweepTotal > 0 ? $" [{Bench.sweepIndex}/{Bench.sweepTotal}]" : "";
                hudLines.Add($">> BENCH {Bench.state} '{Bench.currentLabel}'{sweep}  {Bench.windowRemaining:F1}s left");
            }
            hudLines.Add(Bench.lastResultSummary);
        }

        GUI.color = Color.white;
        GUILayout.BeginArea(new Rect(8, 8, 900, 220));
        foreach (var line in hudLines) GUILayout.Label(line);
        GUILayout.EndArea();
    }

    private void DrawMenuWindow(int id)
    {
        menuScroll = GUILayout.BeginScrollView(menuScroll);

        // ---- presets ----
        GUILayout.Label($"--- Preset ---  (current: {Tunables.CurrentPreset()})");
        GUILayout.BeginHorizontal();
        foreach (Preset p in Enum.GetValues(typeof(Preset)))
        {
            if (p == Preset.Custom) continue;
            if (GUILayout.Button(p.ToString())) Tunables.Apply(p);
        }
        GUILayout.EndHorizontal();
        GUILayout.Label("Baseline = upstream 1.6.2 exactly. CpuOnly is pixel-identical to it.");

        Space();

        // ---- core params ----
        GUILayout.Label("--- Core parameters ---");
        Tunables.mode = EnumGrid("Activation mode", Tunables.mode, 4);
        // Snapped to sane steps: an unsnapped drag would change the scan signature on every
        // frame and force a full cache rebuild per pixel of mouse travel.
        Tunables.detectionRange = Snap(Slider("Detection range", Tunables.detectionRange, 5f, 50f, "F1"), 0.5f);
        Tunables.gridSpacing = Snap(Slider("Grid spacing", Tunables.gridSpacing, 0.1f, 2f, "F2"), 0.05f);
        Tunables.maxPointsPerFrame = Mathf.RoundToInt(Snap(Slider("Max points/frame (x10 internally)", Tunables.maxPointsPerFrame, 10f, 5000f, "F0"), 10f));
        Tunables.detectConcave = GUILayout.Toggle(Tunables.detectConcave, "Detect concave points");
        Tunables.scalePercent = Snap(Slider("Scale %", Tunables.scalePercent, 1f, 200f, "F0"), 5f);
        Tunables.alphaPercent = Snap(Slider("Opacity %", Tunables.alphaPercent, 1f, 100f, "F0"), 5f);
        Tunables.standableColor = EnumGrid("Standable color", Tunables.standableColor, 2);
        Tunables.nonStandableColor = EnumGrid("Non-standable color", Tunables.nonStandableColor, 2);

        Space();

        // ---- mesh ----
        GUILayout.Label($"--- Mesh ---  ({MeshFactory.TriangleCount(Tunables.meshKind)} triangles per indicator)");
        Tunables.meshKind = EnumGrid("", Tunables.meshKind, 4);

        Space();

        // ---- flags ----
        GUILayout.Label("--- Optimizations ---  (all off = upstream behaviour)");
        Tunables.optRenderParams = Flag(Tunables.optRenderParams, "RenderParams: shadows + probes off");
        Tunables.optExactCount = Flag(Tunables.optExactCount, "Exact instance count (no zero-matrix padding)");
        Tunables.optBigBatch = Flag(Tunables.optBigBatch, "1023-instance batches (was 500)");
        Tunables.optNoAlloc = Flag(Tunables.optNoAlloc, "Reuse concave-scan scratch buffers (no GC churn)");
        Tunables.optMicro = Flag(Tunables.optMicro, "Micro: no acos, cached camera/mask, no dead TRS");
        Tunables.optFrameBudget = Flag(Tunables.optFrameBudget, "Honour per-frame raycast budget (fixes full-scan hitch)");
        Tunables.optOpaque = Flag(Tunables.optOpaque, "Opaque path when fully opaque (early-Z, no overdraw)");

        GUI.enabled = unlitShader != null;
        Tunables.optUnlit = Flag(Tunables.optUnlit, $"Unlit shader  [{unlitShaderName}]");
        GUI.enabled = true;

        Tunables.optWideCast = Flag(Tunables.optWideCast, "Wide vertical cast (fewer cache misses while climbing)");

        GUI.enabled = Tunables.BatchedRaysAvailable;
        Tunables.optBatchedRays = Flag(Tunables.optBatchedRays, "Batched RaycastCommand  [phase 2 - not implemented]");
        GUI.enabled = true;

        Space();

        // ---- benchmark ----
        GUILayout.Label("--- Benchmark ---");
        Tunables.benchWarmupSeconds = Slider("Warmup seconds", Tunables.benchWarmupSeconds, 0f, 20f, "F0");
        Tunables.benchSampleSeconds = Slider("Sample seconds", Tunables.benchSampleSeconds, 1f, 60f, "F0");

        GUILayout.BeginHorizontal();
        if (GUILayout.Button(Bench.state == Bench.State.Idle ? $"Run current ({Tunables.benchKey})" : "Abort"))
        {
            Bench.ToggleSingleRun();
        }
        if (GUILayout.Button("Sweep all presets") && Bench.state == Bench.State.Idle)
        {
            SetMenuVisible(false); // the menu itself costs frames - never measure with it open
            Bench.StartSweep(new List<Preset>(sweepPresets));
        }
        GUILayout.EndHorizontal();
        GUILayout.Label("Stand still and look at a dense cliff face. Sweep runs each preset back to back.");
        GUILayout.Label(Bench.lastResultSummary);

        Space();

        // ---- accuracy ----
        GUILayout.Label("--- Accuracy ---");
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Snapshot A")) Bench.TakeSnapshotA();
        if (GUILayout.Button("Compare current to A")) Bench.CompareToSnapshotA();
        GUILayout.EndHorizontal();
        GUILayout.Label("Snapshot under Baseline, switch preset, let it settle, then compare. " +
                        "A behaviour-preserving optimization should report 0 missing / 0 extra.");
        GUILayout.Label(Bench.lastAccuracySummary);

        Space();

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Force full rescan")) ForceRescan();
        if (GUILayout.Button("Save to config")) PushTunablesIntoConfig();
        if (GUILayout.Button("Close")) SetMenuVisible(false);
        GUILayout.EndHorizontal();

        GUILayout.Label($"Keys: menu {Tunables.menuKey} | HUD {Tunables.hudKey} | bench {Tunables.benchKey} | " +
                        $"in-game {Tunables.activationKey}");

        GUILayout.EndScrollView();
        GUI.DragWindow(new Rect(0, 0, 10000, 20));
    }

    // ------------------------------------------------------------------ widgets

    private static void Space() { GUILayout.Space(8); }

    private static float Snap(float v, float step) => Mathf.Round(v / step) * step;

    private static bool Flag(bool value, string label) => GUILayout.Toggle(value, label);

    private static float Slider(string label, float value, float min, float max, string format)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label($"{label}: {value.ToString(format)}", GUILayout.Width(260));
        float result = GUILayout.HorizontalSlider(value, min, max);
        GUILayout.EndHorizontal();
        return result;
    }

    private static T EnumGrid<T>(string label, T value, int perRow) where T : struct, Enum
    {
        if (!string.IsNullOrEmpty(label)) GUILayout.Label(label);

        var values = (T[])Enum.GetValues(typeof(T));
        var names = new string[values.Length];
        int selected = 0;
        for (int i = 0; i < values.Length; i++)
        {
            names[i] = values[i].ToString();
            if (values[i].Equals(value)) selected = i;
        }

        int next = GUILayout.SelectionGrid(selected, names, perRow);
        return values[Mathf.Clamp(next, 0, values.Length - 1)];
    }
}
