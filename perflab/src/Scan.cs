using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace FootholdPerfLab;

public partial class PerfLabPlugin
{
    internal static int overallTotalCallsLastRender = 0;
    internal static int totalRaycastsEver = 0;

    private readonly List<Rect> _newAreasBuf = new(4);
    private readonly List<Rect> _expiredCacheKeepAreasBuf = new(4);
    private readonly List<Rect> _expiredRecheckAreasBuf = new(4);
    private readonly List<(int, int)> _cacheKeyBuf = new(4096);

    /// <summary>Terrain layer mask, resolved once instead of per raycast under OPT[micro].</summary>
    private static int cachedTerrainMask = 0;
    private static bool cachedTerrainMaskValid = false;

    // cos(30 deg) and cos(50 deg). A raycast normal is unit length, so comparing normal.y
    // against these is exactly equivalent to Vector3.Angle(Vector3.up, normal) < 30 / < 50,
    // without the acos.
    private const float COS_30 = 0.8660254f;
    private const float COS_50 = 0.6427876f;

    private const int MaxScratchDepth = 24;
    private static readonly Vector3[][] scratchByDepth = new Vector3[MaxScratchDepth][];

    private static int GetTerrainMask()
    {
        if (Tunables.optMicro)
        {
            if (!cachedTerrainMaskValid)
            {
                cachedTerrainMask = HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
                cachedTerrainMaskValid = true;
            }
            return cachedTerrainMask;
        }
        return HelperFunctions.GetMask(HelperFunctions.LayerType.TerrainMap);
    }

    // ------------------------------------------------------------------ pool teardown

    private void ReturnAllBallsToPool()
    {
        _cacheKeyBuf.Clear();
        foreach (var key in positionCache.Keys) _cacheKeyBuf.Add(key);
        foreach (var key in _cacheKeyBuf) RemoveBallsInVerticalRay(key.Item1, key.Item2);
    }

    private void RemoveBallsInVerticalRay(int xIndex, int zIndex, bool expireCache = true)
    {
        if (!positionCache.TryGetValue((xIndex, zIndex), out var yDict)) return;
        using var _prof = Prof.Measure();

        if (expireCache)
        {
            positionCache.Remove((xIndex, zIndex));
            yDict.ReturnToPool();
        }
        else
        {
            foreach (var cachedKey in yDict.list.Values)
            {
                if (cachedKey != null) ReturnBallToPool(cachedKey);
            }
        }
    }

    // ------------------------------------------------------------------ full rescan

    private IEnumerator RenderVisualizationCoroutine()
    {

        ReturnAllBallsToPool();
        lastScanTime = Time.time;
        float scanStart = Time.realtimeSinceStartup;

        totalCalls = 0;
        int overallTotalCalls = 0;

        // Upstream declares `int totalCalls = 0;` here, shadowing the static field that
        // DoRaycastRecursive actually increments. The local therefore stays at zero forever and
        // the budget check below never fires, so a full rescan runs the entire grid in a single
        // frame - a multi-hundred-millisecond hitch every time Toggle/Trigger/FadeAway fires.
        // OPT[frameBudget] checks the counter that is really being incremented.
        int upstreamShadowedCounter = 0;

        // constrain to grid, and quantize to avoid floating point drift
        nearestGridToCamera.x = (int)Mathf.Round(Mathf.Round(focalReferencePoint.x / freq) * freq * 10f);
        nearestGridToCamera.y = focalReferencePoint.y;
        nearestGridToCamera.z = (int)Mathf.Round(Mathf.Round(focalReferencePoint.z / freq) * freq * 10f);

        cameraFrustum = new FastFrustum(mainCamera, range);

        for (int x = -safeRange; x <= safeRange; x += safeFreq)
        {
            cameraFrustum.PrepX(x / 10f);
            for (int z = -safeRange; z <= safeRange; z += safeFreq)
            {
                cameraFrustum.PrepXZ(z / 10f);
                try
                {
                    CheckAndPlaceBallsInVerticalRay(nearestGridToCamera.x + x, nearestGridToCamera.y, nearestGridToCamera.z + z, false);
                }
                catch (Exception e)
                {
                    Logger.LogError(e);
                }

                int budget = Tunables.optFrameBudget ? totalCalls : upstreamShadowedCounter;
                if (budget >= maximumRaysPerFrame)
                {
                    overallTotalCalls += totalCalls;
                    totalCalls = 0;
                    yield return null;
                }
            }
        }

        overallTotalCalls += totalCalls;
        overallTotalCallsLastRender = overallTotalCalls;
        lastScanDurationMs = (Time.realtimeSinceStartup - scanStart) * 1000f;

        isVisualizationRunning = false;
    }

    // ------------------------------------------------------------------ incremental rescan

    private IEnumerator RenderChangedVisualizationCoroutine()
    {
        lastScanTime = Time.time;
        float scanStart = Time.realtimeSinceStartup;
        totalCalls = 0;
        int overallTotalCalls = 0;

        var (prevMinX, prevMaxX, prevMinZ, prevMaxZ) = cameraFrustum.GetFrequencyQuantizedXZFrustumBounds(freq);

        Rect oldArea = Rect.MinMaxRect(nearestGridToCamera.x - safeRange, nearestGridToCamera.z - safeRange,
                                       nearestGridToCamera.x + safeRange, nearestGridToCamera.z + safeRange);
        Rect oldCacheKeepArea = Rect.MinMaxRect(nearestGridToCamera.x - safeRange * 2, nearestGridToCamera.z - safeRange * 2,
                                                nearestGridToCamera.x + safeRange * 2, nearestGridToCamera.z + safeRange * 2);
        Rect oldRecheckArea = Rect.MinMaxRect(prevMinX, prevMinZ, prevMaxX, prevMaxZ);

        nearestGridToCamera.x = (int)Mathf.Round(Mathf.Round(focalReferencePoint.x / freq) * freq * 10f);
        nearestGridToCamera.y = focalReferencePoint.y;
        nearestGridToCamera.z = (int)Mathf.Round(Mathf.Round(focalReferencePoint.z / freq) * freq * 10f);

        cameraFrustum = new FastFrustum(mainCamera, range);

        var (minX, maxX, minZ, maxZ) = cameraFrustum.GetFrequencyQuantizedXZFrustumBounds(freq);

        Rect newArea = Rect.MinMaxRect(nearestGridToCamera.x - safeRange, nearestGridToCamera.z - safeRange,
                                       nearestGridToCamera.x + safeRange, nearestGridToCamera.z + safeRange);
        Rect newCacheKeepArea = Rect.MinMaxRect(nearestGridToCamera.x - safeRange * 2, nearestGridToCamera.z - safeRange * 2,
                                                nearestGridToCamera.x + safeRange * 2, nearestGridToCamera.z + safeRange * 2);
        Rect recheckArea = Rect.MinMaxRect(minX, minZ, maxX, maxZ);

        SubtractRect(newArea, oldArea, _newAreasBuf);
        SubtractRect(oldCacheKeepArea, newCacheKeepArea, _expiredCacheKeepAreasBuf);
        SubtractRect(oldRecheckArea, recheckArea, _expiredRecheckAreasBuf);

        PositionYList pCache = null;

        // 1. Newly-in-range columns: raycast them and place whatever is visible.
        foreach (var area in _newAreasBuf)
        {
            int axMax = (int)Mathf.Round(area.xMax);
            int ayMax = (int)Mathf.Round(area.yMax);

            for (int x = (int)Mathf.Round(area.xMin); x <= axMax; x += safeFreq)
            {
                cameraFrustum.PrepX(x / 10f);
                for (int z = (int)Mathf.Round(area.yMin); z <= ayMax; z += safeFreq)
                {
                    cameraFrustum.PrepXZ(z / 10f);
                    try { pCache = CheckCacheMiss(x, nearestGridToCamera.y, z); }
                    catch (Exception e) { Logger.LogError(e); }

                    if (totalCalls >= maximumRaysPerFrame)
                    {
                        overallTotalCalls += totalCalls;
                        totalCalls = 0;
                        yield return null;
                    }

                    try { PlaceBallsInVerticalRay(pCache, nearestGridToCamera.y, true); }
                    catch (Exception e) { Logger.LogError(e); }

                    if (totalCalls >= maximumRaysPerFrame)
                    {
                        overallTotalCalls += totalCalls;
                        totalCalls = 0;
                        yield return null;
                    }
                }
            }
        }

        // 2. Columns that fell outside the keep radius: drop their cache entirely.
        foreach (var area in _expiredCacheKeepAreasBuf)
        {
            int axMax = (int)Mathf.Round(area.xMax);
            int ayMax = (int)Mathf.Round(area.yMax);

            for (int x = (int)Mathf.Round(area.xMin); x <= axMax; x += safeFreq)
            {
                for (int z = (int)Mathf.Round(area.yMin); z <= ayMax; z += safeFreq)
                {
                    try { RemoveBallsInVerticalRay(x, z, true); }
                    catch (Exception e) { Logger.LogError(e); }

                    if (totalCalls >= maximumRaysPerFrame)
                    {
                        overallTotalCalls += totalCalls;
                        totalCalls = 0;
                        yield return null;
                    }
                }
            }
        }

        // 3. Columns that left the frustum: hide their balls but keep the cache.
        foreach (var area in _expiredRecheckAreasBuf)
        {
            int axMax = (int)Mathf.Round(area.xMax);
            int ayMax = (int)Mathf.Round(area.yMax);

            for (int x = (int)Mathf.Round(area.xMin); x <= axMax; x += safeFreq)
            {
                for (int z = (int)Mathf.Round(area.yMin); z <= ayMax; z += safeFreq)
                {
                    try { RemoveBallsInVerticalRay(x, z, false); }
                    catch (Exception e) { Logger.LogError(e); }

                    if (totalCalls >= maximumRaysPerFrame)
                    {
                        overallTotalCalls += totalCalls;
                        totalCalls = 0;
                        yield return null;
                    }
                }
            }
        }

        // 4. Everything currently in the frustum: refresh visibility.
        {
            int axMax = (int)Mathf.Round(recheckArea.xMax);
            int ayMax = (int)Mathf.Round(recheckArea.yMax);

            for (int x = (int)Mathf.Round(recheckArea.xMin); x <= axMax; x += safeFreq)
            {
                cameraFrustum.PrepX(x / 10f);
                for (int z = (int)Mathf.Round(recheckArea.yMin); z <= ayMax; z += safeFreq)
                {
                    try
                    {
                        cameraFrustum.PrepXZ(z / 10f);
                        pCache = CheckCacheMiss(x, nearestGridToCamera.y, z);
                    }
                    catch (Exception e) { Logger.LogError(e); }

                    if (totalCalls >= maximumRaysPerFrame)
                    {
                        overallTotalCalls += totalCalls;
                        totalCalls = 0;
                        yield return null;
                    }

                    try { PlaceBallsInVerticalRay(pCache, nearestGridToCamera.y, true); }
                    catch (Exception e) { Logger.LogError(e); }

                    if (totalCalls >= maximumRaysPerFrame)
                    {
                        overallTotalCalls += totalCalls;
                        totalCalls = 0;
                        yield return null;
                    }
                }
            }
        }

        overallTotalCalls += totalCalls;
        overallTotalCallsLastRender = overallTotalCalls;
        lastScanDurationMs = (Time.realtimeSinceStartup - scanStart) * 1000f;

        isVisualizationRunning = false;
    }

    internal static float lastScanDurationMs = 0f;

    // ------------------------------------------------------------------ geometry helper

    /// <summary>Splits `original` minus `cut` into up to four axis-aligned strips.</summary>
    public static void SubtractRect(Rect original, Rect cut, List<Rect> result)
    {
        result.Clear();

        float xMin = Mathf.Max(original.xMin, cut.xMin);
        float xMax = Mathf.Min(original.xMax, cut.xMax);
        float yMin = Mathf.Max(original.yMin, cut.yMin);
        float yMax = Mathf.Min(original.yMax, cut.yMax);

        if (xMax <= xMin || yMax <= yMin)
        {
            result.Add(original);
            return;
        }

        Rect cutArea = Rect.MinMaxRect(xMin, yMin, xMax, yMax);

        if (cutArea.yMin > original.yMin)
            result.Add(new Rect(original.xMin, original.yMin, original.width, cutArea.yMin - original.yMin));

        if (cutArea.yMax < original.yMax)
            result.Add(new Rect(original.xMin, cutArea.yMax, original.width, original.yMax - cutArea.yMax));

        if (cutArea.xMin > original.xMin)
            result.Add(new Rect(original.xMin, cutArea.yMin, cutArea.xMin - original.xMin, cutArea.height));

        if (cutArea.xMax < original.xMax)
            result.Add(new Rect(cutArea.xMax, cutArea.yMin, original.xMax - cutArea.xMax, cutArea.height));
    }

    // ------------------------------------------------------------------ per-column work

    private void CheckAndPlaceBallsInVerticalRay(int x, float y, int z, bool onlyInFrustum)
    {
        var pCache = CheckCacheMiss(x, y, z);
        PlaceBallsInVerticalRay(pCache, y, onlyInFrustum);
    }

    private void PlaceBallsInVerticalRay(PositionYList yDict, float y, bool onlyInFrustum)
    {
        if (yDict == null) return;
        using var _prof = Prof.Measure();

        foreach (var cachedKey in yDict.list.Values)
        {
            if (cachedKey == null) continue;

            bool inFrustum;
            if (onlyInFrustum)
            {
                inFrustum = cameraFrustum.PreppedYContains(cachedKey.position.y);
            }
            else
            {
                inFrustum = Mathf.Abs(y - cachedKey.position.y) <= range;
            }

            if (!cachedKey.ballVisible && inFrustum) PlaceBall(cachedKey);
            else if (cachedKey.ballVisible && !inFrustum) ReturnBallToPool(cachedKey);
        }
    }

    private PositionYList CheckCacheMiss(int x, float y, int z)
    {
        using var _prof = Prof.Measure();

        // OPT[wideCast]: upstream casts a band of +/-1.5x range and invalidates as soon as the
        // player is within 1x range of either end, so roughly half a range of vertical travel
        // forces the whole column to be re-cast. In a climbing game you are moving vertically
        // constantly. A taller band trades longer rays for far fewer re-casts.
        float halfBand = Tunables.optWideCast ? range * 3f : range * 1.5f;

        if (!positionCache.TryGetValue((x, z), out PositionYList pCache) || pCache == null ||
            pCache.rayTop < y + range || pCache.rayBottom > y - range)
        {
            if (pCache != null)
            {
                positionCache.Remove((x, z));
                pCache.ReturnToPool();
            }

            pCache = PositionYList.GetNew();

            // Cast the whole vertical line once and cache every hit for this (x,z). Stopping
            // just above y=0 keeps the shallow water floor out of the results.
            // x/z are scaled up by 10 for integer grid indexing.
            Vector3 from = new(x / 10f, y + halfBand, z / 10f);
            Vector3 to = from + Vector3.down * (halfBand * 2f);

            pCache.rayTop = from.y;
            pCache.rayBottom = to.y;

            DoRaycastRecursive(pCache, from, to, 0);

            positionCache[(x, z)] = pCache;
        }
        return pCache;
    }

    /// <summary>
    /// Casts one downward ray through a column and records every qualifying hit. When the ray
    /// passes through a non-convex mesh it recurses from just below each such hit, because a
    /// single ray only reports the first surface of a given collider and would miss standable
    /// ledges inside an indent.
    /// </summary>
    private void DoRaycastRecursive(PositionYList pCache, Vector3 from, Vector3 to, int depth)
    {
        Vector3[] extraRaycastsNeeded;
        if (Tunables.optNoAlloc && depth < MaxScratchDepth)
        {
            // OPT[noAlloc]: upstream allocates a fresh Vector3[100] (1.2 KB) here on every
            // column at every recursion level. A full scan touches well over a thousand
            // columns, so this is megabytes of garbage per scan - felt as stutter, not as a
            // lower average frame rate. Recursion rules out a single shared buffer, so index
            // one per depth.
            extraRaycastsNeeded = scratchByDepth[depth] ??= new Vector3[100];
        }
        else
        {
            extraRaycastsNeeded = new Vector3[100];
        }

        int totalExtraRaycasts = 0;

        float rayLength = Tunables.optMicro ? (from.y - to.y) : Vector3.Distance(from, to);

        int hitcount = Physics.RaycastNonAlloc(from, Vector3.down, _terrainHitBuffer, rayLength,
                                               GetTerrainMask(), QueryTriggerInteraction.UseGlobal);

        for (int i = 0; i < hitcount; i++)
        {
            totalCalls++;
            totalRaycastsEver++;

            RaycastHit raycastHit = _terrainHitBuffer[i];

            if (!raycastHit.transform) continue;
            if (raycastHit.point.y < 0.5f) continue; // ignore surfaces below sea level

            if (!_collisionModifierCache.TryGetValue(raycastHit.collider, out CollisionModifier component))
            {
                component = raycastHit.collider.GetComponent<CollisionModifier>();
                _collisionModifierCache[raycastHit.collider] = component;
            }
            if (component && !component.standable) continue;

            if (detectConcave && totalExtraRaycasts < 100)
            {
                MeshCollider mc = raycastHit.collider as MeshCollider;
                if (mc && !mc.convex)
                {
                    extraRaycastsNeeded[totalExtraRaycasts] = raycastHit.point;
                    totalExtraRaycasts++;
                }
            }

            int quantizedY = (int)Mathf.Round(raycastHit.point.y * 10f);
            if (pCache.list.ContainsKey(quantizedY)) continue;

            bool standableHere;
            if (Tunables.optMicro)
            {
                // OPT[micro]: Vector3.Angle runs an acos per hit; the normal is unit length so
                // comparing its y against cos(30)/cos(50) is exactly equivalent.
                float ny = raycastHit.normal.y;
                if (ny > COS_30) continue;   // flat enough to stand on anyway
                standableHere = ny > COS_50;
            }
            else
            {
                float angle = Vector3.Angle(Vector3.up, raycastHit.normal);
                if (angle < 30f) continue;
                standableHere = angle < 50f;
            }

            pCache.list.Add(quantizedY, PositionKey.GetNew(
                raycastHit.point.x, raycastHit.point.y, raycastHit.point.z, standableHere));
        }

        if (!detectConcave) return;

        for (int i = 0; i < totalExtraRaycasts; i++)
        {
            var line = extraRaycastsNeeded[i];

            float closestY = to.y;
            PositionKey closestPoint = null;

            foreach (var position in pCache.list.Values)
            {
                if (position == null) continue;
                // Casting top-down, so a higher y is nearer the start point.
                if (position.position.y > closestY && position.position.y < line.y)
                {
                    closestY = position.position.y;
                    closestPoint = position;
                }
            }

            if (closestPoint == null) continue;

            Vector3 newFrom = line + Vector3.down * 0.5f;
            Vector3 newTo = closestPoint.position + Vector3.up * 0.1f;

            if (newTo.y >= newFrom.y) continue; // sanity check

            // Resume just below this hit and stop just above the next known point below it.
            DoRaycastRecursive(pCache, newFrom, newTo, depth + 1);
        }
    }
}
