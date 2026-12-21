using System;
using System.Collections.Generic;
using NPC.Core.Navigation;
using UnityEngine;
using Xunit;
using static NPC.Core.Navigation.StationNavLayout;

namespace ReachChecks;

public sealed class StationNavLayoutTests
{
    [Fact]
    public void PickBestTileOffset_TakesCenterImmediatelyWhenPreferredClear()
    {
        int calls = 0;
        int picked = PickBestTileOffset(offset =>
        {
            calls++;
            return new CandidateScore(true, ClearanceRank.Preferred, offset.DistFromCenter);
        }, out CandidateScore best);

        Assert.Equal(0, picked);
        Assert.Equal(1, calls);
        Assert.Equal(ClearanceRank.Preferred, best.Clearance);
    }

    [Fact]
    public void PickBestTileOffset_PrefersPreferredOffsetOverStrictCenter()
    {
        int picked = PickBestTileOffset(offset =>
        {
            if (offset.X == 0f && offset.Z == 0f)
                return new CandidateScore(true, ClearanceRank.Strict, 0f);
            if (MathF.Abs(offset.X - 0.32f) < 1e-4f && offset.Z == 0f)
                return new CandidateScore(true, ClearanceRank.Preferred, offset.DistFromCenter);
            return new CandidateScore(false, ClearanceRank.Blocked, offset.DistFromCenter);
        }, out CandidateScore best);

        Assert.True(picked > 0);
        Assert.Equal(ClearanceRank.Preferred, best.Clearance);
        Assert.Equal(0.32f, TileOffsets[picked].X, 3);
    }

    [Fact]
    public void PickBestTileOffset_FindsNarrowEdgeAisleWhenCenterBlocked()
    {
        int picked = PickBestTileOffset(offset =>
        {
            bool edge = MathF.Abs(offset.Z + 0.52f) < 1e-4f && offset.X == 0f;
            return new CandidateScore(edge, edge ? ClearanceRank.Strict : ClearanceRank.Blocked, offset.DistFromCenter);
        }, out CandidateScore best);

        Assert.True(picked > 0);
        Assert.Equal(-0.52f, TileOffsets[picked].Z, 3);
        Assert.Equal(ClearanceRank.Strict, best.Clearance);
    }

    [Fact]
    public void PickBestTileOffset_ReturnsNegativeWhenAllBlocked()
    {
        int picked = PickBestTileOffset(_ => default, out CandidateScore best);
        Assert.Equal(-1, picked);
        Assert.False(best.Valid);
    }

    [Theory]
    [InlineData(0f, 0.894f, 0.447f, 0f, 1f)]
    [InlineData(0f, 0.894f, -0.447f, 0f, -1f)]
    [InlineData(0.447f, 0.894f, 0f, 1f, 0f)]
    [InlineData(-0.447f, 0.894f, 0f, -1f, 0f)]
    public void EmitRampApproaches_FollowsDownhillDirectionAcrossRotations(
        float nx, float ny, float nz, float expectedDx, float expectedDz)
    {
        Vector3 normal = new(nx, ny, nz);
        Assert.True(IsWalkableSlope(normal, 0.7f));
        List<Vector3> lower = [], upper = [];
        EmitRampApproaches(new Vector3(1f, 0.3125f, 2f), normal, lower, upper);

        Assert.True(lower.Count >= 3);
        Assert.True(upper.Count >= 3);
        Assert.True(Vector3.Dot(lower[0] - new Vector3(1f, 0.3125f, 2f), new Vector3(expectedDx, 0f, expectedDz)) > 0.8f);
        Assert.True(Vector3.Dot(upper[0] - new Vector3(1f, 0.3125f, 2f), new Vector3(expectedDx, 0f, expectedDz)) < -0.8f);
        Assert.True(lower[0].y < upper[0].y);
    }

    [Fact]
    public void IsWalkableSlope_RejectsFlatAndTooSteep()
    {
        Assert.False(IsWalkableSlope(new Vector3(0f, 1f, 0f), 0.7f));
        Assert.False(IsWalkableSlope(new Vector3(0.8f, 0.6f, 0f), 0.7f));
        Assert.False(TryDownhillDirection(new Vector3(0f, 1f, 0f), out _));
    }

    [Fact]
    public void AcrossDoor_AllowsOffsetWithinOpeningAndRejectsJamb()
    {
        // Clear half-width 0.5625, body radius 0.22 -> max lateral 0.3425.
        Assert.True(AcrossDoor(new Vector3(0.20f, 0f, -0.50f), new Vector3(0.20f, 0f, 0.50f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0.45f, 0f, -0.50f), new Vector3(0.45f, 0f, 0.50f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0f, 0f, 0.20f), new Vector3(0f, 0f, -0.50f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0f, 0f, -0.50f), new Vector3(0f, 0f, -0.80f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0f, 0f, -0.50f), new Vector3(0f, 0.30f, 0.50f), 0.22f, 0.5625f));
    }

    [Fact]
    public void EmitBridgeCandidates_ProducesLTurnAndMidpointShifts()
    {
        List<Vector3> candidates = [];
        EmitBridgeCandidates(new Vector3(0f, 0f, 0f), new Vector3(1.5f, 0f, 1.5f), candidates);
        Assert.Equal(5, candidates.Count);
        Assert.Contains(candidates, p => MathF.Abs(p.x - 0f) < 1e-4f && MathF.Abs(p.z - 1.5f) < 1e-4f);
        Assert.Contains(candidates, p => MathF.Abs(p.x - 1.5f) < 1e-4f && MathF.Abs(p.z - 0f) < 1e-4f);
        Assert.True(CanTryBridge(new Vector3(0f, 0f, 0f), new Vector3(1.5f, 0f, 1.5f)));
        Assert.False(CanTryBridge(new Vector3(0f, 0f, 0f), new Vector3(0f, 1.5f, 1.0f)));
        Assert.False(CanTryBridge(new Vector3(0f, 0f, 0f), new Vector3(4.0f, 0f, 0f)));
    }

    [Fact]
    public void ClassifyReachability_UsesDockNotLargestComponent_AndSeparatesDoorGated()
    {
        // Nodes:
        // 0 (dock) <-> 1 (usable dead end)
        // 0 <-> 2 (locked door) <-> 3 (door-gated room)
        // 4 <-> 5 <-> 6 <-> 7 <-> 8 (larger disconnected exterior cluster)
        List<List<ReachEdge>> adj =
        [
            [new ReachEdge(1, 1f, false, true, false), new ReachEdge(2, 1f, true, false, false)],
            [new ReachEdge(0, 1f, false, true, false)],
            [new ReachEdge(0, 1f, true, false, false), new ReachEdge(3, 1f, false, true, false)],
            [new ReachEdge(2, 1f, false, true, false)],
            [new ReachEdge(5, 1f, false, true, false)],
            [new ReachEdge(4, 1f, false, true, false), new ReachEdge(6, 1f, false, true, false)],
            [new ReachEdge(5, 1f, false, true, false), new ReachEdge(7, 1f, false, true, false)],
            [new ReachEdge(6, 1f, false, true, false), new ReachEdge(8, 1f, false, true, false)],
            [new ReachEdge(7, 1f, false, true, false)]
        ];

        ReachResult res = ClassifyReachability(9, adj, [0]);
        Assert.Equal(ReachState.Usable, res.States[0]);
        Assert.Equal(ReachState.Usable, res.States[1]); // dead end preserved
        Assert.Equal(ReachState.DoorGated, res.States[2]);
        Assert.Equal(ReachState.DoorGated, res.States[3]);
        for (int i = 4; i <= 8; i++) Assert.Equal(ReachState.Unreachable, res.States[i]);
        Assert.Equal(2, res.UsableCount);
        Assert.Equal(2, res.DoorGatedCount);
        Assert.Equal(5, res.UnreachableCount);
        Assert.Equal(2, res.StructuralComponentCount);
        Assert.Equal(3, res.UsableComponentCount);

        // Unlocking the door promotes 2 & 3 to Usable while 4..8 stay Unreachable.
        adj[0][1] = new ReachEdge(2, 1f, true, true, false);
        adj[2][0] = new ReachEdge(0, 1f, true, true, false);
        ClassifyReachability(9, adj, [0], res);
        Assert.Equal(4, res.UsableCount);
        Assert.Equal(0, res.DoorGatedCount);
        Assert.Equal(5, res.UnreachableCount);
    }

    [Fact]
    public void ClassifyReachability_IgnoresAirlockLinks()
    {
        List<List<ReachEdge>> adj =
        [
            [new ReachEdge(1, 1f, true, true, true)],
            [new ReachEdge(0, 1f, true, true, true)]
        ];
        ReachResult res = ClassifyReachability(2, adj, [0]);
        Assert.Equal(ReachState.Usable, res.States[0]);
        Assert.Equal(ReachState.Unreachable, res.States[1]);
    }

    [Fact]
    public void FindRedundantNodes_PrunesOpenCenterOnlyAndPreservesPinnedDeadEndAndRoom()
    {
        // 3x3 open grid (0..8), center is 4; plus dead end 9 attached to 1.
        List<Vector3> pos = [];
        for (int x = 0; x < 3; x++)
        {
            for (int z = 0; z < 3; z++) pos.Add(new Vector3(x * 1.25f, 0f, z * 1.25f));
        }
        pos.Add(new Vector3(-1.25f, 0f, 1.25f)); // dead end #9 connected to node 1 (0,1.25)

        List<List<ReachEdge>> adj = [];
        for (int i = 0; i < pos.Count; i++) adj.Add([]);
        for (int i = 0; i < 9; i++)
        {
            for (int j = i + 1; j < 9; j++)
            {
                if (!Adjacent(pos[i], pos[j], false)) continue;
                float d = Vector3.Distance(pos[i], pos[j]);
                adj[i].Add(new ReachEdge(j, d, false, true, false));
                adj[j].Add(new ReachEdge(i, d, false, true, false));
            }
        }
        adj[1].Add(new ReachEdge(9, 1.25f, false, true, false));
        adj[9].Add(new ReachEdge(1, 1.25f, false, true, false));

        bool[] pinned = new bool[pos.Count];
        int[] rooms = new int[pos.Count]; // all in room 0
        bool[] removed = FindRedundantNodes(pos.Count, adj, pinned, rooms, pos);

        Assert.False(removed[9]); // dead end preserved
        Assert.True(removed[4]);  // interior center safely pruned

        // If center is the sole node in room 7, it must not be pruned.
        rooms[4] = 7;
        removed = FindRedundantNodes(pos.Count, adj, pinned, rooms, pos, removed);
        Assert.False(removed[4]);

        // If center is pinned (e.g. tight clearance or dock), it must not be pruned.
        rooms[4] = 0;
        pinned[4] = true;
        removed = FindRedundantNodes(pos.Count, adj, pinned, rooms, pos, removed);
        Assert.False(removed[4]);
    }

    [Fact]
    public void EmitDoorApproaches_EmitsMirroredNearFarAndLateralOffsets()
    {
        Vector3 origin = new(2f, 0f, -3f);
        Vector3 forward = new(0f, 0f, 1f);
        Vector3 right = new(1f, 0f, 0f);
        List<Vector3> neg = [new(99f, 99f, 99f)], pos = [new(99f, 99f, 99f)];
        EmitDoorApproaches(origin, forward, right, neg, pos);

        Assert.Equal(6, neg.Count);
        Assert.Equal(6, pos.Count);
        float near = Tile * 0.5f;
        float far = near + DoorApproachExtra;
        Assert.Equal(origin - forward * near, neg[0]);
        Assert.Equal(origin + forward * near, pos[0]);
        Assert.Equal(origin - forward * far, neg[1]);
        Assert.Equal(origin + forward * far, pos[1]);
        Assert.Equal(origin - (forward * near + right * DoorLateralFallback), neg[2]);
        Assert.Equal(origin + (forward * near - right * DoorLateralFallback), pos[3]);
    }

    [Fact]
    public void IsBetterCandidate_TieBreaksByCenterDistanceAndHandlesInvalid()
    {
        CandidateScore strictFar = new(true, ClearanceRank.Strict, 0.5f);
        CandidateScore strictNear = new(true, ClearanceRank.Strict, 0.3f);
        Assert.False(IsBetterCandidate(default, strictNear));
        Assert.True(IsBetterCandidate(strictFar, default));
        Assert.True(IsBetterCandidate(strictNear, strictFar));
        Assert.False(IsBetterCandidate(strictFar, strictNear));
        Assert.False(IsBetterCandidate(new(true, ClearanceRank.Strict, 0.29995f), strictNear));
    }

    [Fact]
    public void Adjacent_EnforcesVerticalAndHorizontalLimits()
    {
        Assert.True(Adjacent(Vector3.zero, new Vector3(1.25f, 0.15f, 0f), ramp: false));
        Assert.False(Adjacent(Vector3.zero, new Vector3(1.25f, 0.25f, 0f), ramp: false));
        Assert.True(Adjacent(Vector3.zero, new Vector3(1.25f, 0.50f, 0f), ramp: true));
        Assert.False(Adjacent(Vector3.zero, new Vector3(1.25f, 0.80f, 0f), ramp: true));
        Assert.False(Adjacent(Vector3.zero, new Vector3(0.05f, 0f, 0f), ramp: false));
        Assert.False(Adjacent(Vector3.zero, new Vector3(2.0f, 0f, 0f), ramp: false));
    }

    [Fact]
    public void ClassifyReachability_HandlesEmptyAndInvalidDockEntries()
    {
        ReachResult empty = ClassifyReachability(0, [], [0]);
        Assert.Equal(0, empty.UsableCount);
        Assert.Equal(0, empty.UnreachableCount);

        List<List<ReachEdge>> adj = [[new ReachEdge(1, 1f, false, true, false)], [new ReachEdge(0, 1f, false, true, false)]];
        ReachResult res = ClassifyReachability(2, adj, [-1, 5, 0, 0]);
        Assert.Equal(2, res.UsableCount);
        Assert.Equal(0, res.DoorGatedCount);
        Assert.Equal(0, res.UnreachableCount);
    }

    [Fact]
    public void FindRedundantNodes_PreservesAsymmetricAndDoorAdjacentHubs()
    {
        // Star hub 0 connected to 1..4 with 4-cycle outer ring.
        List<Vector3> pos =
        [
            Vector3.zero,
            new(1.25f, 0f, 0f),
            new(0f, 0f, 1.25f),
            new(-1.25f, 0f, 0f),
            new(0f, 0f, -1.25f)
        ];
        List<List<ReachEdge>> adj = [[], [], [], [], []];
        for (int i = 1; i <= 4; i++)
        {
            adj[0].Add(new ReachEdge(i, 1.25f, false, true, false));
            adj[i].Add(new ReachEdge(0, 1.25f, false, true, false));
            int next = i == 4 ? 1 : i + 1;
            float ringCost = Vector3.Distance(pos[i], pos[next]);
            adj[i].Add(new ReachEdge(next, ringCost, false, true, false));
            adj[next].Add(new ReachEdge(i, ringCost, false, true, false));
        }

        // Empty graph check.
        Assert.Empty(FindRedundantNodes(0, [], [], [], []));

        // Baseline: hub 0 can be pruned even when room is -1.
        bool[] pinned = new bool[5];
        int[] rooms = [-1, -1, -1, -1, -1];
        Assert.True(FindRedundantNodes(5, adj, pinned, rooms, pos)[0]);

        // Asymmetric edge (remove reverse 1->0) preserves hub 0.
        adj[1].RemoveAll(e => e.To == 0);
        Assert.False(FindRedundantNodes(5, adj, pinned, rooms, pos)[0]);

        // Door-adjacent edge preserves hub 0.
        adj[1].Add(new ReachEdge(0, 1.25f, true, true, false));
        adj[0][0] = new ReachEdge(1, 1.25f, true, true, false);
        Assert.False(FindRedundantNodes(5, adj, pinned, rooms, pos)[0]);
    }
}
