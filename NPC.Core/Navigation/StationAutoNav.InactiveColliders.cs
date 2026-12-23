using System.Collections.Generic;
using NPC.Core.World;
using UnityEngine;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    // Physics overlaps omit disabled room content. Active rooms are queried natively by PhysX;
    // inactive rooms are indexed here with analytical primitive tests (Box/Sphere/Capsule) and
    // probe copies only for inactive MeshColliders.
    private sealed class RoomColliderIndex
    {
        private const float CellSize = 2f;

        private enum ShapeKind : byte
        {
            Box,
            Sphere,
            Capsule,
            Mesh
        }

        private sealed class Shape(
            ShapeKind kind,
            Collider? probe,
            Collider source,
            Vector3 min,
            Vector3 max,
            Vector3 worldCenter,
            Quaternion worldRot,
            Quaternion invRotation,
            Vector3 halfExtents,
            Vector3 capA,
            Vector3 capB,
            float radius,
            bool isCrate,
            bool isAirlockGate)
        {
            public readonly ShapeKind Kind = kind;
            public readonly Collider? Probe = probe;
            public readonly Collider Source = source;
            public readonly Vector3 Min = min;
            public readonly Vector3 Max = max;
            public readonly Vector3 WorldCenter = worldCenter;
            public readonly Quaternion WorldRot = worldRot;
            public readonly Quaternion InvRotation = invRotation;
            public readonly Vector3 HalfExtents = halfExtents;
            public readonly Vector3 CapA = capA;
            public readonly Vector3 CapB = capB;
            public readonly float Radius = radius;
            public readonly bool IsCrate = isCrate;
            public readonly bool IsAirlockGate = isAirlockGate;
        }

        private readonly Dictionary<Vector2Int, List<Shape>> buckets = [];
        private readonly HashSet<Collider> indexed = [];
        private readonly List<Collider> buildColliders = [];
        private static readonly List<Collider> FurnitureColliders = [];
        private GameObject? probes;
        private CapsuleCollider? capsule;

        internal int IndexedCount => indexed.Count;
        internal int CopiedMeshCount { get; private set; }
        internal bool Contains(Collider collider) => indexed.Contains(collider);

        internal void Clear()
        {
            buckets.Clear();
            indexed.Clear();
            CopiedMeshCount = 0;
            if (probes != null)
            {
                probes.SetActive(false);
                Object.Destroy(probes);
            }
            probes = null;
            capsule = null;
        }

        internal void Build(List<RoomStatus> rooms, Transform station, int probeLayers)
        {
            for (int ri = 0; ri < rooms.Count; ri++)
            {
                RoomStatus status = rooms[ri];
                if (status.Room == null || status.Room.ContentParent == null) continue;

                Transform content = status.Room.ContentParent;
                buildColliders.Clear();
                content.GetComponentsInChildren(true, buildColliders);
                for (int ci = 0; ci < buildColliders.Count; ci++)
                {
                    Collider col = buildColliders[ci];
                    if (col == null || !col.enabled || col.isTrigger || col is CharacterController ||
                        (probeLayers & (1 << col.gameObject.layer)) == 0 ||
                        !IsActiveUnderContent(col.transform, content) ||
                        !TryGetShapeBounds(col, out Bounds bounds) || !indexed.Add(col)) continue;
                    Door? swing = col.GetComponentInParent<Door>(true);
                    if (swing != null && swing.gameObject.name.StartsWith("FenceGate", System.StringComparison.OrdinalIgnoreCase))
                        continue;

                    Transform pose = col.transform;
                    Vector3 scale = pose.lossyScale;
                    Vector3 absScale = Abs(scale);
                    // Broad-phase bounds must enclose the physics shapes after Unity's scale rules.
                    Matrix4x4 toStation = station.worldToLocalMatrix * Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one);
                    Vector3 center = toStation.MultiplyPoint3x4(Vector3.Scale(bounds.center, scale));
                    Vector3 half = ScaledExtents(col, bounds.extents, absScale);
                    Vector3 extents = Abs(toStation.MultiplyVector(Vector3.right * half.x)) +
                                      Abs(toStation.MultiplyVector(Vector3.up * half.y)) +
                                      Abs(toStation.MultiplyVector(Vector3.forward * half.z));

                    if (IsSmallIgnorableObstacle(col, extents * 2f)) continue;

                    bool isCrate = IsMovableCrate(col);
                    Gate? parentGate = col.GetComponentInParent<Gate>(true);
                    bool isAirlockGate = col.GetComponentInParent<Airlock>(true) != null ||
                                         (parentGate != null && NpcDoors.IsAirlockGate(parentGate));

                    Shape shape = CreateShape(col, pose, scale, absScale, center - extents, center + extents, isCrate, isAirlockGate);
                    Vector2Int low = Cell(shape.Min);
                    Vector2Int high = Cell(shape.Max);
                    for (int x = low.x; x <= high.x; x++)
                    {
                        for (int z = low.y; z <= high.y; z++)
                        {
                            Vector2Int key = new(x, z);
                            if (!buckets.TryGetValue(key, out List<Shape>? list))
                            {
                                list = [];
                                buckets.Add(key, list);
                            }
                            list.Add(shape);
                        }
                    }
                }
            }

            if (probes != null || indexed.Count > 0)
            {
                if (probes == null)
                {
                    probes = new GameObject("NPC.Core station clearance probes") { hideFlags = HideFlags.HideAndDontSave, layer = 2 };
                    probes.transform.position = new Vector3(0f, -10000f, 0f);
                }
                capsule = probes.AddComponent<CapsuleCollider>();
                capsule.isTrigger = true;
            }
        }

        private Shape CreateShape(Collider source, Transform pose, Vector3 scale, Vector3 absScale,
            Vector3 min, Vector3 max, bool isCrate, bool isAirlockGate)
        {
            Vector3 worldPos = pose.position;
            Quaternion worldRot = pose.rotation;
            switch (source)
            {
                case BoxCollider box:
                    {
                        Vector3 worldCenter = worldPos + worldRot * Vector3.Scale(box.center, scale);
                        Vector3 half = Vector3.Scale(box.size * 0.5f, absScale);
                        return new Shape(ShapeKind.Box, null, source, min, max, worldCenter, worldRot,
                            Quaternion.Inverse(worldRot), half, Vector3.zero, Vector3.zero, 0f, isCrate, isAirlockGate);
                    }
                case SphereCollider sphere:
                    {
                        Vector3 worldCenter = worldPos + worldRot * Vector3.Scale(sphere.center, scale);
                        float r = sphere.radius * Mathf.Max(absScale.x, Mathf.Max(absScale.y, absScale.z));
                        return new Shape(ShapeKind.Sphere, null, source, min, max, worldCenter, worldRot,
                            Quaternion.identity, Vector3.zero, Vector3.zero, Vector3.zero, r, isCrate, isAirlockGate);
                    }
                case CapsuleCollider cap:
                    {
                        Vector3 worldCenter = worldPos + worldRot * Vector3.Scale(cap.center, scale);
                        int axis = cap.direction;
                        float rScale = Mathf.Max(absScale[(axis + 1) % 3], absScale[(axis + 2) % 3]);
                        float r = cap.radius * rScale;
                        float h = Mathf.Max(cap.height * absScale[axis], 2f * r);
                        float halfSeg = Mathf.Max(0f, h * 0.5f - r);
                        Vector3 localAxis = axis == 0 ? Vector3.right : (axis == 1 ? Vector3.up : Vector3.forward);
                        Vector3 worldAxis = worldRot * localAxis;
                        return new Shape(ShapeKind.Capsule, null, source, min, max, worldCenter, worldRot,
                            Quaternion.identity, Vector3.zero, worldCenter - worldAxis * halfSeg,
                            worldCenter + worldAxis * halfSeg, r, isCrate, isAirlockGate);
                    }
                case MeshCollider mesh:
                    {
                        // Active MeshColliders already have a live PhysX shape for ComputePenetration;
                        // only clone inactive ones in culled rooms.
                        Collider probe = mesh.gameObject.activeInHierarchy ? mesh : CopyMeshShape(mesh, scale);
                        return new Shape(ShapeKind.Mesh, probe, source, min, max, worldPos, worldRot,
                            Quaternion.identity, Vector3.zero, Vector3.zero, Vector3.zero, 0f, isCrate, isAirlockGate);
                    }
                default:
                    throw new System.InvalidOperationException("Unsupported room collision shape");
            }
        }

        private Collider CopyMeshShape(MeshCollider mesh, Vector3 lossyScale)
        {
            if (probes == null)
            {
                probes = new GameObject("NPC.Core station clearance probes") { hideFlags = HideFlags.HideAndDontSave, layer = 2 };
                probes.transform.position = new Vector3(0f, -10000f, 0f);
            }
            GameObject copy = new("Room mesh") { hideFlags = HideFlags.HideAndDontSave, layer = 2 };
            copy.transform.SetParent(probes.transform, worldPositionStays: false);
            copy.transform.localScale = lossyScale;
            MeshCollider meshCopy = copy.AddComponent<MeshCollider>();
            meshCopy.cookingOptions = mesh.cookingOptions;
            meshCopy.convex = mesh.convex;
            meshCopy.sharedMesh = mesh.sharedMesh;
            CopiedMeshCount++;
            return meshCopy;
        }

        private static bool IsActiveUnderContent(Transform t, Transform content)
        {
            for (Transform? current = t; current != null && current != content; current = current.parent)
            {
                if (!current.gameObject.activeSelf) return false;
            }
            return true;
        }

        private static bool TryGetShapeBounds(Collider collider, out Bounds bounds)
        {
            switch (collider)
            {
                case BoxCollider box:
                    bounds = new Bounds(box.center, box.size);
                    return true;
                case SphereCollider sphere:
                    bounds = new Bounds(sphere.center, Vector3.one * (2f * sphere.radius));
                    return true;
                case CapsuleCollider cap:
                    Vector3 size = Vector3.one * (2f * cap.radius);
                    size[cap.direction] = Mathf.Max(size[cap.direction], cap.height);
                    bounds = new Bounds(cap.center, size);
                    return true;
                case MeshCollider mesh when mesh.sharedMesh != null:
                    bounds = mesh.sharedMesh.bounds;
                    return true;
                default:
                    bounds = default;
                    return false;
            }
        }

        private static Vector3 Abs(Vector3 p) => new(Mathf.Abs(p.x), Mathf.Abs(p.y), Mathf.Abs(p.z));

        private static Vector3 ScaledExtents(Collider col, Vector3 half, Vector3 scale)
        {
            Vector3 extents = Vector3.Scale(half, scale);
            if (col is SphereCollider)
                return Vector3.one * Mathf.Max(extents.x, Mathf.Max(extents.y, extents.z));
            if (col is not CapsuleCollider cap) return extents;
            int axis = cap.direction;
            float radius = Mathf.Max(extents[(axis + 1) % 3], extents[(axis + 2) % 3]);
            Vector3 result = Vector3.one * radius;
            result[axis] = Mathf.Max(extents[axis], radius);
            return result;
        }

        private static Vector2Int Cell(Vector3 p) => new(Mathf.FloorToInt(p.x / CellSize), Mathf.FloorToInt(p.z / CellSize));

        internal bool IntersectsCapsule(Vector3 bottom, Vector3 top, Vector3 localFeet, float radius, Gate? gate,
            bool ignoreCrates = false, bool ignoreAirlockGates = false)
        {
            if (buckets.Count == 0) return false;
            Vector3 min = localFeet - new Vector3(radius, 0f, radius);
            Vector3 max = localFeet + new Vector3(radius, 0f, radius);
            Vector2Int low = Cell(min);
            Vector2Int high = Cell(max);
            bool capsuleConfigured = false;
            Vector3 center = Vector3.zero;

            for (int x = low.x; x <= high.x; x++)
            {
                for (int z = low.y; z <= high.y; z++)
                {
                    if (!buckets.TryGetValue(new Vector2Int(x, z), out List<Shape>? bucket)) continue;
                    for (int si = 0; si < bucket.Count; si++)
                    {
                        Shape shape = bucket[si];
                        if (shape.Max.x < min.x || shape.Min.x > max.x || shape.Max.z < min.z || shape.Min.z > max.z) continue;
                        if (ignoreCrates && shape.IsCrate) continue;
                        if (ignoreAirlockGates && shape.IsAirlockGate) continue;
                        Collider col = shape.Source;
                        if (col == null || (gate != null && col.transform.IsChildOf(gate.transform))) continue;

                        switch (shape.Kind)
                        {
                            case ShapeKind.Box:
                                if (CapsuleIntersectsObb(bottom, top, radius, shape.WorldCenter, shape.InvRotation, shape.HalfExtents))
                                    return true;
                                break;
                            case ShapeKind.Sphere:
                                if (PointSegmentDistSqr(shape.WorldCenter, bottom, top) <= (radius + shape.Radius) * (radius + shape.Radius))
                                    return true;
                                break;
                            case ShapeKind.Capsule:
                                if (SegmentSegmentDistSqr(bottom, top, shape.CapA, shape.CapB) <= (radius + shape.Radius) * (radius + shape.Radius))
                                    return true;
                                break;
                            case ShapeKind.Mesh:
                                if (capsule != null && shape.Probe != null)
                                {
                                    if (!capsuleConfigured)
                                    {
                                        capsule.radius = radius;
                                        capsule.height = top.y - bottom.y + 2f * radius;
                                        center = (bottom + top) * 0.5f;
                                        capsuleConfigured = true;
                                    }
                                    if (Physics.ComputePenetration(capsule, center, Quaternion.identity, shape.Probe,
                                        shape.WorldCenter, shape.WorldRot, out _, out _))
                                    {
                                        return true;
                                    }
                                }
                                break;
                        }
                    }
                }
            }
            return false;
        }

        private static bool CapsuleIntersectsObb(Vector3 bottom, Vector3 top, float radius,
            Vector3 boxCenter, Quaternion invBoxRot, Vector3 half)
        {
            Vector3 p0 = invBoxRot * (bottom - boxCenter);
            Vector3 p1 = invBoxRot * (top - boxCenter);
            Vector3 exp = new(half.x + radius, half.y + radius, half.z + radius);

            // Fast slab test against expanded AABB.
            float tMin = 0f, tMax = 1f;
            Vector3 d = p1 - p0;
            if (!ClipAxis(p0.x, d.x, -exp.x, exp.x, ref tMin, ref tMax)) return false;
            if (!ClipAxis(p0.y, d.y, -exp.y, exp.y, ref tMin, ref tMax)) return false;
            if (!ClipAxis(p0.z, d.z, -exp.z, exp.z, ref tMin, ref tMax)) return false;

            float rSqr = radius * radius;
            if (PointAabbDistSqr(p0 + d * tMin, half) <= rSqr) return true;
            if (PointAabbDistSqr(p0 + d * tMax, half) <= rSqr) return true;

            // Golden-section search on convex squared distance along clipped segment [tMin, tMax].
            float lo = tMin, hi = tMax;
            for (int iter = 0; iter < 5; iter++)
            {
                float m1 = lo + (hi - lo) * 0.381966f;
                float m2 = lo + (hi - lo) * 0.618034f;
                float f1 = PointAabbDistSqr(p0 + d * m1, half);
                if (f1 <= rSqr) return true;
                float f2 = PointAabbDistSqr(p0 + d * m2, half);
                if (f2 <= rSqr) return true;
                if (f1 < f2) hi = m2;
                else lo = m1;
            }
            return PointAabbDistSqr(p0 + d * ((lo + hi) * 0.5f), half) <= rSqr;
        }

        private static bool ClipAxis(float p, float d, float min, float max, ref float tMin, ref float tMax)
        {
            if (Mathf.Abs(d) < 1e-7f) return p >= min && p <= max;
            float inv = 1f / d;
            float t1 = (min - p) * inv;
            float t2 = (max - p) * inv;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tMin) tMin = t1;
            if (t2 < tMax) tMax = t2;
            return tMin <= tMax;
        }

        private static float PointAabbDistSqr(Vector3 p, Vector3 half)
        {
            float dx = Mathf.Max(0f, Mathf.Abs(p.x) - half.x);
            float dy = Mathf.Max(0f, Mathf.Abs(p.y) - half.y);
            float dz = Mathf.Max(0f, Mathf.Abs(p.z) - half.z);
            return dx * dx + dy * dy + dz * dz;
        }

        private static float PointSegmentDistSqr(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSqr = ab.sqrMagnitude;
            if (lenSqr < 1e-8f) return (p - a).sqrMagnitude;
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSqr);
            return (p - (a + ab * t)).sqrMagnitude;
        }

        private static float SegmentSegmentDistSqr(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1;
            Vector3 d2 = q2 - p2;
            Vector3 r = p1 - p2;
            float a = Vector3.Dot(d1, d1);
            float e = Vector3.Dot(d2, d2);
            float f = Vector3.Dot(d2, r);
            float s, t;
            if (a <= 1e-8f && e <= 1e-8f) return r.sqrMagnitude;
            if (a <= 1e-8f) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= 1e-8f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2);
                    float denom = a * e - b * b;
                    s = denom > 1e-8f ? Mathf.Clamp01((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            return (p1 + d1 * s - (p2 + d2 * t)).sqrMagnitude;
        }

        internal static bool IsMovableCrate(Collider col)
        {
            if (col.GetComponentInParent<Grabbable>(true) != null) return true;
            string name = col.name;
            return name.StartsWith("MetalBox", System.StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("CardboardBox", System.StringComparison.OrdinalIgnoreCase);
        }

        private const float SmallObstacleMaxHeight = 0.45f;
        private const float SmallObstacleMaxFootprint = 0.65f;

        internal static bool IsSmallIgnorableObstacle(Collider col)
        {
            if (col == null) return true;
            if (col.GetComponentInParent<Grabbable>(true) != null) return true;
            if (!TryGetWorldSize(col, out Vector3 size)) return false;
            return IsSmallNonStructuralObstacle(col, size);
        }

        internal static bool IsSmallIgnorableObstacle(Collider col, Vector3 worldSize)
        {
            if (col == null) return true;
            if (col.GetComponentInParent<Grabbable>(true) != null) return true;
            return IsSmallNonStructuralObstacle(col, worldSize);
        }

        private static bool IsSmallNonStructuralObstacle(Collider col, Vector3 size)
        {
            if (size.y > SmallObstacleMaxHeight || size.x > SmallObstacleMaxFootprint || size.z > SmallObstacleMaxFootprint)
                return false;
            if (col.GetComponentInParent<Gate>(true) != null ||
                col.GetComponentInParent<Airlock>(true) != null ||
                col.GetComponentInParent<Docker>(true) != null ||
                col.GetComponentInParent<Door>(true) != null)
            {
                return false;
            }
            if (IsStructuralObstacleName(col.name)) return false;
            Transform? parent = col.transform.parent;
            if (parent != null && IsStructuralObstacleName(parent.name)) return false;

            Furniture? furniture = col.GetComponentInParent<Furniture>(true);
            if (furniture != null)
            {
                if (!TryGetFurnitureWorldSize(furniture, out Vector3 furnSize)) return false;
                return furnSize.y <= SmallObstacleMaxHeight &&
                       furnSize.x <= SmallObstacleMaxFootprint &&
                       furnSize.z <= SmallObstacleMaxFootprint;
            }
            return true;
        }

        private static readonly string[] StructuralObstaclePrefixes =
        [
            "Block", "Fence", "Pipe", "Conduit", "Structure", "Wall", "stock.", "shipyard.", "Container"
        ];

        private static bool IsStructuralObstacleName(string name) => StartsWithAny(name, StructuralObstaclePrefixes);

        private static bool TryGetWorldSize(Collider col, out Vector3 size)
        {
            if (col.gameObject.activeInHierarchy)
            {
                size = col.bounds.size;
                return true;
            }
            if (!TryGetShapeBounds(col, out Bounds bounds))
            {
                size = Vector3.zero;
                return false;
            }
            Transform pose = col.transform;
            Vector3 half = ScaledExtents(col, bounds.extents, Abs(pose.lossyScale));
            Quaternion rot = pose.rotation;
            Vector3 extents = Abs(rot * (Vector3.right * half.x)) +
                              Abs(rot * (Vector3.up * half.y)) +
                              Abs(rot * (Vector3.forward * half.z));
            size = extents * 2f;
            return true;
        }

        private static bool TryGetFurnitureWorldSize(Furniture furniture, out Vector3 size)
        {
            bool any = false;
            Vector3 min = Vector3.zero;
            Vector3 max = Vector3.zero;
            FurnitureColliders.Clear();
            furniture.GetComponentsInChildren(true, FurnitureColliders);
            for (int i = 0; i < FurnitureColliders.Count; i++)
            {
                Collider c = FurnitureColliders[i];
                if (c == null || !c.enabled || c.isTrigger || c is CharacterController) continue;
                if (!TryGetShapeBounds(c, out Bounds b)) continue;
                Transform pose = c.transform;
                Vector3 scale = pose.lossyScale;
                Vector3 worldCenter = pose.position + pose.rotation * Vector3.Scale(b.center, scale);
                Vector3 half = ScaledExtents(c, b.extents, Abs(scale));
                Quaternion rot = pose.rotation;
                Vector3 extents = Abs(rot * (Vector3.right * half.x)) +
                                  Abs(rot * (Vector3.up * half.y)) +
                                  Abs(rot * (Vector3.forward * half.z));
                Vector3 cMin = worldCenter - extents;
                Vector3 cMax = worldCenter + extents;
                if (!any)
                {
                    min = cMin;
                    max = cMax;
                    any = true;
                }
                else
                {
                    min = Vector3.Min(min, cMin);
                    max = Vector3.Max(max, cMax);
                }
            }
            size = any ? max - min : Vector3.zero;
            return any;
        }
    }

    internal static bool IsSmallIgnorableObstacle(Collider col) => RoomColliderIndex.IsSmallIgnorableObstacle(col);
}
