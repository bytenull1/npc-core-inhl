using System;
using NPC.Core.Agents;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPC.Core.NativePrototype;

/// <summary>Moves one controller along the campaign's loaded floors and doorways.</summary>
public sealed class GroundFollower
{
    private const float FollowDistance = 1.35f;
    private const float StandOff = 1.15f;
    private const float GateLookAhead = 0.65f;
    // Stock BlockStairs have a 0.25 m lip plus a sloped surface.
    internal const float StairLip = 0.34f;

    private static readonly RaycastHit[] FloorHits = new RaycastHit[64];
    private readonly CharacterController body;
    private readonly Action<string> log;
    private readonly NativeNpcRuntime? runtime;
    private readonly float speed;
    private readonly bool allowsOutside;
    private Transform? routeAnchor;
    private float locateAt;
    private bool outside;
    private Airlock? parkedIn;
    private CustomRoom? suspendedRoom;
    private Vector3 parkedPosition;
    private Vector3[] route = [];
    private int waypoint;
    private bool stairRoute;
    private Vector3 plannedTarget;
    private float planAt;

    private Gate[] _gates = [];
    private float _scanAt;
    private Gate? _crossing;
    private Vector3 _gateNormal;
    private float _startSide;
    private float _deadline;
    private float _reportAt;
    private bool _requestedOpen;

    public GroundFollower(CharacterController body, Action<string> log) : this(body, log, null, 1.8f, false) { }

    internal GroundFollower(CharacterController body, Action<string> log, NativeNpcRuntime? runtime, float speed,
        bool allowsOutside)
    {
        this.body = body;
        this.log = log;
        this.runtime = runtime;
        this.speed = speed;
        this.allowsOutside = allowsOutside;
    }

    private CampaignNavigation? Navigation => runtime?.Navigation;
    public bool IsOutside => outside;
    public bool IsParked => parkedIn != null;
    internal Room? OccupiedRoom { get; private set; }

    internal static int WalkMask
    {
        get
        {
            int mask = ~(1 << 2);
            int playerLayer = LayerMask.NameToLayer("Player");
            return playerLayer < 0 ? mask : mask & ~(1 << playerLayer);
        }
    }

    public static bool TryFloor(Vector3 position, out Vector3 floor) => TryFloor(position, out floor, out _);

    internal static bool TryFloor(Vector3 position, out Vector3 floor, out Collider? collider)
        => TryFloor(position, out floor, out collider, stairs: false);

    internal static bool TryFloor(Vector3 position, out Vector3 floor, out Collider? collider, bool stairs)
    {
        const float castHeight = 1.2f;
        int count = Physics.RaycastNonAlloc(position + Vector3.up * castHeight, Vector3.down, FloorHits,
            castHeight + 1.4f, WalkMask, QueryTriggerInteraction.Ignore);
        floor = default;
        collider = null;
        float closest = float.PositiveInfinity;
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = FloorHits[i];
            float distance = Math.Abs(hit.point.y - position.y);
            if (distance >= closest || hit.collider is CharacterController ||
                (hit.normal.y <= 0.8f && !(stairs && hit.normal.y >= 0.70f && IsStair(hit.collider))))
                continue;
            closest = distance;
            floor = hit.point;
            collider = hit.collider;
        }
        return count < FloorHits.Length && closest < float.PositiveInfinity;
    }

    internal static bool IsStair(Collider surface) => surface.name.StartsWith("BlockStairs", StringComparison.Ordinal);

    private Vector3 Feet => body.transform.position + Vector3.up * (body.center.y - body.height * 0.5f);
    private float StairRim => body.radius + 0.06f;

    public bool Step(Vector3 target, float deltaTime)
    {
        if (deltaTime <= 0f || !CanMove()) return false;
        if (Navigation is { } graph)
        {
            Vector3 position = body.transform.position;
            if (TryFloor(target, out _, out Collider? floor) && floor != null && body.transform.parent != null &&
                graph.TryDockPassage(body.transform.parent, graph.AnchorFor(floor), out Gate[] passage))
            {
                if (passage.Length == 0)
                {
                    Report("Waiting for the docking passage to open.");
                    return false;
                }
                if (_crossing != null) return StepTo(target, deltaTime, _crossing);
                for (int i = 0; i < passage.Length; i++)
                {
                    Gate gate = passage[i];
                    Vector3 center = gate.transform.position;
                    Vector3 next = i + 1 < passage.Length ? passage[i + 1].transform.position : target;
                    Vector3 normal = DoorCloseState.FlatNormal(gate.transform.forward, position, center);
                    if (DoorCloseState.SideOfPlane(position, center, normal) *
                        DoorCloseState.SideOfPlane(next, center, normal) >= 0) continue;
                    return StepTo(next, deltaTime, gate);
                }
            }
            Room? destination = graph.RoomAt(target);
            Gate? portal = graph.NextDoor(OccupiedRoom, destination);
            if (portal != null)
            {
                Vector3 center = portal.transform.position;
                Vector3 normal = DoorCloseState.FlatNormal(portal.transform.forward, position, center);
                float side = portal == _crossing ? _startSide : DoorCloseState.SideSign(position, center, normal);
                if (side != 0f)
                {
                    if (_crossing == null) log($"{body.name} routed through {portal.name} to reach {destination?.name}.");
                    return StepTo(center - normal * (side * StandOff), deltaTime, portal);
                }
            }
        }
        return StepTo(target, deltaTime);
    }

    public bool Wander(float deltaTime)
    {
        if (deltaTime <= 0f || !CanMove()) return false;
        if (route.Length == 0 && Time.time >= planAt)
        {
            planAt = Time.time + 1f;
            SetRoute(LevelWalkGraph.Find(body, null, AllowsSegment), null);
        }
        return route.Length > 0 && FollowRoute(deltaTime);
    }

    public void ClearRoute()
    {
        ClearWaypoints();
        _crossing = null;
    }

    private void ClearWaypoints()
    {
        route = [];
        waypoint = 0;
        routeAnchor = null;
        stairRoute = false;
    }

    private bool CanMove() => body != null && body.enabled && body.gameObject.activeInHierarchy &&
        parkedIn == null && (runtime == null || runtime.Owns(body));

    internal void UpdateLocation()
    {
        if (body == null || Time.unscaledTime < locateAt) return;
        locateAt = Time.unscaledTime + 0.25f;
        if (suspendedRoom != null)
        {
            if (!suspendedRoom.gameObject.activeInHierarchy || !suspendedRoom.ContentEnabled) return;
            body.gameObject.SetActive(true);
            suspendedRoom = null;
        }
        if (!body.gameObject.activeInHierarchy) { OccupiedRoom = null; return; }
        CampaignNavigation? graph = Navigation;
        if (graph == null) return;
        Vector3 position = body.transform.position;
        OccupiedRoom = outside || parkedIn != null ? null : graph.RoomAt(position);
        if (OccupiedRoom is CustomRoom shipRoom && shipRoom != null && !shipRoom.ContentEnabled)
        {
            suspendedRoom = shipRoom;
            OccupiedRoom = null;
            ClearWaypoints();
            body.gameObject.SetActive(false);
            return;
        }
        if (parkedIn != null || !TryFloor(Feet, out _, out Collider? floor, stairs: true) || floor == null) return;
        Transform anchor = graph.AnchorFor(floor);
        if (body.transform.parent != anchor)
        {
            body.transform.SetParent(anchor, true);
            ClearRoute();
        }
    }

    internal void Cycled(Airlock airlock, bool toSpace)
    {
        if (body == null || !body.gameObject.activeInHierarchy ||
            !CampaignNavigation.InChamber(airlock, body.transform.position)) return;
        ClearRoute();
        if (toSpace && (!allowsOutside || airlock.ExitGravity <= 0f))
        {
            parkedPosition = airlock.transform.InverseTransformPoint(body.transform.position);
            body.transform.SetParent(airlock.transform, true);
            body.enabled = false;
            parkedIn = airlock;
            log($"{body.name} is waiting in {airlock.name}.");
            return;
        }

        if (parkedIn == airlock)
        {
            body.transform.position = airlock.transform.TransformPoint(parkedPosition);
            body.enabled = true;
            parkedIn = null;
        }
        outside = toSpace;
        log($"{body.name} cycled {(toSpace ? "outside" : "inside")} through {airlock.name}.");
    }

    private bool AllowsSegment(Vector3 from, Vector3 to) =>
        Navigation?.AllowsSegment(from, to, allowsOutside && outside) ?? true;

    private Vector3 RouteWorld(Vector3 point) => routeAnchor != null ? routeAnchor.TransformPoint(point) : point;

    private void SetRoute(Vector3[] path, Vector3? target)
    {
        route = path;
        routeAnchor = body.transform.parent;
        if (routeAnchor != null)
        {
            for (int i = 0; i < route.Length; i++) route[i] = routeAnchor.InverseTransformPoint(route[i]);
        }
        if (target.HasValue)
            plannedTarget = routeAnchor != null ? routeAnchor.InverseTransformPoint(target.Value) : target.Value;
    }

    private bool FollowRoute(float deltaTime)
    {
        Vector3 remaining = RouteWorld(route[waypoint]) - Feet;
        if (Flat(remaining).sqrMagnitude <= 0.0144f && (!stairRoute || ReachedStairSupport(remaining.y))) waypoint++;
        if (waypoint == route.Length)
        {
            ClearWaypoints();
            return false;
        }
        bool moved = Move(RouteWorld(route[waypoint]) - body.transform.position, deltaTime, stairRoute);
        if (!moved) ClearWaypoints();
        return moved;
    }

    private bool ReachedStairSupport(float remainingHeight)
    {
        if (Math.Abs(remainingHeight) <= 0.19f) return true;
        // At a downhill lip the capsule rim can remain on the ramp after its center clears it.
        return remainingHeight < 0f && remainingHeight >= -(StairLip + StairRim) &&
            TryFloor(Feet, out Vector3 support, out _, stairs: true) &&
            Math.Abs(Feet.y + remainingHeight - support.y) <= 0.10f;
    }

    private bool StepTo(Vector3 target, float deltaTime, Gate? portal = null)
    {
        Vector3 position = body.transform.position;
        Vector3 toward = Flat(target - position);

        if (runtime != null)
        {
            _gates = runtime.ActiveGates();
        }
        else if (Time.time >= _scanAt)
        {
            _scanAt = Time.time + 1f;
            _gates = Object.FindObjectsByType<Gate>();
        }

        if (_crossing != null && Time.time >= _deadline)
        {
            Report($"Stopped at {_crossing.name}: doorway timed out.");
            ClearRoute();
        }

        if (_crossing == null)
        {
            _crossing = portal != null ? portal : FindGate(position, target, toward);
            if (_crossing != null)
            {
                ClearWaypoints();
                Vector3 center = _crossing.transform.position;
                _gateNormal = DoorCloseState.FlatNormal(_crossing.transform.forward, position, center);
                _startSide = DoorCloseState.SideSign(position, center, _gateNormal);
                _deadline = Time.time + (portal != null ? 18f : 7f);
                _requestedOpen = false;
            }
        }

        if (_crossing != null)
        {
            Vector3 center = _crossing.transform.position;
            float targetSide = DoorCloseState.SideOfPlane(target, center, _gateNormal) * _startSide;
            float bodySide = DoorCloseState.SideOfPlane(position, center, _gateNormal) * _startSide;
            if (portal == null && targetSide > GateLookAhead && bodySide > 0f)
            {
                log($"Buddy abandoned {_crossing.name}: the target returned to the approach side.");
                ClearRoute();
            }
        }

        if (_crossing != null)
        {
            Gate gate = _crossing;
            Vector3 center = gate.transform.position;
            Vector3 normal = DoorCloseState.FlatNormal(gate.transform.forward, position, center);
            if (normal.sqrMagnitude < 0.5f) normal = _gateNormal;
            Vector3 near = center + normal * (_startSide * StandOff);
            Vector3 far = center - normal * (_startSide * StandOff);

            bool nearFound = TryFloor(near, out Vector3 nearFloor);
            if (!nearFound)
            {
                Report($"Waiting at {gate.name}: no floor on the approach side.");
                return false;
            }

            if (!gate.FullyOpened)
            {
                if (Flat(near - position).sqrMagnitude > 0.12f)
                    return MoveToward(nearFloor, deltaTime);
                if (!_requestedOpen && !gate.Opened)
                {
                    if (Navigation?.CanOpen(gate) == false || !gate.Enabled || !gate.Powered || gate.Locked)
                    {
                        Report($"Waiting at {gate.name}: gate cannot be opened ({Navigation?.BlockReason(gate)}).");
                        return false;
                    }
                    Navigation?.OpenRooms(gate);
                    gate.Open();
                    _requestedOpen = true;
                    log($"Buddy opened {gate.name}.");
                }
                return false;
            }

            if (!TryFloor(far, out Vector3 farFloor) || Math.Abs(nearFloor.y - farFloor.y) > 0.25f)
            {
                Report($"Waiting at {gate.name}: no level exit floor.");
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
                ClearRoute();
            }
            else
            {
                return MoveToward(farFloor, deltaTime);
            }
        }

        if (!TryFloor(target, out Vector3 there, out _, stairs: true) ||
            !TryFloor(Feet, out Vector3 here, out Collider? support, stairs: true))
        {
            Report($"{body.name} found no floor from {Feet:F3} toward {target:F3}.");
            return false;
        }
        bool onTargetDeck = Math.Abs(here.y - there.y) <= 0.3f && (support == null || !IsStair(support));
        bool settling = stairRoute && Mathf.Abs(Feet.y - here.y) > 0.08f;
        if (onTargetDeck && !settling && toward.sqrMagnitude <= FollowDistance * FollowDistance) return false;
        return MoveToward(there, deltaTime);
    }

    private bool MoveToward(Vector3 target, float deltaTime)
    {
        Vector3 position = body.transform.position;
        if (route.Length > 0)
        {
            if ((target - RouteWorld(plannedTarget)).sqrMagnitude <= 0.64f)
                return FollowRoute(deltaTime);
            ClearWaypoints();
        }
        bool stairs = Math.Abs(target.y - Feet.y) > 0.3f ||
            (TryFloor(Feet, out _, out Collider? support, stairs: true) && support != null && IsStair(support));
        if (!stairs && Move(target - position, deltaTime)) return true;
        if (Time.time < planAt) return false;
        planAt = Time.time + 1f;
        Vector3[] path = stairs ? LevelWalkGraph.FindStairs(body, target, AllowsSegment) :
            LevelWalkGraph.Find(body, target, AllowsSegment);
        if (!stairs && path.Length == 0 && _crossing != null)
            path = LevelWalkGraph.Find(body, target, AllowsSegment, fine: true);
        SetRoute(path, target);
        stairRoute = stairs;
        if (stairs && path.Length == 0) Report($"{body.name} found no walkable stair route to {target:F3}.");
        return route.Length > 0 && FollowRoute(deltaTime);
    }

    private Gate? FindGate(Vector3 position, Vector3 target, Vector3 toward)
    {
        Gate? nearest = null;
        float best = 16f;
        foreach (Gate gate in _gates)
        {
            if (gate == null || !gate.gameObject.activeInHierarchy || Navigation?.IsOverheadHatch(gate) == true)
                continue;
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

    private bool Move(Vector3 toward, float deltaTime, bool stairs = false)
    {
        Vector3 shift = Flat(toward);
        float stride = speed * Math.Min(deltaTime, 0.05f);
        if (shift.sqrMagnitude > stride * stride) shift = shift.normalized * stride;
        if (shift.sqrMagnitude < 0.000001f) return false;

        Transform transform = body.transform;
        Vector3 previous = transform.position;
        Vector3 next = previous + shift;
        bool allowed = AllowsSegment(previous, next);
        Vector3 feet = Feet + shift;
        bool found = TryFloor(feet, out Vector3 floor, out Collider? surface, stairs);
        if (found && stairs)
        {
            // Sample beyond the capsule rim, where it first contacts the stock stair lip.
            Vector3 rim = shift.normalized * StairRim;
            floor.y = Mathf.Max(StairSupport(feet + rim, floor.y, rim.magnitude),
                StairSupport(feet - rim, floor.y, rim.magnitude));
        }
        bool onFloor = found && (stairs
            ? floor.y - feet.y <= StairLip && feet.y - floor.y <= StairLip + StairRim
            : Math.Abs(feet.y - floor.y) <= 0.25f);
        if (!allowed || !onFloor)
        {
            if (Time.time >= _reportAt)
            {
                Gate? gate = _crossing;
                string portal = gate != null ? $"{gate.name} at {gate.transform.position}, open={gate.FullyOpened}" : "none";
                Report($"{body.name} stopped from {previous:F3} to {next:F3}; portal={portal}, " +
                    $"segment allowed={allowed}, floor={onFloor} {floor:F3} ({(surface != null ? surface.name : "none")}).");
            }
            return false;
        }

        transform.rotation = Quaternion.LookRotation(shift, Vector3.up);
        float lift = -stride;
        if (stairs) lift = Mathf.Clamp(floor.y + 0.04f - Feet.y, -stride * 2f, StairLip);
        body.Move(shift + Vector3.up * lift);
        bool moved = Flat(transform.position - previous).sqrMagnitude > 0.000001f;
        if (!moved) Report("Buddy's path is blocked.");
        return moved;
    }

    internal static float StairSupport(Vector3 edge, float centerY, float radius)
    {
        Vector3 sample = new(edge.x, centerY + 0.30f, edge.z);
        return TryFloor(sample, out Vector3 floor, out Collider? ramp, stairs: true) &&
            ramp != null && IsStair(ramp) && floor.y - centerY <= StairLip + radius
            ? Mathf.Max(centerY, floor.y) : centerY;
    }

    private void Report(string message)
    {
        if (Time.time < _reportAt) return;
        _reportAt = Time.time + 5f;
        log(message);
    }

    private static Vector3 Flat(Vector3 vector) => new(vector.x, 0f, vector.z);
}
