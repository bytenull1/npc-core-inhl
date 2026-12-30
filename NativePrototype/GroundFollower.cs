using System;
using NPC.Core.Agents;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPC.Core.NativePrototype;

/// <summary>Moves one controller on level floors and approaches ordinary gates.</summary>
public sealed class GroundFollower(CharacterController body, Action<string> log)
{
    private const float Speed = 1.8f;
    private const float FollowDistance = 1.35f;
    private const float StandOff = 1.15f;
    private const float GateLookAhead = 0.65f;

    private static readonly RaycastHit[] FloorHits = new RaycastHit[64];

    private Gate[] _gates = [];
    private float _scanAt;
    private Gate? _crossing;
    private Vector3 _gateNormal;
    private float _startSide;
    private float _deadline;
    private float _reportAt;
    private bool _requestedOpen;

    public static bool TryFloor(Vector3 position, out Vector3 floor)
    {
        int mask = ~(1 << 2);
        int playerLayer = LayerMask.NameToLayer("Player");
        if (playerLayer >= 0) mask &= ~(1 << playerLayer);

        const float castHeight = 1.2f;
        int count = Physics.RaycastNonAlloc(position + Vector3.up * castHeight, Vector3.down, FloorHits,
            castHeight + 1.4f, mask, QueryTriggerInteraction.Ignore);
        floor = default;
        float closest = float.PositiveInfinity;
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = FloorHits[i];
            if (hit.normal.y <= 0.8f || hit.distance >= closest || hit.collider is CharacterController)
                continue;
            closest = hit.distance;
            floor = hit.point;
        }
        return count < FloorHits.Length && closest < float.PositiveInfinity;
    }

    public bool Step(Vector3 target, float deltaTime)
    {
        if (deltaTime <= 0f || body == null) return false;
        Vector3 position = body.transform.position;
        Vector3 toward = Flat(target - position);

        if (Time.time >= _scanAt)
        {
            _scanAt = Time.time + 1f;
            _gates = Object.FindObjectsByType<Gate>();
        }

        if (_crossing != null && Time.time >= _deadline)
        {
            Report($"Stopped at {_crossing.name}: doorway timed out.");
            _crossing = null;
        }

        if (_crossing == null)
        {
            _crossing = FindGate(position, target, toward);
            if (_crossing != null)
            {
                Vector3 center = _crossing.transform.position;
                _gateNormal = DoorCloseState.FlatNormal(_crossing.transform.forward, position, center);
                _startSide = DoorCloseState.SideSign(position, center, _gateNormal);
                _deadline = Time.time + 7f;
                _requestedOpen = false;
            }
        }

        if (_crossing != null)
        {
            Vector3 center = _crossing.transform.position;
            float targetSide = DoorCloseState.SideOfPlane(target, center, _gateNormal) * _startSide;
            float bodySide = DoorCloseState.SideOfPlane(position, center, _gateNormal) * _startSide;
            if (targetSide > GateLookAhead && bodySide > 0f)
            {
                log($"Buddy abandoned {_crossing.name}: the target returned to the approach side.");
                _crossing = null;
            }
        }

        if (_crossing != null)
        {
            Gate gate = _crossing;
            Vector3 center = gate.transform.position;
            Vector3 normal = _gateNormal;
            Vector3 near = center + normal * (_startSide * StandOff);
            Vector3 far = center - normal * (_startSide * StandOff);

            bool nearFound = TryFloor(near, out Vector3 nearFloor);
            bool farFound = TryFloor(far, out Vector3 farFloor);
            if (!nearFound || !farFound || Math.Abs(nearFloor.y - farFloor.y) > 0.25f)
            {
                Report($"Waiting at {gate.name}: floor on near side {nearFound} at {nearFloor.y:F2}, far side {farFound} at {farFloor.y:F2}.");
                return false;
            }

            if (!gate.FullyOpened)
            {
                if (Flat(near - position).sqrMagnitude > 0.12f)
                    return Move(near - position, deltaTime);
                if (!_requestedOpen && !gate.Opened)
                {
                    if (!gate.Enabled || !gate.Powered || gate.Locked)
                    {
                        Report($"Waiting at {gate.name}: gate cannot be opened.");
                        return false;
                    }
                    gate.Open();
                    _requestedOpen = true;
                    log($"Buddy opened {gate.name}.");
                }
                return false;
            }

            // While the player waits at the threshold, keep their side of the opening clear.
            float targetSide = DoorCloseState.SideOfPlane(target, center, normal) * _startSide;
            if (targetSide > -0.25f &&
                !DoorCloseState.HasCrossedPlane(position, center, normal, _startSide)) return false;
            if (DoorCloseState.HasCrossedPlane(position, center, normal, _startSide) &&
                Flat(far - position).sqrMagnitude < 0.09f)
            {
                log($"Buddy crossed {gate.name}.");
                _crossing = null;
            }
            else
            {
                return Move(far - position, deltaTime);
            }
        }

        if (toward.sqrMagnitude <= FollowDistance * FollowDistance) return false;
        if (!TryFloor(position, out Vector3 here) || !TryFloor(target, out Vector3 there) ||
            Math.Abs(here.y - there.y) > 0.3f)
        {
            Report("Buddy is waiting for a target on the same walkable floor.");
            return false;
        }

        return Move(toward, deltaTime);
    }

    private Gate? FindGate(Vector3 position, Vector3 target, Vector3 toward)
    {
        Gate? nearest = null;
        float best = 16f;
        foreach (Gate gate in _gates)
        {
            if (gate == null || !gate.gameObject.activeInHierarchy) continue;
            Vector3 center = gate.transform.position;
            float distance = Flat(center - position).sqrMagnitude;
            if (distance >= best || Math.Abs(center.y - position.y) > 1.5f) continue;
            Vector3 normal = DoorCloseState.FlatNormal(gate.transform.forward, position, center);
            if (DoorCloseState.SideSign(position, center, normal) == 0f) continue;

            if (!DoorCloseState.SegmentCrossesOpening(position, target + toward.normalized * GateLookAhead,
                    center, normal)) continue;

            best = distance;
            nearest = gate;
        }
        return nearest;
    }

    private bool Move(Vector3 toward, float deltaTime)
    {
        Vector3 shift = Flat(toward);
        float stride = Speed * Math.Min(deltaTime, 0.05f);
        if (shift.sqrMagnitude > stride * stride) shift = shift.normalized * stride;
        if (shift.sqrMagnitude < 0.000001f) return false;

        Transform transform = body.transform;
        Vector3 previous = transform.position;
        if (!TryFloor(previous + shift, out _))
        {
            Report("Buddy stopped at the edge of the floor.");
            return false;
        }

        transform.rotation = Quaternion.LookRotation(shift, Vector3.up);
        body.Move(shift + Vector3.down * stride);
        bool moved = Flat(transform.position - previous).sqrMagnitude > 0.000001f;
        if (!moved) Report("Buddy's path is blocked.");
        return moved;
    }

    private void Report(string message)
    {
        if (Time.time < _reportAt) return;
        _reportAt = Time.time + 5f;
        log(message);
    }

    private static Vector3 Flat(Vector3 vector) => new(vector.x, 0f, vector.z);
}
