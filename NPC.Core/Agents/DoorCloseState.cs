using System;
using UnityEngine;

namespace NPC.Core.Agents;

/// <summary>
/// Pure geometry and readiness checks for closing a door an agent opened. Uses the gate's own
/// doorway plane rather than the approach vector, and holds a door open only while the agent is
/// still trying to walk through it: docs/invariants.md#close-only-what-you-walked-through
/// </summary>
internal static class DoorCloseState
{
    /// <summary>
    /// Signed perpendicular distance past the doorway plane on the opposite side that counts as crossed.
    /// </summary>
    internal const float CrossedMargin = 0.25f;

    /// <summary>
    /// Maximum flat distance from a gate at which an agent that has not crossed yet can still be
    /// considered actively approaching it. Beyond this, it has walked away and is done with the door.
    /// </summary>
    internal const float ApproachHoldRadius = 3.0f;

    /// <summary>
    /// Doorway opening bounds used to test whether a route segment intends to pass through the gate,
    /// matching NavProbe.GateOpeningRadius and NavProbe.GateOpeningHalfHeight.
    /// </summary>
    internal const float PassageHalfWidth = 0.85f;
    internal const float PassageHalfHeight = 2.5f;

    /// <summary>
    /// Horizontal unit normal of the doorway plane (the gate's forward axis, flattened in XZ).
    /// Falls back to the flat direction from the gate to `openedFrom` only when the gate's forward
    /// is vertical.
    /// </summary>
    internal static Vector3 FlatNormal(Vector3 gateForward, Vector3 openedFrom, Vector3 gatePos)
    {
        Vector3 normal = new(gateForward.x, 0f, gateForward.z);
        if (normal.sqrMagnitude > 0.0001f) return normal.normalized;

        Vector3 fallback = new(openedFrom.x - gatePos.x, 0f, openedFrom.z - gatePos.z);
        return fallback.sqrMagnitude > 0.0001f ? fallback.normalized : Vector3.zero;
    }

    /// <summary>
    /// Signed perpendicular distance from the doorway plane in metres.
    /// </summary>
    internal static float SideOfPlane(Vector3 point, Vector3 gatePos, Vector3 flatNormal) =>
        (point.x - gatePos.x) * flatNormal.x + (point.z - gatePos.z) * flatNormal.z;

    /// <summary>
    /// +1 or -1 for the side the agent stood on when opening the gate, or 0 when right on the plane.
    /// Stored as a sign in the gate's own frame so it stays valid if the world moves around the ship.
    /// </summary>
    internal static float SideSign(Vector3 pos, Vector3 gatePos, Vector3 flatNormal)
    {
        if (flatNormal.sqrMagnitude <= 0.0001f) return 0f;

        float side = SideOfPlane(pos, gatePos, flatNormal);
        if (side > 0.01f) return 1f;
        return side < -0.01f ? -1f : 0f;
    }

    /// <summary>
    /// True once `pos` lies at least <see cref="CrossedMargin"/> past the gate plane on the opposite
    /// side from <paramref name="openedSideSign"/>.
    /// </summary>
    internal static bool HasCrossedPlane(Vector3 pos, Vector3 gatePos, Vector3 flatNormal, float openedSideSign)
    {
        if (openedSideSign == 0f || flatNormal.sqrMagnitude <= 0.0001f) return false;

        return SideOfPlane(pos, gatePos, flatNormal) * openedSideSign <= -CrossedMargin;
    }

    /// <summary>
    /// True when the segment `a -> b` crosses the gate plane inside the doorway opening.
    /// </summary>
    internal static bool SegmentCrossesOpening(Vector3 a, Vector3 b, Vector3 gatePos, Vector3 flatNormal)
    {
        if (flatNormal.sqrMagnitude <= 0.0001f) return false;

        float sideA = SideOfPlane(a, gatePos, flatNormal);
        float sideB = SideOfPlane(b, gatePos, flatNormal);
        if (sideA * sideB > 0f) return false;

        float denom = sideA - sideB;
        if (Math.Abs(denom) < 0.0001f) return false;

        float t = sideA / denom;
        Vector3 offset = a + (b - a) * t - gatePos;
        if (Math.Abs(offset.y) > PassageHalfHeight) return false;

        offset.y = 0f;
        return offset.sqrMagnitude <= PassageHalfWidth * PassageHalfWidth;
    }

    /// <summary>
    /// Whether the close should wait because the agent is still trying to walk through this gate.
    /// False once the agent has crossed, left the door, stopped walking, moved away from the doorway,
    /// or turned toward a target that no longer goes through it.
    /// </summary>
    internal static bool ShouldHoldOpenForApproach(
        bool crossed,
        bool left,
        bool waitingToOpen,
        Vector3 agentPos,
        Vector3 gatePos,
        Vector3 flatNormal,
        bool hasMoveTarget,
        Vector3 moveTarget,
        bool planCrossesGate)
    {
        if (left || crossed) return false;
        if (waitingToOpen) return true;
        if (!hasMoveTarget) return false;

        Vector3 delta = agentPos - gatePos;
        if (Math.Abs(delta.y) > PassageHalfHeight) return false;

        float flatDistSq = delta.x * delta.x + delta.z * delta.z;
        if (flatDistSq > ApproachHoldRadius * ApproachHoldRadius) return false;

        return planCrossesGate || SegmentCrossesOpening(agentPos, moveTarget, gatePos, flatNormal);
    }
}
