using System;
using System.Collections.Generic;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StairLayout;

namespace NPC.Core.Navigation;

internal sealed partial class CampaignPreview
{
    internal readonly record struct Surface(Guid Module, int Cell, Vector3 Feet, bool Ramp);
    internal readonly record struct Link(int A, int B, bool Door, bool Blocked);
    internal readonly List<Surface> Surfaces = [];
    internal readonly List<Link> Links = [];
    private readonly List<(Guid Id, Transform Root)> tiles = [];
    private readonly List<(Guid Id, Transform Root)> frames = [];
    private readonly HashSet<Transform> slopes = [];
    private readonly List<int> parents = [];
    private readonly Dictionary<Vector2Int, int> buckets = [];
    private readonly List<int> next = [];

    private static Vector2Int Bucket(Vector3 p) => new(Mathf.FloorToInt(p.x / 1.5f), Mathf.FloorToInt(p.z / 1.5f));

    private int Root(int index)
    {
        while (parents[index] != index)
        {
            parents[index] = parents[parents[index]];
            index = parents[index];
        }
        return index;
    }

    private void Network(SpaceStation station, CharacterController body)
    {
        parents.Clear();
        buckets.Clear();
        next.Clear();
        foreach (var (id, tile) in tiles)
        {
            Vector3 scale = tile.lossyScale;
            int width = Mathf.Clamp(Mathf.RoundToInt(Mathf.Abs(scale.x)), 1, 64);
            int depth = Mathf.Clamp(Mathf.RoundToInt(Mathf.Abs(scale.z)), 1, 64);
            for (int x = 0; x < width; x++)
            {
                for (int z = 0; z < depth; z++)
                {
                    Vector3 p = tile.TransformPoint(new Vector3(((x + 0.5f) / width - 0.5f) * Tile, 0,
                        ((z + 0.5f) / depth - 0.5f) * Tile));
                    AddSurface(id, x * depth + z, p, body);
                }
            }
        }

        // A door may sit at the centre of a tile. Give it a separate approach on each side.
        foreach (var (id, frame) in frames)
        {
            Vector3 offset = frame.forward * (Tile * 0.5f);
            AddSurface(id, 0, frame.position - offset, body);
            AddSurface(id, 1, frame.position + offset, body);
        }

        int passages = 0, blocked = 0, groups = Surfaces.Count, ramps = 0;
        for (int i = 0; i < Surfaces.Count; i++)
        {
            Surface a = Surfaces[i];
            if (a.Ramp) ramps++;
            Vector2Int key = Bucket(a.Feet);
            for (int x = -1; x <= 1; x++)
            {
                for (int z = -1; z <= 1; z++)
                {
                    if (!buckets.TryGetValue(key + new Vector2Int(x, z), out int head)) continue;
                    for (int j = head; j > i; j = next[j])
                    {
                        Surface b = Surfaces[j];
                        if (!Adjacent(a.Feet, b.Feet, a.Ramp || b.Ramp)) continue;
                        bool clear = Passage(a.Feet, b.Feet, body, out bool door);
                        if (!clear && !door) continue;
                        Links.Add(new(i, j, door, !clear));
                        if (!clear)
                        {
                            blocked++;
                            continue;
                        }
                        if (door) passages++;
                        int first = Root(i), second = Root(j);
                        if (first == second) continue;
                        parents[first] = second;
                        groups--;
                    }
                }
            }
        }

        int covered = 0;
        foreach (Room room in station.Rooms)
        {
            if (room == null) continue;
            foreach (Surface point in Surfaces)
            {
                if (!room.Contains(point.Feet + Vector3.up * 0.5f)) continue;
                covered++;
                break;
            }
        }
        Summary = $"Station preview: {Surfaces.Count} points, {Links.Count - blocked} links, {groups} floor groups" +
            $"\nRooms {covered}/{station.Rooms.Count}, ramps {ramps}, door links {passages}, blocked {blocked}";
        if (NavGraph.HasPlayerGraph(station.name)) Summary += "\nPlayer graph preserved (overlay only)";
    }

    private void AddSurface(Guid id, int cell, Vector3 p, CharacterController body)
    {
        if (!Ground(ref p, 0.7f, out bool ramp) || !Clear(p, body, null)) return;
        foreach (Transform frame in doors.Values)
        {
            Vector3 local = frame.InverseTransformPoint(p);
            if (Mathf.Abs(local.x) < 0.85f && Mathf.Abs(local.y) < 1 && Mathf.Abs(local.z) < 0.34f) return;
        }
        Vector2Int key = Bucket(p);
        if (!buckets.TryGetValue(key, out int head)) head = -1;
        for (int j = head; j >= 0; j = next[j])
        {
            if ((Surfaces[j].Feet - p).sqrMagnitude < 0.01f) return;
        }
        buckets[key] = Surfaces.Count;
        next.Add(head);
        parents.Add(Surfaces.Count);
        Surfaces.Add(new(id, cell, p, ramp));
    }

    private bool Ground(ref Vector3 p, float range, out bool ramp)
    {
        ramp = false;
        int count = Physics.RaycastNonAlloc(p + Vector3.up * range, Vector3.down, support, range * 2,
            NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        if (count == support.Length) return false;
        float best = float.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = support[i];
            if (hit.point.y <= best || hit.normal.y < 0.75f) continue;
            Transform t = hit.collider.transform;
            if (!floors.Contains(t)) continue;
            best = hit.point.y;
            ramp = slopes.Contains(t);
        }
        if (float.IsNegativeInfinity(best)) return false;
        p.y = best;
        return true;
    }

    private bool Clear(Vector3 p, CharacterController body, Gate? crossing)
    {
        Vector3 bottom = p + Vector3.up * (body.radius + 0.045f);
        Vector3 top = p + Vector3.up * (body.height - body.radius + body.skinWidth);
        int count = Physics.OverlapCapsuleNonAlloc(bottom, top, body.radius, overlaps,
            NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        if (count == overlaps.Length) return false;
        for (int i = 0; i < count; i++)
        {
            Collider c = overlaps[i];
            if (c == body || c is CharacterController) continue;
            if (crossing != null && !crossing.FullyOpened && c.transform.IsChildOf(crossing.transform)) continue;
            return false;
        }
        return true;
    }

    private bool Passage(Vector3 a, Vector3 b, CharacterController body, out bool door)
    {
        door = false;
        Gate? crossing = null;
        foreach (Gate gate in gates)
        {
            if (gate == null || (gate.transform.position - a).sqrMagnitude > 16) continue;
            bool linked = doors.TryGetValue(gate, out Transform frame);
            Vector3 normal = linked ? frame.forward : gate.transform.forward;
            if (!NavProbe.CrossesPassagePlane(gate, a, b, normal))
            {
                if (!linked && NavProbe.SegmentCrossesGate(gate, a + Vector3.up * 0.5f,
                    b + Vector3.up * 0.5f, body.radius)) return false;
                continue;
            }
            door = true;
            if (!linked || crossing != null || !Accessible(gate) ||
                !AcrossDoor(frame.InverseTransformPoint(a), frame.InverseTransformPoint(b), body.radius)) return false;
            crossing = gate;
        }

        // The same capsule and support samples apply in either direction.
        int steps = Mathf.CeilToInt(Vector3.Distance(a, b) / 0.12f) | 1;
        float previous = a.y;
        for (int i = 1; i < steps; i++)
        {
            Vector3 p = Vector3.Lerp(a, b, (float)i / steps);
            if (!Ground(ref p, 0.23f, out _) || Mathf.Abs(p.y - previous) > 0.14f || !Clear(p, body, crossing))
                return false;
            previous = p.y;
        }
        return Mathf.Abs(b.y - previous) <= 0.14f;
    }

    private static bool Accessible(Gate gate) =>
        gate.Data != null && gate.gameObject.activeInHierarchy && !gate.Locked && !NpcDoors.IsAirlockGate(gate) &&
        NpcDoors.WhyClosedToPlayer(gate) == null && NpcDoors.MayOpen(gate) && !NpcDoors.BlocksRouting(gate);
}
