using BepInEx;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace FootholdPerfLab;

/// <summary>
/// Frame-time capture and CSV reporting.
///
/// A measurement is only meaningful if the thing being measured is in steady state, so every
/// capture is warmup-then-sample: the preset is applied, the scan cache is dropped and rebuilt,
/// the warmup window is discarded, and only then are frame times recorded. The sweep runner does
/// that for a list of presets back to back so an A/B is taken from the same viewpoint under the
/// same conditions rather than from two separate sessions.
/// </summary>
internal static class Bench
{
    public enum State { Idle, Warmup, Sampling }

    public struct Result
    {
        public bool valid;
        public float avgFps, low1Fps, avgMs, maxMs, modCpuMs;
        public int avgBalls;
    }

    /// <summary>Stats from the most recent completed capture, for the guided protocol to report.</summary>
    public static Result lastResult;

    /// <summary>Groups the rows of one guided run together in the CSV.</summary>
    public static string runId = "";
    public static string phaseLabel = "";

    /// <summary>Optional per-frame hook while sampling, so a phase can drive the thing it measures.</summary>
    public static Action sampleTick;

    /// <summary>
    /// Wait for the indicator count to stop changing before the warmup window, instead of relying
    /// on a fixed warmup. At high density a fixed 1.5s left the cache still filling during the
    /// sample, so rows meant to be compared ended up with very different indicator counts - the
    /// comparison was between different amounts of work, not between configurations.
    /// </summary>
    public static bool settleBeforeWarmup = false;

    public static State state = State.Idle;
    public static string currentLabel = "";
    public static float windowRemaining = 0f;
    public static int sweepIndex = 0;
    public static int sweepTotal = 0;
    public static string lastResultSummary = "(no runs yet)";
    public static string lastAccuracySummary = "(no comparison yet)";

    // ---- rolling window for the live HUD ----
    private const int RingSize = 512;
    private static readonly float[] ring = new float[RingSize];
    private static int ringCount = 0;
    private static int ringHead = 0;

    private static float smoothedMs = 16.6f;

    // ---- active capture ----
    private static readonly List<float> captured = new(20000);
    private static long captureStartMemory;
    private static int captureStartGcCount;
    private static Vector3 captureStartPos;
    private static readonly List<int> ballSamples = new(20000);
    private static readonly List<float> modMsSamples = new(20000);
    private static int captureStartRaycasts;
    private static int captureDrawCalls;

    private static string csvPath;

    public static float SmoothedFps => smoothedMs > 0.0001f ? 1000f / smoothedMs : 0f;

    public static float RingAvgFps
    {
        get
        {
            if (ringCount == 0) return 0f;
            float sum = 0f;
            for (int i = 0; i < ringCount; i++) sum += ring[i];
            float avg = sum / ringCount;
            return avg > 0.0001f ? 1000f / avg : 0f;
        }
    }

    public static float RingLow1Fps => PercentileFps(ring, ringCount, 0.99f);

    // ------------------------------------------------------------------ per-frame

    public static void SampleFrame()
    {
        float ms = Time.unscaledDeltaTime * 1000f;
        if (ms <= 0f || ms > 5000f) return; // ignore load-spike outliers and paused frames

        smoothedMs = Mathf.Lerp(smoothedMs, ms, 0.1f);

        ring[ringHead] = ms;
        ringHead = (ringHead + 1) % RingSize;
        if (ringCount < RingSize) ringCount++;

        if (state == State.Sampling)
        {
            captured.Add(ms);
            ballSamples.Add(PerfLabPlugin.VisibleBallCount);
            modMsSamples.Add(Prof.LastFrameMs);
            captureDrawCalls += Prof.lastFrameDrawCalls;
            sampleTick?.Invoke();
        }
    }

    // ------------------------------------------------------------------ single capture

    public static void ToggleSingleRun()
    {
        if (state != State.Idle)
        {
            Abort();
            return;
        }
        PerfLabPlugin.Instance.StartBench(RunOne(Tunables.CurrentPreset().ToString(), applyPreset: null));
    }

    public static void Abort()
    {
        PerfLabPlugin.Instance.StopBenchCoroutines();
        state = State.Idle;
        currentLabel = "";
        sweepIndex = sweepTotal = 0;
        lastResultSummary = "aborted";
    }

    public static void StartSweep(List<Preset> presets)
    {
        if (state != State.Idle) return;
        PerfLabPlugin.Instance.StartBench(SweepRoutine(presets));
    }

    private static IEnumerator SweepRoutine(List<Preset> presets)
    {
        sweepTotal = presets.Count;
        for (int i = 0; i < presets.Count; i++)
        {
            sweepIndex = i + 1;
            Preset p = presets[i];
            yield return RunOne(p.ToString(), () => Tunables.Apply(p));
        }
        sweepIndex = sweepTotal = 0;
    }

    public static IEnumerator RunOne(string label, Action applyPreset)
    {
        currentLabel = label;
        lastResult = default;

        applyPreset?.Invoke();

        // Rebuild from scratch so neither preset inherits the other's warm cache.
        PerfLabPlugin.Instance.ForceRescan();

        state = State.Warmup;
        if (settleBeforeWarmup) yield return WaitForBallCountToSettle(10f);

        windowRemaining = Tunables.benchWarmupSeconds;
        while (windowRemaining > 0f)
        {
            windowRemaining -= Time.unscaledDeltaTime;
            yield return null;
        }

        captured.Clear();
        ballSamples.Clear();
        modMsSamples.Clear();
        captureDrawCalls = 0;
        captureStartRaycasts = PerfLabPlugin.TotalRaycastsEver;
        captureStartMemory = GC.GetTotalMemory(false);
        captureStartGcCount = GC.CollectionCount(0);
        captureStartPos = PerfLabPlugin.FocalPoint;

        state = State.Sampling;
        windowRemaining = Tunables.benchSampleSeconds;
        while (windowRemaining > 0f)
        {
            windowRemaining -= Time.unscaledDeltaTime;
            yield return null;
        }

        state = State.Idle;
        WriteRow(label);
        currentLabel = "";
    }

    /// <summary>
    /// Polls the indicator count until it stops moving. Continuous mode restarts its scan
    /// coroutine every frame, so "a scan is running" is never stably false - the count levelling
    /// off is the only usable signal that the cache has finished filling.
    /// </summary>
    private static IEnumerator WaitForBallCountToSettle(float timeout)
    {
        float elapsed = 0f;
        int stable = 0;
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
            if (previous >= 0 && Mathf.Abs(now - previous) <= Mathf.Max(10, previous / 20))
            {
                if (++stable >= 3) yield break;
            }
            else stable = 0;
            previous = now;
        }
    }

    // ------------------------------------------------------------------ reporting

    private static void WriteRow(string label)
    {
        if (captured.Count == 0)
        {
            lastResultSummary = "no frames captured";
            return;
        }

        var arr = captured.ToArray();
        Array.Sort(arr);

        float sum = 0f;
        for (int i = 0; i < arr.Length; i++) sum += arr[i];
        float avgMs = sum / arr.Length;
        float avgFps = 1000f / avgMs;
        float low1 = PercentileFps(arr, arr.Length, 0.99f);
        float low01 = PercentileFps(arr, arr.Length, 0.999f);
        float maxMs = arr[arr.Length - 1];
        float medianMs = arr[arr.Length / 2];

        int avgBalls = 0, maxBalls = 0;
        for (int i = 0; i < ballSamples.Count; i++)
        {
            avgBalls += ballSamples[i];
            if (ballSamples[i] > maxBalls) maxBalls = ballSamples[i];
        }
        if (ballSamples.Count > 0) avgBalls /= ballSamples.Count;

        float modMsAvg = 0f, modMsMax = 0f;
        for (int i = 0; i < modMsSamples.Count; i++)
        {
            modMsAvg += modMsSamples[i];
            if (modMsSamples[i] > modMsMax) modMsMax = modMsSamples[i];
        }
        if (modMsSamples.Count > 0) modMsAvg /= modMsSamples.Count;

        int raycastsDuringSample = PerfLabPlugin.TotalRaycastsEver - captureStartRaycasts;
        float raycastsPerSec = raycastsDuringSample / Mathf.Max(0.001f, Tunables.benchSampleSeconds);
        float drawCallsPerFrame = captureDrawCalls / (float)Mathf.Max(1, arr.Length);
        long trisPerFrame = (long)avgBalls * MeshFactory.TriangleCount(Tunables.meshKind);

        float allocMb = (GC.GetTotalMemory(false) - captureStartMemory) / (1024f * 1024f);
        int gcRuns = GC.CollectionCount(0) - captureStartGcCount;
        float moved = Vector3.Distance(captureStartPos, PerfLabPlugin.FocalPoint);

        lastResult = new Result { valid = true, avgFps = avgFps, low1Fps = low1, avgMs = avgMs, maxMs = maxMs, modCpuMs = modMsAvg, avgBalls = avgBalls };

        lastResultSummary =
            $"{label}: {avgFps:F1} fps avg | 1% low {low1:F1} | mod cpu {modMsAvg:F2} ms | " +
            $"max {maxMs:F1} ms | {avgBalls} balls | {raycastsPerSec:F0} rays/s | {gcRuns} gc | moved {moved:F1} m";

        PerfLabPlugin.Logger.LogInfo("[bench] " + lastResultSummary);
        if (moved > 1.0f)
        {
            PerfLabPlugin.Logger.LogWarning(
                $"[bench] moved {moved:F1} m during the sample - results are not comparable to a stationary run.");
        }

        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", inv)).Append(',');
        sb.Append(Csv(runId)).Append(',');
        sb.Append(Csv(phaseLabel)).Append(',');
        sb.Append(Csv(label)).Append(',');
        sb.Append(Csv(PerfLabPlugin.CurrentSceneName)).Append(',');
        sb.Append(Csv(PerfLabPlugin.FocalPoint.ToString("F1"))).Append(',');
        sb.Append(moved.ToString("F2", inv)).Append(',');
        sb.Append(Tunables.mode).Append(',');
        sb.Append(Tunables.detectionRange.ToString(inv)).Append(',');
        sb.Append(Tunables.gridSpacing.ToString(inv)).Append(',');
        sb.Append(Tunables.maxPointsPerFrame).Append(',');
        sb.Append(Tunables.detectConcave).Append(',');
        sb.Append(Tunables.scalePercent.ToString(inv)).Append(',');
        sb.Append(Tunables.alphaPercent.ToString(inv)).Append(',');
        sb.Append(Tunables.FlagsCsv()).Append(',');
        sb.Append(MeshFactory.TriangleCount(Tunables.meshKind)).Append(',');
        sb.Append(Tunables.benchSampleSeconds.ToString(inv)).Append(',');
        sb.Append(arr.Length).Append(',');
        sb.Append(avgFps.ToString("F2", inv)).Append(',');
        sb.Append(low1.ToString("F2", inv)).Append(',');
        sb.Append(low01.ToString("F2", inv)).Append(',');
        sb.Append(avgMs.ToString("F3", inv)).Append(',');
        sb.Append(medianMs.ToString("F3", inv)).Append(',');
        sb.Append(maxMs.ToString("F3", inv)).Append(',');
        sb.Append(avgBalls).Append(',');
        sb.Append(maxBalls).Append(',');
        sb.Append(PerfLabPlugin.CachedColumnCount).Append(',');
        sb.Append(PerfLabPlugin.RaycastsLastRender).Append(',');
        sb.Append(PerfLabPlugin.LastScanMs.ToString("F2", inv)).Append(',');
        sb.Append(allocMb.ToString("F2", inv)).Append(',');
        sb.Append(gcRuns).Append(',');
        sb.Append(modMsAvg.ToString("F4", inv)).Append(',');
        sb.Append(modMsMax.ToString("F4", inv)).Append(',');
        sb.Append(raycastsPerSec.ToString("F0", inv)).Append(',');
        sb.Append(drawCallsPerFrame.ToString("F2", inv)).Append(',');
        sb.Append(trisPerFrame);

        AppendCsv(sb.ToString());
    }

    private const string CsvHeader =
        "timestamp,runId,phase,label,scene,position,movedMeters,mode,range,spacing,maxPointsPerFrame,detectConcave," +
        "scalePercent,alphaPercent," + Tunables.FlagsCsvHeader + ",meshTris,sampleSeconds,frames," +
        "avgFps,low1Fps,low01Fps,avgMs,medianMs,maxMs,avgBalls,maxBalls,cachedColumns," +
        "raycastsLastScan,lastScanMs,netAllocMB,gen0Collections," +
        "modCpuMsAvg,modCpuMsMax,raycastsPerSec,drawCallsPerFrame,trianglesPerFrame";

    private static void AppendCsv(string row)
    {
        try
        {
            if (csvPath == null)
            {
                string dir = Path.Combine(Paths.BepInExRootPath, "FootholdPerfLab");
                Directory.CreateDirectory(dir);
                csvPath = Path.Combine(dir, "bench.csv");

                // If the column layout changed since the file was created, rows written now would
                // silently mis-align with the old header. Retire the old file instead.
                if (File.Exists(csvPath))
                {
                    string existing = File.ReadLines(csvPath).FirstOrDefault();
                    if (existing != CsvHeader)
                    {
                        string retired = Path.Combine(dir, "bench-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv");
                        File.Move(csvPath, retired);
                        PerfLabPlugin.Logger.LogWarning($"[bench] CSV columns changed; previous results moved to {Path.GetFileName(retired)}");
                    }
                }
                if (!File.Exists(csvPath)) File.WriteAllText(csvPath, CsvHeader + Environment.NewLine);
            }
            File.AppendAllText(csvPath, row + Environment.NewLine);
            PerfLabPlugin.Logger.LogInfo("[bench] appended to " + csvPath);
        }
        catch (Exception e)
        {
            PerfLabPlugin.Logger.LogError("[bench] could not write CSV: " + e.Message);
        }
    }

    private static string Csv(string s) =>
        s != null && (s.Contains(",") || s.Contains("\"")) ? "\"" + s.Replace("\"", "\"\"") + "\"" : s ?? "";

    /// <summary>
    /// Frame rate at a frame-time percentile - the "1% low" convention: the 99th percentile
    /// frame time expressed as fps, i.e. how bad the worst 1% of frames feel.
    /// </summary>
    private static float PercentileFps(float[] data, int count, float percentile)
    {
        if (count == 0) return 0f;
        var copy = new float[count];
        Array.Copy(data, copy, count);
        Array.Sort(copy);
        int idx = Mathf.Clamp(Mathf.RoundToInt(percentile * (count - 1)), 0, count - 1);
        float ms = copy[idx];
        return ms > 0.0001f ? 1000f / ms : 0f;
    }

    // ------------------------------------------------------------------ accuracy

    private static Dictionary<(int, int, int), bool> snapshotA;
    private static string snapshotALabel = "";

    public static void TakeSnapshotA()
    {
        snapshotA = new Dictionary<(int, int, int), bool>(8192);
        PerfLabPlugin.SnapshotPoints(snapshotA);
        snapshotALabel = Tunables.CurrentPreset() + "/" + Tunables.meshKind;
        lastAccuracySummary = $"snapshot A taken: {snapshotA.Count} points ({snapshotALabel})";
        PerfLabPlugin.Logger.LogInfo("[accuracy] " + lastAccuracySummary);
    }

    /// <summary>
    /// Diffs the current point cloud against snapshot A. Positions are already quantized to a
    /// tenth of a metre by the scanner, so an optimization that preserves behaviour should
    /// produce a byte-identical set - any missing or extra point is a real accuracy regression.
    /// </summary>
    public static void CompareToSnapshotA()
    {
        if (snapshotA == null)
        {
            lastAccuracySummary = "take snapshot A first";
            return;
        }

        var b = new Dictionary<(int, int, int), bool>(8192);
        PerfLabPlugin.SnapshotPoints(b);

        int missing = 0, extra = 0, flipped = 0;
        foreach (var kv in snapshotA)
        {
            if (!b.TryGetValue(kv.Key, out bool standable)) missing++;
            else if (standable != kv.Value) flipped++;
        }
        foreach (var kv in b)
        {
            if (!snapshotA.ContainsKey(kv.Key)) extra++;
        }

        string labelB = Tunables.CurrentPreset() + "/" + Tunables.meshKind;
        lastAccuracySummary =
            $"A({snapshotALabel})={snapshotA.Count} vs B({labelB})={b.Count} | " +
            $"missing {missing}, extra {extra}, standability flipped {flipped}";
        PerfLabPlugin.Logger.LogInfo("[accuracy] " + lastAccuracySummary);

        try
        {
            string dir = Path.Combine(Paths.BepInExRootPath, "FootholdPerfLab");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "accuracy.csv");
            if (!File.Exists(path))
            {
                File.WriteAllText(path,
                    "timestamp,labelA,countA,labelB,countB,missing,extra,flipped,scene,position" + Environment.NewLine);
            }
            File.AppendAllText(path,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss},{snapshotALabel},{snapshotA.Count},{labelB},{b.Count}," +
                $"{missing},{extra},{flipped},{PerfLabPlugin.CurrentSceneName}," +
                $"{Csv(PerfLabPlugin.FocalPoint.ToString("F1"))}" + Environment.NewLine);
        }
        catch (Exception e)
        {
            PerfLabPlugin.Logger.LogError("[accuracy] could not write CSV: " + e.Message);
        }
    }
}
