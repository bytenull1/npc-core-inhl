using System.Collections.Generic;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StationNavLayout;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    private readonly record struct NeighborPair(int A, int B, float Distance);
    private readonly record struct OffsetOption(Vector3 World, Vector3 Local, Vector3 Normal, ClearanceRank Clearance, float Dist);
    private readonly Queue<int> localSearch = new();
    private readonly Dictionary<int, float> localCosts = [];

    private bool LinkCardinalSliced(Snapshot snap, BuildJob job, long sliceStart, double budgetMs)
    {
        int count = snap.Nodes.Count;
        int bucketRadius = Mathf.CeilToInt(MaxBridgeDist / BucketSize);
        while (job.LinkNodeCursor < count)
        {
            int i = job.LinkNodeCursor++;
            GeneratedNode a = snap.Nodes[i];
            Vector2Int key = Bucket(a.LocalFeet);
            for (int dx = -bucketRadius; dx <= bucketRadius; dx++)
            {
                for (int dz = -bucketRadius; dz <= bucketRadius; dz++)
                {
                    if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                    foreach (int j in bucket)
                    {
                        if (job.RoomScopedCopied)
                        {
                            if (j == i || (j >= job.FirstNewNode && j < i)) continue;
                        }
                        else if (j <= i) continue;
                        GeneratedNode b = snap.Nodes[j];
                        if (a.IsOutdoor != b.IsOutdoor) continue;
                        Vector3 delta = a.LocalFeet - b.LocalFeet;
                        bool rampPair = a.Kind is NodeKind.Ramp or NodeKind.Stair || b.Kind is NodeKind.Ramp or NodeKind.Stair;
                        bool terrainPair = a.IsOutdoor || b.IsOutdoor;
                        if (a.Kind == NodeKind.Stair && b.Kind == NodeKind.Stair) continue;
                        if (!CanTryBridge(a.LocalFeet, b.LocalFeet)) continue;
                        bool near = Adjacent(a.LocalFeet, b.LocalFeet, rampPair || terrainPair);
                        int lo = i < j ? i : j;
                        int hi = i < j ? j : i;
                        NeighborPair pair = new(lo, hi, delta.sqrMagnitude);
                        if (near && IsCardinal(delta))
                        {
                            TryLink(snap, lo, hi, reportRejection: true);
                        }
                        else if (near && (a.Kind == NodeKind.Ramp) != (b.Kind == NodeKind.Ramp))
                        {
                            job.RampFallbacks.Add(pair);
                        }
                        else if (!IsCardinal(delta))
                        {
                            job.Turns.Add(pair);
                        }
                        else
                        {
                            job.Gaps.Add(pair);
                        }
                    }
                }
            }
            if ((i & 7) == 7 && ElapsedMs(sliceStart) >= budgetMs) return false;
        }
        job.RampFallbacks.Sort(ComparePairs);
        job.Gaps.Sort(ComparePairs);
        job.Turns.Sort(ComparePairs);
        return true;
    }

    private bool LinkSecondarySliced(Snapshot snap, BuildJob job, long sliceStart, double budgetMs)
    {
        // Phase 0: rampFallbacks, 1: gaps, 2: direct turns, 3: corner bridges, 4: last-resort disconnected bridges.
        while (job.SecondaryPhase < 5)
        {
            switch (job.SecondaryPhase)
            {
                case 0:
                    while (job.SecondaryCursor < job.RampFallbacks.Count)
                    {
                        NeighborPair pair = job.RampFallbacks[job.SecondaryCursor++];
                        GeneratedNode a = snap.Nodes[pair.A];
                        GeneratedNode b = snap.Nodes[pair.B];
                        int rampIdx = a.Kind == NodeKind.Ramp ? pair.A : pair.B;
                        GeneratedNode ramp = snap.Nodes[rampIdx];
                        GeneratedNode landing = rampIdx == pair.A ? b : a;
                        if (TryRampSide(ramp.LocalFeet, ramp.LocalNormal, landing.LocalFeet, out bool isDownhill) &&
                            !HasRampSideLink(snap, rampIdx, isDownhill))
                        {
                            TryLink(snap, pair.A, pair.B, reportRejection: false);
                        }
                        if ((job.SecondaryCursor & 7) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
                    }
                    break;
                case 1:
                    while (job.SecondaryCursor < job.Gaps.Count)
                    {
                        NeighborPair pair = job.Gaps[job.SecondaryCursor++];
                        if (NeedsLocalLink(snap, pair, cardinal: true)) TryLink(snap, pair.A, pair.B);
                        if ((job.SecondaryCursor & 15) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
                    }
                    break;
                case 2:
                    while (job.SecondaryCursor < job.Turns.Count)
                    {
                        NeighborPair pair = job.Turns[job.SecondaryCursor++];
                        bool disconnected = FindRoot(pair.A) != FindRoot(pair.B);
                        if (disconnected || NeedsLocalLink(snap, pair, cardinal: false))
                            TryLink(snap, pair.A, pair.B);
                        if ((job.SecondaryCursor & 15) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
                    }
                    break;
                case 3:
                    while (job.SecondaryCursor < job.Turns.Count)
                    {
                        NeighborPair pair = job.Turns[job.SecondaryCursor++];
                        GeneratedNode a = snap.Nodes[pair.A];
                        GeneratedNode b = snap.Nodes[pair.B];
                        bool disconnected = FindRoot(pair.A) != FindRoot(pair.B);
                        if (a.RoomIndex == b.RoomIndex && a.RoomIndex >= 0 &&
                            Mathf.Abs(a.LocalFeet.y - b.LocalFeet.y) <= MaxFlatDeltaY &&
                            (disconnected || (a.Kind == NodeKind.Flat && b.Kind == NodeKind.Flat)) &&
                            IsFloorLike(a.Kind) && IsFloorLike(b.Kind) &&
                            NeedsLocalLink(snap, pair, cardinal: false, forCornerBridge: true))
                        {
                            Vector3 p = a.LocalFeet;
                            Vector3 q = b.LocalFeet;
                            float height = (p.y + q.y) * 0.5f;
                            float minLeg = disconnected || HasLargeDetour(snap, pair) ? 0.15f : MinBridgeClearDist;
                            if (!TryBridge(snap, pair, new Vector3(p.x, height, q.z), minLeg))
                                TryBridge(snap, pair, new Vector3(q.x, height, p.z), minLeg);
                        }
                        if ((job.SecondaryCursor & 15) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
                    }
                    break;
                case 4:
                    while (job.SecondaryCursor < job.Turns.Count)
                    {
                        NeighborPair pair = job.Turns[job.SecondaryCursor++];
                        if (FindRoot(pair.A) != FindRoot(pair.B))
                        {
                            GeneratedNode a = snap.Nodes[pair.A];
                            GeneratedNode b = snap.Nodes[pair.B];
                            if (a.RoomIndex == b.RoomIndex && a.Kind == NodeKind.Flat && b.Kind == NodeKind.Flat)
                            {
                                bool bridged = false;
                                EmitOffsetBridgeCandidates(a.LocalFeet, b.LocalFeet, tempBridge);
                                foreach (Vector3 point in tempBridge)
                                {
                                    if (TryBridge(snap, pair, point, minLeg: 0.25f)) { bridged = true; break; }
                                }
                                if (!bridged)
                                {
                                    EmitNudgedCornerCandidates(a.LocalFeet, b.LocalFeet, tempBridge);
                                    foreach (Vector3 point in tempBridge)
                                    {
                                        if (TryBridge(snap, pair, point, minLeg: 0.25f)) { bridged = true; break; }
                                    }
                                }
                                if (!bridged && a.RoomIndex >= 0 && Mathf.Abs(a.LocalFeet.y - b.LocalFeet.y) <= MaxFlatDeltaY)
                                {
                                    TryTwoStepCornerBridge(snap, pair);
                                }
                            }
                        }
                        if ((job.SecondaryCursor & 15) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
                    }
                    break;
            }
            job.SecondaryPhase++;
            job.SecondaryCursor = 0;
        }
        return true;
    }

    private void ProcessSecondaryLinkLists(Snapshot snap, List<NeighborPair> rampFallbacks,
        List<NeighborPair> gaps, List<NeighborPair> turns)
    {
        if (snap.Station == null) return;
        BuildJob tmp = new(snap.Station, snap) { RampFallbacks = rampFallbacks, Gaps = gaps, Turns = turns };
        rampFallbacks.Sort(ComparePairs);
        gaps.Sort(ComparePairs);
        turns.Sort(ComparePairs);
        LinkSecondarySliced(snap, tmp, 0, double.PositiveInfinity);
    }

    private void LinkNeighbors(Snapshot snap)
    {
        foreach (var (door, (negative, positive)) in doorApproaches)
        {
            if (!NpcDoors.IsAirlockGate(door))
                TryLink(snap, negative, positive, door, reportRejection: true);
        }

        List<NeighborPair> gaps = [];
        List<NeighborPair> turns = [];
        List<NeighborPair> rampFallbacks = [];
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
                        if (a.IsOutdoor != b.IsOutdoor) continue;
                        Vector3 delta = a.LocalFeet - b.LocalFeet;
                        bool rampPair = a.Kind is NodeKind.Ramp or NodeKind.Stair || b.Kind is NodeKind.Ramp or NodeKind.Stair;
                        bool terrainPair = a.IsOutdoor || b.IsOutdoor;
                        if (a.Kind == NodeKind.Stair && b.Kind == NodeKind.Stair) continue;
                        if (!CanTryBridge(a.LocalFeet, b.LocalFeet)) continue;
                        bool near = Adjacent(a.LocalFeet, b.LocalFeet, rampPair || terrainPair);
                        NeighborPair pair = new(i, j, delta.sqrMagnitude);
                        if (near && IsCardinal(delta))
                        {
                            TryLink(snap, i, j, reportRejection: true);
                        }
                        else if (near && (a.Kind == NodeKind.Ramp) != (b.Kind == NodeKind.Ramp))
                        {
                            rampFallbacks.Add(pair);
                        }
                        else if (!IsCardinal(delta))
                        {
                            turns.Add(pair);
                        }
                        else
                        {
                            gaps.Add(pair);
                        }
                    }
                }
            }
        }

        // Narrow off-axis ramp-to-landing fallback: only link a ramp tile to an off-axis adjacent
        // landing when that ramp tile has no cardinal link on its uphill (or downhill) side.
        rampFallbacks.Sort(ComparePairs);
        foreach (NeighborPair pair in rampFallbacks)
        {
            GeneratedNode a = snap.Nodes[pair.A];
            GeneratedNode b = snap.Nodes[pair.B];
            int rampIdx = a.Kind == NodeKind.Ramp ? pair.A : pair.B;
            GeneratedNode ramp = snap.Nodes[rampIdx];
            GeneratedNode landing = rampIdx == pair.A ? b : a;
            if (!TryRampSide(ramp.LocalFeet, ramp.LocalNormal, landing.LocalFeet, out bool isDownhill))
                continue;
            if (HasRampSideLink(snap, rampIdx, isDownhill)) continue;
            TryLink(snap, pair.A, pair.B, reportRejection: false);
        }

        gaps.Sort(ComparePairs);
        foreach (NeighborPair pair in gaps)
        {
            if (NeedsLocalLink(snap, pair, cardinal: true)) TryLink(snap, pair.A, pair.B);
        }

        // Test a verified direct short angled edge before inserting any bridge point.
        // Open cardinal squares stay diagonal-free because LocalDetourBudget exceeds sqrt(2).
        turns.Sort(ComparePairs);
        foreach (NeighborPair pair in turns)
        {
            bool disconnected = FindRoot(pair.A) != FindRoot(pair.B);
            if (!disconnected && !NeedsLocalLink(snap, pair, cardinal: false)) continue;
            TryLink(snap, pair.A, pair.B);
        }

        // Only add a right-angle corner bridge when the direct segment was blocked and the
        // local route still needs connection (e.g. turning around furniture or a pillar).
        // Never spawn bridge stubs next to DoorApproach/DockEntry unless joining components.
        foreach (NeighborPair pair in turns)
        {
            GeneratedNode a = snap.Nodes[pair.A];
            GeneratedNode b = snap.Nodes[pair.B];
            bool disconnected = FindRoot(pair.A) != FindRoot(pair.B);
            if (a.RoomIndex != b.RoomIndex || a.RoomIndex < 0 ||
                Mathf.Abs(a.LocalFeet.y - b.LocalFeet.y) > MaxFlatDeltaY) continue;
            if (!disconnected && (a.Kind != NodeKind.Flat || b.Kind != NodeKind.Flat)) continue;
            if (!IsFloorLike(a.Kind) || !IsFloorLike(b.Kind)) continue;
            if (!NeedsLocalLink(snap, pair, cardinal: false, forCornerBridge: true)) continue;
            Vector3 p = a.LocalFeet;
            Vector3 q = b.LocalFeet;
            float height = (p.y + q.y) * 0.5f;
            float minLeg = disconnected || HasLargeDetour(snap, pair) ? 0.15f : MinBridgeClearDist;
            if (!TryBridge(snap, pair, new Vector3(p.x, height, q.z), minLeg))
                TryBridge(snap, pair, new Vector3(q.x, height, p.z), minLeg);
        }

        // Last resort for still-disconnected components: shifted midpoint & nudged corner bridges.
        foreach (NeighborPair pair in turns)
        {
            if (FindRoot(pair.A) == FindRoot(pair.B)) continue;
            GeneratedNode a = snap.Nodes[pair.A];
            GeneratedNode b = snap.Nodes[pair.B];
            if (a.IsOutdoor != b.IsOutdoor || a.RoomIndex != b.RoomIndex ||
                a.Kind != NodeKind.Flat || b.Kind != NodeKind.Flat) continue;
            bool bridged = false;
            EmitOffsetBridgeCandidates(a.LocalFeet, b.LocalFeet, tempBridge);
            foreach (Vector3 point in tempBridge)
            {
                if (TryBridge(snap, pair, point, minLeg: 0.25f))
                {
                    bridged = true;
                    break;
                }
            }
            if (bridged) continue;
            EmitNudgedCornerCandidates(a.LocalFeet, b.LocalFeet, tempBridge);
            foreach (Vector3 point in tempBridge)
            {
                if (TryBridge(snap, pair, point, minLeg: 0.25f))
                {
                    bridged = true;
                    break;
                }
            }
            if (!bridged && a.RoomIndex >= 0 && Mathf.Abs(a.LocalFeet.y - b.LocalFeet.y) <= MaxFlatDeltaY)
            {
                TryTwoStepCornerBridge(snap, pair);
            }
        }
    }

    // Last resort for a disconnected same-room alcove behind U-shaped furniture (e.g. a reception desk):
    // tries a 2-waypoint bend around an obstacle arm when a single corner bridge cannot clear both legs.
    private bool TryTwoStepCornerBridge(Snapshot snap, NeighborPair pair)
    {
        GeneratedNode a = snap.Nodes[pair.A];
        GeneratedNode b = snap.Nodes[pair.B];
        if (a.IsOutdoor != b.IsOutdoor) return false;
        Transform st = RequireStation();
        float y = (a.LocalFeet.y + b.LocalFeet.y) * 0.5f;
        float sx = b.LocalFeet.x >= a.LocalFeet.x ? 1f : -1f;
        float sz = b.LocalFeet.z >= a.LocalFeet.z ? 1f : -1f;

        (Vector3 P1, Vector3 P2)[] candidates =
        [
            (new(a.LocalFeet.x + sx * 0.35f, y, b.LocalFeet.z - sz * 0.18f), new(b.LocalFeet.x, y, b.LocalFeet.z - sz * 0.18f)),
            (new(a.LocalFeet.x + sx * 0.35f, y, b.LocalFeet.z + sz * 0.18f), new(b.LocalFeet.x, y, b.LocalFeet.z + sz * 0.18f)),
            (new(b.LocalFeet.x - sx * 0.18f, y, a.LocalFeet.z + sz * 0.35f), new(b.LocalFeet.x - sx * 0.18f, y, b.LocalFeet.z)),
            (new(b.LocalFeet.x + sx * 0.18f, y, a.LocalFeet.z + sz * 0.35f), new(b.LocalFeet.x + sx * 0.18f, y, b.LocalFeet.z))
        ];

        for (int c = 0; c < candidates.Length; c++)
        {
            var (raw1, raw2) = candidates[c];
            if ((raw1 - a.LocalFeet).sqrMagnitude < 0.09f || (raw2 - b.LocalFeet).sqrMagnitude < 0.01f ||
                (raw2 - raw1).sqrMagnitude < 0.09f) continue;

            Vector3 w1 = st.TransformPoint(raw1);
            if (!GroundNear(w1, w1.y, 0.35f, 0.35f, out float y1, out Vector3 n1, out bool r1) || r1) continue;
            w1.y = y1;
            Vector3 l1 = QuantizeFeet(st.InverseTransformPoint(w1));
            if (FindRoomIndex(snap, w1) != a.RoomIndex || InsideDoorThreshold(snap, l1)) continue;
            ClearanceRank clr1 = EvaluateClearance(w1, l1, crossingGate: null);
            if (clr1 == ClearanceRank.Blocked) continue;

            Vector3 w2 = st.TransformPoint(raw2);
            if (!GroundNear(w2, w2.y, 0.35f, 0.35f, out float y2, out Vector3 n2, out bool r2) || r2) continue;
            w2.y = y2;
            Vector3 l2 = QuantizeFeet(st.InverseTransformPoint(w2));
            if (FindRoomIndex(snap, w2) != a.RoomIndex || InsideDoorThreshold(snap, l2)) continue;
            ClearanceRank clr2 = EvaluateClearance(w2, l2, crossingGate: null);
            if (clr2 == ClearanceRank.Blocked) continue;

            GeneratedNode p1 = new() { LocalFeet = l1, Kind = NodeKind.Bridge };
            GeneratedNode p2 = new() { LocalFeet = l2, Kind = NodeKind.Bridge };
            if (!CanWalkBothWays(snap, a, p1) || !CanWalkBothWays(snap, p1, p2) || !CanWalkBothWays(snap, p2, b))
                continue;

            int idx1 = ForceInsertNode(snap, a.ModuleId, -1, a.RoomIndex, l1, st.InverseTransformDirection(n1),
                NodeKind.Bridge, clr1, pinned: false);
            ufParents.Add(idx1);
            snap.Adjacency.Add([]);
            int idx2 = ForceInsertNode(snap, a.ModuleId, -1, a.RoomIndex, l2, st.InverseTransformDirection(n2),
                NodeKind.Bridge, clr2, pinned: false);
            ufParents.Add(idx2);
            snap.Adjacency.Add([]);
            AddLink(snap, pair.A, idx1, Vector3.Distance(a.LocalFeet, l1), null, false, false, false, false, true);
            AddLink(snap, idx1, idx2, Vector3.Distance(l1, l2), null, false, false, false, false, true);
            AddLink(snap, idx2, pair.B, Vector3.Distance(l2, b.LocalFeet), null, false, false, false, false, true);
            snap.BridgeNodeCount += 2;
            return true;
        }
        return false;
    }

    private static bool IsFloorLike(NodeKind kind) =>
        kind is NodeKind.Flat or NodeKind.DoorApproach or NodeKind.DockEntry;

    private static bool HasRampSideLink(Snapshot snap, int rampIdx, bool isDownhill)
    {
        GeneratedNode ramp = snap.Nodes[rampIdx];
        List<ReachEdge> edges = snap.Adjacency[rampIdx];
        for (int i = 0; i < edges.Count; i++)
        {
            GeneratedNode other = snap.Nodes[edges[i].To];
            if (TryRampSide(ramp.LocalFeet, ramp.LocalNormal, other.LocalFeet, out bool otherDownhill) &&
                otherDownhill == isDownhill)
            {
                return true;
            }
        }
        return false;
    }

    private bool NeedsLocalLink(Snapshot snap, NeighborPair pair, bool cardinal, bool forCornerBridge = false)
    {
        if (FindRoot(pair.A) != FindRoot(pair.B)) return true;
        GeneratedNode a = snap.Nodes[pair.A];
        GeneratedNode b = snap.Nodes[pair.B];
        if (a.RoomIndex != b.RoomIndex || !IsFloorLike(a.Kind) || !IsFloorLike(b.Kind))
            return false;
        // Keep doorways clean: avoid extra angled fan links around already-connected DoorApproach/DockEntry nodes.
        if (!cardinal && (a.Kind is NodeKind.DoorApproach or NodeKind.DockEntry ||
                          b.Kind is NodeKind.DoorApproach or NodeKind.DockEntry))
        {
            return false;
        }

        float budget = LocalDetourBudget(a.LocalFeet, b.LocalFeet, cardinal, forCornerBridge);
        if (budget <= 0f) return false;

        // Only a genuinely short existing path makes the local connection redundant.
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
        if (a.IsOutdoor != b.IsOutdoor) return false;
        // ValidateDirectedPassage checks symmetric gate crossings, midpoint, interior floor steps,
        // and final step height, so a single pass verifies bidirectional walkability.
        bool ok = ValidateDirectedPassage(snap, a, b, out Gate[]? gatesAB, out bool doorAB, out bool airlockAB, out string? failAB, door);
        if (!ok)
        {
            if (reportRejection && (door != null || !doorAB && !airlockAB) &&
                snap.Rejected.Count < MaxRejectedCrossings)
            {
                snap.Rejected.Add(new RejectedCrossing(a.LocalFeet, b.LocalFeet, failAB ?? "blocked"));
            }
            return false;
        }

        float cost = Vector3.Distance(a.LocalFeet, b.LocalFeet);
        bool ramp = a.Kind == NodeKind.Ramp || b.Kind == NodeKind.Ramp;
        AddLink(snap, i, j, cost, gatesAB, doorAB, ramp, isStair: false, airlockAB, bidirectional: true);
        return true;
    }

    private bool HasNearbyDoorApproach(Snapshot snap, Vector3 local, float minDist)
    {
        float minSqr = minDist * minDist;
        Vector2Int key = Bucket(local);
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? list)) continue;
                foreach (int i in list)
                {
                    GeneratedNode n = snap.Nodes[i];
                    if (n.Kind != NodeKind.DoorApproach) continue;
                    Vector3 d = n.LocalFeet - local;
                    if (Mathf.Abs(d.y) > MaxFlatDeltaY) continue;
                    d.y = 0f;
                    if (d.sqrMagnitude < minSqr) return true;
                }
            }
        }
        return false;
    }

    private static void PruneRedundantSliverChords(Snapshot snap, List<int>[] incident, bool[] removed)
    {
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            if (link.A < 0 || link.B < 0 || !link.Bidirectional || link.IsDoor || link.IsAirlock || link.IsStair)
                continue;
            int u = link.A, w = link.B;
            if (removed[u] || removed[w]) continue;
            GeneratedNode nu = snap.Nodes[u], nw = snap.Nodes[w];
            if (nu.RoomIndex != nw.RoomIndex) continue;

            // Check if there is a shared neighbor v forming a narrow sliver or collinear overlap.
            foreach (int eIdx in incident[u])
            {
                if (eIdx == i) continue;
                GeneratedLink eu = snap.Links[eIdx];
                if (eu.A < 0 || eu.B < 0 || !eu.Bidirectional || eu.IsDoor || eu.IsAirlock || eu.IsStair) continue;
                int v = eu.A == u ? eu.B : eu.A;
                if (v == w || removed[v]) continue;
                GeneratedNode nv = snap.Nodes[v];
                if (nv.RoomIndex != nu.RoomIndex) continue;
                if (!HasActiveFlatOrRampEdge(snap, v, w, incident[v])) continue;
                if (!IsRedundantSliverChord(nu.LocalFeet, nv.LocalFeet, nw.LocalFeet)) continue;

                link.A = -1;
                link.B = -1;
                break;
            }
        }
    }

    private static bool HasActiveFlatOrRampEdge(Snapshot snap, int a, int b, List<int> edges)
    {
        foreach (int index in edges)
        {
            GeneratedLink link = snap.Links[index];
            if (link.A < 0 || link.B < 0 || !link.Bidirectional || link.IsDoor || link.IsAirlock || link.IsStair)
                continue;
            if (link.A == a && link.B == b || link.A == b && link.B == a) return true;
        }
        return false;
    }

    private bool HasNearbyNode(Snapshot snap, Vector3 local, float minDist, int ignoreIndex = -1)
    {
        float minSqr = minDist * minDist;
        Vector2Int key = Bucket(local);
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? list)) continue;
                foreach (int i in list)
                {
                    if (i == ignoreIndex) continue;
                    Vector3 d = snap.Nodes[i].LocalFeet - local;
                    if (Mathf.Abs(d.y) > MaxFlatDeltaY) continue;
                    d.y = 0f;
                    if (d.sqrMagnitude < minSqr) return true;
                }
            }
        }
        return false;
    }

    private bool HasLargeDetour(Snapshot snap, NeighborPair pair)
    {
        GeneratedNode a = snap.Nodes[pair.A];
        GeneratedNode b = snap.Nodes[pair.B];
        float straight = Vector3.Distance(a.LocalFeet, b.LocalFeet);
        float largeBudget = straight * 2.2f + Tile;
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
                if (next > largeBudget || localCosts.TryGetValue(edge.To, out float previous) && next >= previous) continue;
                if (edge.To == pair.B) return false;
                localCosts[edge.To] = next;
                localSearch.Enqueue(edge.To);
            }
        }
        return true;
    }

    private bool TryBridge(Snapshot snap, NeighborPair pair, Vector3 local, float minLeg = MinBridgeClearDist)
    {
        GeneratedNode a = snap.Nodes[pair.A];
        GeneratedNode b = snap.Nodes[pair.B];
        if (a.IsOutdoor != b.IsOutdoor) return false;
        float minLegSqr = minLeg * minLeg;
        if ((local - a.LocalFeet).sqrMagnitude < minLegSqr || (local - b.LocalFeet).sqrMagnitude < minLegSqr)
            return false;

        Transform station = RequireStation();
        Vector3 world = station.TransformPoint(local);
        if (!GroundNear(world, world.y, 0.35f, 0.35f, out float y, out Vector3 normal, out bool ramp)) return false;
        world.y = y;
        local = QuantizeFeet(station.InverseTransformPoint(world));
        if (FindRoomIndex(snap, world) != a.RoomIndex || InsideDoorThreshold(snap, local)) return false;
        if (HasNearbyNode(snap, local, minLeg)) return false;
        if (FindRoot(pair.A) == FindRoot(pair.B) && HasNearbyDoorApproach(snap, local, 0.85f)) return false;
        ClearanceRank clearance = EvaluateClearance(world, local, crossingGate: null);
        if (clearance == ClearanceRank.Blocked) return false;

        GeneratedNode probe = new() { LocalFeet = local, Kind = ramp ? NodeKind.Ramp : NodeKind.Bridge };
        if (!CanWalkBothWays(snap, a, probe) || !CanWalkBothWays(snap, probe, b)) return false;

        int node = ForceInsertNode(snap, a.ModuleId, -1, a.RoomIndex, local, station.InverseTransformDirection(normal),
            probe.Kind, clearance, pinned: ramp);
        ufParents.Add(node);
        snap.Adjacency.Add([]);
        AddLink(snap, pair.A, node, Vector3.Distance(a.LocalFeet, local), null, false, ramp, false, false, true);
        AddLink(snap, node, pair.B, Vector3.Distance(local, b.LocalFeet), null, false, ramp, false, false, true);
        snap.BridgeNodeCount++;
        if (ramp) snap.RampCount++;
        return true;
    }

    // Strict tile centers or blocked-tile offsets that ended up with zero links can often
    // connect cleanly from another offset inside the same tile (restoring corners around furniture).
    private void RecoverIsolatedTileNodes(Snapshot snap)
    {
        if (tileOrigins.Count == 0) return;

        bool[] linked = new bool[snap.Nodes.Count];
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            linked[link.A] = true;
            linked[link.B] = true;
        }

        Transform st = RequireStation();
        List<OffsetOption> options = new(TileOffsets.Length);
        List<int> cardinalNeighbors = new(4);
        List<int> recovered = [];

        for (int oi = 0; oi < tileOrigins.Count; oi++)
        {
            TileOrigin origin = tileOrigins[oi];
            GeneratedNode node = snap.Nodes[origin.NodeIndex];
            if (linked[origin.NodeIndex] || node.Pinned || node.Kind != NodeKind.Flat || node.RoomIndex < 0 ||
                origin.Tile == null) continue;

            options.Clear();
            for (int k = 0; k < TileOffsets.Length; k++)
            {
                if (k == origin.ChosenOffset) continue;
                OffsetCandidate offset = TileOffsets[k];
                Vector3 candWorld = offset.X == 0f && offset.Z == 0f
                    ? origin.BaseWorld
                    : origin.BaseWorld + origin.Tile.right * (offset.X * origin.CellW) +
                      origin.Tile.forward * (offset.Z * origin.CellD);
                if (!GroundNear(candWorld, origin.BaseWorld.y, 0.55f, 0.68f, out float hitY, out Vector3 normal, out bool isRamp))
                    continue;
                if (isRamp) continue;
                candWorld.y = hitY;
                Vector3 candLocal = QuantizeFeet(st.InverseTransformPoint(candWorld));
                if (FindRoomIndex(snap, candWorld) != node.RoomIndex || InsideDoorThreshold(snap, candLocal)) continue;
                if (IsUnderLowStair(candWorld)) continue;
                if (HasNearbyNode(snap, candLocal, MinBridgeClearDist, ignoreIndex: origin.NodeIndex)) continue;
                ClearanceRank rank = EvaluateClearance(candWorld, candLocal, crossingGate: null);
                if (rank == ClearanceRank.Blocked) continue;
                options.Add(new OffsetOption(candWorld, candLocal, st.InverseTransformDirection(normal).normalized, rank, offset.DistFromCenter));
            }

            if (options.Count == 0) continue;
            options.Sort(static (a, b) =>
            {
                int cmp = b.Clearance.CompareTo(a.Clearance);
                return cmp != 0 ? cmp : a.Dist.CompareTo(b.Dist);
            });

            foreach (OffsetOption opt in options)
            {
                GeneratedNode probe = new() { LocalFeet = opt.Local, Kind = NodeKind.Flat };
                cardinalNeighbors.Clear();
                int bestAny = -1;
                float bestAnySqr = float.PositiveInfinity;
                Vector2Int key = Bucket(opt.Local);
                for (int dx = -2; dx <= 2; dx++)
                {
                    for (int dz = -2; dz <= 2; dz++)
                    {
                        if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                        foreach (int j in bucket)
                        {
                            if (j == origin.NodeIndex || !linked[j]) continue;
                            GeneratedNode other = snap.Nodes[j];
                            if (other.IsOutdoor != node.IsOutdoor || other.RoomIndex != node.RoomIndex || !IsFloorLike(other.Kind)) continue;
                            if (!Adjacent(opt.Local, other.LocalFeet, ramp: false)) continue;
                            Vector3 delta = other.LocalFeet - opt.Local;
                            float sqr = delta.sqrMagnitude;
                            if (IsCardinal(delta))
                            {
                                if (CanWalkBothWays(snap, probe, other)) cardinalNeighbors.Add(j);
                            }
                            else if (sqr < bestAnySqr && CanWalkBothWays(snap, probe, other))
                            {
                                bestAnySqr = sqr;
                                bestAny = j;
                            }
                        }
                    }
                }

                if (cardinalNeighbors.Count == 0 && bestAny < 0) continue;

                // Move the isolated node to this connected offset and update its spatial bucket.
                Vector2Int oldKey = Bucket(node.LocalFeet);
                if (nodeBuckets.TryGetValue(oldKey, out List<int>? oldBucket)) oldBucket.Remove(origin.NodeIndex);
                node.LocalFeet = opt.Local;
                node.LocalNormal = opt.Normal;
                node.Clearance = opt.Clearance;
                Vector2Int newKey = Bucket(node.LocalFeet);
                if (!nodeBuckets.TryGetValue(newKey, out List<int>? newBucket))
                {
                    newBucket = [];
                    nodeBuckets[newKey] = newBucket;
                }
                newBucket.Add(origin.NodeIndex);

                if (cardinalNeighbors.Count > 0)
                {
                    foreach (int j in cardinalNeighbors)
                    {
                        AddLink(snap, origin.NodeIndex, j, Vector3.Distance(node.LocalFeet, snap.Nodes[j].LocalFeet),
                            null, false, false, false, false, true);
                    }
                }
                else
                {
                    AddLink(snap, origin.NodeIndex, bestAny, Vector3.Distance(node.LocalFeet, snap.Nodes[bestAny].LocalFeet),
                        null, false, false, false, false, true);
                }
                linked[origin.NodeIndex] = true;
                recovered.Add(origin.NodeIndex);
                break;
            }
        }

        if (recovered.Count == 0) return;

        // Connect recovered corner/aisle nodes to any other nearby nodes in the same room
        // that still have a large local detour (e.g. joining a recovered corner into an aisle).
        List<NeighborPair> pairs = [];
        int bucketRadius = Mathf.CeilToInt(MaxBridgeDist / BucketSize);
        foreach (int i in recovered)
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
                        if (j == i || !linked[j]) continue;
                        GeneratedNode b = snap.Nodes[j];
                        if (b.IsOutdoor != a.IsOutdoor || b.RoomIndex != a.RoomIndex || !IsFloorLike(b.Kind)) continue;
                        if (!CanTryBridge(a.LocalFeet, b.LocalFeet)) continue;
                        int lo = i < j ? i : j;
                        int hi = i < j ? j : i;
                        pairs.Add(new NeighborPair(lo, hi, (a.LocalFeet - b.LocalFeet).sqrMagnitude));
                    }
                }
            }
        }
        pairs.Sort(ComparePairs);
        for (int p = 0; p < pairs.Count; p++)
        {
            NeighborPair pair = pairs[p];
            if (p > 0 && pair.A == pairs[p - 1].A && pair.B == pairs[p - 1].B) continue;
            bool cardinal = IsCardinal(snap.Nodes[pair.A].LocalFeet - snap.Nodes[pair.B].LocalFeet);
            if (NeedsLocalLink(snap, pair, cardinal)) TryLink(snap, pair.A, pair.B);
        }
    }

    private bool CanWalkBothWays(Snapshot snap, GeneratedNode a, GeneratedNode b) =>
        ValidateDirectedPassage(snap, a, b, out _, out _, out _, out _);

    private bool SimplifyGridCoreSliced(Snapshot snap, BuildJob job, long sliceStart, double budgetMs)
    {
        int count = snap.Nodes.Count;
        if (job.Incident == null || job.Removed == null)
        {
            List<int>[] inc = new List<int>[count];
            for (int i = 0; i < count; i++) inc[i] = [];
            for (int i = 0; i < snap.Links.Count; i++)
            {
                GeneratedLink link = snap.Links[i];
                inc[link.A].Add(i);
                inc[link.B].Add(i);
            }
            job.Incident = inc;
            job.Removed = new bool[count];
            job.SimplifySubStage = 0;
            job.SimplifyCursor = 0;
            job.SimplifyPass = 0;
        }

        List<int>[] incident = job.Incident;
        bool[] removed = job.Removed;
        List<int> neighbors = new(8);

        while (job.SimplifySubStage < 4)
        {
            switch (job.SimplifySubStage)
            {
                case 0:
                    MergeNearDuplicates(snap, incident, removed);
                    job.SimplifySubStage = 1;
                    job.SimplifyCursor = 0;
                    if (ElapsedMs(sliceStart) >= budgetMs) return false;
                    break;
                case 1:
                    while (job.SimplifyCursor < count)
                    {
                        int i = job.SimplifyCursor++;
                        GeneratedNode node = snap.Nodes[i];
                        if (!removed[i] && !node.Pinned && node.Kind == NodeKind.Flat &&
                            node.Clearance == ClearanceRank.Preferred &&
                            ReadCardinalFlatNeighbors(snap, i, incident[i], removed, neighbors) && neighbors.Count == 4 &&
                            HasGridPerimeter(snap, i, incident, removed, neighbors, out int a0, out int a1, out int b0, out int b1))
                        {
                            GeneratedNode na0 = snap.Nodes[a0], na1 = snap.Nodes[a1];
                            GeneratedNode nb0 = snap.Nodes[b0], nb1 = snap.Nodes[b1];
                            bool hasA = HasAnyEdge(snap, a0, a1, incident[a0]);
                            bool hasB = HasAnyEdge(snap, b0, b1, incident[b0]);
                            if ((hasA || CanWalkBothWays(snap, na0, na1)) && (hasB || CanWalkBothWays(snap, nb0, nb1)))
                            {
                                removed[i] = true;
                                if (!hasA) AddFlatLinkTracked(snap, incident, a0, a1);
                                if (!hasB) AddFlatLinkTracked(snap, incident, b0, b1);
                            }
                        }
                        if ((i & 15) == 15 && ElapsedMs(sliceStart) >= budgetMs) return false;
                    }
                    job.SimplifySubStage = 2;
                    break;
                case 2:
                    PruneRedundantSliverChords(snap, incident, removed);
                    job.SimplifySubStage = 3;
                    job.SimplifyPass = 0;
                    job.SimplifyCursor = 0;
                    job.SimplifyChanged = false;
                    if (ElapsedMs(sliceStart) >= budgetMs) return false;
                    break;
                case 3:
                    while (job.SimplifyPass < 4)
                    {
                        while (job.SimplifyCursor < count)
                        {
                            int i = job.SimplifyCursor++;
                            GeneratedNode node = snap.Nodes[i];
                            if (!removed[i] && !node.Pinned && node.Kind is NodeKind.Flat or NodeKind.Bridge &&
                                ReadFlatNeighbors(snap, i, incident[i], removed, neighbors) && neighbors.Count == 2)
                            {
                                GeneratedNode a = snap.Nodes[neighbors[0]];
                                GeneratedNode b = snap.Nodes[neighbors[1]];
                                if (CanMergeCardinalRun(a.LocalFeet, node.LocalFeet, b.LocalFeet) ||
                                    CanCollapseShallowTurn(a.LocalFeet, node.LocalFeet, b.LocalFeet))
                                {
                                    bool alreadyLinked = HasAnyEdge(snap, a.Index, b.Index, incident[a.Index]);
                                    if (alreadyLinked || CanWalkBothWays(snap, a, b))
                                    {
                                        removed[i] = true;
                                        if (!alreadyLinked) AddFlatLinkTracked(snap, incident, a.Index, b.Index);
                                        job.SimplifyChanged = true;
                                    }
                                }
                            }
                            if ((i & 15) == 15 && ElapsedMs(sliceStart) >= budgetMs) return false;
                        }
                        if (!job.SimplifyChanged) break;
                        job.SimplifyPass++;
                        job.SimplifyCursor = 0;
                        job.SimplifyChanged = false;
                    }
                    job.SimplifySubStage = 4;
                    break;
            }
        }
        return true;
    }

    private bool[] SimplifyGridCore(Snapshot snap, out List<int>[] incident)
    {
        int count = snap.Nodes.Count;
        incident = new List<int>[count];
        for (int i = 0; i < count; i++) incident[i] = [];
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            incident[link.A].Add(i);
            incident[link.B].Add(i);
        }

        bool[] removed = new bool[count];
        List<int> neighbors = new(8);

        // 1. Merge redundant near-duplicates when the survivor can safely inherit every neighbor.
        MergeNearDuplicates(snap, incident, removed);

        // 2. Collapse open-grid centers only when both direct cross-edges are clear, preserving
        // straight traversal across open rooms with zero perimeter detour.
        for (int i = 0; i < count; i++)
        {
            GeneratedNode node = snap.Nodes[i];
            if (removed[i] || node.Pinned || node.Kind != NodeKind.Flat || node.Clearance != ClearanceRank.Preferred)
                continue;
            if (!ReadCardinalFlatNeighbors(snap, i, incident[i], removed, neighbors) || neighbors.Count != 4)
                continue;
            if (!HasGridPerimeter(snap, i, incident, removed, neighbors, out int a0, out int a1, out int b0, out int b1))
                continue;

            GeneratedNode na0 = snap.Nodes[a0], na1 = snap.Nodes[a1];
            GeneratedNode nb0 = snap.Nodes[b0], nb1 = snap.Nodes[b1];
            bool hasA = HasAnyEdge(snap, a0, a1, incident[a0]);
            bool hasB = HasAnyEdge(snap, b0, b1, incident[b0]);
            if (!hasA && !CanWalkBothWays(snap, na0, na1)) continue;
            if (!hasB && !CanWalkBothWays(snap, nb0, nb1)) continue;

            removed[i] = true;
            if (!hasA) AddFlatLinkTracked(snap, incident, a0, a1);
            if (!hasB) AddFlatLinkTracked(snap, incident, b0, b1);
        }

        // 2b. Prune redundant sliver-triangle / collinear overlapping chords.
        PruneRedundantSliverChords(snap, incident, removed);

        // 3. Iteratively collapse collinear runs and shallow aisle jogs up to 3 tiles when
        // a direct segment passes full bidirectional clearance.
        for (int pass = 0; pass < 4; pass++)
        {
            bool changed = false;
            for (int i = 0; i < count; i++)
            {
                GeneratedNode node = snap.Nodes[i];
                if (removed[i] || node.Pinned || node.Kind is not (NodeKind.Flat or NodeKind.Bridge)) continue;
                if (!ReadFlatNeighbors(snap, i, incident[i], removed, neighbors) || neighbors.Count != 2) continue;

                GeneratedNode a = snap.Nodes[neighbors[0]];
                GeneratedNode b = snap.Nodes[neighbors[1]];
                if (!CanMergeCardinalRun(a.LocalFeet, node.LocalFeet, b.LocalFeet) &&
                    !CanCollapseShallowTurn(a.LocalFeet, node.LocalFeet, b.LocalFeet)) continue;

                bool alreadyLinked = HasAnyEdge(snap, a.Index, b.Index, incident[a.Index]);
                if (!alreadyLinked && !CanWalkBothWays(snap, a, b)) continue;

                removed[i] = true;
                if (!alreadyLinked) AddFlatLinkTracked(snap, incident, a.Index, b.Index);
                changed = true;
            }
            if (!changed) break;
        }
        return removed;
    }

    private bool[] SimplifyGrid(Snapshot snap)
    {
        bool[] removed = SimplifyGridCore(snap, out List<int>[] incident);
        // 4. Add clean, non-crossing open-space diagonal links (zero X-webs, zero ramp/door clutter).
        long tDiag = System.Diagnostics.Stopwatch.GetTimestamp();
        AddOpenSpaceDiagonals(snap, incident, removed);
        snap.Profile.OpenDiagonalsMs = ElapsedMs(tDiag);
        return removed;
    }

    private bool AddOpenSpaceDiagonalsSliced(Snapshot snap, BuildJob job, long sliceStart, double budgetMs)
    {
        const int maxDiagsPerNode = 2;
        const int maxTotalDegree = 6;
        if (job.Incident == null || job.Removed == null) return true;
        List<int>[] incident = job.Incident;
        bool[] removed = job.Removed;
        int count = snap.Nodes.Count;

        if (job.DiagCount == null)
        {
            job.DiagCount = new int[count];
            int bucketRadius = Mathf.CeilToInt(MaxOpenDiagonalDist / BucketSize);
            for (int i = 0; i < count; i++)
            {
                if (removed[i]) continue;
                GeneratedNode a = snap.Nodes[i];
                if (a.Kind != NodeKind.Flat || a.Clearance != ClearanceRank.Preferred) continue;
                Vector2Int key = Bucket(a.LocalFeet);
                for (int dx = -bucketRadius; dx <= bucketRadius; dx++)
                {
                    for (int dz = -bucketRadius; dz <= bucketRadius; dz++)
                    {
                        if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                        foreach (int j in bucket)
                        {
                            if (j <= i || removed[j]) continue;
                            GeneratedNode b = snap.Nodes[j];
                            if (b.Kind != NodeKind.Flat || b.Clearance != ClearanceRank.Preferred) continue;
                            if (b.RoomIndex != a.RoomIndex || b.IsOutdoor != a.IsOutdoor) continue;
                            if (!IsCleanOpenDiagonal(a.LocalFeet, b.LocalFeet)) continue;
                            if (HasAnyEdge(snap, i, j, incident[i])) continue;
                            Vector3 d = b.LocalFeet - a.LocalFeet;
                            d.y = 0f;
                            job.DiagCandidates.Add(new NeighborPair(i, j, d.sqrMagnitude));
                        }
                    }
                }
            }
            if (job.DiagCandidates.Count == 0) return true;
            job.DiagCandidates.Sort(ComparePairs);

            for (int i = 0; i < snap.Links.Count; i++)
            {
                GeneratedLink link = snap.Links[i];
                if (link.A < 0 || link.B < 0 || removed[link.A] || removed[link.B] || !IsFlatLink(link)) continue;
                GeneratedNode na = snap.Nodes[link.A];
                GeneratedNode nb = snap.Nodes[link.B];
                if (na.RoomIndex != nb.RoomIndex || na.IsOutdoor != nb.IsOutdoor) continue;
                Vector3 p = na.LocalFeet;
                Vector3 q = nb.LocalFeet;
                FlatSegment2D seg = new(p, q, na.RoomIndex, na.IsOutdoor,
                    Mathf.Min(p.x, q.x), Mathf.Max(p.x, q.x), Mathf.Min(p.z, q.z), Mathf.Max(p.z, q.z));
                int segIdx = job.ActiveEdges.Count;
                job.ActiveEdges.Add(seg);
                IndexEdgeSegment(job.EdgeGrid, seg, segIdx);
            }
        }

        while (job.DiagCursor < job.DiagCandidates.Count)
        {
            NeighborPair pair = job.DiagCandidates[job.DiagCursor++];
            if (job.DiagCount[pair.A] < maxDiagsPerNode && job.DiagCount[pair.B] < maxDiagsPerNode &&
                ActiveDegree(snap, pair.A, incident[pair.A], removed) < maxTotalDegree &&
                ActiveDegree(snap, pair.B, incident[pair.B], removed) < maxTotalDegree)
            {
                GeneratedNode a = snap.Nodes[pair.A];
                GeneratedNode b = snap.Nodes[pair.B];
                float dist = Mathf.Sqrt(pair.Distance);
                if (!HasShortFlatPath(snap, incident, removed, pair.A, pair.B, dist * 1.25f))
                {
                    float minX = Mathf.Min(a.LocalFeet.x, b.LocalFeet.x);
                    float maxX = Mathf.Max(a.LocalFeet.x, b.LocalFeet.x);
                    float minZ = Mathf.Min(a.LocalFeet.z, b.LocalFeet.z);
                    float maxZ = Mathf.Max(a.LocalFeet.z, b.LocalFeet.z);
                    bool crosses = false;
                    job.CheckedEdges.Clear();
                    int gx0 = Mathf.FloorToInt(minX / EdgeGridCell);
                    int gx1 = Mathf.FloorToInt(maxX / EdgeGridCell);
                    int gz0 = Mathf.FloorToInt(minZ / EdgeGridCell);
                    int gz1 = Mathf.FloorToInt(maxZ / EdgeGridCell);
                    float avgY = (a.LocalFeet.y + b.LocalFeet.y) * 0.5f;
                    for (int gx = gx0; gx <= gx1 && !crosses; gx++)
                    {
                        for (int gz = gz0; gz <= gz1 && !crosses; gz++)
                        {
                            if (!job.EdgeGrid.TryGetValue(new Vector2Int(gx, gz), out List<int>? cellEdges)) continue;
                            for (int ci = 0; ci < cellEdges.Count; ci++)
                            {
                                int e = cellEdges[ci];
                                if (!job.CheckedEdges.Add(e)) continue;
                                FlatSegment2D seg = job.ActiveEdges[e];
                                if (seg.Room != a.RoomIndex || seg.Outdoor != a.IsOutdoor) continue;
                                if (seg.MaxX < minX || seg.MinX > maxX || seg.MaxZ < minZ || seg.MinZ > maxZ) continue;
                                if (Mathf.Abs((seg.P.y + seg.Q.y) * 0.5f - avgY) > MaxFlatDeltaY * 2f) continue;
                                if (SegmentsCross2D(a.LocalFeet, b.LocalFeet, seg.P, seg.Q)) { crosses = true; break; }
                            }
                        }
                    }
                    if (!crosses && CanWalkBothWays(snap, a, b))
                    {
                        AddFlatLinkTracked(snap, incident, pair.A, pair.B);
                        job.DiagCount[pair.A]++;
                        job.DiagCount[pair.B]++;
                        FlatSegment2D addedSeg = new(a.LocalFeet, b.LocalFeet, a.RoomIndex, a.IsOutdoor, minX, maxX, minZ, maxZ);
                        int addedIdx = job.ActiveEdges.Count;
                        job.ActiveEdges.Add(addedSeg);
                        IndexEdgeSegment(job.EdgeGrid, addedSeg, addedIdx);
                    }
                }
            }
            if ((job.DiagCursor & 15) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
        }
        return true;
    }

    private readonly record struct FlatSegment2D(Vector3 P, Vector3 Q, int Room, bool Outdoor,
        float MinX, float MaxX, float MinZ, float MaxZ);

    private void AddOpenSpaceDiagonals(Snapshot snap, List<int>[] incident, bool[] removed)
    {
        const int maxDiagsPerNode = 2;
        const int maxTotalDegree = 6;

        int count = snap.Nodes.Count;
        List<NeighborPair> candidates = [];
        int bucketRadius = Mathf.CeilToInt(MaxOpenDiagonalDist / BucketSize);

        for (int i = 0; i < count; i++)
        {
            if (removed[i]) continue;
            GeneratedNode a = snap.Nodes[i];
            if (a.Kind != NodeKind.Flat || a.Clearance != ClearanceRank.Preferred) continue;
            Vector2Int key = Bucket(a.LocalFeet);
            for (int dx = -bucketRadius; dx <= bucketRadius; dx++)
            {
                for (int dz = -bucketRadius; dz <= bucketRadius; dz++)
                {
                    if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                    foreach (int j in bucket)
                    {
                        if (j <= i || removed[j]) continue;
                        GeneratedNode b = snap.Nodes[j];
                        if (b.Kind != NodeKind.Flat || b.Clearance != ClearanceRank.Preferred) continue;
                        if (b.RoomIndex != a.RoomIndex || b.IsOutdoor != a.IsOutdoor) continue;
                        if (!IsCleanOpenDiagonal(a.LocalFeet, b.LocalFeet)) continue;
                        if (HasAnyEdge(snap, i, j, incident[i])) continue;
                        Vector3 d = b.LocalFeet - a.LocalFeet;
                        d.y = 0f;
                        candidates.Add(new NeighborPair(i, j, d.sqrMagnitude));
                    }
                }
            }
        }

        if (candidates.Count == 0) return;
        candidates.Sort(ComparePairs);

        List<FlatSegment2D> activeEdges = new(snap.Links.Count);
        Dictionary<Vector2Int, List<int>> edgeGrid = [];
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            if (link.A < 0 || link.B < 0 || removed[link.A] || removed[link.B] || !IsFlatLink(link)) continue;
            GeneratedNode na = snap.Nodes[link.A];
            GeneratedNode nb = snap.Nodes[link.B];
            if (na.RoomIndex != nb.RoomIndex || na.IsOutdoor != nb.IsOutdoor) continue;
            Vector3 p = na.LocalFeet;
            Vector3 q = nb.LocalFeet;
            FlatSegment2D seg = new(p, q, na.RoomIndex, na.IsOutdoor,
                Mathf.Min(p.x, q.x), Mathf.Max(p.x, q.x), Mathf.Min(p.z, q.z), Mathf.Max(p.z, q.z));
            int segIdx = activeEdges.Count;
            activeEdges.Add(seg);
            IndexEdgeSegment(edgeGrid, seg, segIdx);
        }

        int[] diagCount = new int[count];
        HashSet<int> checkedEdges = [];
        foreach (NeighborPair pair in candidates)
        {
            if (diagCount[pair.A] >= maxDiagsPerNode || diagCount[pair.B] >= maxDiagsPerNode) continue;
            if (ActiveDegree(snap, pair.A, incident[pair.A], removed) >= maxTotalDegree ||
                ActiveDegree(snap, pair.B, incident[pair.B], removed) >= maxTotalDegree) continue;

            GeneratedNode a = snap.Nodes[pair.A];
            GeneratedNode b = snap.Nodes[pair.B];
            float dist = Mathf.Sqrt(pair.Distance);
            if (HasShortFlatPath(snap, incident, removed, pair.A, pair.B, dist * 1.25f)) continue;

            float minX = Mathf.Min(a.LocalFeet.x, b.LocalFeet.x);
            float maxX = Mathf.Max(a.LocalFeet.x, b.LocalFeet.x);
            float minZ = Mathf.Min(a.LocalFeet.z, b.LocalFeet.z);
            float maxZ = Mathf.Max(a.LocalFeet.z, b.LocalFeet.z);
            bool crosses = false;
            checkedEdges.Clear();
            int gx0 = Mathf.FloorToInt(minX / EdgeGridCell);
            int gx1 = Mathf.FloorToInt(maxX / EdgeGridCell);
            int gz0 = Mathf.FloorToInt(minZ / EdgeGridCell);
            int gz1 = Mathf.FloorToInt(maxZ / EdgeGridCell);
            float avgY = (a.LocalFeet.y + b.LocalFeet.y) * 0.5f;
            for (int gx = gx0; gx <= gx1 && !crosses; gx++)
            {
                for (int gz = gz0; gz <= gz1 && !crosses; gz++)
                {
                    if (!edgeGrid.TryGetValue(new Vector2Int(gx, gz), out List<int>? cellEdges)) continue;
                    for (int ci = 0; ci < cellEdges.Count; ci++)
                    {
                        int e = cellEdges[ci];
                        if (!checkedEdges.Add(e)) continue;
                        FlatSegment2D seg = activeEdges[e];
                        if (seg.Room != a.RoomIndex || seg.Outdoor != a.IsOutdoor) continue;
                        if (seg.MaxX < minX || seg.MinX > maxX || seg.MaxZ < minZ || seg.MinZ > maxZ) continue;
                        if (Mathf.Abs((seg.P.y + seg.Q.y) * 0.5f - avgY) > MaxFlatDeltaY * 2f) continue;
                        if (SegmentsCross2D(a.LocalFeet, b.LocalFeet, seg.P, seg.Q))
                        {
                            crosses = true;
                            break;
                        }
                    }
                }
            }
            if (crosses) continue;
            if (!CanWalkBothWays(snap, a, b)) continue;

            AddFlatLinkTracked(snap, incident, pair.A, pair.B);
            diagCount[pair.A]++;
            diagCount[pair.B]++;
            FlatSegment2D addedSeg = new(a.LocalFeet, b.LocalFeet, a.RoomIndex, a.IsOutdoor, minX, maxX, minZ, maxZ);
            int addedIdx = activeEdges.Count;
            activeEdges.Add(addedSeg);
            IndexEdgeSegment(edgeGrid, addedSeg, addedIdx);
        }
    }

    private const float EdgeGridCell = 2.5f;

    private static void IndexEdgeSegment(Dictionary<Vector2Int, List<int>> grid, FlatSegment2D seg, int segIdx)
    {
        int gx0 = Mathf.FloorToInt(seg.MinX / EdgeGridCell);
        int gx1 = Mathf.FloorToInt(seg.MaxX / EdgeGridCell);
        int gz0 = Mathf.FloorToInt(seg.MinZ / EdgeGridCell);
        int gz1 = Mathf.FloorToInt(seg.MaxZ / EdgeGridCell);
        for (int gx = gx0; gx <= gx1; gx++)
        {
            for (int gz = gz0; gz <= gz1; gz++)
            {
                Vector2Int key = new(gx, gz);
                if (!grid.TryGetValue(key, out List<int>? list))
                {
                    list = [];
                    grid[key] = list;
                }
                list.Add(segIdx);
            }
        }
    }

    private bool HasShortFlatPath(Snapshot snap, List<int>[] incident, bool[] removed, int start, int goal, float budget)
    {
        localSearch.Clear();
        localCosts.Clear();
        localSearch.Enqueue(start);
        localCosts.Add(start, 0f);
        while (localSearch.Count > 0)
        {
            int cur = localSearch.Dequeue();
            float cost = localCosts[cur];
            foreach (int edgeIdx in incident[cur])
            {
                GeneratedLink link = snap.Links[edgeIdx];
                if (link.A < 0 || link.B < 0 || !IsFlatLink(link)) continue;
                int nextNode = link.A == cur ? link.B : link.A;
                if (removed[nextNode]) continue;
                float nextCost = cost + link.Cost;
                if (nextCost > budget || (localCosts.TryGetValue(nextNode, out float prev) && nextCost >= prev)) continue;
                if (nextNode == goal) return true;
                localCosts[nextNode] = nextCost;
                localSearch.Enqueue(nextNode);
            }
        }
        return false;
    }

    private void MergeNearDuplicates(Snapshot snap, List<int>[] incident, bool[] removed)
    {
        float maxSqr = NearMergeDist * NearMergeDist;
        List<NeighborPair> closePairs = [];
        int count = snap.Nodes.Count;
        for (int i = 0; i < count; i++)
        {
            GeneratedNode a = snap.Nodes[i];
            if (a.RoomIndex < 0) continue;
            Vector2Int key = Bucket(a.LocalFeet);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                    foreach (int j in bucket)
                    {
                        if (j <= i) continue;
                        GeneratedNode b = snap.Nodes[j];
                        if (b.IsOutdoor != a.IsOutdoor || b.RoomIndex != a.RoomIndex || Mathf.Abs(a.LocalFeet.y - b.LocalFeet.y) > AxisTolerance) continue;
                        if (a.Pinned && b.Pinned) continue;
                        Vector3 d = a.LocalFeet - b.LocalFeet;
                        d.y = 0f;
                        if (d.sqrMagnitude <= maxSqr) closePairs.Add(new NeighborPair(i, j, d.sqrMagnitude));
                    }
                }
            }
        }

        closePairs.Sort(ComparePairs);
        List<int> toRewire = new(8);
        foreach (NeighborPair pair in closePairs)
        {
            if (removed[pair.A] || removed[pair.B]) continue;
            GeneratedNode na = snap.Nodes[pair.A];
            GeneratedNode nb = snap.Nodes[pair.B];
            int keep = PickSurvivor(na, nb, ActiveDegree(snap, pair.A, incident[pair.A], removed),
                ActiveDegree(snap, pair.B, incident[pair.B], removed));
            int drop = keep == pair.A ? pair.B : pair.A;
            if (!TryMergePair(snap, incident, removed, keep, drop, toRewire))
                TryMergePair(snap, incident, removed, drop, keep, toRewire);
        }
    }

    private bool TryMergePair(Snapshot snap, List<int>[] incident, bool[] removed, int keep, int drop, List<int> toRewire)
    {
        GeneratedNode dropNode = snap.Nodes[drop];
        GeneratedNode keepNode = snap.Nodes[keep];
        if (dropNode.Pinned || dropNode.Kind is not (NodeKind.Flat or NodeKind.Bridge)) return false;

        toRewire.Clear();
        foreach (int edgeIdx in incident[drop])
        {
            GeneratedLink link = snap.Links[edgeIdx];
            int other = link.A == drop ? link.B : link.A;
            if (removed[other] || other == keep) continue;
            if (link.IsDoor || link.IsAirlock || link.IsStair || !link.Bidirectional) return false;
            if (!HasAnyEdge(snap, keep, other, incident[keep]))
            {
                if (!CanWalkBothWays(snap, keepNode, snap.Nodes[other])) return false;
                toRewire.Add(other);
            }
        }

        removed[drop] = true;
        foreach (int other in toRewire)
        {
            bool ramp = keepNode.Kind == NodeKind.Ramp || snap.Nodes[other].Kind == NodeKind.Ramp;
            int linkIndex = snap.Links.Count;
            AddLink(snap, keep, other, Vector3.Distance(keepNode.LocalFeet, snap.Nodes[other].LocalFeet),
                null, false, ramp, false, false, true);
            incident[keep].Add(linkIndex);
            incident[other].Add(linkIndex);
        }
        return true;
    }

    private static int PickSurvivor(GeneratedNode a, GeneratedNode b, int degA, int degB)
    {
        if (a.Pinned != b.Pinned) return a.Pinned ? a.Index : b.Index;
        if ((a.Kind == NodeKind.Flat) != (b.Kind == NodeKind.Flat)) return a.Kind == NodeKind.Flat ? a.Index : b.Index;
        if (a.Clearance != b.Clearance) return a.Clearance > b.Clearance ? a.Index : b.Index;
        if (degA != degB) return degA > degB ? a.Index : b.Index;
        return a.Index < b.Index ? a.Index : b.Index;
    }

    private static int ActiveDegree(Snapshot snap, int node, List<int> edges, bool[] removed)
    {
        int deg = 0;
        foreach (int index in edges)
        {
            GeneratedLink link = snap.Links[index];
            if (link.A < 0 || link.B < 0) continue;
            int other = link.A == node ? link.B : link.A;
            if (!removed[other]) deg++;
        }
        return deg;
    }

    private void AddFlatLinkTracked(Snapshot snap, List<int>[] incident, int a, int b)
    {
        int linkIndex = snap.Links.Count;
        AddLink(snap, a, b, Vector3.Distance(snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet),
            null, false, false, false, false, true);
        incident[a].Add(linkIndex);
        incident[b].Add(linkIndex);
    }

    private static bool ReadCardinalFlatNeighbors(Snapshot snap, int node, List<int> edges, bool[] removed, List<int> result)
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
            if (!result.Contains(other)) result.Add(other);
        }
        return true;
    }

    private static bool ReadFlatNeighbors(Snapshot snap, int node, List<int> edges, bool[] removed, List<int> result)
    {
        result.Clear();
        int room = snap.Nodes[node].RoomIndex;
        foreach (int index in edges)
        {
            GeneratedLink link = snap.Links[index];
            if (link.A < 0 || link.B < 0) continue;
            int other = link.A == node ? link.B : link.A;
            if (removed[other]) continue;
            if (!IsFlatLink(link) || snap.Nodes[other].RoomIndex != room) return false;
            if (!result.Contains(other)) result.Add(other);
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

    private static bool HasAnyEdge(Snapshot snap, int a, int b, List<int> edges)
    {
        foreach (int index in edges)
        {
            GeneratedLink link = snap.Links[index];
            if (link.A < 0 || link.B < 0) continue;
            if (link.A == a && link.B == b || link.A == b && link.B == a) return true;
        }
        return false;
    }

    private static bool HasGridPerimeter(Snapshot snap, int index, List<int>[] incident, bool[] removed, List<int> neighbors,
        out int a0, out int a1, out int b0, out int b1)
    {
        a0 = a1 = b0 = b1 = -1;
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
                float dot = Vector3.Dot(da, db);
                if (dot < -0.5f * Tile * Tile)
                {
                    if (a0 < 0)
                    {
                        a0 = a;
                        a1 = b;
                    }
                    else
                    {
                        b0 = a;
                        b1 = b;
                    }
                    continue;
                }
                if (Mathf.Abs(dot) > AxisTolerance) continue;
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
        return corners == 4 && a0 >= 0 && b0 >= 0;
    }
}
