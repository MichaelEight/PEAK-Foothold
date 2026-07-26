using BepInEx;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

namespace FootholdPerfLab;

public partial class PerfLabPlugin
{
    static int cullingLayer = 0;
    static RenderParams standableRP;
    static RenderParams nonStandableRP;
    internal static Material standableMaterial;
    internal static Material nonStandableMaterial;
    internal static float alpha = 1f;
    internal static float baseAlpha = 1f;
    internal static bool continuousPaused = false;
    internal static bool continuousPauseToggleQueued = false;

    private static Camera cachedMainCamera;

    private static Shader litShader;
    private static Shader unlitShader;
    internal static string unlitShaderName = "(none found)";
    internal static string materialSourceName = "(none)";

    /// <summary>Camera rotation the billboard matrices were last built for.</summary>
    private static Quaternion lastBillboardRotation = Quaternion.identity;

    // ------------------------------------------------------------------ setup

    private void InitRendering()
    {
        Material bundleMat = LoadBundleMaterial();

        if (bundleMat != null)
        {
            litShader = bundleMat.shader;
            materialSourceName = "assetbundle:" + bundleMat.shader.name;
        }
        else
        {
            litShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            materialSourceName = litShader != null ? "runtime:" + litShader.name : "(none)";
            Logger.LogWarning($"No asset bundle material; falling back to {materialSourceName}. " +
                              "Instanced rendering may be slower without the bundle's instancing-enabled shader.");
        }

        if (litShader == null)
        {
            Logger.LogError("No usable shader found - the mod cannot render.");
            return;
        }

        unlitShader = FindUnlitShader();
        unlitShaderName = unlitShader != null ? unlitShader.name : "(none found)";
        Logger.LogInfo($"Lit shader: {materialSourceName}; Unlit shader: {unlitShaderName}");

        standableMaterial = new Material(litShader) { name = "FootholdPerfLab_Standable" };
        nonStandableMaterial = new Material(litShader) { name = "FootholdPerfLab_NonStandable" };

        ForceMaterialRebuild();
        RefreshMaterialsIfNeeded();
    }

    private static Material LoadBundleMaterial()
    {
        // If the original Foothold is also installed it will already have loaded a bundle with
        // these exact files, and Unity refuses to load the same bundle twice. Reuse it instead.
        foreach (var loaded in AssetBundle.GetAllLoadedAssetBundles())
        {
            try
            {
                if (loaded == null || loaded.isStreamedSceneAssetBundle) continue;
                var m = loaded.LoadAsset<Material>("Foothold");
                if (m != null)
                {
                    Logger.LogInfo($"Reusing already-loaded asset bundle '{loaded.name}'.");
                    return m;
                }
            }
            catch (Exception) { /* not our bundle */ }
        }

        string assemblyFolder;
        try
        {
            assemblyFolder = Path.GetDirectoryName(new Uri(System.Reflection.Assembly.GetExecutingAssembly().CodeBase).LocalPath);
        }
        catch (Exception e)
        {
            Logger.LogWarning("Could not resolve assembly folder: " + e.Message);
            return null;
        }

        var candidates = new List<string>
        {
            Path.Combine(assemblyFolder, "foothold.assetbundle"),
            Path.Combine(assemblyFolder, "Foothold.assetbundle"),
            Path.Combine(assemblyFolder, "foothold"),
            Path.Combine(assemblyFolder, "assets", "foothold.assetbundle"),
        };

        // Under BepInEx ScriptEngine the assembly is hot-loaded from BepInEx/scripts, nowhere
        // near its own asset bundle, so also sweep the plugin tree.
        try
        {
            foreach (var found in Directory.GetFiles(Paths.PluginPath, "*.assetbundle", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(found).IndexOf("foothold", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    candidates.Add(found);
                }
            }
        }
        catch (Exception e)
        {
            Logger.LogWarning("Could not scan plugin folder for the asset bundle: " + e.Message);
        }

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var bundle = AssetBundle.LoadFromFile(path);
                var m = bundle?.LoadAsset<Material>("Foothold");
                if (m != null)
                {
                    Logger.LogInfo("Loaded asset bundle from " + path);
                    return m;
                }
            }
            catch (Exception e)
            {
                Logger.LogWarning($"Failed loading bundle at {path}: {e.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// Looks for an Unlit shader that actually shipped in the running game. Shader.Find only
    /// sees shaders included in the build, so we also sweep everything already loaded.
    /// </summary>
    private static Shader FindUnlitShader()
    {
        string[] preferred =
        {
            "Universal Render Pipeline/Unlit",
            "Universal Render Pipeline/Particles/Unlit",
        };

        foreach (var name in preferred)
        {
            var s = Shader.Find(name);
            if (s != null && s.isSupported) return s;
        }

        Shader best = null;
        foreach (var s in Resources.FindObjectsOfTypeAll<Shader>())
        {
            if (s == null || !s.isSupported) continue;
            if (s.name.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (s.name.IndexOf("Universal Render Pipeline", StringComparison.OrdinalIgnoreCase) < 0) continue;

            // Prefer the plain URP/Unlit; it exposes _BaseColor and supports instancing.
            if (s.name == "Universal Render Pipeline/Unlit") return s;
            best ??= s;
        }

        return best;
    }

    // ------------------------------------------------------------------ material state

    private struct MatState
    {
        public bool unlit, opaque, cullOff, renderParams, fadeMode;
        public Color sc, nsc;
        public float baseAlpha;

        public bool Equals(MatState o) =>
            unlit == o.unlit && opaque == o.opaque && cullOff == o.cullOff &&
            renderParams == o.renderParams && fadeMode == o.fadeMode &&
            sc == o.sc && nsc == o.nsc && baseAlpha == o.baseAlpha;
    }

    private MatState appliedMat;

    private void ForceMaterialRebuild()
    {
        // Guaranteed not to compare equal to anything we would legitimately want.
        appliedMat = new MatState { baseAlpha = float.NaN };
    }

    private bool WantOpaque() => Tunables.optOpaque && alpha >= 0.999f;

    private void RefreshMaterialsIfNeeded()
    {
        if (standableMaterial == null) return;

        if (Tunables.mode != Mode.FadeAway) alpha = baseAlpha;

        var want = new MatState
        {
            unlit = Tunables.optUnlit && unlitShader != null,
            opaque = WantOpaque(),
            cullOff = MeshFactory.IsBillboard(Tunables.meshKind),
            renderParams = Tunables.optRenderParams,
            fadeMode = Tunables.mode == Mode.FadeAway,
            sc = standable,
            nsc = nonStandable,
            baseAlpha = baseAlpha,
        };

        if (want.Equals(appliedMat)) return;
        appliedMat = want;

        Shader target = want.unlit ? unlitShader : litShader;
        if (standableMaterial.shader != target) standableMaterial.shader = target;
        if (nonStandableMaterial.shader != target) nonStandableMaterial.shader = target;

        ConfigureMaterial(standableMaterial, want.sc, want.opaque, want.cullOff);
        ConfigureMaterial(nonStandableMaterial, want.nsc, want.opaque, want.cullOff);

        BuildRenderParams();
    }

    private static void ConfigureMaterial(Material mat, Color rgb, bool opaque, bool cullOff)
    {
        Color c = rgb;
        c.a = alpha;

        mat.SetInt("_IgnoreProjector", 1);   // ignore projectors (rain etc.)
        mat.SetInt("_ReceiveShadows", 0);
        mat.SetFloat("_Cull", cullOff ? 0f : 2f);
        mat.DisableKeyword("_ALPHATEST_ON");

        if (opaque)
        {
            // OPT[opaque]: real opaque path. Restores early-Z and drops alpha-blend overdraw
            // across thousands of overlapping instances.
            mat.SetFloat("_Surface", 0f);
            mat.SetInt("_SrcBlend", (int)BlendMode.One);
            mat.SetInt("_DstBlend", (int)BlendMode.Zero);
            mat.SetInt("_ZWrite", 1);
            mat.DisableKeyword("_ALPHABLEND_ON");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.renderQueue = (int)RenderQueue.Geometry;
        }
        else
        {
            // Upstream's path.
            mat.SetFloat("_Surface", 1f);
            mat.SetFloat("_Blend", 0f);
            mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            mat.SetInt("_ZWrite", 0);
            mat.EnableKeyword("_ALPHABLEND_ON");
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.renderQueue = (int)RenderQueue.Transparent;
        }

        mat.color = c;
        mat.SetColor("_BaseColor", c);
        mat.enableInstancing = true;
    }

    private static void BuildRenderParams()
    {
        standableRP = new RenderParams(standableMaterial) { layer = cullingLayer };
        nonStandableRP = new RenderParams(nonStandableMaterial) { layer = cullingLayer };

        if (Tunables.optRenderParams)
        {
            // OPT[renderParams]: upstream leaves these at their defaults - shadows On and
            // lightProbeUsage BlendProbes - so every instance is fed through shadow submission
            // and per-instance probe blending it can never benefit from.
            standableRP.shadowCastingMode = ShadowCastingMode.Off;
            standableRP.receiveShadows = false;
            standableRP.lightProbeUsage = LightProbeUsage.Off;
            standableRP.reflectionProbeUsage = ReflectionProbeUsage.Off;
            standableRP.motionVectorMode = MotionVectorGenerationMode.ForceNoMotion;

            nonStandableRP.shadowCastingMode = ShadowCastingMode.Off;
            nonStandableRP.receiveShadows = false;
            nonStandableRP.lightProbeUsage = LightProbeUsage.Off;
            nonStandableRP.reflectionProbeUsage = ReflectionProbeUsage.Off;
            nonStandableRP.motionVectorMode = MotionVectorGenerationMode.ForceNoMotion;
        }
    }

    // ------------------------------------------------------------------ drawing

    /// <summary>
    /// Last draw failure, surfaced on the HUD. A silently swallowed exception here looks exactly
    /// like "the optimization made everything invisible", which is the one thing that must never
    /// be ambiguous in a measurement harness.
    /// </summary>
    internal static string lastDrawError = "";
    internal static int drawErrorCount = 0;
    private static string lastLoggedDrawError = "";

    private void DrawInstances(Camera cam)
    {
        Mesh mesh = MeshFactory.Get(Tunables.meshKind);
        if (mesh == null)
        {
            NoteDrawError($"mesh {Tunables.meshKind} failed to build");
            return;
        }
        if (standableMaterial == null)
        {
            NoteDrawError("no material");
            return;
        }

        using var _prof = Prof.Measure();

        UpdateBallRotation(cam);

        try
        {
            DrawBatchList(standableRP, mesh, standableMatrices, nextFreeStandableMatrixIndex);
            DrawBatchList(nonStandableRP, mesh, nonStandableMatrices, nextFreeNonStandableMatrixIndex);
        }
        catch (Exception e)
        {
            NoteDrawError($"{Tunables.meshKind}/{(Tunables.optUnlit ? unlitShaderName : materialSourceName)}: {e.Message}");
        }
    }

    private static void NoteDrawError(string message)
    {
        drawErrorCount++;
        lastDrawError = message;
        // Log once per distinct message - this runs every frame, and flooding the log would
        // itself distort the frame times we are trying to measure.
        if (message != lastLoggedDrawError)
        {
            lastLoggedDrawError = message;
            Logger.LogError("[draw] " + message);
        }
    }

    private static void DrawBatchList(RenderParams rp, Mesh mesh,
                                      System.Collections.Generic.List<Matrix4x4[]> batches,
                                      (int, int) nextFree)
    {
        int lastBatch = nextFree.Item1;
        int lastFill = nextFree.Item2;

        for (int i = 0; i < batches.Count && i <= lastBatch; i++)
        {
            var arr = batches[i];
            if (arr == null || arr.Length == 0) continue;

            int count = (i < lastBatch) ? arr.Length : lastFill;
            if (count <= 0) break;

            Prof.drawCallsThisFrame++;

            if (Tunables.optExactCount)
            {
                // OPT[exactCount]: upstream always submits the whole array, so the trailing
                // partial batch ships up to `batchSize` Matrix4x4.zero instances - degenerate
                // geometry with w=0 in clip space.
                Graphics.RenderMeshInstanced(rp, mesh, 0, arr, count);
            }
            else
            {
                Graphics.RenderMeshInstanced(rp, mesh, 0, arr);
            }
        }
    }

    /// <summary>
    /// Billboards need a rotation that faces the camera. It is the same rotation for every
    /// instance, so this rebuilds all live matrices only when the camera actually turns.
    /// </summary>
    private void UpdateBallRotation(Camera cam)
    {
        if (MeshFactory.IsBillboard(Tunables.meshKind))
        {
            Quaternion want = cam != null ? cam.transform.rotation : Quaternion.identity;
            if (Quaternion.Angle(want, lastBillboardRotation) < 0.25f && ballRotation != Quaternion.identity) return;
            lastBillboardRotation = want;
            ballRotation = want;
            RebuildAllMatrices();
        }
        else if (ballRotation != Quaternion.identity)
        {
            ballRotation = Quaternion.identity;
            lastBillboardRotation = Quaternion.identity;
            RebuildAllMatrices();
        }
    }

    private static void RebuildAllMatrices()
    {
        RebuildBatchMatrices(standableMatrices, linkedStandableMatrices, nextFreeStandableMatrixIndex);
        RebuildBatchMatrices(nonStandableMatrices, linkedNonStandableMatrices, nextFreeNonStandableMatrixIndex);
    }

    private static void RebuildBatchMatrices(System.Collections.Generic.List<Matrix4x4[]> batches,
                                             System.Collections.Generic.List<PositionKey[]> linked,
                                             (int, int) nextFree)
    {
        for (int b = 0; b < batches.Count && b <= nextFree.Item1; b++)
        {
            var arr = batches[b];
            var link = linked[b];
            if (arr == null || link == null) continue;

            int fill = (b < nextFree.Item1) ? arr.Length : nextFree.Item2;
            for (int s = 0; s < fill; s++)
            {
                var pk = link[s];
                if (pk == null) continue;
                arr[s] = Matrix4x4.TRS(pk.position, ballRotation, scale);
                pk.matrix = arr[s];
            }
        }
    }

    // ------------------------------------------------------------------ batch slot management

    private void PlaceBall(PositionKey positionKey)
    {
        if (positionKey.ballVisible) return;

        Matrix4x4 position = Matrix4x4.TRS(positionKey.position, ballRotation, scale);
        positionKey.matrix = position;
        positionKey.ballVisible = true;

        if (positionKey.standable)
        {
            standableMatrices[nextFreeStandableMatrixIndex.Item1][nextFreeStandableMatrixIndex.Item2] = position;
            linkedStandableMatrices[nextFreeStandableMatrixIndex.Item1][nextFreeStandableMatrixIndex.Item2] = positionKey;
            positionKey.ballMatrixIndex = (nextFreeStandableMatrixIndex.Item1, nextFreeStandableMatrixIndex.Item2);

            nextFreeStandableMatrixIndex.Item2++;
            if (nextFreeStandableMatrixIndex.Item2 >= batchSize)
            {
                nextFreeStandableMatrixIndex.Item1++;
                nextFreeStandableMatrixIndex.Item2 = 0;
                if (standableMatrices.Count <= nextFreeStandableMatrixIndex.Item1)
                {
                    standableMatrices.Add(new Matrix4x4[batchSize]);
                    linkedStandableMatrices.Add(new PositionKey[batchSize]);
                }
            }
        }
        else
        {
            nonStandableMatrices[nextFreeNonStandableMatrixIndex.Item1][nextFreeNonStandableMatrixIndex.Item2] = position;
            linkedNonStandableMatrices[nextFreeNonStandableMatrixIndex.Item1][nextFreeNonStandableMatrixIndex.Item2] = positionKey;
            positionKey.ballMatrixIndex = (nextFreeNonStandableMatrixIndex.Item1, nextFreeNonStandableMatrixIndex.Item2);

            nextFreeNonStandableMatrixIndex.Item2++;
            if (nextFreeNonStandableMatrixIndex.Item2 >= batchSize)
            {
                nextFreeNonStandableMatrixIndex.Item1++;
                nextFreeNonStandableMatrixIndex.Item2 = 0;
                if (nonStandableMatrices.Count <= nextFreeNonStandableMatrixIndex.Item1)
                {
                    nonStandableMatrices.Add(new Matrix4x4[batchSize]);
                    linkedNonStandableMatrices.Add(new PositionKey[batchSize]);
                }
            }
        }
    }

    /// <summary>
    /// Frees a ball's instancing slot by swapping the last live entry into the hole, keeping
    /// the batch arrays densely packed so a draw call never has gaps in the middle.
    /// </summary>
    private static void ReturnBallToPool(PositionKey ball)
    {
        if (!ball.ballVisible || ball.ballMatrixIndex.Item1 < 0 || ball.ballMatrixIndex.Item2 < 0)
        {
            ball.ballVisible = false;
            ball.ballMatrixIndex.Item1 = -1;
            ball.ballMatrixIndex.Item2 = -1;
            return;
        }

        if (ball.standable)
        {
            nextFreeStandableMatrixIndex.Item2 -= 1;
            if (nextFreeStandableMatrixIndex.Item2 < 0)
            {
                nextFreeStandableMatrixIndex.Item1 -= 1;
                nextFreeStandableMatrixIndex.Item2 = batchSize - 1;
            }
            if (nextFreeStandableMatrixIndex.Item1 >= 0 && nextFreeStandableMatrixIndex.Item2 >= 0)
            {
                Matrix4x4 previousLastEntry = standableMatrices[nextFreeStandableMatrixIndex.Item1][nextFreeStandableMatrixIndex.Item2];
                PositionKey previousLastPositionKey = linkedStandableMatrices[nextFreeStandableMatrixIndex.Item1][nextFreeStandableMatrixIndex.Item2];
                standableMatrices[ball.ballMatrixIndex.Item1][ball.ballMatrixIndex.Item2] = previousLastEntry;
                linkedStandableMatrices[ball.ballMatrixIndex.Item1][ball.ballMatrixIndex.Item2] = previousLastPositionKey;
                if (previousLastPositionKey != null)
                {
                    previousLastPositionKey.ballMatrixIndex = (ball.ballMatrixIndex.Item1, ball.ballMatrixIndex.Item2);
                }
            }
            if (nextFreeStandableMatrixIndex.Item1 < 0)
            {
                nextFreeStandableMatrixIndex.Item1 = 0;
                nextFreeStandableMatrixIndex.Item2 = 0;
                standableMatrices[0][0] = Matrix4x4.zero;
            }
        }
        else
        {
            nextFreeNonStandableMatrixIndex.Item2 -= 1;
            if (nextFreeNonStandableMatrixIndex.Item2 < 0)
            {
                nextFreeNonStandableMatrixIndex.Item1 -= 1;
                nextFreeNonStandableMatrixIndex.Item2 = batchSize - 1;
            }
            if (nextFreeNonStandableMatrixIndex.Item1 >= 0 && nextFreeNonStandableMatrixIndex.Item2 >= 0)
            {
                Matrix4x4 previousLastEntry = nonStandableMatrices[nextFreeNonStandableMatrixIndex.Item1][nextFreeNonStandableMatrixIndex.Item2];
                PositionKey previousLastPositionKey = linkedNonStandableMatrices[nextFreeNonStandableMatrixIndex.Item1][nextFreeNonStandableMatrixIndex.Item2];
                nonStandableMatrices[ball.ballMatrixIndex.Item1][ball.ballMatrixIndex.Item2] = previousLastEntry;
                linkedNonStandableMatrices[ball.ballMatrixIndex.Item1][ball.ballMatrixIndex.Item2] = previousLastPositionKey;
                if (previousLastPositionKey != null)
                {
                    previousLastPositionKey.ballMatrixIndex = (ball.ballMatrixIndex.Item1, ball.ballMatrixIndex.Item2);
                }
                nonStandableMatrices[nextFreeNonStandableMatrixIndex.Item1][nextFreeNonStandableMatrixIndex.Item2] = Matrix4x4.zero;
            }
            if (nextFreeNonStandableMatrixIndex.Item1 < 0)
            {
                nextFreeNonStandableMatrixIndex.Item1 = 0;
                nextFreeNonStandableMatrixIndex.Item2 = 0;
                nonStandableMatrices[0][0] = Matrix4x4.zero;
            }
        }

        ball.ballVisible = false;
        ball.ballMatrixIndex.Item1 = -1;
        ball.ballMatrixIndex.Item2 = -1;
    }

    // ------------------------------------------------------------------ fade

    private void SetBallAlphas()
    {
        if (Tunables.mode != Mode.FadeAway) return;

        // Effectively cap the alpha animation at 20 Hz.
        if (Time.time - lastAlphaChangeTime < 0.05f) return;
        lastAlphaChangeTime = Time.time;

        float previous = alpha;
        alpha = Mathf.Lerp(baseAlpha, 0f, Mathf.Clamp01((Time.time - (lastScanTime + 3)) / 3));

        if (Mathf.Abs(previous - alpha) > 0.0001f)
        {
            Color baseColor = standableMaterial.GetColor("_BaseColor");
            baseColor.a = alpha;
            standableMaterial.SetColor("_BaseColor", baseColor);
            standableRP.material = standableMaterial;

            baseColor = nonStandableMaterial.GetColor("_BaseColor");
            baseColor.a = alpha;
            nonStandableMaterial.SetColor("_BaseColor", baseColor);
            nonStandableRP.material = nonStandableMaterial;
        }

        if (alpha <= 0) ReturnAllBallsToPool();
    }
}
