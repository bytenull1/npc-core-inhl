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
    public void PickBestTileOffset_TakesPreferredCenter()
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
    public void PickBestTileOffset_KeepsStrictCenter()
    {
        int picked = PickBestTileOffset(offset =>
        {
            if (offset.X == 0f && offset.Z == 0f)
                return new CandidateScore(true, ClearanceRank.Strict, 0f);
            if (MathF.Abs(offset.X - 0.32f) < 1e-4f && offset.Z == 0f)
                return new CandidateScore(true, ClearanceRank.Preferred, offset.DistFromCenter);
            return new CandidateScore(false, ClearanceRank.Blocked, offset.DistFromCenter);
        }, out CandidateScore best);

        Assert.Equal(0, picked);
        Assert.Equal(ClearanceRank.Strict, best.Clearance);
    }

    [Fact]
    public void PickBestTileOffset_FindsEdgeAisle()
    {
        int picked = PickBestTileOffset(offset =>
        {
            bool edge = MathF.Abs(offset.Z + 0.48f) < 1e-4f && offset.X == 0f;
            return new CandidateScore(edge, edge ? ClearanceRank.Strict : ClearanceRank.Blocked, offset.DistFromCenter);
        }, out CandidateScore best);

        Assert.True(picked > 0);
        Assert.Equal(-0.48f, TileOffsets[picked].Z, 3);
        Assert.Equal(ClearanceRank.Strict, best.Clearance);
    }

    [Fact]
    public void PickBestTileOffset_ReturnsNegativeWhenBlocked()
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
    public void EmitRampApproaches_FollowsDownhill(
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
    public void AcrossDoor_ChecksOpeningBounds()
    {
        // Clear half-width 0.5625, body radius 0.22 -> max lateral 0.3425.
        Assert.True(AcrossDoor(new Vector3(0.20f, 0f, -0.50f), new Vector3(0.20f, 0f, 0.50f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0.45f, 0f, -0.50f), new Vector3(0.45f, 0f, 0.50f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0f, 0f, 0.20f), new Vector3(0f, 0f, -0.50f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0f, 0f, -0.50f), new Vector3(0f, 0f, -0.80f), 0.22f, 0.5625f));
        Assert.False(AcrossDoor(new Vector3(0f, 0f, -0.50f), new Vector3(0f, 0.30f, 0.50f), 0.22f, 0.5625f));
    }

    [Fact]
    public void EmitOffsetBridgeCandidates_ShiftsMidpoint()
    {
        List<Vector3> candidates = [];
        EmitOffsetBridgeCandidates(new Vector3(0f, 0f, 0f), new Vector3(1.5f, 0f, 1.5f), candidates);
        Assert.Equal(5, candidates.Count);
        Assert.Equal(0.75f, (candidates[0].x + candidates[1].x) * 0.5f, 3);
        Assert.Equal(0.75f, (candidates[0].z + candidates[1].z) * 0.5f, 3);
        Assert.Equal(2f * CornerMidShift, Vector3.Distance(candidates[0], candidates[1]), 3);
        Assert.Equal(new Vector3(0.75f, 0f, 0.75f), candidates[2]);
        Assert.True(CanTryBridge(new Vector3(0f, 0f, 0f), new Vector3(1.5f, 0f, 1.5f)));
        Assert.False(CanTryBridge(new Vector3(0f, 0f, 0f), new Vector3(0f, 1.5f, 1.0f)));
        Assert.False(CanTryBridge(new Vector3(0f, 0f, 0f), new Vector3(4.0f, 0f, 0f)));
    }

    [Fact]
    public void EmitNudgedCornerCandidates_ShiftsCorners()
    {
        List<Vector3> candidates = [];
        EmitNudgedCornerCandidates(new Vector3(-2.5f, 0f, 23.13f), new Vector3(0f, 0.06f, 24.38f), candidates);
        Assert.Equal(12, candidates.Count);
        Assert.Contains(candidates, c => MathF.Abs(c.x - (-2.10f)) < 0.01f && MathF.Abs(c.z - 24.18f) < 0.01f);
    }

    [Fact]
    public void IsRedundantSliverChord_DetectsSlivers()
    {
        // Narrow sliver triangle beside a counter: (5.30,-14.70) -> (5.30,-13.75) -> (5.00,-12.50).
        Assert.True(IsRedundantSliverChord(new(5.30f, 0f, -14.70f), new(5.30f, 0f, -13.75f), new(5.00f, 0f, -12.50f)));
        // Collinear overlap along a ramp approach.
        Assert.True(IsRedundantSliverChord(new(-2.50f, 0f, -13.75f), new(-2.50f, 0f, -13.10f), new(-2.50f, 0.31f, -12.50f)));
        // Wide right-angle corner (perp = 0.88 m > 0.35 m) is NOT a sliver.
        Assert.False(IsRedundantSliverChord(new(0f, 0f, 0f), new(1.25f, 0f, 0f), new(1.25f, 0f, 1.25f)));
        // Midpoint outside segment projection is NOT a sliver.
        Assert.False(IsRedundantSliverChord(new(0f, 0f, 0f), new(-0.5f, 0f, 0f), new(1.25f, 0f, 0f)));
    }

    [Fact]
    public void ClassifyReachability_KeepsOutdoorSeparate()
    {
        // 0 (dock) <-> 1 (indoor); 1 --airlock--> 2 (outdoor entry) <-> 3 (exterior terrain); 4 (isolated)
        List<List<ReachEdge>> adj =
        [
            [new ReachEdge(1, 1f, false, true, false)],
            [new ReachEdge(0, 1f, false, true, false), new ReachEdge(2, 1f, true, false, true)],
            [new ReachEdge(1, 1f, true, false, true), new ReachEdge(3, 1f, false, true, false)],
            [new ReachEdge(2, 1f, false, true, false)],
            []
        ];
        ReachResult res = ClassifyReachability(5, adj, [0], outdoorEntries: [2]);
        Assert.Equal(ReachState.Usable, res.States[0]);
        Assert.Equal(ReachState.Usable, res.States[1]);
        Assert.Equal(ReachState.OutdoorUsable, res.States[2]);
        Assert.Equal(ReachState.OutdoorUsable, res.States[3]);
        Assert.Equal(ReachState.Unreachable, res.States[4]);
        Assert.Equal(2, res.UsableCount);
        Assert.Equal(2, res.OutdoorUsableCount);
        Assert.Equal(1, res.UnreachableCount);
    }

    [Fact]
    public void ClassifyReachability_UsesDockAndDoorGated()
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
    public void ClassifyReachability_LockedDockDoorLeavesTheLobbyInTheNpcsOwnComponent()
    {
        // Shipyard layout: 0,1 YardEntry; 1<->2 the tutorial-locked dock door; 2..4 YardHallway;
        // 4<->5 an unlocked door to YardLibrary (5,6); 6<->7 an unlocked door to YardCryo.
        List<List<ReachEdge>> adj =
        [
            [new ReachEdge(1, 1f, false, true, false)],
            [new ReachEdge(0, 1f, false, true, false), new ReachEdge(2, 1f, true, false, false)],
            [new ReachEdge(1, 1f, true, false, false), new ReachEdge(3, 1f, false, true, false)],
            [new ReachEdge(2, 1f, false, true, false), new ReachEdge(4, 1f, false, true, false)],
            [new ReachEdge(3, 1f, false, true, false), new ReachEdge(5, 1f, true, true, false)],
            [new ReachEdge(4, 1f, true, true, false), new ReachEdge(6, 1f, false, true, false)],
            [new ReachEdge(5, 1f, false, true, false), new ReachEdge(7, 1f, true, true, false)],
            [new ReachEdge(6, 1f, true, true, false)]
        ];

        ReachResult res = ClassifyReachability(8, adj, [0]);
        Assert.Equal(ReachState.Usable, res.States[0]);
        Assert.Equal(ReachState.Usable, res.States[1]);
        for (int i = 2; i < 8; i++) Assert.Equal(ReachState.DoorGated, res.States[i]);

        int lobby = res.UsableComponent[2];
        Assert.NotEqual(res.UsableComponent[0], lobby);
        Assert.Equal(lobby, res.UsableComponent[4]);
        Assert.Equal(lobby, res.UsableComponent[6]);
        Assert.False(IsInUsableComponent(res, 0, lobby, isOutdoor: false, outdoors: false));
        Assert.True(IsInUsableComponent(res, 2, lobby, isOutdoor: false, outdoors: false));
        Assert.True(IsInUsableComponent(res, 5, lobby, isOutdoor: false, outdoors: false));
        Assert.True(IsInUsableComponent(res, 7, lobby, isOutdoor: false, outdoors: false));
    }

    [Fact]
    public void ClassifyReachability_AirlockChambers()
    {
        // 0: indoor dock -> 1: airlock1 chamber -> 2: exterior1 -> 3: exterior2 -> 4: airlock2 chamber -> 5: refinery
        List<List<ReachEdge>> adj =
        [
            [new ReachEdge(1, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true)],
            [
                new ReachEdge(0, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true),
                new ReachEdge(2, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true)
            ],
            [
                new ReachEdge(1, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true),
                new ReachEdge(3, 1f, IsDoor: false, DoorAccessible: true, IsAirlock: false)
            ],
            [
                new ReachEdge(2, 1f, IsDoor: false, DoorAccessible: true, IsAirlock: false),
                new ReachEdge(4, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true)
            ],
            [
                new ReachEdge(3, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true),
                new ReachEdge(5, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true)
            ],
            [new ReachEdge(4, 1f, IsDoor: true, DoorAccessible: false, IsAirlock: true)]
        ];
        bool[] isOutdoor = [false, false, true, true, false, false];

        // With all airlock doors shut: dock is Usable, chambers & refinery are DoorGated, exterior is OutdoorUsable.
        ReachResult res = ClassifyReachability(6, adj, [0], outdoorEntries: [2, 3], isOutdoor: isOutdoor);
        Assert.Equal(ReachState.Usable, res.States[0]);
        Assert.Equal(ReachState.DoorGated, res.States[1]);
        Assert.Equal(ReachState.OutdoorUsable, res.States[2]);
        Assert.Equal(ReachState.OutdoorUsable, res.States[3]);
        Assert.Equal(ReachState.DoorGated, res.States[4]);
        Assert.Equal(ReachState.DoorGated, res.States[5]);

        // Opening InnerDoor (0<->1) promotes chamber 1 to Usable; even if OuterDoor (1<->2) opens,
        // outdoor nodes never leak into indoor Usable.
        adj[0][0] = new ReachEdge(1, 1f, IsDoor: true, DoorAccessible: true, IsAirlock: true);
        adj[1][0] = new ReachEdge(0, 1f, IsDoor: true, DoorAccessible: true, IsAirlock: true);
        adj[1][1] = new ReachEdge(2, 1f, IsDoor: true, DoorAccessible: true, IsAirlock: true);
        adj[2][0] = new ReachEdge(1, 1f, IsDoor: true, DoorAccessible: true, IsAirlock: true);
        ClassifyReachability(6, adj, [0], res, outdoorEntries: [2, 3], isOutdoor: isOutdoor);
        Assert.Equal(ReachState.Usable, res.States[0]);
        Assert.Equal(ReachState.Usable, res.States[1]);
        Assert.Equal(ReachState.OutdoorUsable, res.States[2]);
        Assert.Equal(ReachState.OutdoorUsable, res.States[3]);
        Assert.Equal(ReachState.DoorGated, res.States[4]);
        Assert.Equal(ReachState.DoorGated, res.States[5]);
    }

    [Fact]
    public void TryRampSide_ClassifiesDirection()
    {
        // Ramp sloping down toward +X.
        Vector3 normal = new Vector3(0.5f, 0.866f, 0f).normalized;
        Vector3 center = Vector3.zero;

        Assert.True(TryRampSide(center, normal, new Vector3(1.25f, -0.31f, 0f), out bool down));
        Assert.True(down);

        Assert.True(TryRampSide(center, normal, new Vector3(-1.25f, 0.31f, 0.30f), out bool up));
        Assert.False(up);

        // Lateral ramp neighbor along Z is neither uphill nor downhill.
        Assert.False(TryRampSide(center, normal, new Vector3(0f, 0f, 1.25f), out _));
        // Flat floor has no downhill axis.
        Assert.False(TryRampSide(center, Vector3.up, new Vector3(1.25f, 0f, 0f), out _));
    }

    [Fact]
    public void EmitDoorApproaches_EmitsOffsets()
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
    public void IsBetterCandidate_TieBreaksByDistance()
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
    public void Adjacent_EnforcesLimits()
    {
        Assert.True(Adjacent(Vector3.zero, new Vector3(1.25f, 0.15f, 0f), ramp: false));
        Assert.False(Adjacent(Vector3.zero, new Vector3(1.25f, 0.25f, 0f), ramp: false));
        Assert.True(Adjacent(Vector3.zero, new Vector3(1.25f, 0.50f, 0f), ramp: true));
        Assert.False(Adjacent(Vector3.zero, new Vector3(1.25f, 0.80f, 0f), ramp: true));
        Assert.False(Adjacent(Vector3.zero, new Vector3(0.05f, 0f, 0f), ramp: false));
        Assert.False(Adjacent(Vector3.zero, new Vector3(2.0f, 0f, 0f), ramp: false));
    }

    [Fact]
    public void ClassifyReachability_HandlesEmptyOrInvalid()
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
    public void CanMergeCardinalRun_ChecksRunLimits()
    {
        Vector3 start = new(0f, 0f, 0.625f);
        Vector3 middle = new(1.25f, 0f, 0.625f);
        Assert.True(CanMergeCardinalRun(start, middle, new Vector3(3.75f, 0f, 0.625f)));
        Assert.False(CanMergeCardinalRun(start, middle, new Vector3(5f, 0f, 0.625f)));
        Assert.False(CanMergeCardinalRun(start, middle, new Vector3(1.25f, 0f, 1.875f)));
        Assert.False(CanMergeCardinalRun(start, middle, new Vector3(2.5f, 0.10f, 0.625f)));
        Assert.False(CanMergeCardinalRun(start, middle, new Vector3(0.625f, 0f, 0.625f)));
    }

    [Fact]
    public void CanCollapseShallowTurn_CollapsesSmallBends()
    {
        // Shallow bend (~160 deg interior) collapses.
        Assert.True(CanCollapseShallowTurn(new(0f, 0f, 0f), new(1.25f, 0f, 0.25f), new(2.5f, 0f, 0f)));
        // Tiny 20 cm lateral jog in a narrow aisle collapses.
        Assert.True(CanCollapseShallowTurn(new(0f, 0f, 0f), new(1.0f, 0f, 0f), new(1.0f, 0f, 0.20f)));
        // Genuine 90-degree corner (1.25 m legs) is preserved.
        Assert.False(CanCollapseShallowTurn(new(0f, 0f, 0f), new(1.25f, 0f, 0f), new(1.25f, 0f, 1.25f)));
        // Elevation step or over-length span is preserved.
        Assert.False(CanCollapseShallowTurn(new(0f, 0f, 0f), new(1.25f, 0.10f, 0.10f), new(2.5f, 0f, 0f)));
        Assert.False(CanCollapseShallowTurn(new(0f, 0f, 0f), new(2.5f, 0f, 0.10f), new(5.0f, 0f, 0f)));
    }

    [Fact]
    public void LocalDetourBudget_BoundsDetours()
    {
        // Cardinal 2.5 m gap: 5.0 m perimeter detour exceeds budget -> repaired.
        float cardBudget = LocalDetourBudget(Vector3.zero, new(2.5f, 0f, 0f), cardinal: true);
        Assert.True(cardBudget > 2.5f && cardBudget < 5.0f);

        // Open 1.25 x 1.25 cardinal square diagonal (1.768 m): 2.50 m cardinal path is within budget -> no diagonal.
        float squareBudget = LocalDetourBudget(Vector3.zero, new(1.25f, 0f, 1.25f), cardinal: false);
        Assert.True(squareBudget >= 2.50f);

        // Small lateral offset (0.20 m over 1.25 m): long detour exceeds budget -> direct link tested.
        float offsetBudget = LocalDetourBudget(Vector3.zero, new(0.20f, 0f, 1.25f), cardinal: false);
        Assert.True(offsetBudget > 1.27f && offsetBudget < 2.2f);
    }

    [Fact]
    public void EmitRampApproaches_PrefersGridCenter()
    {
        List<Vector3> lower = [], upper = [];
        EmitRampApproaches(new(0f, 0.3125f, 0f), new(0f, 0.894f, 0.447f), lower, upper);
        Assert.Equal(Tile, lower[0].z, 2);
        Assert.Equal(-Tile, upper[0].z, 2);
        Assert.Equal(RampApproachOffset, lower[1].z, 2);
        Assert.Equal(-RampApproachOffset, upper[1].z, 2);
    }

    [Fact]
    public void IsUnderLowStair_ChecksHeadroom()
    {
        Vector3 flight0 = new(0f, 0f, 0f);
        Vector3 flight1 = new(0f, Tile, 0f);
        Vector3 flight2 = new(0f, 2f * Tile, 0f);
        Vector3 fwd = new(0f, 0f, 1f);

        // Directly under flight 0 and anywhere inside flight 1's footprint (even slid toward the high edge): cramped.
        Assert.True(IsUnderLowStair(new(0f, 0f, 0f), flight0, fwd, 1.85f, 0.22f));
        Assert.True(IsUnderLowStair(new(0f, 0f, 0f), flight1, fwd, 1.85f, 0.22f));
        Assert.True(IsUnderLowStair(new(0f, 0f, -0.4f), flight1, fwd, 1.85f, 0.22f));
        Assert.True(IsUnderLowStair(new(0f, 0f, 0.4f), flight1, fwd, 1.85f, 0.22f));

        // Directly under flight 2 (2.5 m up): full standing headroom (>= 1.85 m).
        Assert.False(IsUnderLowStair(new(0f, 0f, 0f), flight2, fwd, 1.85f, 0.22f));

        // Foot landing (1 tile behind) and head landing (1 tile ahead): outside flight footprint.
        Assert.False(IsUnderLowStair(new(0f, 0f, -Tile), flight0, fwd, 1.85f, 0.22f));
        Assert.False(IsUnderLowStair(new(0f, Tile, Tile), flight0, fwd, 1.85f, 0.22f));
    }

    [Fact]
    public void IsCleanOpenDiagonal_ChecksSquares()
    {
        // 1x1 square diagonal (1.768 m) and 2x1 / 1.5x1.5 open diagonal accepted.
        Assert.True(IsCleanOpenDiagonal(Vector3.zero, new(Tile, 0f, Tile)));
        Assert.True(IsCleanOpenDiagonal(Vector3.zero, new(2f * Tile, 0f, Tile)));

        // Cardinal, too short, too long, or elevation step rejected.
        Assert.False(IsCleanOpenDiagonal(Vector3.zero, new(Tile, 0f, 0f)));
        Assert.False(IsCleanOpenDiagonal(Vector3.zero, new(0.5f, 0f, 0.5f)));
        Assert.False(IsCleanOpenDiagonal(Vector3.zero, new(3f * Tile, 0f, 3f * Tile)));
        Assert.False(IsCleanOpenDiagonal(Vector3.zero, new(Tile, 0.4f, Tile)));
    }

    [Fact]
    public void CanAddOpenDiagonal_CapsAtFourDiagonalsAndEightLinks()
    {
        Assert.True(CanAddOpenDiagonal(activeDegree: 7, openDiagonals: 3));
        Assert.False(CanAddOpenDiagonal(activeDegree: 8, openDiagonals: 0));
        Assert.False(CanAddOpenDiagonal(activeDegree: 0, openDiagonals: 4));
    }

    [Fact]
    public void ClassifyReachability_SkipsIndoorInOutdoorPass()
    {
        // Node 0: outdoor entry. Node 1: outdoor neighbor.
        // Node 2: indoor node erroneously bridged to Node 1 by a non-airlock edge.
        // Node 3: indoor node connected only to Node 2.
        List<List<ReachEdge>> adj =
        [
            [new ReachEdge(1, 1f, false, true, false)],
            [new ReachEdge(0, 1f, false, true, false), new ReachEdge(2, 1f, false, true, false)],
            [new ReachEdge(1, 1f, false, true, false), new ReachEdge(3, 1f, false, true, false)],
            [new ReachEdge(2, 1f, false, true, false)]
        ];
        bool[] isOutdoor = [true, true, false, false];
        ReachResult res = ClassifyReachability(4, adj, dockEntries: [], outdoorEntries: [0, 2], isOutdoor: isOutdoor);

        Assert.Equal(ReachState.OutdoorUsable, res.States[0]);
        Assert.Equal(ReachState.OutdoorUsable, res.States[1]);
        Assert.NotEqual(ReachState.OutdoorUsable, res.States[2]);
        Assert.NotEqual(ReachState.OutdoorUsable, res.States[3]);
        Assert.Equal(2, res.OutdoorUsableCount);
    }

    [Fact]
    public void SegmentsCross2D_DetectsCrossings()
    {
        Vector3 a = new(0f, 0f, 0f);
        Vector3 b = new(Tile, 0f, Tile);
        Vector3 c = new(Tile, 0f, 0f);
        Vector3 d = new(0f, 0f, Tile);

        // Opposite diagonals of a square cross -> X-web prevented.
        Assert.True(SegmentsCross2D(a, b, c, d));
        // Edges sharing a corner endpoint do not cross.
        Assert.False(SegmentsCross2D(a, b, a, c));
        // Parallel non-intersecting edges do not cross.
        Assert.False(SegmentsCross2D(a, c, d, b));
    }
}
