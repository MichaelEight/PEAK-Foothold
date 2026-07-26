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

    private const float WarmupSeconds = 3f;
    private const float SampleSeconds = 10f;
    private const float CardSeconds = 4f;

    /// <summary>Below this the location is too sparse for the numbers to mean anything.</summary>
    private const int MinUsefulBalls = 400;

    private static readonly Preset[] Presets =
    {
        Preset.Baseline, Preset.CpuOnly, Preset.CpuAndGpu, Preset.Everything,
    };

    /// <summary>
    /// Workload levels, tried in order until one produces enough indicators.
    ///
    /// Grid columns scale as (2*range/spacing + 1)^2, and the mod caches a radius of twice the
    /// detection range, so the cached column count is four times that again. The top level here
    /// is ~14.6k columns / ~59k cached - deliberately short of the point where the cache itself
    /// becomes the bottleneck and we would be measuring the harness instead of the mod.
    /// </summary>
    private static readonly (float range, float spacing)[] LoadLevels =
    {
        (10f, 0.50f),   // stock defaults - 1.7k columns
        (13f, 0.40f),   // 4.4k
        (16f, 0.35f),   // 8.6k
        (18f, 0.30f),   // 14.6k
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
            yield return WaitForSettle(4f);

            achievedBalls = PerfLabPlugin.VisibleBallCount;
            subInstruction = $"Trying range {LoadLevels[i].range:F0} / spacing {LoadLevels[i].spacing:F2}  ->  {achievedBalls} indicators";

            if (achievedBalls >= MinUsefulBalls * 3) break;   // comfortably heavy, stop here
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

        int totalSteps = Presets.Length * 2;
        int stepDone = 0;
        float perStep = WarmupSeconds + SampleSeconds;

        // ---------------------------------------------------------- phase 1: still
        Bench.phaseLabel = "still";
        bigInstruction = "PHASE 1 of 2:  STAND STILL";
        subInstruction = "Do not move. Do not touch the mouse. Starting in a moment...";
        totalRemaining = totalSteps * perStep + CardSeconds;
        yield return Hold(CardSeconds);

        foreach (var preset in Presets)
        {
            bigInstruction = "STAND STILL";
            subInstruction = $"Do not move, do not touch the mouse   ({stepDone + 1} of {totalSteps})";
            yield return RunPreset(preset, "still");
            stepDone++;
            totalRemaining = (totalSteps - stepDone) * perStep + CardSeconds;
        }

        // ---------------------------------------------------------- phase 2: turning
        Bench.phaseLabel = "turning";
        bigInstruction = "PHASE 2 of 2:  TURN SLOWLY";
        subInstruction = "Keep your feet planted. Sweep the mouse left and right, slow and steady.";
        yield return Hold(CardSeconds);

        foreach (var preset in Presets)
        {
            bigInstruction = "TURN SLOWLY - KEEP FEET PLANTED";
            subInstruction = $"Sweep the camera left and right, steadily   ({stepDone + 1} of {totalSteps})";
            yield return RunPreset(preset, "turning");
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

    private static IEnumerator RunPreset(Preset preset, string phase)
    {
        stepLabel = $"{phase} / {preset}";
        yield return Bench.RunOne(preset.ToString(), () => Tunables.Apply(preset));

        var r = Bench.lastResult;
        if (r.valid)
        {
            resultLines.Add($"{phase,-8} {preset,-11} {r.avgFps,6:F1} fps   1% low {r.low1Fps,6:F1}   {r.avgBalls} balls");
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
