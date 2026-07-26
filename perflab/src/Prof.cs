using System;
using System.Diagnostics;

namespace FootholdPerfLab;

/// <summary>
/// Measures how much CPU time the mod itself burns each frame.
///
/// Total frame rate is a blunt instrument: at moderate load the mod's cost is buried under
/// everything else the game is doing, so two configurations can differ by a factor of two in
/// their own cost and still report the same FPS. Timing only our own work exposes that
/// difference directly, and with far less variance than frame rate.
///
/// Covers the raycast scan, ball placement/eviction, and draw submission - not the GPU time
/// those draws go on to cost, which nothing on the CPU side can see.
/// </summary>
internal static class Prof
{
    private static long accumulated;

    /// <summary>Mod CPU time for the frame that just ended, in milliseconds.</summary>
    public static float LastFrameMs { get; private set; }

    public static int drawCallsThisFrame;
    public static int lastFrameDrawCalls;

    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    /// <summary>Rolls the accumulators over. Call once per frame, after the values are read.</summary>
    public static void EndFrame()
    {
        LastFrameMs = (float)(accumulated * TicksToMs);
        accumulated = 0;
        lastFrameDrawCalls = drawCallsThisFrame;
        drawCallsThisFrame = 0;
    }

    public static Scope Measure() => new Scope(Stopwatch.GetTimestamp());

    /// <summary>
    /// A struct so `using (Prof.Measure())` in the scan hot path costs no allocation - this runs
    /// thousands of times per frame and must not itself create garbage.
    /// </summary>
    public readonly struct Scope : IDisposable
    {
        private readonly long start;
        public Scope(long start) { this.start = start; }
        public void Dispose() { accumulated += Stopwatch.GetTimestamp() - start; }
    }
}
