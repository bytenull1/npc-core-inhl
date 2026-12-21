using System;
using System.Collections.Generic;
using UnityEngine;

namespace NPC.Core.Navigation;

/// <summary>
/// Pure geometry, reachability and simplification helpers for automatic station navigation.
/// Kept free of scene references so ReachChecks exercises it directly.
/// </summary>
internal static class StationNavLayout
{
    internal const float Tile = StairLayout.Tile;
    internal const float PreferredMargin = 0.08f;
    internal const float MaxFlatNeighborDist = 1.85f;
    internal const float MaxFlatDeltaY = 0.16f;
    internal const float MaxRampDeltaY = 0.70f;
    internal const float MaxBridgeDist = 3.0f;
    internal const float MaxBridgeDeltaY = 0.70f;
    internal const float FlatNormalMinY = 0.985f;
    internal const float MinSlopeNormalMinY = 0.69f;
    internal const float DoorLateralFallback = 0.20f;
    internal const float DoorApproachExtra = 0.20f;
    internal const float RampApproachOffset = Tile * 0.5f + 0.30f;
    internal const float RampLateralFallback = 0.28f;
    internal const float CornerMidShift = 0.40f;
    // On a diagonally linked square grid, routing around one removed tile center
    // between opposite edge midpoints has ratio sqrt(2) ≈ 1.414.
    internal const float PruneMaxDetourRatio = 1.45f;

    /// <summary>
    /// Normalized XZ offsets within a single tile, ordered center-first, then inner cardinals,
    /// then edge midpoints, then inner diagonals.
    /// </summary>
    internal readonly record struct OffsetCandidate(float X, float Z, float DistFromCenter);

    internal static readonly OffsetCandidate[] TileOffsets = BuildTileOffsets();

    private static OffsetCandidate[] BuildTileOffsets()
    {
        (float x, float z)[] raw =
        [
            (0f, 0f),
            (0.32f, 0f), (-0.32f, 0f), (0f, 0.32f), (0f, -0.32f),
            (0.52f, 0f), (-0.52f, 0f), (0f, 0.52f), (0f, -0.52f),
            (0.32f, 0.32f), (0.32f, -0.32f), (-0.32f, 0.32f), (-0.32f, -0.32f)
        ];
        OffsetCandidate[] result = new OffsetCandidate[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            float dist = MathF.Sqrt(raw[i].x * raw[i].x + raw[i].z * raw[i].z);
            result[i] = new OffsetCandidate(raw[i].x, raw[i].z, dist);
        }
        return result;
    }

    internal enum ClearanceRank : byte
    {
        Blocked = 0,
        Strict = 1,
        Preferred = 2
    }

    internal readonly record struct CandidateScore(bool Valid, ClearanceRank Clearance, float DistFromCenter);

    /// <summary>
    /// Returns true if candidate <paramref name="next"/> strictly beats <paramref name="best"/>.
    /// Prefers full preferred margin, then strict body clearance, then closest to center.
    /// </summary>
    internal static bool IsBetterCandidate(CandidateScore next, CandidateScore best)
    {
        if (!next.Valid) return false;
        if (!best.Valid) return true;
        if (next.Clearance != best.Clearance) return next.Clearance > best.Clearance;
        return next.DistFromCenter < best.DistFromCenter - 1e-4f;
    }

    /// <summary>
    /// Picks the best offset inside a tile using the caller's clearance evaluator.
    /// Stops immediately when the center clears the preferred margin.
    /// </summary>
    internal static int PickBestTileOffset(Func<OffsetCandidate, CandidateScore> evaluate, out CandidateScore best)
    {
        int bestIndex = -1;
        best = default;
        for (int i = 0; i < TileOffsets.Length; i++)
        {
            CandidateScore score = evaluate(TileOffsets[i]);
            if (i == 0 && score.Valid && score.Clearance == ClearanceRank.Preferred)
            {
                best = score;
                return 0;
            }
            if (IsBetterCandidate(score, best))
            {
                best = score;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    /// <summary>
    /// Returns true when a hit normal represents a walkable slope steeper than flat floor.
    /// </summary>
    internal static bool IsWalkableSlope(Vector3 normal, float minWalkableNormalY)
    {
        float floorCos = Math.Max(minWalkableNormalY, MinSlopeNormalMinY);
        return normal.y >= floorCos && normal.y < FlatNormalMinY;
    }

    /// <summary>
    /// Horizontal downhill unit direction derived purely from a sloped floor normal.
    /// Returns false if the normal is effectively flat.
    /// </summary>
    internal static bool TryDownhillDirection(Vector3 normal, out Vector3 downDir)
    {
        Vector3 flat = new(normal.x, 0f, normal.z);
        float sqr = flat.sqrMagnitude;
        if (sqr < 1e-4f)
        {
            downDir = Vector3.zero;
            return false;
        }
        downDir = flat / MathF.Sqrt(sqr);
        return true;
    }

    /// <summary>
    /// Emits explicit lower-entry and upper-landing approach candidates (with lateral fallbacks)
    /// along the slope axis of a ramp tile.
    /// </summary>
    internal static void EmitRampApproaches(Vector3 center, Vector3 normal, List<Vector3> lower, List<Vector3> upper)
    {
        lower.Clear();
        upper.Clear();
        if (!TryDownhillDirection(normal, out Vector3 down)) return;

        Vector3 perp = new(-down.z, 0f, down.x);
        float sin = MathF.Sqrt(MathF.Max(0f, 1f - normal.y * normal.y));
        float halfRise = Math.Clamp((Tile * 0.5f) * sin / MathF.Max(normal.y, 0.25f), 0.15f, Tile);
        Vector3 lowCenter = center + down * RampApproachOffset - new Vector3(0f, halfRise, 0f);
        Vector3 highCenter = center - down * RampApproachOffset + new Vector3(0f, halfRise, 0f);

        lower.Add(lowCenter);
        lower.Add(lowCenter + perp * RampLateralFallback);
        lower.Add(lowCenter - perp * RampLateralFallback);
        lower.Add(center + down * (RampApproachOffset + 0.35f) - new Vector3(0f, halfRise, 0f));

        upper.Add(highCenter);
        upper.Add(highCenter + perp * RampLateralFallback);
        upper.Add(highCenter - perp * RampLateralFallback);
        upper.Add(center - down * (RampApproachOffset + 0.35f) + new Vector3(0f, halfRise, 0f));
    }

    /// <summary>
    /// Emits doorway approach positions on both sides of a gate frame, including slightly deeper
    /// and laterally shifted fallbacks when furniture crowds the immediate threshold.
    /// </summary>
    internal static void EmitDoorApproaches(Vector3 origin, Vector3 forward, Vector3 right,
        List<Vector3> negSide, List<Vector3> posSide)
    {
        negSide.Clear();
        posSide.Clear();
        float near = Tile * 0.5f;
        float far = near + DoorApproachExtra;
        Vector3[] offsets =
        [
            forward * near,
            forward * far,
            forward * near + right * DoorLateralFallback,
            forward * near - right * DoorLateralFallback,
            forward * far + right * DoorLateralFallback,
            forward * far - right * DoorLateralFallback
        ];
        foreach (Vector3 offset in offsets)
        {
            negSide.Add(origin - offset);
            posSide.Add(origin + offset);
        }
    }

    /// <summary>
    /// Generalized door crossing check in the gate frame's local space.
    /// Allows slight lateral offsets within the clear opening while still blocking jamb grazing.
    /// </summary>
    internal static bool AcrossDoor(Vector3 start, Vector3 end, float bodyRadius, float clearHalfWidth)
    {
        float minDepth = bodyRadius + 0.10f;
        if (MathF.Min(MathF.Abs(start.z), MathF.Abs(end.z)) <= minDepth) return false;
        if (start.z * end.z >= 0f) return false;
        float maxLateral = MathF.Max(0.15f, clearHalfWidth - bodyRadius);
        if (MathF.Max(MathF.Abs(start.x), MathF.Abs(end.x)) > maxLateral) return false;
        return MathF.Abs(start.y - end.y) <= 0.15f;
    }

    /// <summary>
    /// Returns true when two points are close enough to test as direct neighbors.
    /// </summary>
    internal static bool Adjacent(Vector3 a, Vector3 b, bool ramp)
    {
        Vector3 delta = a - b;
        float maxDy = ramp ? MaxRampDeltaY : MaxFlatDeltaY;
        if (MathF.Abs(delta.y) > maxDy) return false;
        delta.y = 0f;
        return delta.sqrMagnitude is >= 0.01f and <= MaxFlatNeighborDist * MaxFlatNeighborDist;
    }

    /// <summary>
    /// Returns true when two disconnected component nodes are eligible for corner/turn bridging.
    /// </summary>
    internal static bool CanTryBridge(Vector3 a, Vector3 b)
    {
        Vector3 delta = a - b;
        if (MathF.Abs(delta.y) > MaxBridgeDeltaY) return false;
        delta.y = 0f;
        float sqr = delta.sqrMagnitude;
        return sqr is >= 0.04f and <= MaxBridgeDist * MaxBridgeDist;
    }

    /// <summary>
    /// Generates L-turn and lateral-midpoint intermediate candidates in the station's local frame
    /// to bridge a pair of disconnected nodes around a corner or pillar.
    /// </summary>
    internal static void EmitBridgeCandidates(Vector3 a, Vector3 b, List<Vector3> candidates)
    {
        candidates.Clear();
        float midY = (a.y + b.y) * 0.5f;
        Vector3 mid = (a + b) * 0.5f;
        Vector3 flat = new(b.x - a.x, 0f, b.z - a.z);
        float len = MathF.Sqrt(flat.sqrMagnitude);

        // L-turn corners in the station's local XZ axes.
        if (MathF.Abs(b.x - a.x) > 0.25f && MathF.Abs(b.z - a.z) > 0.25f)
        {
            candidates.Add(new Vector3(a.x, midY, b.z));
            candidates.Add(new Vector3(b.x, midY, a.z));
        }

        candidates.Add(mid);
        if (len > 0.1f)
        {
            Vector3 perp = new(-flat.z / len, 0f, flat.x / len);
            candidates.Add(mid + perp * CornerMidShift);
            candidates.Add(mid - perp * CornerMidShift);
        }
    }

    internal enum ReachState : byte
    {
        Unreachable = 0,
        DoorGated = 1,
        Usable = 2
    }

    internal readonly record struct ReachEdge(int To, float Cost, bool IsDoor, bool DoorAccessible, bool IsAirlock);

    internal sealed class ReachResult
    {
        public ReachState[] States = [];
        public int[] StructuralComponent = [];
        public int[] UsableComponent = [];
        public int StructuralComponentCount;
        public int UsableComponentCount;
        public int UsableCount;
        public int DoorGatedCount;
        public int UnreachableCount;
    }

    /// <summary>
    /// Classifies every node via two dock-rooted breadth-first searches:
    /// Pass 1 traverses all non-airlock links (including locked doors) for structural reachability.
    /// Pass 2 traverses only currently accessible links for live usability.
    /// Never assumes the largest component is the dock component.
    /// </summary>
    internal static ReachResult ClassifyReachability(
        int nodeCount,
        IReadOnlyList<List<ReachEdge>> adjacency,
        IReadOnlyList<int> dockEntries,
        ReachResult? reuse = null)
    {
        ReachResult result = reuse ?? new ReachResult();
        if (result.States.Length != nodeCount)
        {
            result.States = new ReachState[nodeCount];
            result.StructuralComponent = new int[nodeCount];
            result.UsableComponent = new int[nodeCount];
        }
        else
        {
            Array.Clear(result.States, 0, nodeCount);
        }

        Array.Fill(result.StructuralComponent, -1);
        Array.Fill(result.UsableComponent, -1);
        result.StructuralComponentCount = 0;
        result.UsableComponentCount = 0;
        result.UsableCount = 0;
        result.DoorGatedCount = 0;
        result.UnreachableCount = 0;

        if (nodeCount == 0) return result;

        Queue<int> queue = new(Math.Min(nodeCount, 256));

        // Connected components over all non-airlock links (for diagnostics).
        for (int start = 0; start < nodeCount; start++)
        {
            if (result.StructuralComponent[start] >= 0) continue;
            int compId = result.StructuralComponentCount++;
            result.StructuralComponent[start] = compId;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                List<ReachEdge> edges = adjacency[cur];
                for (int i = 0; i < edges.Count; i++)
                {
                    ReachEdge edge = edges[i];
                    if (edge.IsAirlock || edge.To < 0 || edge.To >= nodeCount) continue;
                    if (result.StructuralComponent[edge.To] >= 0) continue;
                    result.StructuralComponent[edge.To] = compId;
                    queue.Enqueue(edge.To);
                }
            }
        }

        // Pass 1: structural reachability from verified dock entries.
        for (int i = 0; i < dockEntries.Count; i++)
        {
            int entry = dockEntries[i];
            if (entry < 0 || entry >= nodeCount || result.States[entry] != ReachState.Unreachable) continue;
            result.States[entry] = ReachState.DoorGated;
            queue.Enqueue(entry);
        }
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            List<ReachEdge> edges = adjacency[cur];
            for (int i = 0; i < edges.Count; i++)
            {
                ReachEdge edge = edges[i];
                if (edge.IsAirlock || edge.To < 0 || edge.To >= nodeCount) continue;
                if (result.States[edge.To] != ReachState.Unreachable) continue;
                result.States[edge.To] = ReachState.DoorGated;
                queue.Enqueue(edge.To);
            }
        }

        // Pass 2: live-accessible reachability from verified dock entries.
        for (int i = 0; i < dockEntries.Count; i++)
        {
            int entry = dockEntries[i];
            if (entry < 0 || entry >= nodeCount || result.States[entry] == ReachState.Usable) continue;
            result.States[entry] = ReachState.Usable;
            queue.Enqueue(entry);
        }
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            List<ReachEdge> edges = adjacency[cur];
            for (int i = 0; i < edges.Count; i++)
            {
                ReachEdge edge = edges[i];
                if (edge.IsAirlock || (edge.IsDoor && !edge.DoorAccessible)) continue;
                if (edge.To < 0 || edge.To >= nodeCount || result.States[edge.To] == ReachState.Usable) continue;
                result.States[edge.To] = ReachState.Usable;
                queue.Enqueue(edge.To);
            }
        }

        // Usable connected components (excluding door-blocked edges).
        for (int start = 0; start < nodeCount; start++)
        {
            if (result.UsableComponent[start] >= 0) continue;
            int compId = result.UsableComponentCount++;
            result.UsableComponent[start] = compId;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                List<ReachEdge> edges = adjacency[cur];
                for (int i = 0; i < edges.Count; i++)
                {
                    ReachEdge edge = edges[i];
                    if (edge.IsAirlock || (edge.IsDoor && !edge.DoorAccessible)) continue;
                    if (edge.To < 0 || edge.To >= nodeCount || result.UsableComponent[edge.To] >= 0) continue;
                    result.UsableComponent[edge.To] = compId;
                    queue.Enqueue(edge.To);
                }
            }
        }

        for (int i = 0; i < nodeCount; i++)
        {
            switch (result.States[i])
            {
                case ReachState.Usable: result.UsableCount++; break;
                case ReachState.DoorGated: result.DoorGatedCount++; break;
                default: result.UnreachableCount++; break;
            }
        }
        return result;
    }

    /// <summary>
    /// Marks redundant interior open-space nodes for removal without losing connectivity,
    /// room coverage, dead ends, or special nodes (dock, door, ramp, stair, bridge, tight clearance).
    /// Returns a bool array where true means the node should be pruned.
    /// </summary>
    internal static bool[] FindRedundantNodes(
        int nodeCount,
        IReadOnlyList<List<ReachEdge>> adjacency,
        IReadOnlyList<bool> pinned,
        IReadOnlyList<int> roomIds,
        IReadOnlyList<Vector3> positions,
        bool[]? reuse = null)
    {
        bool[] removed = reuse != null && reuse.Length == nodeCount ? reuse : new bool[nodeCount];
        Array.Clear(removed, 0, nodeCount);
        if (nodeCount == 0) return removed;

        Dictionary<int, int> roomCounts = [];
        for (int i = 0; i < nodeCount; i++)
        {
            int room = roomIds[i];
            if (room < 0) continue;
            roomCounts.TryGetValue(room, out int count);
            roomCounts[room] = count + 1;
        }

        // Track incoming edges so we never prune a node with asymmetric directional links.
        bool[] symmetric = new bool[nodeCount];
        for (int i = 0; i < nodeCount; i++)
        {
            symmetric[i] = true;
            List<ReachEdge> edges = adjacency[i];
            for (int e = 0; e < edges.Count; e++)
            {
                int to = edges[e].To;
                if (to < 0 || to >= nodeCount) continue;
                if (!HasEdge(adjacency[to], i))
                {
                    symmetric[i] = false;
                    break;
                }
            }
        }

        // Evaluate highest-degree interior hubs first so a 3x3 center is pruned
        // before its lower-degree perimeter nodes.
        int[] order = new int[nodeCount];
        for (int i = 0; i < nodeCount; i++) order[i] = i;
        Array.Sort(order, (a, b) => adjacency[b].Count.CompareTo(adjacency[a].Count));

        // Only prune interior nodes with 4+ neighbors and only non-door, non-airlock links.
        List<int> neighbors = new(16);
        for (int oi = 0; oi < nodeCount; oi++)
        {
            int v = order[oi];
            if (pinned[v] || !symmetric[v]) continue;
            int room = roomIds[v];
            if (room >= 0 && roomCounts.TryGetValue(room, out int remaining) && remaining <= 1) continue;

            neighbors.Clear();
            List<ReachEdge> edges = adjacency[v];
            bool skip = false;
            for (int e = 0; e < edges.Count; e++)
            {
                ReachEdge edge = edges[e];
                if (edge.IsDoor || edge.IsAirlock || edge.To < 0 || edge.To >= nodeCount || removed[edge.To])
                {
                    if (edge.IsDoor || edge.IsAirlock)
                    {
                        skip = true;
                        break;
                    }
                    continue;
                }
                if (!neighbors.Contains(edge.To)) neighbors.Add(edge.To);
            }
            // Only prune true interior hubs (4+ neighbors), never outer corners or alcove walls.
            if (skip || neighbors.Count < 4) continue;

            // Every pair of neighbors must remain connected in G \ {v} within 3 hops
            // and without detouring more than PruneMaxDetourRatio over the path through v.
            bool allGood = true;
            for (int aIdx = 0; aIdx < neighbors.Count && allGood; aIdx++)
            {
                int a = neighbors[aIdx];
                for (int bIdx = aIdx + 1; bIdx < neighbors.Count; bIdx++)
                {
                    int b = neighbors[bIdx];
                    float viaV = Vector3.Distance(positions[a], positions[v]) + Vector3.Distance(positions[v], positions[b]);
                    float alt = BestThreeHopCost(a, b, v, adjacency, removed);
                    if (alt > viaV * PruneMaxDetourRatio)
                    {
                        allGood = false;
                        break;
                    }
                }
            }
            if (!allGood) continue;

            removed[v] = true;
            if (room >= 0) roomCounts[room]--;
        }
        return removed;
    }

    private static bool HasEdge(List<ReachEdge> edges, int target)
    {
        for (int i = 0; i < edges.Count; i++)
        {
            if (edges[i].To == target) return true;
        }
        return false;
    }

    private static float BestThreeHopCost(int a, int b, int excluded,
        IReadOnlyList<List<ReachEdge>> adjacency, bool[] removed)
    {
        float best = float.PositiveInfinity;
        List<ReachEdge> aEdges = adjacency[a];
        for (int i = 0; i < aEdges.Count; i++)
        {
            ReachEdge e1 = aEdges[i];
            if (e1.IsDoor || e1.IsAirlock || e1.To == excluded || removed[e1.To]) continue;
            if (e1.To == b)
            {
                if (e1.Cost < best) best = e1.Cost;
                continue;
            }
            if (e1.Cost >= best) continue;

            List<ReachEdge> m1Edges = adjacency[e1.To];
            for (int j = 0; j < m1Edges.Count; j++)
            {
                ReachEdge e2 = m1Edges[j];
                if (e2.IsDoor || e2.IsAirlock || e2.To == excluded || e2.To == a || removed[e2.To]) continue;
                float c12 = e1.Cost + e2.Cost;
                if (c12 >= best) continue;
                if (e2.To == b)
                {
                    best = c12;
                    continue;
                }

                List<ReachEdge> m2Edges = adjacency[e2.To];
                for (int k = 0; k < m2Edges.Count; k++)
                {
                    ReachEdge e3 = m2Edges[k];
                    if (e3.IsDoor || e3.IsAirlock || e3.To != b) continue;
                    float total = c12 + e3.Cost;
                    if (total < best) best = total;
                }
            }
        }
        return best;
    }
}
