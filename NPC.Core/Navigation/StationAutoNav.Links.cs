using System.Collections.Generic;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StationNavLayout;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    private readonly record struct NeighborPair(int A, int B, float Distance);
    private readonly Queue<int> localSearch = new();
    private readonly Dictionary<int, float> localCosts = [];

    private void LinkNeighbors(Snapshot snap)
    {
        foreach (var (door, (negative, positive)) in doorApproaches)
        {
            if (!NpcDoors.IsAirlockGate(door))
                TryLink(snap, negative, positive, door, reportRejection: true);
        }

        List<NeighborPair> gaps = [];
        List<NeighborPair> turns = [];
        int count = snap.Nodes.Count;
        int bucketRadius = Mathf.CeilToInt(MaxBridgeDist / BucketSize);
        for (int i = 0; i < count; i++)
        {
            GeneratedNode a = snap.Nodes[i];
            Vector2Int key = Bucket(a.LocalFeet);
            for (int dx = -bucketRadius; dx <= bucketRadius; dx++)
            {
                for (int dz = -bucketRadius; dz <= bucketRadius; dz++)
                {
                    if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                    foreach (int j in bucket)
                    {
                        if (j <= i) continue;
                        GeneratedNode b = snap.Nodes[j];
                        Vector3 delta = a.LocalFeet - b.LocalFeet;
                        bool rampPair = a.Kind is NodeKind.Ramp or NodeKind.Stair || b.Kind is NodeKind.Ramp or NodeKind.Stair;
                        if (a.Kind == NodeKind.Stair && b.Kind == NodeKind.Stair) continue;
                        if (!CanTryBridge(a.LocalFeet, b.LocalFeet)) continue;
                        bool near = Adjacent(a.LocalFeet, b.LocalFeet, rampPair);
                        NeighborPair pair = new(i, j, delta.sqrMagnitude);
                        if (!IsCardinal(delta))
                        {
                            turns.Add(pair);
                        }
                        else if (near)
                        {
                            TryLink(snap, i, j, reportRejection: true);
                        }
                        else
                        {
                            gaps.Add(pair);
                        }
                    }
                }
            }
        }

        gaps.Sort(ComparePairs);
        foreach (NeighborPair pair in gaps)
        {
            if (NeedsLocalLink(snap, pair)) TryLink(snap, pair.A, pair.B);
        }

        // Prefer a supported right-angle path over any angled link. Try every local pair
        // whose components still need joining, regardless of earlier rooms' probe counts.
        turns.Sort(ComparePairs);
        foreach (NeighborPair pair in turns)
        {
            GeneratedNode a = snap.Nodes[pair.A];
            GeneratedNode b = snap.Nodes[pair.B];
            if (a.RoomIndex != b.RoomIndex || a.RoomIndex < 0 ||
                a.Kind != NodeKind.Flat || b.Kind != NodeKind.Flat ||
                Mathf.Abs(a.LocalFeet.y - b.LocalFeet.y) > MaxFlatDeltaY ||
                !NeedsLocalLink(snap, pair)) continue;
            Vector3 p = a.LocalFeet;
            Vector3 q = b.LocalFeet;
            float height = (p.y + q.y) * 0.5f;
            if (!TryBridge(snap, pair, new Vector3(p.x, height, q.z)))
                TryBridge(snap, pair, new Vector3(q.x, height, p.z));
        }

        foreach (NeighborPair pair in turns)
        {
            GeneratedNode a = snap.Nodes[pair.A];
            GeneratedNode b = snap.Nodes[pair.B];
            bool disconnected = FindRoot(pair.A) != FindRoot(pair.B);
            Vector3 delta = a.LocalFeet - b.LocalFeet;
            bool offset = Mathf.Min(Mathf.Abs(delta.x), Mathf.Abs(delta.z)) <= Tile * 0.25f;
            if (!disconnected && (!offset || !NeedsLocalLink(snap, pair))) continue;
            // Connecting offset tiles and off-grid landings sometimes needs a short angled leg.
            if (TryLink(snap, pair.A, pair.B)) continue;
            if (a.RoomIndex != b.RoomIndex || a.RoomIndex < 0 ||
                a.Kind != NodeKind.Flat || b.Kind != NodeKind.Flat) continue;
            EmitOffsetBridgeCandidates(a.LocalFeet, b.LocalFeet, tempBridge);
            foreach (Vector3 point in tempBridge)
            {
                if (TryBridge(snap, pair, point)) break;
            }
        }
    }

    private bool NeedsLocalLink(Snapshot snap, NeighborPair pair)
    {
        if (FindRoot(pair.A) != FindRoot(pair.B)) return true;
        GeneratedNode a = snap.Nodes[pair.A];
        GeneratedNode b = snap.Nodes[pair.B];
        if (a.RoomIndex < 0 || a.RoomIndex != b.RoomIndex || a.Kind != NodeKind.Flat || b.Kind != NodeKind.Flat)
            return false;

        Vector3 delta = a.LocalFeet - b.LocalFeet;
        float distance = Mathf.Abs(delta.x) + Mathf.Abs(delta.z);
        // Repair a missing lane continuation even when there is a remote way around.
        // General corner and diagonal candidates only join disconnected sections.
        if (Mathf.Min(Mathf.Abs(delta.x), Mathf.Abs(delta.z)) > Tile * 0.34f ||
            distance > MaxBridgeDist + AxisTolerance || Mathf.Abs(delta.y) > MaxFlatDeltaY) return false;
        float budget = distance + 2f * Tile;

        // The far end of an aisle may already belong to the same component via a long detour
        // around the containers. Only a short existing path makes the local connection redundant.
        localSearch.Clear();
        localCosts.Clear();
        localSearch.Enqueue(pair.A);
        localCosts.Add(pair.A, 0f);
        while (localSearch.Count > 0)
        {
            int current = localSearch.Dequeue();
            float cost = localCosts[current];
            foreach (ReachEdge edge in snap.Adjacency[current])
            {
                float next = cost + edge.Cost;
                if (next > budget || localCosts.TryGetValue(edge.To, out float previous) && next >= previous) continue;
                if (edge.To == pair.B) return false;
                localCosts[edge.To] = next;
                localSearch.Enqueue(edge.To);
            }
        }
        return true;
    }

    private static int ComparePairs(NeighborPair a, NeighborPair b)
    {
        int order = a.Distance.CompareTo(b.Distance);
        if (order == 0) order = a.A.CompareTo(b.A);
        return order == 0 ? a.B.CompareTo(b.B) : order;
    }

    private bool TryLink(Snapshot snap, int i, int j, Gate? door = null, bool reportRejection = false)
    {
        GeneratedNode a = snap.Nodes[i];
        GeneratedNode b = snap.Nodes[j];
        bool ab = ValidateDirectedPassage(snap, a, b, out Gate[]? gatesAB, out bool doorAB, out bool airlockAB, out string? failAB, door);
        bool ba = ValidateDirectedPassage(snap, b, a, out Gate[]? gatesBA, out bool doorBA, out bool airlockBA, out string? failBA, door);

        if (!ab && !ba)
        {
            if (reportRejection && (door != null || !doorAB && !doorBA && !airlockAB && !airlockBA) &&
                snap.Rejected.Count < MaxRejectedCrossings)
            {
                snap.Rejected.Add(new RejectedCrossing(a.LocalFeet, b.LocalFeet, failAB ?? failBA ?? "blocked"));
            }
            return false;
        }

        float cost = Vector3.Distance(a.LocalFeet, b.LocalFeet);
        bool ramp = a.Kind == NodeKind.Ramp || b.Kind == NodeKind.Ramp;
        if (ab)
        {
            AddLink(snap, i, j, cost, gatesAB, doorAB, ramp, isStair: false, airlockAB, bidirectional: ba);
        }
        else
        {
            AddLink(snap, j, i, cost, gatesBA, doorBA, ramp, isStair: false, airlockBA, bidirectional: false);
        }
        return true;
    }

    private bool TryBridge(Snapshot snap, NeighborPair pair, Vector3 local)
    {
        GeneratedNode a = snap.Nodes[pair.A];
        GeneratedNode b = snap.Nodes[pair.B];
        const float minLegSqr = 0.10f * 0.10f;
        if ((local - a.LocalFeet).sqrMagnitude < minLegSqr || (local - b.LocalFeet).sqrMagnitude < minLegSqr)
            return false;

        Transform station = RequireStation();
        Vector3 world = station.TransformPoint(local);
        if (!GroundNear(world, world.y, 0.35f, 0.35f, out float y, out Vector3 normal, out bool ramp)) return false;
        world.y = y;
        local = QuantizeFeet(station.InverseTransformPoint(world));
        if (FindRoomIndex(snap, world) != a.RoomIndex || InsideDoorThreshold(snap, local)) return false;
        ClearanceRank clearance = EvaluateClearance(world, local, crossingGate: null);
        if (clearance == ClearanceRank.Blocked) return false;

        GeneratedNode probe = new() { LocalFeet = local, Kind = ramp ? NodeKind.Ramp : NodeKind.Bridge };
        if (!CanWalkBothWays(snap, a, probe) || !CanWalkBothWays(snap, probe, b)) return false;

        int node = ForceInsertNode(snap, a.ModuleId, -1, a.RoomIndex, local, station.InverseTransformDirection(normal),
            probe.Kind, clearance, pinned: true);
        ufParents.Add(node);
        snap.Adjacency.Add([]);
        AddLink(snap, pair.A, node, Vector3.Distance(a.LocalFeet, local), null, false, ramp, false, false, true);
        AddLink(snap, node, pair.B, Vector3.Distance(local, b.LocalFeet), null, false, ramp, false, false, true);
        snap.BridgeNodeCount++;
        if (ramp) snap.RampCount++;
        return true;
    }

    private bool CanWalkBothWays(Snapshot snap, GeneratedNode a, GeneratedNode b) =>
        ValidateDirectedPassage(snap, a, b, out _, out _, out _, out _) &&
        ValidateDirectedPassage(snap, b, a, out _, out _, out _, out _);

    private bool[] SimplifyGrid(Snapshot snap)
    {
        int count = snap.Nodes.Count;
        List<int>[] incident = new List<int>[count];
        for (int i = 0; i < count; i++) incident[i] = [];
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            incident[link.A].Add(i);
            incident[link.B].Add(i);
        }

        bool[] removed = new bool[count];
        List<int> neighbors = new(4);
        for (int i = 0; i < count; i++)
        {
            GeneratedNode node = snap.Nodes[i];
            if (node.Pinned || node.Kind != NodeKind.Flat || node.Clearance != ClearanceRank.Preferred) continue;
            if (!ReadFlatNeighbors(snap, i, incident[i], removed, neighbors) || neighbors.Count != 4) continue;
            if (HasGridPerimeter(snap, i, incident, removed, neighbors)) removed[i] = true;
        }

        RemoveAlternateRungs(snap, incident, removed, neighbors);

        for (int i = 0; i < count; i++)
        {
            GeneratedNode node = snap.Nodes[i];
            if (removed[i] || node.Pinned || node.Kind != NodeKind.Flat) continue;
            if (!ReadFlatNeighbors(snap, i, incident[i], removed, neighbors) || neighbors.Count != 2) continue;
            GeneratedNode a = snap.Nodes[neighbors[0]];
            GeneratedNode b = snap.Nodes[neighbors[1]];
            if (!CanMergeCardinalRun(a.LocalFeet, node.LocalFeet, b.LocalFeet) ||
                HasFlatEdge(snap, a.Index, b.Index, incident[a.Index]) || !CanWalkBothWays(snap, a, b)) continue;

            removed[i] = true;
            int linkIndex = snap.Links.Count;
            AddLink(snap, a.Index, b.Index, Vector3.Distance(a.LocalFeet, b.LocalFeet), null, false, false, false, false, true);
            incident[a.Index].Add(linkIndex);
            incident[b.Index].Add(linkIndex);
        }
        return removed;
    }

    private static void RemoveAlternateRungs(Snapshot snap, List<int>[] incident, bool[] removed, List<int> neighbors)
    {
        List<int> otherNeighbors = new(3);
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            GeneratedNode a = snap.Nodes[link.A];
            GeneratedNode b = snap.Nodes[link.B];
            if (removed[link.A] || removed[link.B] || a.Pinned || b.Pinned || !IsFlatLink(link)) continue;
            Vector3 delta = b.LocalFeet - a.LocalFeet;
            if (!IsCardinal(delta) || Mathf.Abs(delta.magnitude - Tile) > AxisTolerance) continue;
            if (!ReadFlatNeighbors(snap, link.A, incident[link.A], removed, neighbors) || neighbors.Count < 3 ||
                !ReadFlatNeighbors(snap, link.B, incident[link.B], removed, otherNeighbors) || otherNeighbors.Count < 3)
                continue;

            bool alongX = Mathf.Abs(delta.x) > AxisTolerance;
            float row = alongX ? a.LocalFeet.z : a.LocalFeet.x;
            int gridRow = Mathf.FloorToInt((row + AxisTolerance) / Tile);
            if ((gridRow & 1) == 0) continue;
            Vector3 lane = (alongX ? Vector3.forward : Vector3.right) * Tile;
            int prevA = NeighborAt(snap, neighbors, a.LocalFeet - lane);
            int prevB = NeighborAt(snap, otherNeighbors, b.LocalFeet - lane);
            if (prevA < 0 || prevB < 0 || NeighborAt(snap, neighbors, a.LocalFeet + lane) < 0 ||
                NeighborAt(snap, otherNeighbors, b.LocalFeet + lane) < 0 ||
                !HasFlatEdge(snap, prevA, prevB, incident[prevA])) continue;

            incident[link.A].Remove(i);
            incident[link.B].Remove(i);
            // Finalization discards this link. Its neighboring rung provides the same access.
            link.B = link.A;
        }
    }

    private static int NeighborAt(Snapshot snap, List<int> neighbors, Vector3 feet)
    {
        foreach (int i in neighbors)
        {
            if ((snap.Nodes[i].LocalFeet - feet).sqrMagnitude <= AxisTolerance * AxisTolerance) return i;
        }
        return -1;
    }

    private static bool ReadFlatNeighbors(Snapshot snap, int node, List<int> edges, bool[] removed, List<int> result)
    {
        result.Clear();
        int room = snap.Nodes[node].RoomIndex;
        foreach (int index in edges)
        {
            GeneratedLink link = snap.Links[index];
            int other = link.A == node ? link.B : link.A;
            if (removed[other]) continue;
            if (!IsFlatLink(link) || snap.Nodes[other].RoomIndex != room ||
                !IsCardinal(snap.Nodes[other].LocalFeet - snap.Nodes[node].LocalFeet)) return false;
            result.Add(other);
        }
        return true;
    }

    private static bool IsFlatLink(GeneratedLink link) =>
        link.Bidirectional && !link.IsDoor && !link.IsAirlock && !link.IsRamp && !link.IsStair;

    private static bool HasFlatEdge(Snapshot snap, int a, int b, List<int> edges)
    {
        foreach (int index in edges)
        {
            GeneratedLink link = snap.Links[index];
            if (IsFlatLink(link) && (link.A == a && link.B == b || link.A == b && link.B == a)) return true;
        }
        return false;
    }

    private static bool HasGridPerimeter(Snapshot snap, int index, List<int>[] incident, bool[] removed, List<int> neighbors)
    {
        GeneratedNode center = snap.Nodes[index];
        int corners = 0;
        for (int i = 0; i < neighbors.Count; i++)
        {
            int a = neighbors[i];
            Vector3 da = snap.Nodes[a].LocalFeet - center.LocalFeet;
            if (Mathf.Abs(da.magnitude - Tile) > AxisTolerance) return false;
            for (int j = i + 1; j < neighbors.Count; j++)
            {
                int b = neighbors[j];
                Vector3 db = snap.Nodes[b].LocalFeet - center.LocalFeet;
                if (Mathf.Abs(Vector3.Dot(da, db)) > AxisTolerance) continue;
                Vector3 expected = center.LocalFeet + da + db;
                bool found = false;
                foreach (int edge in incident[a])
                {
                    GeneratedLink link = snap.Links[edge];
                    int c = link.A == a ? link.B : link.A;
                    if (c == index || removed[c] || !IsFlatLink(link) || snap.Nodes[c].RoomIndex != center.RoomIndex ||
                        (snap.Nodes[c].LocalFeet - expected).sqrMagnitude > AxisTolerance * AxisTolerance ||
                        !HasFlatEdge(snap, b, c, incident[b])) continue;
                    found = true;
                    break;
                }
                if (!found) return false;
                corners++;
            }
        }
        return corners == 4;
    }
}
