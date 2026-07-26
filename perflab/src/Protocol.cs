using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace FootholdPerfLab;

/// <summary>
/// The guided benchmark: one keypress runs the whole experiment.
///
/// Three things it deliberately does differently from a naive sweep:
///
/// 1. It measures across a range of workloads, not one. A single density tells you nothing about
///    scaling - and if that density is too light, every configuration reports the same number and
///    looks like a null result rather than an unmeasured one.
/// 2. It drives the scan centre itself on a fixed synthetic path rather than asking the player to
///    move. A human "turning slowly" produces a different amount of movement every sample, and on
///    a slope produces unintended sliding, so the load is not the same load twice.
/// 3. It times the mod's own CPU work, not just frame rate. At moderate load the mod's cost is
///    buried under the rest of the game, so two configurations can differ by 2x in their own cost
///    and still report identical FPS.
/// </summary>
internal static class Protocol
{
    public static bool running = false;
    public static string bigInstruction = "";
    public static string subInstruction = "";
    public static string stepLabel = "";
    public static float stepRemaining = 0f;
    public static float totalRemaining = 0f;
    public static readonly List<string> resultLines = new();
    public static bool finished = false;

    private const float WarmupSeconds = 1.5f;
    private const float SampleSeconds = 5f;
    private const float CardSeconds = 3.5f;

    private const int MaxCachedColumns = 45000;

    // ------------------------------------------------------------------ synthetic motion

    private static bool motionActive = false;

    /// <summary>
    /// Offset applied to the scan centre while a motion phase is running. A slow horizontal orbit
    /// plus a vertical bob: the orbit forces the incremental rescan to keep finding newly in-range
    /// columns, and the bob invalidates the vertical cache, which is what the wide-cast option
    /// targets. Radius is kept small relative to detection range so the scanned area still overlaps
    /// the camera frustum and the indicators stay on screen.
    /// </summary>
    public static Vector3 SyntheticOffset(float range)
    {
        if (!motionActive) return Vector3.zero;

        float t = Time.unscaledTime;
        float r = range * 0.20f;
        float horizontal = t * (2f * Mathf.PI / 8f);   // one orbit per 8s
        float vertical = t * (2f * Mathf.PI / 6f);     // one bob per 6s

        return new Vector3(
            Mathf.Cos(horizontal) * r,
            Mathf.Sin(vertical) * range * 0.20f,
            Mathf.Sin(horizontal) * r);
    }

    // ------------------------------------------------------------------ what gets measured

    /// <summary>
    /// Cumulative ladder. Consecutive rungs differ by exactly one change, so the delta between two
    /// rows is attributable to that change - which bundled presets can never tell you. It also
    /// localizes a rendering failure: the rung where the indicators vanish names the cause.
    /// </summary>
    private static readonly (string label, Action apply)[] Ladder =
    {
        ("1_baseline",    () => { }),
        ("2_renderParam", () => { Tunables.optRenderParams = true; }),
        ("3_batching",    () => { Tunables.optExactCount = true; Tunables.optBigBatch = true; }),
        ("4_cpu",         () => { Tunables.optNoAlloc = true; Tunables.optMicro = true; Tunables.optFrameBudget = true; }),
        ("5_mesh_ico20",  () => { Tunables.meshKind = MeshKind.Ico20; }),
        ("6_opaque",      () => { Tunables.optOpaque = true; }),
        ("7_unlit",       () => { Tunables.optUnlit = true; }),
        ("8_billboard",   () => { Tunables.meshKind = MeshKind.Billboard6; Tunables.optWideCast = true; }),
    };

    /// <summary>
    /// The three configurations tracked across the density curve. `full` deliberately stops short
    /// of the unlit shader: a runtime-found URP/Unlit may have had its GPU-instancing variant
    /// stripped at build time, which renders nothing without erroring, and one suspect option
    /// must not be allowed to poison the whole curve. Unlit is isolated on the ladder instead.
    /// </summary>
    private static readonly (string label, int throughRung)[] CurveConfigs =
    {
        ("base", 0),   // rung 1 only
        ("cpu",  3),   // through 4_cpu - pixel-identical to base
        ("full", 5),   // through 6_opaque - adds mesh and blending, no shader swap
    };

    /// <summary>Densest first; the run steps down only if the scan cache would blow past its cap.</summary>
    private static readonly (string name, float range, float spacing)[] Densities =
    {
        ("low",  10f, 0.50f),
        ("med",  15f, 0.35f),
        ("high", 20f, 0.26f),
    };

    private struct SavedSettings
    {
        public Mode mode;
        public float range, spacing, scalePct, alphaPct;
        public int maxPpf;
        public bool concave;
        public Tunables.FlagSet flags;
        public bool hud;
    }

    private static SavedSettings saved;
    private static bool settingsSaved = false;

    // ------------------------------------------------------------------ control

    public static void Toggle()
    {
        if (running) { Abort("aborted by keypress"); return; }
        PerfLabPlugin.Instance.StartBench(Run());
    }

    public static void Dismiss()
    {
        finished = false;
        bigInstruction = "";
        subInstruction = "";
        resultLines.Clear();
    }

    public static void Abort(string why)
    {
        PerfLabPlugin.Instance.StopBenchCoroutines();
        Bench.state = Bench.State.Idle;
        Bench.sampleTick = null;
        Bench.settleBeforeWarmup = false;
        motionActive = false;
        RestoreSettings();
        running = false;
        finished = false;
        bigInstruction = "";
        subInstruction = "";
        PerfLabPlugin.Logger.LogWarning("[protocol] " + why);
    }

    private static void SaveSettings()
    {
        saved = new SavedSettings
        {
            mode = Tunables.mode,
            range = Tunables.detectionRange,
            spacing = Tunables.gridSpacing,
            scalePct = Tunables.scalePercent,
            alphaPct = Tunables.alphaPercent,
            maxPpf = Tunables.maxPointsPerFrame,
            concave = Tunables.detectConcave,
            flags = Tunables.Capture(),
            hud = PerfLabPlugin.hudVisible,
        };
        settingsSaved = true;
    }

    private static void RestoreSettings()
    {
        if (!settingsSaved) return;
        settingsSaved = false;

        Tunables.mode = saved.mode;
        Tunables.detectionRange = saved.range;
        Tunables.gridSpacing = saved.spacing;
        Tunables.scalePercent = saved.scalePct;
        Tunables.alphaPercent = saved.alphaPct;
        Tunables.maxPointsPerFrame = saved.maxPpf;
        Tunables.detectConcave = saved.concave;
        Tunables.Restore(saved.flags);
        PerfLabPlugin.hudVisible = saved.hud;
    }

    // ------------------------------------------------------------------ the run

    private static IEnumerator Run()
    {
        running = true;
        finished = false;
        resultLines.Clear();
        SaveSettings();

        PerfLabPlugin.SetMenuVisibleExternal(false);
        Bench.runId = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        Tunables.mode = Mode.Continuous;
        Tunables.detectConcave = true;
        Tunables.maxPointsPerFrame = 150;
        Tunables.benchWarmupSeconds = WarmupSeconds;
        Tunables.benchSampleSeconds = SampleSeconds;
        Bench.settleBeforeWarmup = true;

        bigInstruction = "STAND STILL";
        subInstruction = "Face the densest rock you can see. Do not move for the whole run.";

        // Which densities are actually usable here - a very dense level in a huge open cave can
        // blow the scan cache, at which point we would be measuring the harness.
        var usable = new List<(string name, float range, float spacing, int balls)>();
        for (int i = 0; i < Densities.Length; i++)
        {
            Tunables.Apply(Preset.Baseline);
            Tunables.detectionRange = Densities[i].range;
            Tunables.gridSpacing = Densities[i].spacing;
            PerfLabPlugin.Instance.ForceRescan();
            yield return WaitForSettle(6f);

            int balls = PerfLabPlugin.VisibleBallCount;
            int columns = PerfLabPlugin.CachedColumnCount;
            subInstruction = $"probing {Densities[i].name}: {balls} indicators, {columns} columns";

            if (columns <= MaxCachedColumns) usable.Add((Densities[i].name, Densities[i].range, Densities[i].spacing, balls));
            else PerfLabPlugin.Logger.LogWarning($"[protocol] skipping density {Densities[i].name}: {columns} columns exceeds cap");
        }

        if (usable.Count == 0 || usable[usable.Count - 1].balls < 300)
        {
            bigInstruction = "TOO SPARSE HERE";
            subInstruction = "Not enough indicators to measure. Move to a big rock face and press the key again.";
            finished = true;
            yield return Hold(8f);
            RestoreSettings();
            PerfLabPlugin.Instance.ForceRescan();
            running = false;
            bigInstruction = "";
            yield break;
        }

        var heaviest = usable[usable.Count - 1];
        PerfLabPlugin.Logger.LogInfo(
            $"[protocol] densities: {string.Join(", ", usable.ConvertAll(u => $"{u.name}={u.balls} balls"))}");

        int totalSteps = usable.Count * CurveConfigs.Length * 2 + Ladder.Length + 2;
        int stepDone = 0;
        float perStep = WarmupSeconds + SampleSeconds;
        totalRemaining = totalSteps * perStep + CardSeconds * 4;

        // ---------------------------------------------------------- phase 1+2: density curve
        foreach (bool moving in new[] { false, true })
        {
            motionActive = moving;
            Bench.phaseLabel = moving ? "curve-moving" : "curve-static";

            bigInstruction = "STAND STILL";
            subInstruction = moving
                ? "PHASE 2: the mod now moves the scan area by itself. Still do not move."
                : "PHASE 1: measuring at three densities. Do not move, do not touch the mouse.";
            yield return Hold(CardSeconds);

            foreach (var density in usable)
            {
                foreach (var config in CurveConfigs)
                {
                    string label = $"{density.name}_{config.label}";
                    subInstruction = $"{label}   ({stepDone + 1}/{totalSteps})   -   stay still";

                    yield return RunConfig(label, Bench.phaseLabel, density.range, density.spacing,
                                           () => ApplyThroughRung(config.throughRung));
                    stepDone++;
                    totalRemaining = (totalSteps - stepDone) * perStep + CardSeconds * 2;
                }
            }
        }

        // ---------------------------------------------------------- phase 3: per-flag ladder
        motionActive = true;
        Bench.phaseLabel = "ladder";
        bigInstruction = "STAND STILL";
        subInstruction = "PHASE 3: one option at a time. WATCH FOR WHEN THE DOTS DISAPPEAR.";
        yield return Hold(CardSeconds);

        for (int i = 0; i < Ladder.Length; i++)
        {
            int rung = i;
            subInstruction = $"{Ladder[i].label}   ({stepDone + 1}/{totalSteps})   -   watch the dots!";
            yield return RunConfig(Ladder[i].label, "ladder", heaviest.range, heaviest.spacing,
                                   () => ApplyThroughRung(rung));
            stepDone++;
            totalRemaining = (totalSteps - stepDone) * perStep + CardSeconds;
        }

        // ---------------------------------------------------------- phase 4: FadeAway hitch
        // FadeAway is the mode actually played in, and it is the only one that runs the full-rescan
        // coroutine - where upstream's dead budget check lives. Neither phase above can see that
        // bug, because Continuous never calls that code path.
        motionActive = false;
        Bench.phaseLabel = "fade-hitch";
        bigInstruction = "STAND STILL";
        subInstruction = "PHASE 4: measuring the stutter when the indicator triggers.";
        yield return Hold(CardSeconds);

        Tunables.mode = Mode.FadeAway;
        Tunables.alphaPercent = 100f;

        foreach (bool withFix in new[] { false, true })
        {
            string label = withFix ? "fade_budgetFIX" : "fade_baseline";
            subInstruction = $"{label}   ({stepDone + 1}/{totalSteps})   -   watch the 'worst ms' number";

            float nextTrigger = 0f;
            Bench.sampleTick = () =>
            {
                if (Time.unscaledTime < nextTrigger) return;
                nextTrigger = Time.unscaledTime + 1.5f;
                PerfLabPlugin.Instance.TriggerFullRescan();
            };

            bool fix = withFix;
            yield return RunConfig(label, "fade-hitch", heaviest.range, heaviest.spacing, () =>
            {
                Tunables.Apply(Preset.Baseline);
                Tunables.optFrameBudget = fix;
            });

            Bench.sampleTick = null;
            stepDone++;
            totalRemaining = (totalSteps - stepDone) * perStep;
        }

        // ---------------------------------------------------------- done
        motionActive = false;
        Bench.settleBeforeWarmup = false;
        RestoreSettings();
        PerfLabPlugin.Instance.ForceRescan();

        bigInstruction = "DONE - you can move again";
        subInstruction = "Full results in BepInEx/FootholdPerfLab/bench.csv   (Escape to dismiss)";
        stepLabel = "";
        finished = true;
        running = false;

        var log = new StringBuilder("[protocol] results\n");
        foreach (var line in resultLines) log.Append("  ").Append(line).Append('\n');
        PerfLabPlugin.Logger.LogInfo(log.ToString());
    }

    /// <summary>Applies Baseline plus every ladder rung up to and including <paramref name="through"/>.</summary>
    private static void ApplyThroughRung(int through)
    {
        Tunables.Apply(Preset.Baseline);
        for (int i = 0; i <= through && i < Ladder.Length; i++) Ladder[i].apply();
    }

    private static IEnumerator RunConfig(string label, string phase, float range, float spacing, Action apply)
    {
        stepLabel = $"{phase} / {label}";

        yield return Bench.RunOne(label, () =>
        {
            apply();
            // After the flags, since detection range and spacing are not part of a preset.
            Tunables.detectionRange = range;
            Tunables.gridSpacing = spacing;
        });

        var res = Bench.lastResult;
        if (res.valid)
        {
            resultLines.Add(
                $"{phase,-13}{label,-16}{res.avgFps,6:F1}fps  mod{res.modCpuMs,6:F2}ms  " +
                $"worst{res.maxMs,5:F0}ms  {res.avgBalls,6} balls");
        }
    }

    // ------------------------------------------------------------------ helpers

    private static IEnumerator Hold(float seconds)
    {
        stepRemaining = seconds;
        while (stepRemaining > 0f)
        {
            stepRemaining -= Time.unscaledDeltaTime;
            yield return null;
        }
        stepRemaining = 0f;
    }

    /// <summary>
    /// Waits until the indicator count stops changing. Continuous mode restarts its scan coroutine
    /// every frame, so "is a scan running" is never stably false - the count settling is the only
    /// usable signal that the cache has finished filling.
    /// </summary>
    private static IEnumerator WaitForSettle(float timeout)
    {
        float elapsed = 0f;
        int stableSamples = 0;
        int previous = -1;

        while (elapsed < timeout)
        {
            float wait = 0.25f;
            while (wait > 0f)
            {
                wait -= Time.unscaledDeltaTime;
                elapsed += Time.unscaledDeltaTime;
                yield return null;
            }

            int now = PerfLabPlugin.VisibleBallCount;
            if (previous >= 0 && Mathf.Abs(now - previous) <= Mathf.Max(5, previous / 50))
            {
                if (++stableSamples >= 3) yield break;
            }
            else
            {
                stableSamples = 0;
            }
            previous = now;
        }
    }
}
