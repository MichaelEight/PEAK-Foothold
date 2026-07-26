using System.Collections.Generic;
using UnityEngine;

namespace FootholdPerfLab;

public partial class PerfLabPlugin
{
    /// <summary>
    /// One indicator: a world position, whether it counts as standable, and - when visible -
    /// which slot of which instancing batch currently holds its transform. Pooled, because a
    /// continuous scan churns through tens of thousands of these.
    /// </summary>
    internal class PositionKey
    {
        private static readonly Queue<PositionKey> pool = new();
        public static int PoolCount => pool.Count;
        private const int poolSize = 40000;
        public static int totalAllocations = 0;
        public static int totalInUse = 0;

        private bool isInUse = false;

        public Vector3 position;
        public bool standable;
        public Matrix4x4 matrix;
        public bool ballVisible = false;
        public (int, int) ballMatrixIndex = (-1, -1);

        static PositionKey()
        {
            for (int i = 0; i < poolSize; i++)
            {
                pool.Enqueue(new PositionKey());
                totalAllocations++;
            }
        }

        private PositionKey() { }

        public static PositionKey GetNew(float x, float y, float z, bool standable)
        {
            if (pool.Count <= 0)
            {
                for (int i = 0; i < poolSize / 5; i++)
                {
                    pool.Enqueue(new PositionKey());
                    totalAllocations++;
                }
            }
            PositionKey drop = pool.Dequeue();
            drop.position = new Vector3(x, y, z);
            // OPT[micro]: upstream builds the TRS here and PlaceBall immediately recomputes
            // and overwrites it, so every allocation does one full matrix build of dead work.
            if (!Tunables.optMicro)
            {
                drop.matrix = Matrix4x4.TRS(drop.position, Quaternion.identity, scale);
            }
            drop.standable = standable;
            drop.ballVisible = false;
            drop.isInUse = true;
            totalInUse++;
            return drop;
        }

        public void ReturnToPool()
        {
            if (isInUse == false) return;

            ReturnBallToPool(this);
            position = Vector3.zero;
            standable = false;
            ballVisible = false;
            isInUse = false;
            pool.Enqueue(this);
            totalInUse--;
        }
    }

    /// <summary>
    /// Every indicator found in one vertical (x,z) column, keyed by quantized Y, plus the
    /// vertical extent the column was actually cast over so we know when the cache no longer
    /// covers where the player is.
    /// </summary>
    internal class PositionYList
    {
        private static readonly Queue<PositionYList> pool = new();
        public static int PoolCount => pool.Count;
        private const int poolSize = 10000;
        public static int totalAllocations = 0;
        public static int totalInUse = 0;

        public readonly Dictionary<int, PositionKey> list = new();
        private bool isInUse = false;
        public float rayTop = 0;
        public float rayBottom = 0;

        static PositionYList()
        {
            for (int i = 0; i < poolSize; i++)
            {
                pool.Enqueue(new PositionYList());
                totalAllocations++;
            }
        }

        private PositionYList() { }

        public static PositionYList GetNew()
        {
            if (pool.Count <= 0)
            {
                for (int i = 0; i < poolSize / 5; i++)
                {
                    pool.Enqueue(new PositionYList());
                    totalAllocations++;
                }
            }
            PositionYList drop = pool.Dequeue();
            drop.list.Clear();
            drop.isInUse = true;
            totalInUse++;
            return drop;
        }

        public void ReturnToPool()
        {
            if (isInUse == false) return;

            totalInUse--;
            isInUse = false;

            foreach (var pk in list.Values)
            {
                if (pk != null) pk.ReturnToPool();
            }

            list.Clear();
            pool.Enqueue(this);
        }
    }

    /// <summary>
    /// Hand-rolled frustum. PrepX/PrepXZ hoist the per-column work out of the innermost Y
    /// loop, so testing many candidate Y values in one column costs only a few multiply-adds
    /// each.
    /// </summary>
    public struct FastFrustum
    {
        public Vector3 camPos;
        public Vector3 forward;
        public Vector3 right;
        public Vector3 up;

        public float near;
        public float far;

        public float nearSqr;
        public float farSqr;

        public float tanHalfVertFov;
        public float tanHalfHorFov;

        public FastFrustum(Camera cam, float farClipPlaneOverride = -1f)
        {
            Transform t = cam.transform;

            camPos = t.position;
            forward = t.forward;
            right = t.right;
            up = t.up;

            near = cam.nearClipPlane;
            far = cam.farClipPlane;

            nearSqr = near * near;
            farSqr = far * far;

            if (farClipPlaneOverride > 0f)
            {
                far = farClipPlaneOverride;
            }

            float halfVertRad = 0.5f * cam.fieldOfView * Mathf.Deg2Rad;
            tanHalfVertFov = Mathf.Tan(halfVertRad);
            tanHalfHorFov = tanHalfVertFov * cam.aspect;
        }

        float XPrepZ, XZPrepZ, XPrepX, XZPrepX, XPrepY, XZPrepY;
        float XPrepDistance, XZPrepDistance;

        public void PrepX(float x)
        {
            x -= camPos.x;
            XPrepZ = x * forward.x;
            XPrepX = x * right.x;
            XPrepY = x * up.x;

            XPrepDistance = x * x;
        }

        public void PrepXZ(float z)
        {
            z -= camPos.z;
            XZPrepZ = XPrepZ + (z * forward.z);
            XZPrepX = XPrepX + (z * right.z);
            XZPrepY = XPrepY + (z * up.z);

            XZPrepDistance = XPrepDistance + (z * z);
        }

        public bool PreppedYContains(float pointY)
        {
            pointY -= camPos.y;

            // Approximate distance along camera forward. Cheap enough to short-circuit on
            // before the true distance check below.
            float z = XZPrepZ + (pointY * forward.y);
            if (z < near || z > far)
                return false;

            float x = XZPrepX + (pointY * right.y);
            float maxX = z * tanHalfHorFov;
            if (Mathf.Abs(x) > maxX) return false;

            float y = XZPrepY + (pointY * up.y);
            float maxY = z * tanHalfVertFov;
            if (Mathf.Abs(y) > maxY) return false;

            // True pythagoras distance from camera - a real far *plane* looked fish-eyed at
            // these short ranges, so the far clip is spherical instead.
            float distSqr = XZPrepDistance + (pointY * pointY);
            if (distSqr < nearSqr || distSqr > farSqr)
                return false;

            return true;
        }

        /// <summary>
        /// Grid-restricted quantized axis-aligned bounding box of the frustum projected onto
        /// the XZ plane.
        /// </summary>
        public (int, int, int, int) GetFrequencyQuantizedXZFrustumBounds(float freq)
        {
            var (minX, maxX, minZ, maxZ) = GetXZFrustumBounds();
            int qMinX = (int)Mathf.Round(Mathf.Round(minX / freq) * freq * 10f);
            int qMaxX = (int)Mathf.Round(Mathf.Round(maxX / freq) * freq * 10f);
            int qMinZ = (int)Mathf.Round(Mathf.Round(minZ / freq) * freq * 10f);
            int qMaxZ = (int)Mathf.Round(Mathf.Round(maxZ / freq) * freq * 10f);

            return (qMinX, qMaxX, qMinZ, qMaxZ);
        }

        public (float, float, float, float) GetXZFrustumBounds()
        {
            float nearHalfHeight = near * tanHalfVertFov;
            float nearHalfWidth = near * tanHalfHorFov;

            float farHalfHeight = far * tanHalfVertFov;
            float farHalfWidth = far * tanHalfHorFov;

            Vector3 centerNear = camPos + forward * near;
            Vector3 centerFar = camPos + forward * far;

            Vector3 nearTL = centerNear + up * nearHalfHeight - right * nearHalfWidth;
            Vector3 nearTR = centerNear + up * nearHalfHeight + right * nearHalfWidth;
            Vector3 nearBL = centerNear - up * nearHalfHeight - right * nearHalfWidth;
            Vector3 nearBR = centerNear - up * nearHalfHeight + right * nearHalfWidth;

            Vector3 farTL = centerFar + up * farHalfHeight - right * farHalfWidth;
            Vector3 farTR = centerFar + up * farHalfHeight + right * farHalfWidth;
            Vector3 farBL = centerFar - up * farHalfHeight - right * farHalfWidth;
            Vector3 farBR = centerFar - up * farHalfHeight + right * farHalfWidth;

            float minX = float.PositiveInfinity;
            float maxX = float.NegativeInfinity;
            float minZ = float.PositiveInfinity;
            float maxZ = float.NegativeInfinity;

            void Encapsulate(Vector3 p)
            {
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.z > maxZ) maxZ = p.z;
            }

            Encapsulate(nearTL); Encapsulate(nearTR); Encapsulate(nearBL); Encapsulate(nearBR);
            Encapsulate(farTL); Encapsulate(farTR); Encapsulate(farBL); Encapsulate(farBR);

            return (minX, maxX, minZ, maxZ);
        }
    }

    internal struct SafeXZ
    {
        public int x;
        public float y;
        public int z;
    }
}
