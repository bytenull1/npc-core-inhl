using NPC.Core.Agents;
using UnityEngine;
using Xunit;

namespace ReachChecks;

public sealed class DoorCloseStateTests
{
    private static readonly Vector3 YardCryoGate = new(-6.25f, 0f, 20f);
    private static readonly Vector3 YardCryoForward = new(0f, 0f, 1f);

    [Fact]
    public void HasCrossedPlane_UsesGateNormalEvenAfterAngledApproachAndLateralTurn()
    {
        // Approached YardCryo door diagonally from YardLibrary, then turned east inside YardCryo.
        Vector3 openedFrom = new(-5.4f, 0.52f, 19.2f);
        Vector3 normal = DoorCloseState.FlatNormal(YardCryoForward, openedFrom, YardCryoGate);
        float sideSign = DoorCloseState.SideSign(openedFrom, YardCryoGate, normal);

        Assert.Equal(-1f, sideSign);
        // Old Dot(now, then) returned +0.26 > 0 here; plane normal sees z = +1.0 m across.
        Assert.True(DoorCloseState.HasCrossedPlane(new Vector3(-5.0f, 0.52f, 21.0f), YardCryoGate, normal, sideSign));
        Assert.False(DoorCloseState.HasCrossedPlane(new Vector3(-6.25f, 0.52f, 20.11f), YardCryoGate, normal, sideSign));
    }

    [Fact]
    public void ShouldHoldOpenForApproach_HoldsWhileWaitingOrHeadingThroughDoor()
    {
        Vector3 agentPos = new(-6.25f, 0.52f, 18.85f);
        Vector3 acrossTarget = new(-6.25f, 1.00f, 20.63f);

        Assert.True(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: false, waitingToOpen: true,
            agentPos, YardCryoGate, YardCryoForward,
            hasMoveTarget: false, moveTarget: Vector3.zero, planCrossesGate: false));

        Assert.True(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: false, waitingToOpen: false,
            agentPos, YardCryoGate, YardCryoForward,
            hasMoveTarget: true, moveTarget: acrossTarget, planCrossesGate: false));

        // Near-side waypoint followed by a bridge leg through the door (planCrossesGate = true).
        Assert.True(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: false, waitingToOpen: false,
            new Vector3(-6.25f, 0.52f, 18.20f), YardCryoGate, YardCryoForward,
            hasMoveTarget: true, moveTarget: new Vector3(-6.25f, 1.00f, 19.38f), planCrossesGate: true));
    }

    [Fact]
    public void ShouldHoldOpenForApproach_ReleasesWhenAgentAbandonsOrWalksAwayOnSameSide()
    {
        // Opened YardCryo door from YardLibrary, then abandoned target (no move target).
        Assert.False(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: false, waitingToOpen: false,
            new Vector3(-6.25f, 0.52f, 18.50f), YardCryoGate, YardCryoForward,
            hasMoveTarget: false, moveTarget: Vector3.zero, planCrossesGate: false));

        // Turned away toward YardHallway on the same side (never crossed YardCryo door).
        Assert.False(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: false, waitingToOpen: false,
            new Vector3(-5.00f, 0.52f, 18.00f), YardCryoGate, YardCryoForward,
            hasMoveTarget: true, moveTarget: new Vector3(-3.75f, 1.00f, 17.50f), planCrossesGate: false));

        // Walked into YardWorkshop (beyond ApproachHoldRadius).
        Assert.False(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: false, waitingToOpen: false,
            new Vector3(3.75f, 0.52f, 17.50f), YardCryoGate, YardCryoForward,
            hasMoveTarget: true, moveTarget: new Vector3(5.00f, 1.00f, 17.50f), planCrossesGate: true));

        // Climbed to upper deck in the same room (vertical delta > PassageHalfHeight).
        Assert.False(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: false, waitingToOpen: false,
            new Vector3(-6.25f, 4.27f, 20.50f), YardCryoGate, YardCryoForward,
            hasMoveTarget: true, moveTarget: new Vector3(-6.25f, 4.75f, 19.00f), planCrossesGate: false));
    }

    [Fact]
    public void ShouldHoldOpenForApproach_ReleasesAfterCrossingOrLeaveDoors()
    {
        Vector3 agentPos = new(-6.25f, 0.52f, 18.85f);
        Vector3 acrossTarget = new(-6.25f, 1.00f, 20.63f);

        Assert.False(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: true, left: false, waitingToOpen: false,
            agentPos, YardCryoGate, YardCryoForward,
            hasMoveTarget: true, moveTarget: acrossTarget, planCrossesGate: true));

        Assert.False(DoorCloseState.ShouldHoldOpenForApproach(
            crossed: false, left: true, waitingToOpen: true,
            agentPos, YardCryoGate, YardCryoForward,
            hasMoveTarget: true, moveTarget: acrossTarget, planCrossesGate: true));
    }

    [Fact]
    public void SegmentCrossesOpening_RejectsWallBypassOutsideOpeningWidth()
    {
        // Crosses the z = 20 plane at x = -1.0 (in YardHallway, 5.25 m east of YardCryo door).
        Assert.False(DoorCloseState.SegmentCrossesOpening(
            new Vector3(-1.0f, 0.52f, 18.5f),
            new Vector3(-1.0f, 0.52f, 21.5f),
            YardCryoGate,
            YardCryoForward));

        // Crosses through the actual YardCryo doorway opening.
        Assert.True(DoorCloseState.SegmentCrossesOpening(
            new Vector3(-6.25f, 0.52f, 19.38f),
            new Vector3(-6.25f, 1.00f, 20.63f),
            YardCryoGate,
            YardCryoForward));
    }
}
