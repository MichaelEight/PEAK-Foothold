using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace FootholdPerfLab;

/// <summary>
/// The guided benchmark: one keypress runs the whole experiment.
///
/// It picks a workload heavy enough to actually stress the mod, then measures every preset twice
/// - once with the camera held still (isolates GPU cost) and once with the camera turning
/// (exercises the scanner, which does almost no work when nothing moves). It tells the player what
/// to do in large text on screen and restores their settings when it finishes or is aborted.
///
/// The two phases exist because they can disagree, and that disagreement *is* the answer: if the
/// still phase separates the presets but the turning phase does not, the mod is GPU-bound and the
/// CPU-side work is not worth doing. If it is the other way round, the raycast path is the ceiling.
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

    private const float WarmupSeconds = 2f;
    private const float SampleSeconds = 8f;
    private const float CardSeconds = 4f;

    private const int MinUsefulBalls = 400;

    /// <summary>
    /// Beyond this the scan cache itself becomes the bottleneck and we would be measuring the
    /// harness rather than the mod.
    /// </summary>
    private const int MaxCachedColumns = 45000;

    /// <summary>
    /// The measurement ladder. Each rung adds to the one before it, so the difference between two
    /// consecutive rows is attributable to exactly what that rung turned on - which bundled
    /// presets cannot tell you. It also means that if the indicators vanish, the rung where they
    /// vanish names the culprit.
    /// </summary>
    private static readonly (string label, Action apply)[] Ladder =
    {
        ("1_baseline",   () => { }),
        ("2_renderParam", () => { Tunables.optRenderParams = true; }),
        ("3_batching",   () => { Tunables.optExactCount = true; Tunables.optBigBatch = true; }),
        ("4_cpu",        () => { Tunables.optNoAlloc = true; Tunables.optMicro = true; Tunables.optFrameBudget = true; }),
        ("5_mesh_ico20", () => { Tunables.meshKind = MeshKind.Ico20; }),
        ("6_opaque",     () => { Tunables.optOpaque = true; }),
        ("7_unlit",      () => { Tunables.optUnlit = true; }),
        ("8_billboard",  () => { Tunables.meshKind = MeshKind.Billboard6; Tunables.optWideCast = true; }),
    };

    /// <summary>
    /// Workload levels, densest first. The run starts at the top and steps down only if the scan
    /// cache blows past MaxCachedColumns. A previous version escalated *up* and stopped at ~1200
    /// indicators, which is nowhere near enough load to separate a 768-triangle sphere from a
    /// 6-triangle billboard - the whole GPU half of the question went unmeasured.
    /// </summary>
    private static readonly (float range, float spacing)[] LoadLevels =
    {
        (20f, 0.26f),
        (18f, 0.32f),
        (14f, 0.40f),
        (10f, 0.50f),   // stock defaults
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

    /// <summary>Clears the results banner once the player has read it.</summary>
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

        // The measurement only makes sense in Continuous - the other modes hide the indicators
        // partway through a sample.
        Tunables.mode = Mode.Continuous;
        Tunables.detectConcave = true;
        // The budget is denominated in hits processed per frame, not milliseconds, so a cheaper
        // per-hit path does the same amount of work in less time - which is exactly what the
        // turning phase is meant to expose. Too low a budget and the scanner is invisible.
        Tunables.maxPointsPerFrame = 150;
        Tunables.benchWarmupSeconds = WarmupSeconds;
        Tunables.benchSampleSeconds = SampleSeconds;

        // ---------------------------------------------------------- calibrate
        stepLabel = "calibrating";
        bigInstruction = "STAND STILL";
        subInstruction = "Face the densest rock you can see. Finding a workload...";

        int chosen = 0;
        int achievedBalls = 0;
        for (int i = 0; i < LoadLevels.Length; i++)
        {
            chosen = i;
            Tunables.Apply(Preset.Baseline);
            Tunables.detectionRange = LoadLevels[i].range;
            Tunables.gridSpacing = LoadLevels[i].spacing;

            PerfLabPlugin.Instance.ForceRescan();
            yield return WaitForSettle(6f);

            achievedBalls = PerfLabPlugin.VisibleBallCount;
            int columns = PerfLabPlugin.CachedColumnCount;
            subInstruction = $"range {LoadLevels[i].range:F0} / spacing {LoadLevels[i].spacing:F2}  ->  " +
                             $"{achievedBalls} indicators, {columns} columns";

            // Take the densest level the scan cache can carry.
            if (columns <= MaxCachedColumns) break;
            if (i == LoadLevels.Length - 1) break;
        }

        if (achievedBalls < MinUsefulBalls)
        {
            bigInstruction = "TOO SPARSE HERE";
            subInstruction = $"Only {achievedBalls} indicators even at max density. " +
                             "Move to a big rock face and press the key again.";
            finished = true;
            yield return Hold(8f);
            RestoreSettings();
            PerfLabPlugin.Instance.ForceRescan();
            running = false;
            bigInstruction = "";
            yield break;
        }

        PerfLabPlugin.Logger.LogInfo(
            $"[protocol] workload: range {Tunables.detectionRange:F0}, spacing {Tunables.gridSpacing:F2}, " +
            $"{achievedBalls} indicators (level {chosen + 1}/{LoadLevels.Length})");

        int totalSteps = Ladder.Length * 2 + 2;
        int stepDone = 0;
        float perStep = WarmupSeconds + SampleSeconds;
        totalRemaining = totalSteps * perStep + CardSeconds * 3;

        // ---------------------------------------------------------- phase 1: still
        Bench.phaseLabel = "still";
        bigInstruction = "PHASE 1 of 3:  STAND STILL";
        subInstruction = "Do not move. Do not touch the mouse. Watch for when the dots disappear.";
        yield return Hold(CardSeconds);

        foreach (var rung in Ladder)
        {
            bigInstruction = "STAND STILL";
            subInstruction = $"{rung.label}   -   do not move, do not touch the mouse   ({stepDone + 1}/{totalSteps})";
            yield return RunRung(rung, "still");
            stepDone++;
            totalRemaining = (totalSteps - stepDone) * perStep + CardSeconds * 2;
        }

        // ---------------------------------------------------------- phase 2: turning
        Bench.phaseLabel = "turning";
        bigInstruction = "PHASE 2 of 3:  TURN SLOWLY";
        subInstruction = "Keep your feet planted. Sweep the mouse left and right, slow and steady.";
        yield return Hold(CardSeconds);

        foreach (var rung in Ladder)
        {
            bigInstruction = "TURN SLOWLY - KEEP FEET PLANTED";
            subInstruction = $"{rung.label}   -   sweep the camera steadily   ({stepDone + 1}/{totalSteps})";
            yield return RunRung(rung, "turning");
            stepDone++;
            totalRemaining = (totalSteps - stepDone) * perStep + CardSeconds;
        }

        // ---------------------------------------------------------- phase 3: FadeAway hitch
        // FadeAway is the mode actually in use, and it is the only one that runs the full-rescan
        // coroutine - which is where upstream's dead budget check lives. Neither phase above can
        // see that bug, because Continuous never calls that code path.
        Bench.phaseLabel = "fade-hitch";
        bigInstruction = "PHASE 3 of 3:  STAND STILL";
        subInstruction = "Measuring the stutter when the indicator is triggered. Do not move.";
        yield return Hold(CardSeconds);

        Tunables.mode = Mode.FadeAway;
        Tunables.alphaPercent = 100f;

        foreach (bool withFix in new[] { false, true })
        {
            bigInstruction = "STAND STILL";
            subInstruction = $"trigger hitch, budget fix {(withFix ? "ON" : "OFF")}   ({stepDone + 1}/{totalSteps})";

            float nextTrigger = 0f;
            Bench.sampleTick = () =>
            {
                if (Time.unscaledTime < nextTrigger) return;
                nextTrigger = Time.unscaledTime + 2f;
                PerfLabPlugin.Instance.TriggerFullRescan();
            };

            yield return RunRung((withFix ? "9_fade_budgetfix" : "9_fade_baseline", (Action)(() =>
            {
                Tunables.Apply(Preset.Baseline);
                Tunables.optFrameBudget = withFix;
            })), "fade-hitch");

            Bench.sampleTick = null;
            stepDone++;
            totalRemaining = (totalSteps - stepDone) * perStep;
        }

        // ---------------------------------------------------------- done
        RestoreSettings();
        PerfLabPlugin.Instance.ForceRescan();

        bigInstruction = "DONE - you can move again";
        subInstruction = "Results saved to BepInEx/FootholdPerfLab/bench.csv";
        stepLabel = "";
        finished = true;
        running = false;

        var log = new StringBuilder("[protocol] results\n");
        foreach (var line in resultLines) log.Append("  ").Append(line).Append('\n');
        PerfLabPlugin.Logger.LogInfo(log.ToString());
    }

    /// <summary>
    /// Runs one rung. Rungs are cumulative, so each starts from Baseline and replays every rung up
    /// to and including this one - that way an aborted or reordered run can never leave a rung
    /// measuring flags it did not mean to enable.
    /// </summary>
    private static IEnumerator RunRung((string label, Action apply) rung, string phase)
    {
        stepLabel = $"{phase} / {rung.label}";

        bool inLadder = false;
        foreach (var r in Ladder) if (r.label == rung.label) { inLadder = true; break; }

        yield return Bench.RunOne(rung.label, () =>
        {
            Tunables.Apply(Preset.Baseline);

            if (!inLadder)
            {
                // A standalone rung (the fade-hitch pair). Replaying the ladder here would turn
                // on every flag, since no rung would ever match the label to stop at.
                rung.apply();
                return;
            }

            foreach (var r in Ladder)
            {
                r.apply();
                if (r.label == rung.label) return;
            }
        });

        var res = Bench.lastResult;
        if (res.valid)
        {
            resultLines.Add($"{phase,-10} {rung.label,-17} {res.avgFps,6:F1} fps  1% low {res.low1Fps,5:F1}  " +
                            $"worst {res.maxMs,5:F0} ms  {res.avgBalls} balls");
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
    /// Waits until the indicator count stops changing. Continuous mode restarts its scan
    /// coroutine every frame, so "is a scan running" is never stably false - the count settling
    /// is the only usable signal that the cache has finished filling.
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
