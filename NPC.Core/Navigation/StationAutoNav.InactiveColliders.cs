using System.Collections.Generic;
using UnityEngine;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    /// <summary>
    /// Cached collider bounds for a room whose ContentParent is currently disabled (culled).
    /// Used strictly for provisional sampling so we never place nodes inside unstreamed furniture
    /// and never force SetContentEnabled(true) behind the game's back.
    /// </summary>
    private sealed class InactiveRoomColliders
    {
        private enum ShapeKind : byte
        {
            Box,
            Sphere,
            Capsule,
            MeshBounds
        }

        private readonly struct Shape
        {
            public readonly ShapeKind Kind;
            public readonly Vector3 AabbMin;
            public readonly Vector3 AabbMax;
            public readonly Matrix4x4 StationToLocal;
            public readonly Vector3 LocalCenter;
            public readonly Vector3 LocalSizeOrParams; // Box/Mesh: size; Sphere: (r,0,0); Capsule: (r,h,dir)
            public readonly string Name;

            public Shape(ShapeKind kind, Vector3 aabbMin, Vector3 aabbMax, Matrix4x4 stationToLocal,
                Vector3 localCenter, Vector3 localSizeOrParams, string name)
            {
                Kind = kind;
                AabbMin = aabbMin;
                AabbMax = aabbMax;
                StationToLocal = stationToLocal;
                LocalCenter = localCenter;
                LocalSizeOrParams = localSizeOrParams;
                Name = name;
            }
        }

        private const float CellSize = 2.0f;
        private readonly List<Shape> shapes = [];
        private readonly Dictionary<Vector2Int, List<int>> buckets = [];
        private Vector3 roomMin;
        private Vector3 roomMax;
        private bool hasShapes;

        internal int Count => shapes.Count;

        internal void Clear()
        {
            shapes.Clear();
            buckets.Clear();
            hasShapes = false;
        }

        internal void Build(Room room, Transform stationTransform, int probeLayers)
        {
            Clear();
            if (room == null) return;
            Transform? content = room.ContentParent;
            if (content == null) return;

            Matrix4x4 worldToStation = stationTransform.worldToLocalMatrix;
            Collider[] found = content.GetComponentsInChildren<Collider>(true);
            Vector3 minAll = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 maxAll = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

            for (int i = 0; i < found.Length; i++)
            {
                Collider col = found[i];
                if (col == null || !col.enabled || col.isTrigger || col is CharacterController) continue;
                GameObject go = col.gameObject;
                if (((1 << go.layer) & probeLayers) == 0) continue;
                if (!IsActiveUnderContent(col.transform, content)) continue;

                ShapeKind kind;
                Vector3 localCenter;
                Vector3 localParams;
                if (col is BoxCollider box)
                {
                    kind = ShapeKind.Box;
                    localCenter = box.center;
                    localParams = box.size;
                }
                else if (col is SphereCollider sphere)
                {
                    kind = ShapeKind.Sphere;
                    localCenter = sphere.center;
                    localParams = new Vector3(sphere.radius, 0f, 0f);
                }
                else if (col is CapsuleCollider capsule)
                {
                    kind = ShapeKind.Capsule;
                    localCenter = capsule.center;
                    localParams = new Vector3(capsule.radius, capsule.height, capsule.direction);
                }
                else if (col is MeshCollider mesh && mesh.sharedMesh != null)
                {
                    Bounds mb = mesh.sharedMesh.bounds;
                    kind = ShapeKind.MeshBounds;
                    localCenter = mb.center;
                    localParams = mb.size;
                }
                else
                {
                    continue;
                }

                Matrix4x4 localToStation = worldToStation * col.transform.localToWorldMatrix;
                Matrix4x4 stationToLocal = localToStation.inverse;
                Vector3 half = kind switch
                {
                    ShapeKind.Sphere => Vector3.one * localParams.x,
                    ShapeKind.Capsule => CapsuleLocalExtents(localParams),
                    _ => localParams * 0.5f
                };

                // Transform the 8 local AABB corners into station-local space for a tight broad-phase AABB.
                Vector3 bMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                Vector3 bMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
                for (int cx = -1; cx <= 1; cx += 2)
                {
                    for (int cy = -1; cy <= 1; cy += 2)
                    {
                        for (int cz = -1; cz <= 1; cz += 2)
                        {
                            Vector3 corner = localCenter + new Vector3(half.x * cx, half.y * cy, half.z * cz);
                            Vector3 sCorner = localToStation.MultiplyPoint3x4(corner);
                            bMin = Vector3.Min(bMin, sCorner);
                            bMax = Vector3.Max(bMax, sCorner);
                        }
                    }
                }

                int shapeIndex = shapes.Count;
                shapes.Add(new Shape(kind, bMin, bMax, stationToLocal, localCenter, localParams, go.name));
                minAll = Vector3.Min(minAll, bMin);
                maxAll = Vector3.Max(maxAll, bMax);

                int x0 = Mathf.FloorToInt(bMin.x / CellSize);
                int x1 = Mathf.FloorToInt(bMax.x / CellSize);
                int z0 = Mathf.FloorToInt(bMin.z / CellSize);
                int z1 = Mathf.FloorToInt(bMax.z / CellSize);
                // Guard against degenerate giant meshes exploding bucket insertions.
                if ((x1 - x0 + 1) * (z1 - z0 + 1) > 64) continue;

                for (int x = x0; x <= x1; x++)
                {
                    for (int z = z0; z <= z1; z++)
                    {
                        Vector2Int key = new(x, z);
                        if (!buckets.TryGetValue(key, out List<int>? list))
                        {
                            list = [];
                            buckets[key] = list;
                        }
                        list.Add(shapeIndex);
                    }
                }
            }

            if (shapes.Count > 0)
            {
                roomMin = minAll;
                roomMax = maxAll;
                hasShapes = true;
            }
        }

        private static bool IsActiveUnderContent(Transform t, Transform content)
        {
            Transform? cur = t;
            while (cur != null && cur != content)
            {
                if (!cur.gameObject.activeSelf) return false;
                cur = cur.parent;
            }
            return cur == content;
        }

        private static Vector3 CapsuleLocalExtents(Vector3 p)
        {
            float r = p.x;
            float halfH = Mathf.Max(r, p.y * 0.5f);
            return (int)p.z switch
            {
                0 => new Vector3(halfH, r, r),
                2 => new Vector3(r, r, halfH),
                _ => new Vector3(r, halfH, r)
            };
        }

        internal bool IntersectsCapsule(Vector3 localBottom, Vector3 localTop, float radius, out string? hitName)
        {
            hitName = null;
            if (!hasShapes) return false;

            float cMinX = Mathf.Min(localBottom.x, localTop.x) - radius;
            float cMaxX = Mathf.Max(localBottom.x, localTop.x) + radius;
            float cMinY = Mathf.Min(localBottom.y, localTop.y) - radius;
            float cMaxY = Mathf.Max(localBottom.y, localTop.y) + radius;
            float cMinZ = Mathf.Min(localBottom.z, localTop.z) - radius;
            float cMaxZ = Mathf.Max(localBottom.z, localTop.z) + radius;

            if (cMaxX < roomMin.x || cMinX > roomMax.x ||
                cMaxY < roomMin.y || cMinY > roomMax.y ||
                cMaxZ < roomMin.z || cMinZ > roomMax.z)
            {
                return false;
            }

            int x0 = Mathf.FloorToInt(cMinX / CellSize);
            int x1 = Mathf.FloorToInt(cMaxX / CellSize);
            int z0 = Mathf.FloorToInt(cMinZ / CellSize);
            int z1 = Mathf.FloorToInt(cMaxZ / CellSize);

            for (int x = x0; x <= x1; x++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    if (!buckets.TryGetValue(new Vector2Int(x, z), out List<int>? list)) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        Shape s = shapes[list[i]];
                        if (cMaxX < s.AabbMin.x || cMinX > s.AabbMax.x ||
                            cMaxY < s.AabbMin.y || cMinY > s.AabbMax.y ||
                            cMaxZ < s.AabbMin.z || cMinZ > s.AabbMax.z)
                        {
                            continue;
                        }

                        if (!TestShape(s, localBottom, localTop, radius)) continue;
                        hitName = s.Name;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TestShape(in Shape s, Vector3 stationBottom, Vector3 stationTop, float radius)
        {
            Vector3 a = s.StationToLocal.MultiplyPoint3x4(stationBottom);
            Vector3 b = s.StationToLocal.MultiplyPoint3x4(stationTop);
            // Scale radius conservatively by the transform's max local scale factor.
            Vector3 sx = s.StationToLocal.MultiplyVector(Vector3.right);
            Vector3 sz = s.StationToLocal.MultiplyVector(Vector3.forward);
            float localRadius = radius * Mathf.Max(sx.magnitude, sz.magnitude);

            switch (s.Kind)
            {
                case ShapeKind.Sphere:
                    {
                        float dist = SegmentPointDistance(a, b, s.LocalCenter);
                        return dist <= s.LocalSizeOrParams.x + localRadius;
                    }
                case ShapeKind.Capsule:
                    {
                        float cr = s.LocalSizeOrParams.x;
                        float ch = Mathf.Max(cr * 2f, s.LocalSizeOrParams.y);
                        float segHalf = ch * 0.5f - cr;
                        Vector3 axis = (int)s.LocalSizeOrParams.z switch
                        {
                            0 => Vector3.right,
                            2 => Vector3.forward,
                            _ => Vector3.up
                        };
                        float dist = SegmentSegmentDistance(a, b, s.LocalCenter - axis * segHalf, s.LocalCenter + axis * segHalf);
                        return dist <= cr + localRadius;
                    }
                default:
                    {
                        // Box / MeshBounds: test 3 points along the capsule axis (bottom, mid, top) against expanded OBB.
                        Vector3 half = s.LocalSizeOrParams * 0.5f;
                        Vector3 expand = new(half.x + localRadius, half.y + localRadius, half.z + localRadius);
                        Vector3 min = s.LocalCenter - expand;
                        Vector3 max = s.LocalCenter + expand;
                        Vector3 mid = (a + b) * 0.5f;
                        return Inside(a, min, max) || Inside(mid, min, max) || Inside(b, min, max) ||
                               SegmentIntersectsAabb(a, b, min, max);
                    }
            }
        }

        private static bool Inside(Vector3 p, Vector3 min, Vector3 max) =>
            p.x >= min.x && p.x <= max.x && p.y >= min.y && p.y <= max.y && p.z >= min.z && p.z <= max.z;

        private static bool SegmentIntersectsAabb(Vector3 a, Vector3 b, Vector3 min, Vector3 max)
        {
            Vector3 d = b - a;
            float tMin = 0f, tMax = 1f;
            if (!Slab(a.x, d.x, min.x, max.x, ref tMin, ref tMax)) return false;
            if (!Slab(a.y, d.y, min.y, max.y, ref tMin, ref tMax)) return false;
            return Slab(a.z, d.z, min.z, max.z, ref tMin, ref tMax);
        }

        private static bool Slab(float origin, float dir, float min, float max, ref float tMin, ref float tMax)
        {
            if (Mathf.Abs(dir) < 1e-6f) return origin >= min && origin <= max;
            float inv = 1f / dir;
            float t1 = (min - origin) * inv;
            float t2 = (max - origin) * inv;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tMin) tMin = t1;
            if (t2 < tMax) tMax = t2;
            return tMin <= tMax;
        }

        private static float SegmentPointDistance(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float lenSqr = ab.sqrMagnitude;
            float t = lenSqr > 1e-6f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSqr) : 0f;
            return Vector3.Distance(a + ab * t, p);
        }

        private static float SegmentSegmentDistance(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            // Fast 3-sample approximation with endpoint checks, adequate for vertical character capsules.
            float d = Mathf.Min(
                SegmentPointDistance(p1, q1, p2),
                SegmentPointDistance(p1, q1, q2));
            d = Mathf.Min(d, SegmentPointDistance(p2, q2, p1));
            d = Mathf.Min(d, SegmentPointDistance(p2, q2, q1));
            return d;
        }
    }
}
