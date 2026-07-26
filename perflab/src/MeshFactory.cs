using System.Collections.Generic;
using UnityEngine;

namespace FootholdPerfLab;

/// <summary>
/// Builds the low-poly indicator meshes procedurally at runtime, so swapping geometry
/// needs no asset bundle rebuild.
///
/// Every mesh is generated at the same nominal radius as Unity's builtin sphere (0.5, so
/// diameter 1.0 before the mod's 0.1 scale), then multiplied by a per-shape compensation
/// factor. Without that, a shape whose faces cut inside the circumsphere - an octahedron
/// most of all - reads as visibly smaller than the sphere it replaces, which would make
/// any A/B comparison unfair.
/// </summary>
internal static class MeshFactory
{
    private const float R = 0.5f;

    private static readonly Dictionary<MeshKind, Mesh> cache = new();

    public static int TriangleCount(MeshKind kind) => kind switch
    {
        MeshKind.Sphere768 => 768,
        MeshKind.Ico80 => 80,
        MeshKind.Ico20 => 20,
        MeshKind.Cube12 => 12,
        MeshKind.Octa8 => 8,
        MeshKind.Tetra4 => 4,
        MeshKind.Billboard6 => 6,
        _ => 0,
    };

    /// <summary>True for meshes that must be re-oriented toward the camera every frame.</summary>
    public static bool IsBillboard(MeshKind kind) => kind == MeshKind.Billboard6;

    public static Mesh Get(MeshKind kind)
    {
        if (cache.TryGetValue(kind, out var m) && m != null) return m;

        m = kind switch
        {
            MeshKind.Sphere768 => Resources.GetBuiltinResource<Mesh>("Sphere.fbx"),
            MeshKind.Ico80 => BuildIcosphere(1, 1.02f),
            MeshKind.Ico20 => BuildIcosphere(0, 1.10f),
            MeshKind.Cube12 => BuildCube(1.00f),
            MeshKind.Octa8 => BuildOctahedron(1.25f),
            MeshKind.Tetra4 => BuildTetrahedron(1.60f),
            MeshKind.Billboard6 => BuildBillboard(1.00f),
            _ => Resources.GetBuiltinResource<Mesh>("Sphere.fbx"),
        };

        if (m != null)
        {
            m.name = "FootholdPerfLab_" + kind;
            cache[kind] = m;
        }
        return m;
    }

    public static void Clear()
    {
        foreach (var kv in cache)
        {
            // Never destroy the builtin sphere - it is owned by Unity, not by us.
            if (kv.Key != MeshKind.Sphere768 && kv.Value != null) Object.Destroy(kv.Value);
        }
        cache.Clear();
    }

    // ---------------------------------------------------------------- icosphere

    private static readonly float T = (1f + Mathf.Sqrt(5f)) * 0.5f;

    private static Mesh BuildIcosphere(int subdivisions, float sizeCompensation)
    {
        var verts = new List<Vector3>
        {
            new(-1,  T,  0), new( 1,  T,  0), new(-1, -T,  0), new( 1, -T,  0),
            new( 0, -1,  T), new( 0,  1,  T), new( 0, -1, -T), new( 0,  1, -T),
            new( T,  0, -1), new( T,  0,  1), new(-T,  0, -1), new(-T,  0,  1),
        };
        for (int i = 0; i < verts.Count; i++) verts[i] = verts[i].normalized;

        var tris = new List<int>
        {
            0, 11, 5,  0, 5, 1,   0, 1, 7,   0, 7, 10,  0, 10, 11,
            1, 5, 9,   5, 11, 4,  11, 10, 2, 10, 7, 6,  7, 1, 8,
            3, 9, 4,   3, 4, 2,   3, 2, 6,   3, 6, 8,   3, 8, 9,
            4, 9, 5,   2, 4, 11,  6, 2, 10,  8, 6, 7,   9, 8, 1,
        };

        for (int s = 0; s < subdivisions; s++)
        {
            var midpoints = new Dictionary<long, int>();
            var next = new List<int>(tris.Count * 4);

            int Midpoint(int a, int b)
            {
                long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                if (midpoints.TryGetValue(key, out int idx)) return idx;
                idx = verts.Count;
                verts.Add(((verts[a] + verts[b]) * 0.5f).normalized);
                midpoints[key] = idx;
                return idx;
            }

            for (int i = 0; i < tris.Count; i += 3)
            {
                int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                int ab = Midpoint(a, b), bc = Midpoint(b, c), ca = Midpoint(c, a);
                next.AddRange(new[] { a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca });
            }
            tris = next;
        }

        return BuildConvex(verts, tris, R * sizeCompensation);
    }

    // ---------------------------------------------------------------- platonics

    private static Mesh BuildOctahedron(float sizeCompensation)
    {
        var verts = new List<Vector3>
        {
            new( 1, 0, 0), new(-1, 0, 0),
            new( 0, 1, 0), new( 0,-1, 0),
            new( 0, 0, 1), new( 0, 0,-1),
        };
        var tris = new List<int>
        {
            0, 2, 4,  2, 1, 4,  1, 3, 4,  3, 0, 4,
            2, 0, 5,  1, 2, 5,  3, 1, 5,  0, 3, 5,
        };
        return BuildConvex(verts, tris, R * sizeCompensation);
    }

    private static Mesh BuildTetrahedron(float sizeCompensation)
    {
        var verts = new List<Vector3>
        {
            new( 1,  1,  1), new( 1, -1, -1), new(-1,  1, -1), new(-1, -1,  1),
        };
        for (int i = 0; i < verts.Count; i++) verts[i] = verts[i].normalized;

        var tris = new List<int> { 0, 1, 2,  0, 2, 3,  0, 3, 1,  1, 3, 2 };
        return BuildConvex(verts, tris, R * sizeCompensation);
    }

    /// <summary>
    /// Normalizes vertices onto the unit sphere, fixes triangle winding so every face points
    /// away from the origin, and uses the position as the (smooth) normal - which is exactly
    /// right for a shape inscribed in a sphere and makes a 20-triangle icosahedron read as
    /// round rather than faceted at indicator scale.
    /// </summary>
    private static Mesh BuildConvex(List<Vector3> verts, List<int> tris, float radius)
    {
        var positions = new Vector3[verts.Count];
        var normals = new Vector3[verts.Count];
        for (int i = 0; i < verts.Count; i++)
        {
            Vector3 n = verts[i].normalized;
            normals[i] = n;
            positions[i] = n * radius;
        }

        var idx = new int[tris.Count];
        for (int i = 0; i < tris.Count; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            Vector3 faceNormal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            Vector3 centroid = (positions[a] + positions[b] + positions[c]) / 3f;
            if (Vector3.Dot(faceNormal, centroid) < 0f) (b, c) = (c, b); // flip inward-facing winding
            idx[i] = a; idx[i + 1] = b; idx[i + 2] = c;
        }

        var mesh = new Mesh { vertices = positions, normals = normals, triangles = idx };
        mesh.RecalculateBounds();
        mesh.UploadMeshData(true); // mark no-longer-readable: frees the managed-side copy
        return mesh;
    }

    private static Mesh BuildCube(float sizeCompensation)
    {
        float h = R * sizeCompensation;

        Vector3[] faceNormals =
        {
            Vector3.forward, Vector3.back, Vector3.up, Vector3.down, Vector3.right, Vector3.left,
        };

        var positions = new Vector3[24];
        var normals = new Vector3[24];
        var tris = new int[36];

        for (int f = 0; f < 6; f++)
        {
            Vector3 n = faceNormals[f];
            // Any two axes perpendicular to the face normal give a valid quad basis.
            Vector3 u = new Vector3(n.y, n.z, n.x);
            Vector3 v = Vector3.Cross(n, u);

            int b = f * 4;
            positions[b + 0] = (n - u - v) * h;
            positions[b + 1] = (n + u - v) * h;
            positions[b + 2] = (n + u + v) * h;
            positions[b + 3] = (n - u + v) * h;
            for (int i = 0; i < 4; i++) normals[b + i] = n;

            int t = f * 6;
            // Winding chosen so the face normal points outward under Unity's convention.
            bool flip = Vector3.Dot(Vector3.Cross(positions[b + 1] - positions[b + 0],
                                                  positions[b + 2] - positions[b + 0]), n) < 0f;
            if (flip)
            {
                tris[t + 0] = b + 0; tris[t + 1] = b + 2; tris[t + 2] = b + 1;
                tris[t + 3] = b + 0; tris[t + 4] = b + 3; tris[t + 5] = b + 2;
            }
            else
            {
                tris[t + 0] = b + 0; tris[t + 1] = b + 1; tris[t + 2] = b + 2;
                tris[t + 3] = b + 0; tris[t + 4] = b + 2; tris[t + 5] = b + 3;
            }
        }

        var mesh = new Mesh { vertices = positions, normals = normals, triangles = tris };
        mesh.RecalculateBounds();
        mesh.UploadMeshData(true);
        return mesh;
    }

    // ---------------------------------------------------------------- billboard

    /// <summary>
    /// A flat octagon in the local XY plane, drawn as a 6-triangle fan. Rendered with the
    /// same camera-facing rotation for every instance it is a perfect circle from any angle
    /// at 128x fewer triangles than the sphere. Normals are splayed outward so it still
    /// shades like a hemisphere under a lit shader; the material sets Cull Off for it, so
    /// winding does not matter.
    /// </summary>
    private static Mesh BuildBillboard(float sizeCompensation)
    {
        const int sides = 8;
        float r = R * sizeCompensation;

        var positions = new Vector3[sides];
        var normals = new Vector3[sides];
        for (int i = 0; i < sides; i++)
        {
            float a = i * Mathf.PI * 2f / sides;
            float x = Mathf.Cos(a), y = Mathf.Sin(a);
            positions[i] = new Vector3(x * r, y * r, 0f);
            normals[i] = new Vector3(x, y, -1.2f).normalized;
        }

        var tris = new int[(sides - 2) * 3];
        for (int i = 0; i < sides - 2; i++)
        {
            tris[i * 3 + 0] = 0;
            tris[i * 3 + 1] = i + 1;
            tris[i * 3 + 2] = i + 2;
        }

        var mesh = new Mesh { vertices = positions, normals = normals, triangles = tris };
        mesh.RecalculateBounds();
        mesh.UploadMeshData(true);
        return mesh;
    }
}
