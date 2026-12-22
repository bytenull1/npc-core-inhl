using System.Collections.Generic;
using UnityEngine;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    // Physics overlaps omit disabled room content. Index the same shapes in both streaming states
    // and test them at their explicit poses without activating rooms.
    private sealed class RoomColliderIndex
    {
        private const float CellSize = 2f;
        private readonly record struct Shape(Collider Probe, Collider Source, Vector3 Min, Vector3 Max);
        private readonly Dictionary<Vector2Int, List<Shape>> buckets = [];
        private readonly HashSet<Collider> indexed = [];
        private GameObject? probes;
        private CapsuleCollider? capsule;

        internal bool Contains(Collider collider) => indexed.Contains(collider);

        internal void Clear()
        {
            buckets.Clear();
            indexed.Clear();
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
            foreach (RoomStatus status in rooms)
            {
                if (status.Room == null || status.Room.ContentParent == null) continue;
                Transform content = status.Room.ContentParent;
                foreach (Collider col in content.GetComponentsInChildren<Collider>(true))
                {
                    if (col == null || !col.enabled || col.isTrigger || col is CharacterController ||
                        (probeLayers & (1 << col.gameObject.layer)) == 0 ||
                        !IsActiveUnderContent(col.transform, content) ||
                        !TryGetShapeBounds(col, out Bounds bounds) || !indexed.Add(col)) continue;
                    Door? swing = col.GetComponentInParent<Door>();
                    if (swing != null && swing.gameObject.name.StartsWith("FenceGate", System.StringComparison.OrdinalIgnoreCase))
                        continue;

                    Transform pose = col.transform;
                    Vector3 scale = pose.lossyScale;
                    // Broad-phase bounds must enclose the physics shapes after Unity's scale rules.
                    Matrix4x4 toStation = station.worldToLocalMatrix * Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one);
                    Vector3 center = toStation.MultiplyPoint3x4(Vector3.Scale(bounds.center, scale));
                    Vector3 half = ScaledExtents(col, bounds.extents, Abs(scale));
                    Vector3 extents = Abs(toStation.MultiplyVector(Vector3.right * half.x)) +
                                      Abs(toStation.MultiplyVector(Vector3.up * half.y)) +
                                      Abs(toStation.MultiplyVector(Vector3.forward * half.z));
                    Shape shape = new(CopyShape(col), col, center - extents, center + extents);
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

            if (probes != null)
            {
                capsule = probes.AddComponent<CapsuleCollider>();
                capsule.isTrigger = true;
            }
        }

        private Collider CopyShape(Collider source)
        {
            // Disabled campaign colliders have no usable shape for ComputePenetration.
            // Keep the copies outside the play area and query them at the authored poses.
            if (probes == null)
            {
                probes = new GameObject("NPC.Core station clearance probes") { hideFlags = HideFlags.HideAndDontSave, layer = 2 };
                probes.transform.position = new Vector3(0f, -10000f, 0f);
            }
            GameObject copy = new("Room shape") { hideFlags = HideFlags.HideAndDontSave, layer = 2 };
            copy.transform.SetParent(probes.transform, worldPositionStays: false);
            copy.transform.localScale = source.transform.lossyScale;
            switch (source)
            {
                case BoxCollider box:
                    BoxCollider boxCopy = copy.AddComponent<BoxCollider>();
                    boxCopy.center = box.center;
                    boxCopy.size = box.size;
                    return boxCopy;
                case SphereCollider sphere:
                    SphereCollider sphereCopy = copy.AddComponent<SphereCollider>();
                    sphereCopy.center = sphere.center;
                    sphereCopy.radius = sphere.radius;
                    return sphereCopy;
                case CapsuleCollider cap:
                    CapsuleCollider capCopy = copy.AddComponent<CapsuleCollider>();
                    capCopy.direction = cap.direction;
                    capCopy.center = cap.center;
                    capCopy.radius = cap.radius;
                    capCopy.height = cap.height;
                    return capCopy;
                case MeshCollider mesh:
                    MeshCollider meshCopy = copy.AddComponent<MeshCollider>();
                    meshCopy.cookingOptions = mesh.cookingOptions;
                    meshCopy.convex = mesh.convex;
                    meshCopy.sharedMesh = mesh.sharedMesh;
                    return meshCopy;
                default:
                    throw new System.InvalidOperationException("Unsupported room collision shape");
            }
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
            if (col is not CapsuleCollider capsule) return extents;
            int axis = capsule.direction;
            float radius = Mathf.Max(extents[(axis + 1) % 3], extents[(axis + 2) % 3]);
            Vector3 result = Vector3.one * radius;
            result[axis] = Mathf.Max(extents[axis], radius);
            return result;
        }

        private static Vector2Int Cell(Vector3 p) => new(Mathf.FloorToInt(p.x / CellSize), Mathf.FloorToInt(p.z / CellSize));

        internal bool IntersectsCapsule(Vector3 bottom, Vector3 top, Vector3 localFeet, float radius, Gate? gate,
            bool ignoreCrates = false, bool ignoreAirlockGates = false)
        {
            if (capsule == null) return false;
            Vector3 min = localFeet - new Vector3(radius, 0f, radius);
            Vector3 max = localFeet + new Vector3(radius, 0f, radius);
            Vector2Int low = Cell(min);
            Vector2Int high = Cell(max);
            capsule.radius = radius;
            capsule.height = top.y - bottom.y + 2f * radius;
            Vector3 center = (bottom + top) * 0.5f;
            for (int x = low.x; x <= high.x; x++)
            {
                for (int z = low.y; z <= high.y; z++)
                {
                    if (!buckets.TryGetValue(new Vector2Int(x, z), out List<Shape>? bucket)) continue;
                    foreach (Shape shape in bucket)
                    {
                        if (shape.Max.x < min.x || shape.Min.x > max.x || shape.Max.z < min.z || shape.Min.z > max.z) continue;
                        Collider col = shape.Source;
                        if (col == null || (gate != null && col.transform.IsChildOf(gate.transform))) continue;
                        if (ignoreCrates && IsMovableCrate(col)) continue;
                        if (ignoreAirlockGates)
                        {
                            Gate? parentGate = col.GetComponentInParent<Gate>();
                            if (parentGate != null && NPC.Core.World.NpcDoors.IsAirlockGate(parentGate)) continue;
                        }
                        if (Physics.ComputePenetration(capsule, center, Quaternion.identity, shape.Probe,
                            col.transform.position, col.transform.rotation, out _, out _)) return true;
                    }
                }
            }
            return false;
        }

        internal static bool IsMovableCrate(Collider col) =>
            col.GetComponentInParent<Grabbable>() != null ||
            col.name.StartsWith("MetalBox", System.StringComparison.OrdinalIgnoreCase) ||
            col.name.StartsWith("CardboardBox", System.StringComparison.OrdinalIgnoreCase);
    }
}
