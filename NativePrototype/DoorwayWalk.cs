using System;
using NPC.Core.Agents;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPC.Core.NativePrototype;

/// <summary>Runs one collision-checked walk through a nearby, fully open doorway.</summary>
public sealed class DoorwayWalk : IDisposable
{
    public const string BodyName = "NPC.Core Native Doorway Body";
    private const float StandOff = 1.15f;
    private const float Speed = 1.2f;
    private const float Timeout = 5f;
    private const int IgnoreRaycastLayer = 2;

    private readonly Gate _gate;
    private readonly CharacterController _body;
    private readonly Vector3 _localGoal;
    private readonly float _startSide;
    private float _elapsed;

    private DoorwayWalk(Gate gate, CharacterController body, Vector3 goal, float startSide)
    {
        _gate = gate;
        _body = body;
        _localGoal = gate.transform.InverseTransformPoint(goal);
        _startSide = startSide;
    }

    public static DoorwayWalk? TryStart(Gate gate, Vector3 origin, out string reason)
    {
        if (gate == null || !gate.gameObject.activeInHierarchy || !gate.FullyOpened)
        {
            reason = "Wait for the gate to open fully.";
            return null;
        }

        Vector3 center = gate.transform.position;
        Vector3 normal = DoorCloseState.FlatNormal(gate.transform.forward, origin, center);
        float side = DoorCloseState.SideSign(origin, center, normal);
        if (side == 0f)
        {
            reason = "Stand clear of the doorway plane.";
            return null;
        }

        Vector3 offset = normal * (StandOff * side);
        if (!TryFloor(center + offset, out Vector3 start) ||
            !TryFloor(center - offset, out Vector3 goal) || Math.Abs(start.y - goal.y) > 0.25f)
        {
            reason = "Both sides need a level, walkable floor.";
            return null;
        }

        GameObject actor = new(BodyName);
        try
        {
            actor.transform.SetParent(gate.transform.parent, false);
            CharacterController body = actor.AddComponent<CharacterController>();
            actor.transform.position = start + Vector3.up * (body.height * 0.5f + 0.05f) - body.center;
            reason = "";
            return new DoorwayWalk(gate, body, goal, side);
        }
        catch
        {
            Object.Destroy(actor);
            throw;
        }
    }

    /// <summary>Returns the terminal outcome, or null while the walk is in progress.</summary>
    public string? Step(float deltaTime)
    {
        if (_body == null || _gate == null || !_gate.FullyOpened) return "Stopped: doorway no longer open.";
        _elapsed += deltaTime;
        if (_elapsed >= Timeout) return $"Stopped: {_gate.name} crossing timed out at {_body.transform.position}.";

        Vector3 position = _body.transform.position;
        Vector3 goal = _gate.transform.TransformPoint(_localGoal);
        Vector3 delta = goal - position;
        delta.y = 0f;

        float distance = Speed * Math.Min(deltaTime, 0.05f);
        Vector3 shift = delta.sqrMagnitude > distance * distance ? delta.normalized * distance : delta;
        _body.Move(shift + Vector3.down * distance);

        Vector3 gatePosition = _gate.transform.position;
        Vector3 normal = DoorCloseState.FlatNormal(_gate.transform.forward, position, gatePosition);
        Vector3 after = _body.transform.position;
        float crossedDistance = DoorCloseState.SideOfPlane(after, gatePosition, normal);
        Vector3 remaining = goal - after;
        remaining.y = 0f;
        if (remaining.sqrMagnitude > 0.04f ||
            !DoorCloseState.HasCrossedPlane(after, gatePosition, normal, _startSide))
        {
            return null;
        }

        return $"Crossed {_gate.name}: start side {_startSide:F0}, final distance {crossedDistance:F2} m.";
    }

    private static bool TryFloor(Vector3 point, out Vector3 floor)
    {
        int mask = ~(1 << IgnoreRaycastLayer);
        int playerLayer = LayerMask.NameToLayer("Player");
        if (playerLayer >= 0) mask &= ~(1 << playerLayer);
        bool hit = Physics.Raycast(point + Vector3.up * 1.5f, Vector3.down, out RaycastHit surface,
            3.5f, mask, QueryTriggerInteraction.Ignore);
        floor = surface.point;
        return hit && surface.normal.y > 0.8f;
    }

    public void Dispose()
    {
        if (_body != null) Object.Destroy(_body.gameObject);
    }
}
