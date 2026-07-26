using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace FootholdPerfLab;

/// <summary>
/// A side-by-side instrumented fork of Foothold 1.6.2 (upstream's `vibes` branch).
///
/// It carries the original scanning and rendering code intact, plus every candidate
/// optimization behind an individually toggleable flag, an in-game menu to flip those flags
/// and retune the core parameters without a restart, and a benchmark harness that writes
/// FPS/accuracy measurements to CSV. With every flag off it is meant to behave exactly like
/// upstream, so "Baseline" really is the thing being measured against.
///
/// It deliberately uses its own plugin GUID, config file and plugin folder, so it can be
/// installed alongside the original mod without either one clobbering the other.
/// </summary>
[BepInPlugin(ModInfo.Guid, ModInfo.Name, ModInfo.Version)]
public partial class PerfLabPlugin : BaseUnityPlugin
{
    internal static new ManualLogSource Logger;
    internal static PerfLabPlugin Instance;

    internal static Scene currentScene;
    internal static Camera mainCamera;
    internal static Vector3 focalReferencePoint;
    internal static FastFrustum cameraFrustum;
    internal static bool activated = false;

    static Vector3 scale = new(0.2f, 0.2f, 0.2f);

    /// <summary>
    /// Rotation applied to every indicator. Identity for solid meshes; recomputed to face the
    /// camera each frame in billboard mode.
    /// </summary>
    static Quaternion ballRotation = Quaternion.identity;

    // ---- instancing batches ----
    static readonly List<Matrix4x4[]> standableMatrices = new();
    static readonly List<PositionKey[]> linkedStandableMatrices = new();
    static readonly List<Matrix4x4[]> nonStandableMatrices = new();
    static readonly List<PositionKey[]> linkedNonStandableMatrices = new();
    static (int, int) nextFreeStandableMatrixIndex = (0, 0);
    static (int, int) nextFreeNonStandableMatrixIndex = (0, 0);

    /// <summary>Instances per batch array. 500 upstream; 1023 under OPT[bigBatch].</summary>
    static int batchSize = 500;

    // ---- scan state ----
    private static readonly Dictionary<(int, int), PositionYList> positionCache = new();
    private static readonly Dictionary<Collider, CollisionModifier> _collisionModifierCache = new();
    private static readonly RaycastHit[] _terrainHitBuffer = new RaycastHit[1000];

    private static float lastScanTime = 0;
    private static float lastAlphaChangeTime = 0;

    private static SafeXZ nearestGridToCamera;

    private static float freq;
    private static int safeFreq;
    private static float range;
    private static int safeRange;
    private static int maximumRaysPerFrame;
    private static bool detectConcave;

    private static float scalePercent = 1f;

    private static bool isVisualizationRunning = false;
    private static bool hasFocalPoint = false;

    static Color standable;
    static Color nonStandable;
    static int totalCalls = 0;

    // ---- BepInEx config (seeds Tunables at boot; written back on demand) ----
    private ConfigEntry<KeyCode> cfgActivationKey;
    private ConfigEntry<Mode> cfgMode;
    private ConfigEntry<StandableColor> cfgStandableColor;
    private ConfigEntry<NonStandableColor> cfgNonStandableColor;
    private ConfigEntry<float> cfgScalePercent;
    private ConfigEntry<float> cfgAlpha;
    private ConfigEntry<float> cfgRange;
    private ConfigEntry<float> cfgXZFreq;
    private ConfigEntry<int> cfgMaxPointsPerFrame;
    private ConfigEntry<bool> cfgDetectConcave;

    private ConfigEntry<Preset> cfgPreset;
    private ConfigEntry<MeshKind> cfgMesh;
    private ConfigEntry<bool> cfgOptRenderParams;
    private ConfigEntry<bool> cfgOptOpaque;
    private ConfigEntry<bool> cfgOptUnlit;
    private ConfigEntry<bool> cfgOptExactCount;
    private ConfigEntry<bool> cfgOptBigBatch;
    private ConfigEntry<bool> cfgOptNoAlloc;
    private ConfigEntry<bool> cfgOptMicro;
    private ConfigEntry<bool> cfgOptFrameBudget;
    private ConfigEntry<bool> cfgOptWideCast;

    private ConfigEntry<KeyCode> cfgMenuKey;
    private ConfigEntry<KeyCode> cfgHudKey;
    private ConfigEntry<KeyCode> cfgBenchKey;
    private ConfigEntry<bool> cfgHudVisibleOnStart;
    private ConfigEntry<float> cfgUiScale;
    private ConfigEntry<float> cfgBenchWarmup;
    private ConfigEntry<float> cfgBenchSample;

    private void Awake()
    {
        Logger = base.Logger;
        Instance = this;

        BindConfig();
        PullConfigIntoTunables();

        // Core params first: InitRendering builds the materials from `standable`/`nonStandable`,
        // which are default-black until ApplyCoreParams has read the config.
        ApplyCoreParams(forceReset: false);
        ResetBatches();
        lastAppliedSignature = CurrentSignature();

        InitRendering();

        SceneManager.sceneLoaded += OnSceneLoaded;

        Logger.LogInfo($"{ModInfo.Name} {ModInfo.Version} loaded. " +
                       $"Menu={Tunables.menuKey}, HUD={Tunables.hudKey}, Bench={Tunables.benchKey}");
    }

    private void BindConfig()
    {
        cfgMode = Config.Bind("General", "Activation Mode", Mode.FadeAway, """
            Toggle: Press once to activate; press again to hide the indicator.
            Fade Away: Activates every time the button is pressed, then fades after 3 seconds.
            Trigger: Activates every time the button is pressed. The indicator remains visible.
            Continuous: Always active, updates as you move. Best mode for benchmarking.
            """);
        cfgActivationKey = Config.Bind("General", "Activation Key", KeyCode.Mouse3);
        cfgRange = Config.Bind("General", "Detection Range", 10f,
            new ConfigDescription("How far from the camera the balls are placed.", new AcceptableValueRange<float>(5f, 50f)));
        cfgXZFreq = Config.Bind("General", "Horizontal grid spacing", 0.5f,
            new ConfigDescription("How far apart the balls are placed horizontally.", new AcceptableValueRange<float>(0.1f, 2f)));
        cfgMaxPointsPerFrame = Config.Bind("General", "Maximum points per frame", 50,
            new ConfigDescription("Raycast budget per frame. NOTE: the mod multiplies this by 10 internally, matching upstream.", new AcceptableValueRange<int>(10, 20000)));
        cfgDetectConcave = Config.Bind("General", "Detect Concave Points", true,
            "Detect standing spots inside indents in non-convex meshes. Costs many extra raycasts.");

        cfgStandableColor = Config.Bind("Appearance", "Standable ground Color", StandableColor.White, "Ball color of standable ground.");
        cfgNonStandableColor = Config.Bind("Appearance", "Non-standable ground Color", NonStandableColor.Red, "Ball color of non-standable ground.");
        cfgAlpha = Config.Bind("Appearance", "Transparency Percent", 100f,
            new ConfigDescription("How opaque the balls are. 100 = fully opaque.", new AcceptableValueRange<float>(1f, 100f)));
        cfgScalePercent = Config.Bind("Appearance", "Scale Percent", 100f,
            new ConfigDescription("How large the indicators are.", new AcceptableValueRange<float>(1f, 200f)));

        cfgPreset = Config.Bind("PerfLab", "Preset", Preset.Baseline,
            "Applied at startup, overwriting the individual flags below unless set to Custom.");
        cfgMesh = Config.Bind("PerfLab", "Mesh", MeshKind.Sphere768,
            "Indicator mesh. Sphere768 is what upstream ships; the rest trade facets for triangles.");
        cfgOptRenderParams = Config.Bind("PerfLab", "Opt RenderParams", false, "Disable shadow casting/receiving and probe blending on the RenderParams.");
        cfgOptOpaque = Config.Bind("PerfLab", "Opt Opaque", false, "Use an opaque z-writing path when the indicators are fully opaque.");
        cfgOptUnlit = Config.Bind("PerfLab", "Opt Unlit", false, "Use an Unlit shader found in the running game instead of the bundled URP Lit shader.");
        cfgOptExactCount = Config.Bind("PerfLab", "Opt ExactCount", false, "Submit only the filled part of the trailing instancing batch.");
        cfgOptBigBatch = Config.Bind("PerfLab", "Opt BigBatch", false, "Use 1023-instance batches instead of 500.");
        cfgOptNoAlloc = Config.Bind("PerfLab", "Opt NoAlloc", false, "Reuse scratch buffers in the recursive concave raycast.");
        cfgOptMicro = Config.Bind("PerfLab", "Opt Micro", false, "Per-hit micro-optimizations (no acos, cached camera/mask, no redundant TRS).");
        cfgOptFrameBudget = Config.Bind("PerfLab", "Opt FrameBudget", false,
            "Honour the per-frame raycast budget during full rescans. Upstream's budget check is dead code (a shadowed local), so Toggle/Trigger/FadeAway scan the whole grid in one frame.");
        cfgOptWideCast = Config.Bind("PerfLab", "Opt WideCast", false, "Cast a taller vertical band per column so the cache survives climbing longer.");

        cfgMenuKey = Config.Bind("PerfLab Keys", "Menu Key", KeyCode.F6, "Opens the live tuning menu.");
        cfgHudKey = Config.Bind("PerfLab Keys", "HUD Key", KeyCode.F7, "Toggles the performance overlay.");
        cfgBenchKey = Config.Bind("PerfLab Keys", "Benchmark Key", KeyCode.F10, "Starts/stops a timed benchmark capture.");
        cfgHudVisibleOnStart = Config.Bind("PerfLab Keys", "HUD Visible On Start", true, "Show the performance overlay immediately at load.");
        cfgUiScale = Config.Bind("PerfLab Keys", "UI Scale", 0f,
            new ConfigDescription("Size multiplier for the overlay and menu. 0 = auto from screen height (IMGUI is not DPI aware).", new AcceptableValueRange<float>(0f, 4f)));

        cfgBenchWarmup = Config.Bind("PerfLab Bench", "Warmup Seconds", 3f,
            new ConfigDescription("Discarded settling time before each measurement.", new AcceptableValueRange<float>(0f, 30f)));
        cfgBenchSample = Config.Bind("PerfLab Bench", "Sample Seconds", 15f,
            new ConfigDescription("Length of each measurement window.", new AcceptableValueRange<float>(1f, 120f)));
    }

    private void PullConfigIntoTunables()
    {
        Tunables.mode = cfgMode.Value;
        Tunables.activationKey = cfgActivationKey.Value;
        Tunables.detectionRange = cfgRange.Value;
        Tunables.gridSpacing = cfgXZFreq.Value;
        Tunables.maxPointsPerFrame = cfgMaxPointsPerFrame.Value;
        Tunables.detectConcave = cfgDetectConcave.Value;
        Tunables.standableColor = cfgStandableColor.Value;
        Tunables.nonStandableColor = cfgNonStandableColor.Value;
        Tunables.alphaPercent = cfgAlpha.Value;
        Tunables.scalePercent = cfgScalePercent.Value;

        Tunables.meshKind = cfgMesh.Value;
        Tunables.optRenderParams = cfgOptRenderParams.Value;
        Tunables.optOpaque = cfgOptOpaque.Value;
        Tunables.optUnlit = cfgOptUnlit.Value;
        Tunables.optExactCount = cfgOptExactCount.Value;
        Tunables.optBigBatch = cfgOptBigBatch.Value;
        Tunables.optNoAlloc = cfgOptNoAlloc.Value;
        Tunables.optMicro = cfgOptMicro.Value;
        Tunables.optFrameBudget = cfgOptFrameBudget.Value;
        Tunables.optWideCast = cfgOptWideCast.Value;

        // A named preset overrides the individual flags, so the common case is one setting.
        if (cfgPreset.Value != Preset.Custom) Tunables.Apply(cfgPreset.Value);

        Tunables.menuKey = cfgMenuKey.Value;
        Tunables.hudKey = cfgHudKey.Value;
        Tunables.benchKey = cfgBenchKey.Value;
        Tunables.uiScale = cfgUiScale.Value;
        Tunables.benchWarmupSeconds = cfgBenchWarmup.Value;
        Tunables.benchSampleSeconds = cfgBenchSample.Value;

        hudVisible = cfgHudVisibleOnStart.Value;
    }

    /// <summary>Writes the current live values back into the BepInEx config file.</summary>
    internal void PushTunablesIntoConfig()
    {
        cfgMode.Value = Tunables.mode;
        cfgActivationKey.Value = Tunables.activationKey;
        cfgRange.Value = Tunables.detectionRange;
        cfgXZFreq.Value = Tunables.gridSpacing;
        cfgMaxPointsPerFrame.Value = Tunables.maxPointsPerFrame;
        cfgDetectConcave.Value = Tunables.detectConcave;
        cfgStandableColor.Value = Tunables.standableColor;
        cfgNonStandableColor.Value = Tunables.nonStandableColor;
        cfgAlpha.Value = Tunables.alphaPercent;
        cfgScalePercent.Value = Tunables.scalePercent;

        cfgPreset.Value = Tunables.CurrentPreset();
        cfgMesh.Value = Tunables.meshKind;
        cfgOptRenderParams.Value = Tunables.optRenderParams;
        cfgOptOpaque.Value = Tunables.optOpaque;
        cfgOptUnlit.Value = Tunables.optUnlit;
        cfgOptExactCount.Value = Tunables.optExactCount;
        cfgOptBigBatch.Value = Tunables.optBigBatch;
        cfgOptNoAlloc.Value = Tunables.optNoAlloc;
        cfgOptMicro.Value = Tunables.optMicro;
        cfgOptFrameBudget.Value = Tunables.optFrameBudget;
        cfgOptWideCast.Value = Tunables.optWideCast;

        cfgUiScale.Value = Tunables.uiScale;
        cfgBenchWarmup.Value = Tunables.benchWarmupSeconds;
        cfgBenchSample.Value = Tunables.benchSampleSeconds;

        Config.Save();
        Logger.LogInfo("Saved live settings to config.");
    }

    // ------------------------------------------------------------------ live re-apply

    /// <summary>
    /// Values that invalidate scan results or the instancing layout when they change. Anything
    /// in here forces a full rescan; everything else takes effect on the next frame for free.
    /// </summary>
    private struct Signature
    {
        public float range, spacing, scalePct;
        public bool concave, wideCast, bigBatch;
        public StandableColor sc;
        public NonStandableColor nsc;

        public bool Equals(Signature o) =>
            range == o.range && spacing == o.spacing && scalePct == o.scalePct &&
            concave == o.concave && wideCast == o.wideCast && bigBatch == o.bigBatch &&
            sc == o.sc && nsc == o.nsc;
    }

    private static Signature CurrentSignature() => new()
    {
        range = Tunables.detectionRange,
        spacing = Tunables.gridSpacing,
        scalePct = Tunables.scalePercent,
        concave = Tunables.detectConcave,
        wideCast = Tunables.optWideCast,
        bigBatch = Tunables.optBigBatch,
        sc = Tunables.standableColor,
        nsc = Tunables.nonStandableColor,
    };

    private Signature lastAppliedSignature;

    private void ApplyLiveChanges()
    {
        var sig = CurrentSignature();
        if (!sig.Equals(lastAppliedSignature))
        {
            lastAppliedSignature = sig;
            ApplyCoreParams(forceReset: true);
        }

        // Cheap per-frame, and only does real work when something actually changed.
        RefreshMaterialsIfNeeded();
    }

    private void ApplyCoreParams(bool forceReset)
    {
        freq = Tunables.gridSpacing;
        safeFreq = (int)Mathf.Round(freq * 10f);
        // range must be a multiple of the grid spacing for the grid to step evenly
        range = Mathf.Round(Tunables.detectionRange / freq) * freq;
        safeRange = (int)Mathf.Round(range * 10f);
        maximumRaysPerFrame = Tunables.maxPointsPerFrame * 10;
        scalePercent = Tunables.scalePercent / 100f;
        scale = Vector3.one / 10 * scalePercent;
        baseAlpha = Tunables.alphaPercent / 100f;
        detectConcave = Tunables.detectConcave;

        standable = Tunables.standableColor == StandableColor.Green ? Color.green : Color.white;
        nonStandable = Tunables.nonStandableColor == NonStandableColor.Magenta ? Color.magenta : Color.red;

        if (forceReset && IsScannableScene())
        {
            ReturnAllBallsToPool();
            positionCache.Clear();
            ResetBatches();

            nearestGridToCamera.x = 0;
            nearestGridToCamera.y = 0;
            nearestGridToCamera.z = 0;
        }
    }

    private static bool IsScannableScene() =>
        currentScene.name != null &&
        (currentScene.name.StartsWith("Level_") || currentScene.name.StartsWith("Airport"));

    /// <summary>Drops and re-creates the instancing batches, picking up any batch-size change.</summary>
    private static void ResetBatches()
    {
        batchSize = Tunables.BatchSize;

        standableMatrices.Clear();
        linkedStandableMatrices.Clear();
        nonStandableMatrices.Clear();
        linkedNonStandableMatrices.Clear();

        standableMatrices.Add(new Matrix4x4[batchSize]);
        linkedStandableMatrices.Add(new PositionKey[batchSize]);
        nonStandableMatrices.Add(new Matrix4x4[batchSize]);
        linkedNonStandableMatrices.Add(new PositionKey[batchSize]);

        nextFreeStandableMatrixIndex = (0, 0);
        nextFreeNonStandableMatrixIndex = (0, 0);
    }

    // ------------------------------------------------------------------ lifecycle

    private void OnSceneLoaded(Scene scene, LoadSceneMode _)
    {
        currentScene = scene;
        mainCamera = null;
        hasFocalPoint = false;
        cachedMainCamera = null;

        ReturnAllBallsToPool();
        positionCache.Clear();
        _collisionModifierCache.Clear();
        ResetBatches();

        ApplyCoreParams(forceReset: false);
        lastAppliedSignature = CurrentSignature();

        nearestGridToCamera.x = 0;
        nearestGridToCamera.y = 0;
        nearestGridToCamera.z = 0;

        if (IsScannableScene())
        {
            ForceMaterialRebuild();
        }
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;

        foreach (var key in new List<(int, int)>(positionCache.Keys))
        {
            RemoveBallsInVerticalRay(key.Item1, key.Item2);
        }
        MeshFactory.Clear();

        // Under a hot reload this instance is torn down and a fresh assembly takes over, so the
        // materials and meshes we made would otherwise pile up once per reload.
        if (standableMaterial != null) Destroy(standableMaterial);
        if (nonStandableMaterial != null) Destroy(nonStandableMaterial);
        standableMaterial = null;
        nonStandableMaterial = null;

        // Restore the cursor if the menu happened to be open.
        if (menuVisible)
        {
            menuVisible = false;
            Cursor.lockState = savedLockState;
            Cursor.visible = savedCursorVisible;
        }
    }

    private void Update()
    {
        // Dev-tool keys work everywhere, including the main menu.
        CheckDevHotkeys();
        Bench.SampleFrame();
        Prof.EndFrame();

        if (!IsScannableScene()) return;

        if (mainCamera == null)
        {
            mainCamera = FindFirstObjectByType<MainCamera>()?.GetComponent<Camera>();
            return;
        }

        // OPT[micro]: upstream calls Camera.main every frame, which is a tagged-object lookup.
        Camera renderCamera;
        if (Tunables.optMicro)
        {
            if (cachedMainCamera == null) cachedMainCamera = Camera.main;
            renderCamera = cachedMainCamera;
        }
        else
        {
            renderCamera = Camera.main;
        }
        if (renderCamera == null) return;

        ApplyLiveChanges();

        standableRP.camera = renderCamera;
        nonStandableRP.camera = renderCamera;

        if (!isVisualizationRunning)
        {
            Character specCharacter = MainCameraMovement.specCharacter;
            if (MainCameraMovement.IsSpectating && specCharacter != null)
            {
                focalReferencePoint = specCharacter.refs.ragdoll.partDict[BodypartType.Head].transform.position;
                hasFocalPoint = true;
            }
            else if (Character.localCharacter != null)
            {
                // Not the camera position, in case a third-person view mod is installed.
                focalReferencePoint = Character.localCharacter.refs.ragdoll.partDict[BodypartType.Head].transform.position;
                hasFocalPoint = true;
            }
        }

        // Without a character there is no sensible place to scan, and scanning around the world
        // origin would burn the entire raycast budget on nothing.
        if (!hasFocalPoint) return;

        // The benchmark drives the scan centre on a fixed path instead of asking the player to
        // walk one. Asking a human to "turn slowly" produced a different amount of movement in
        // every sample - and on a slope, unintended sliding - so the load being measured was not
        // the same load twice. This is identical on every run.
        focalReferencePoint += Protocol.SyntheticOffset(range);

        CheckHotkeys();
        if (Tunables.mode == Mode.FadeAway) SetBallAlphas();

        if (Tunables.mode == Mode.Continuous)
        {
            if (continuousPauseToggleQueued && !isVisualizationRunning)
            {
                continuousPauseToggleQueued = false;
                continuousPaused = !continuousPaused;

                // Reuse the gem message as a paused/unpaused indicator, same as upstream.
                GlobalEvents.OnGemActivated?.Invoke(!continuousPaused);
            }

            if (!isVisualizationRunning && !continuousPaused)
            {
                isVisualizationRunning = true;
                StartScan(RenderChangedVisualizationCoroutine());
            }
        }

        DrawInstances(mainCamera);
    }

    private void CheckHotkeys()
    {
        if (!Input.GetKeyDown(Tunables.activationKey)) return;
        if (menuVisible) return; // don't fire the game hotkey while the menu has focus

        if (Tunables.mode == Mode.Continuous)
        {
            continuousPauseToggleQueued = true;
            return;
        }

        if (isVisualizationRunning) return;

        if (Tunables.mode == Mode.Trigger)
        {
            isVisualizationRunning = true;
            StartScan(RenderVisualizationCoroutine());
            return;
        }

        if (Tunables.mode == Mode.Toggle) activated = !activated;

        // The `activated` check is after the flip, so this tests whether it just turned on.
        if (activated || Tunables.mode == Mode.FadeAway)
        {
            isVisualizationRunning = true;
            StartScan(RenderVisualizationCoroutine());
        }
        else
        {
            ReturnAllBallsToPool();
        }
    }

    // Scan and benchmark coroutines are tracked separately so that dropping the scan (which the
    // benchmark does between presets) never takes the benchmark down with it.
    private Coroutine scanCoroutine;
    private Coroutine benchCoroutine;

    private void StartScan(System.Collections.IEnumerator routine)
    {
        if (scanCoroutine != null) StopCoroutine(scanCoroutine);
        scanCoroutine = StartCoroutine(routine);
    }

    internal void StartBench(System.Collections.IEnumerator routine)
    {
        if (benchCoroutine != null) StopCoroutine(benchCoroutine);
        benchCoroutine = StartCoroutine(routine);
    }

    internal void StopBenchCoroutines()
    {
        if (benchCoroutine != null) StopCoroutine(benchCoroutine);
        benchCoroutine = null;
    }

    /// <summary>
    /// Fires a full rescan exactly as the activation hotkey would. The benchmark uses this to
    /// reproduce the trigger stutter without needing the player to press anything.
    /// </summary>
    internal void TriggerFullRescan()
    {
        if (isVisualizationRunning) return;
        isVisualizationRunning = true;
        StartScan(RenderVisualizationCoroutine());
    }

    /// <summary>Drops all scan state so the next scan starts cold. Used between benchmark presets.</summary>
    internal void ForceRescan()
    {
        if (scanCoroutine != null) StopCoroutine(scanCoroutine);
        scanCoroutine = null;
        isVisualizationRunning = false;
        ReturnAllBallsToPool();
        positionCache.Clear();
        ResetBatches();
        nearestGridToCamera.x = 0;
        nearestGridToCamera.y = 0;
        nearestGridToCamera.z = 0;
    }

    internal static bool ScanSettled => !isVisualizationRunning;
    internal static int CachedColumnCount => positionCache.Count;
    internal static int VisibleBallCount =>
        nextFreeStandableMatrixIndex.Item1 * batchSize + nextFreeStandableMatrixIndex.Item2 +
        nextFreeNonStandableMatrixIndex.Item1 * batchSize + nextFreeNonStandableMatrixIndex.Item2;
    internal static int StandableBallCount =>
        nextFreeStandableMatrixIndex.Item1 * batchSize + nextFreeStandableMatrixIndex.Item2;
    internal static int RaycastsLastRender => overallTotalCallsLastRender;
    /// <summary>Monotonic raycast-hit counter, so the benchmark can measure a rate over a window.</summary>
    internal static int TotalRaycastsEver => totalRaycastsEver;
    internal static float LastScanMs => lastScanDurationMs;
    internal static Vector3 FocalPoint => focalReferencePoint;
    internal static string CurrentSceneName => currentScene.name ?? "(none)";
    internal static int CachedPointCount
    {
        get
        {
            int n = 0;
            foreach (var col in positionCache.Values) n += col.list.Count;
            return n;
        }
    }

    /// <summary>Dumps the whole cached point cloud, keyed by (gridX, quantizedY, gridZ).</summary>
    internal static void SnapshotPoints(Dictionary<(int, int, int), bool> into)
    {
        foreach (var column in positionCache)
        {
            foreach (var point in column.Value.list)
            {
                if (point.Value == null) continue;
                into[(column.Key.Item1, point.Key, column.Key.Item2)] = point.Value.standable;
            }
        }
    }
}

internal static class ModInfo
{
    public const string Guid = "Foothold.PerfLab";
    public const string Name = "Foothold PerfLab";
    public const string Version = "0.1.0";
}
