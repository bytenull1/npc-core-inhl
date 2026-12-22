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
    internal const float MinBridgeClearDist = 0.45f;
    internal const float NearMergeDist = 0.45f;
    internal const float ShallowTurnMinCos = 0.707f; // <= 45 deg turn deflection (>= 135 deg interior)
    internal const float MaxShallowJogOffset = 0.45f;
    internal const float SliverChordMaxPerp = 0.35f;
    internal const float SliverChordMaxRatio = 1.10f;
    internal const float StairUndersideSlab = 0.25f;
    internal const float MinOpenDiagonalDist = 1.1f * Tile;
    internal const float MaxOpenDiagonalDist = 2.3f * Tile;
    internal const float MinOpenDiagonalAspect = 0.45f;
    internal const int MaxOpenDiagonalsPerNode = 4;
    internal const int MaxOpenDiagonalDegree = 8;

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
            (0.16f, 0f), (-0.16f, 0f), (0f, 0.16f), (0f, -0.16f),
            (0.32f, 0f), (-0.32f, 0f), (0f, 0.32f), (0f, -0.32f),
            (0.48f, 0f), (-0.48f, 0f), (0f, 0.48f), (0f, -0.48f),
            (0.24f, 0.24f), (0.24f, -0.24f), (-0.24f, 0.24f), (-0.24f, -0.24f),
            (0.40f, 0.40f), (0.40f, -0.40f), (-0.40f, 0.40f), (-0.40f, -0.40f)
        ];
        OffsetCandidate[] result = new OffsetCandidate[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            float dist = MathF.Sqrt(raw[i].x * raw[i].x + raw[i].z * raw[i].z);
            result[i] = new OffsetCandidate(raw[i].x, raw[i].z, dist);
        }
        // Sort by distance from center ascending so the first Preferred hit in PickBestTileOffset
        // is guaranteed optimal and allows an immediate early exit.
        Array.Sort(result, static (a, b) => a.DistFromCenter.CompareTo(b.DistFromCenter));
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
    /// Always keeps a walkable center, including when it has only body clearance.
    /// </summary>
    internal static int PickBestTileOffset(Func<OffsetCandidate, CandidateScore> evaluate, out CandidateScore best)
    {
        int bestIndex = -1;
        best = default;
        for (int i = 0; i < TileOffsets.Length; i++)
        {
            CandidateScore score = evaluate(TileOffsets[i]);
            if (i == 0 && score.Valid)
            {
                best = score;
                return 0;
            }
            if (IsBetterCandidate(score, best))
            {
                best = score;
                bestIndex = i;
                if (best.Clearance == ClearanceRank.Preferred) return i;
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
    /// Classifies whether <paramref name="neighbor"/> lies on the downhill or uphill side of a
    /// ramp at <paramref name="rampCenter"/> with <paramref name="rampNormal"/>. Returns false
    /// when the neighbor is primarily lateral to the slope axis.
    /// </summary>
    internal static bool TryRampSide(Vector3 rampCenter, Vector3 rampNormal, Vector3 neighbor, out bool isDownhill)
    {
        isDownhill = false;
        if (!TryDownhillDirection(rampNormal, out Vector3 down)) return false;
        Vector3 flat = new(neighbor.x - rampCenter.x, 0f, neighbor.z - rampCenter.z);
        float lenSqr = flat.sqrMagnitude;
        if (lenSqr < 1e-4f) return false;
        float along = Vector3.Dot(flat, down) / MathF.Sqrt(lenSqr);
        if (MathF.Abs(along) < 0.35f) return false;
        isDownhill = along > 0f;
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
        Vector3 lowCenter = center + down * Tile - new Vector3(0f, halfRise, 0f);
        Vector3 highCenter = center - down * Tile + new Vector3(0f, halfRise, 0f);
        Vector3 lowNear = center + down * RampApproachOffset - new Vector3(0f, halfRise, 0f);
        Vector3 highNear = center - down * RampApproachOffset + new Vector3(0f, halfRise, 0f);

        lower.Add(lowCenter);
        lower.Add(lowNear);
        lower.Add(lowNear + perp * RampLateralFallback);
        lower.Add(lowNear - perp * RampLateralFallback);
        lower.Add(center + down * (RampApproachOffset + 0.35f) - new Vector3(0f, halfRise, 0f));

        upper.Add(highCenter);
        upper.Add(highNear);
        upper.Add(highNear + perp * RampLateralFallback);
        upper.Add(highNear - perp * RampLateralFallback);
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
    /// Generates shifted midpoints to bridge a pair when cardinal turns and direct travel are blocked.
    /// </summary>
    internal static void EmitOffsetBridgeCandidates(Vector3 a, Vector3 b, List<Vector3> candidates)
    {
        candidates.Clear();
        Vector3 mid = (a + b) * 0.5f;
        Vector3 flat = new(b.x - a.x, 0f, b.z - a.z);
        float len = MathF.Sqrt(flat.sqrMagnitude);

        if (len > 0.1f)
        {
            Vector3 perp = new(-flat.z / len, 0f, flat.x / len);
            candidates.Add(mid + perp * CornerMidShift);
            candidates.Add(mid - perp * CornerMidShift);
            candidates.Add(mid);
            candidates.Add(mid + perp * (CornerMidShift * 0.5f));
            candidates.Add(mid - perp * (CornerMidShift * 0.5f));
        }
    }

    /// <summary>
    /// Emits nudged right-angle corner candidates for joining disconnected components around
    /// tight furniture alcoves or chamfered walls (e.g. a U-shaped reception desk).
    /// </summary>
    internal static void EmitNudgedCornerCandidates(Vector3 a, Vector3 b, List<Vector3> candidates)
    {
        candidates.Clear();
        float height = (a.y + b.y) * 0.5f;
        Vector3 c1 = new(a.x, height, b.z);
        Vector3 c2 = new(b.x, height, a.z);
        float sx = b.x >= a.x ? 1f : -1f;
        float sz = b.z >= a.z ? 1f : -1f;
        float[] shifts = [0.25f, 0.40f];
        foreach (float s in shifts)
        {
            candidates.Add(c1 + new Vector3(sx * s, 0f, -sz * s * 0.5f));
            candidates.Add(c1 + new Vector3(sx * s, 0f, 0f));
            candidates.Add(c1 + new Vector3(0f, 0f, -sz * s));
            candidates.Add(c2 + new Vector3(-sx * s * 0.5f, 0f, sz * s));
            candidates.Add(c2 + new Vector3(0f, 0f, sz * s));
            candidates.Add(c2 + new Vector3(-sx * s, 0f, 0f));
        }
    }

    /// <summary>
    /// Returns true when direct chord <paramref name="a"/>-&gt;<paramref name="b"/> forms a narrow
    /// sliver triangle (or collinear overlap) over intermediate node <paramref name="mid"/>.
    /// </summary>
    internal static bool IsRedundantSliverChord(Vector3 a, Vector3 mid, Vector3 b)
    {
        Vector3 ab = b - a;
        Vector3 am = mid - a;
        Vector3 mb = b - mid;
        ab.y = 0f;
        am.y = 0f;
        mb.y = 0f;
        float abSqr = ab.sqrMagnitude;
        float amSqr = am.sqrMagnitude;
        float mbSqr = mb.sqrMagnitude;
        if (abSqr < 0.04f || amSqr < 0.01f || mbSqr < 0.01f) return false;
        if (Vector3.Dot(am, ab) <= 0f || Vector3.Dot(mb, ab) <= 0f) return false;

        float abLen = MathF.Sqrt(abSqr);
        float cross = MathF.Abs(ab.x * am.z - ab.z * am.x);
        float perp = cross / abLen;
        if (perp > SliverChordMaxPerp) return false;
        return MathF.Sqrt(amSqr) + MathF.Sqrt(mbSqr) <= abLen * SliverChordMaxRatio;
    }

    internal enum ReachState : byte
    {
        Unreachable = 0,
        DoorGated = 1,
        Usable = 2,
        OutdoorUsable = 3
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
        public int OutdoorUsableCount;
        public int DoorGatedCount;
        public int UnreachableCount;
        internal readonly Queue<int> ScratchQueue = new();
    }

    /// <summary>
    /// Classifies every node via dock-rooted breadth-first searches (plus optional exterior airlock
    /// entries for OutdoorUsable classification):
    /// Pass 1 traverses all links (including airlock links) from dock and outdoor entries for
    /// structural reachability, marking airlock chambers and airlock-separated indoor rooms
    /// (e.g. FuelRefinery) as DoorGated instead of Unreachable.
    /// Pass 2 traverses only currently accessible indoor links from dock entries (never entering
    /// outdoor nodes) for live indoor usability.
    /// Pass 3 traverses exterior non-airlock links from airlock outer exits for OutdoorUsable
    /// classification without ever overwriting indoor Usable states or crossing airlocks.
    /// Never assumes the largest component is the dock component.
    /// </summary>
    internal static ReachResult ClassifyReachability(
        int nodeCount,
        IReadOnlyList<List<ReachEdge>> adjacency,
        IReadOnlyList<int> dockEntries,
        ReachResult? reuse = null,
        IReadOnlyList<int>? outdoorEntries = null,
        bool[]? isOutdoor = null)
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
        result.OutdoorUsableCount = 0;
        result.DoorGatedCount = 0;
        result.UnreachableCount = 0;

        if (nodeCount == 0) return result;

        Queue<int> queue = result.ScratchQueue;
        queue.Clear();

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

        // Pass 1: structural reachability from verified dock entries and airlock exterior entries
        // (including airlock links so chambers and airlock-separated rooms like FuelRefinery stay
        // DoorGated rather than Unreachable).
        for (int i = 0; i < dockEntries.Count; i++)
        {
            int entry = dockEntries[i];
            if (entry < 0 || entry >= nodeCount || result.States[entry] != ReachState.Unreachable) continue;
            result.States[entry] = ReachState.DoorGated;
            queue.Enqueue(entry);
        }
        if (outdoorEntries != null)
        {
            for (int i = 0; i < outdoorEntries.Count; i++)
            {
                int entry = outdoorEntries[i];
                if (entry < 0 || entry >= nodeCount || result.States[entry] != ReachState.Unreachable) continue;
                result.States[entry] = ReachState.DoorGated;
                queue.Enqueue(entry);
            }
        }
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            List<ReachEdge> edges = adjacency[cur];
            for (int i = 0; i < edges.Count; i++)
            {
                ReachEdge edge = edges[i];
                if (edge.To < 0 || edge.To >= nodeCount) continue;
                if (result.States[edge.To] != ReachState.Unreachable) continue;
                result.States[edge.To] = ReachState.DoorGated;
                queue.Enqueue(edge.To);
            }
        }

        // Pass 2: live-accessible indoor reachability from verified dock entries (never enters outdoor nodes).
        for (int i = 0; i < dockEntries.Count; i++)
        {
            int entry = dockEntries[i];
            if (entry < 0 || entry >= nodeCount || result.States[entry] == ReachState.Usable) continue;
            if (isOutdoor != null && entry < isOutdoor.Length && isOutdoor[entry]) continue;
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
                if (edge.IsDoor && !edge.DoorAccessible) continue;
                if (edge.To < 0 || edge.To >= nodeCount || result.States[edge.To] == ReachState.Usable) continue;
                if (isOutdoor != null && edge.To < isOutdoor.Length && isOutdoor[edge.To]) continue;
                if (edge.IsAirlock && isOutdoor == null) continue;
                result.States[edge.To] = ReachState.Usable;
                queue.Enqueue(edge.To);
            }
        }

        // Pass 3: exterior reachability from EVA airlock outer exits (never crosses airlocks,
        // never enters indoor nodes, and never overwrites Usable).
        if (outdoorEntries != null)
        {
            for (int i = 0; i < outdoorEntries.Count; i++)
            {
                int entry = outdoorEntries[i];
                if (entry < 0 || entry >= nodeCount || result.States[entry] == ReachState.Usable ||
                    result.States[entry] == ReachState.OutdoorUsable) continue;
                if (isOutdoor != null && entry < isOutdoor.Length && !isOutdoor[entry]) continue;
                result.States[entry] = ReachState.OutdoorUsable;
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
                    if (edge.To < 0 || edge.To >= nodeCount) continue;
                    if (isOutdoor != null && edge.To < isOutdoor.Length && !isOutdoor[edge.To]) continue;
                    if (result.States[edge.To] == ReachState.Usable ||
                        result.States[edge.To] == ReachState.OutdoorUsable) continue;
                    result.States[edge.To] = ReachState.OutdoorUsable;
                    queue.Enqueue(edge.To);
                }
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
                case ReachState.OutdoorUsable: result.OutdoorUsableCount++; break;
                case ReachState.DoorGated: result.DoorGatedCount++; break;
                default: result.UnreachableCount++; break;
            }
        }
        return result;
    }

    internal const float AxisTolerance = 0.02f;
    internal const float MaxMergedLength = 3f * Tile + AxisTolerance;

    internal static bool IsCardinal(Vector3 delta) =>
        MathF.Min(MathF.Abs(delta.x), MathF.Abs(delta.z)) <= AxisTolerance;

    internal static bool CanMergeCardinalRun(Vector3 a, Vector3 middle, Vector3 b)
    {
        Vector3 run = b - a;
        Vector3 first = middle - a;
        Vector3 last = b - middle;
        if (!IsCardinal(run) || run.sqrMagnitude > MaxMergedLength * MaxMergedLength ||
            Vector3.Dot(first, last) <= 0f || MathF.Abs(first.y) > AxisTolerance || MathF.Abs(last.y) > AxisTolerance)
            return false;

        return MathF.Abs(run.x) >= MathF.Abs(run.z)
            ? MathF.Abs(first.z) <= AxisTolerance && MathF.Abs(last.z) <= AxisTolerance
            : MathF.Abs(first.x) <= AxisTolerance && MathF.Abs(last.x) <= AxisTolerance;
    }

    /// <summary>
    /// Returns true when <paramref name="middle"/> is a shallow turn or small lateral jog along
    /// a flat segment from <paramref name="a"/> to <paramref name="b"/> that can be replaced by
    /// a verified direct edge without cutting a genuine 90-degree corner.
    /// </summary>
    internal static bool CanCollapseShallowTurn(Vector3 a, Vector3 middle, Vector3 b)
    {
        Vector3 run = b - a;
        Vector3 first = middle - a;
        Vector3 last = b - middle;
        if (MathF.Abs(first.y) > AxisTolerance || MathF.Abs(last.y) > AxisTolerance) return false;
        run.y = 0f;
        first.y = 0f;
        last.y = 0f;
        float runSqr = run.sqrMagnitude;
        float firstSqr = first.sqrMagnitude;
        float lastSqr = last.sqrMagnitude;
        if (runSqr < 0.01f || runSqr > MaxMergedLength * MaxMergedLength || firstSqr < 1e-6f || lastSqr < 1e-6f)
            return false;

        float dot = Vector3.Dot(first, last);
        if (dot > 0f)
        {
            float cosTurn = dot / MathF.Sqrt(firstSqr * lastSqr);
            if (cosTurn >= ShallowTurnMinCos) return true;
        }

        // Also collapse a short sideways jog whose perpendicular deviation from A->B is small,
        // as long as the middle point projects strictly between A and B.
        if (Vector3.Dot(first, run) <= 0f || Vector3.Dot(last, run) <= 0f) return false;
        float runLen = MathF.Sqrt(runSqr);
        float cross = MathF.Abs(run.x * first.z - run.z * first.x);
        float perpDist = cross / runLen;
        return perpDist <= MaxShallowJogOffset && MathF.Min(firstSqr, lastSqr) <= 0.55f * 0.55f;
    }

    /// <summary>
    /// Returns the maximum acceptable existing graph distance between two same-room flat points
    /// before adding a direct link or bridge. Returns 0 when the pair is not eligible for local
    /// detour repair (disconnected components are always eligible separately).
    /// </summary>
    internal static float LocalDetourBudget(Vector3 a, Vector3 b, bool cardinal, bool forCornerBridge = false)
    {
        Vector3 delta = b - a;
        if (MathF.Abs(delta.y) > MaxFlatDeltaY) return 0f;
        float dx = MathF.Abs(delta.x);
        float dz = MathF.Abs(delta.z);
        float straight = MathF.Sqrt(dx * dx + dz * dz);
        if (straight < 0.10f || straight > MaxBridgeDist + AxisTolerance) return 0f;

        if (cardinal) return straight * 1.25f + 0.25f;

        float minAxis = MathF.Min(dx, dz);
        if (minAxis <= Tile * 0.36f) return straight * 1.30f + 0.20f;

        // Keep open cardinal squares (ratio sqrt(2) = 1.414) and mild L-turns diagonal-free;
        // only add a short angled shortcut when the existing local path is a real detour.
        if (straight <= MaxFlatNeighborDist + AxisTolerance) return straight * 1.65f;

        // For right-angle corner bridges (not direct diagonals), allow repairing large
        // multi-meter detours around container rows or furniture corners up to MaxBridgeDist.
        if (forCornerBridge) return straight * 2.2f + Tile;
        return 0f;
    }

    /// <summary>
    /// Returns true when a floor point lies directly underneath a sloped BlockStairs flight
    /// whose base sits below standing <paramref name="headroom"/> (prevents cramped under-stair
    /// dead-end pockets without blocking landings or higher overhead flights).
    /// </summary>
    internal static bool IsUnderLowStair(Vector3 point, Vector3 flightCenter, Vector3 flightForward,
        float headroom, float bodyRadius)
    {
        float dy = flightCenter.y - point.y;
        if (dy < -0.15f || dy >= headroom) return false;

        Vector3 fwd = new(flightForward.x, 0f, flightForward.z);
        float fwdLenSqr = fwd.sqrMagnitude;
        if (fwdLenSqr < 1e-4f) return false;
        fwd /= MathF.Sqrt(fwdLenSqr);
        Vector3 right = new(fwd.z, 0f, -fwd.x);

        Vector3 delta = point - flightCenter;
        float along = delta.x * fwd.x + delta.z * fwd.z;
        float across = delta.x * right.x + delta.z * right.z;
        float halfFootprint = Tile * 0.52f + bodyRadius * 0.5f;
        return MathF.Abs(along) <= halfFootprint && MathF.Abs(across) <= halfFootprint;
    }

    /// <summary>
    /// Returns true when two flat points form a clean octilinear diagonal candidate in open space
    /// (bounded length, clearly diagonal rather than nearly cardinal).
    /// </summary>
    internal static bool IsCleanOpenDiagonal(Vector3 a, Vector3 b)
    {
        if (MathF.Abs(b.y - a.y) > MaxFlatDeltaY) return false;
        float dx = MathF.Abs(b.x - a.x);
        float dz = MathF.Abs(b.z - a.z);
        float maxAxis = MathF.Max(dx, dz);
        float minAxis = MathF.Min(dx, dz);
        if (maxAxis < 1e-4f || minAxis < maxAxis * MinOpenDiagonalAspect) return false;
        float distSqr = dx * dx + dz * dz;
        return distSqr >= MinOpenDiagonalDist * MinOpenDiagonalDist &&
               distSqr <= MaxOpenDiagonalDist * MaxOpenDiagonalDist;
    }

    /// <summary>
    /// Limits only open-space diagonal additions; existing links still count toward the
    /// node's total degree so the result remains a bounded, planar-looking neighborhood.
    /// </summary>
    internal static bool CanAddOpenDiagonal(int activeDegree, int openDiagonals) =>
        activeDegree < MaxOpenDiagonalDegree && openDiagonals < MaxOpenDiagonalsPerNode;

    /// <summary>
    /// Returns true when 2D XZ segments <paramref name="a"/>-<paramref name="b"/> and
    /// <paramref name="c"/>-<paramref name="d"/> strictly cross at an interior point (ignoring shared endpoints).
    /// </summary>
    internal static bool SegmentsCross2D(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        if (SameXZ(a, c) || SameXZ(a, d) || SameXZ(b, c) || SameXZ(b, d)) return false;
        float d1 = Cross2D(c, d, a);
        float d2 = Cross2D(c, d, b);
        float d3 = Cross2D(a, b, c);
        float d4 = Cross2D(a, b, d);
        const float eps = 1e-4f;
        return ((d1 > eps && d2 < -eps) || (d1 < -eps && d2 > eps)) &&
               ((d3 > eps && d4 < -eps) || (d3 < -eps && d4 > eps));
    }

    private static bool SameXZ(Vector3 a, Vector3 b)
    {
        float dx = a.x - b.x;
        float dz = a.z - b.z;
        return dx * dx + dz * dz < 1e-4f;
    }

    private static float Cross2D(Vector3 o, Vector3 a, Vector3 b) =>
        (a.x - o.x) * (b.z - o.z) - (a.z - o.z) * (b.x - o.x);
}
