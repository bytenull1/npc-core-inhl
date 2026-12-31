using System;
using System.Collections.Generic;
using UnityEngine;

namespace NPC.Core.NativePrototype;

/// <summary>Samples currently loaded, level floor into a bounded graph for short detours and wandering.</summary>
internal static class LevelWalkGraph
{
    private const float StepSize = 0.625f;
    private const float MaximumRise = 0.16f;
    private const float WanderRange = 4f;
    private const int MaximumNodes = 384;
    private const float StairStep = StepSize * 0.5f;
    private static readonly Vector2Int[] Directions =
        [new(1, 0), new(-1, 0), new(0, 1), new(0, -1)];
    private static readonly float[] StairSearchOffsets = [0f, 0.5f, -0.5f];

    private readonly record struct Node(Vector2Int Cell, Vector3 Floor, int Previous);

    internal static Vector3[] FindStairs(CharacterController body, Vector3 target,
        Func<Vector3, Vector3, bool> allowsSegment)
    {
        Vector3 feet = body.transform.position + Vector3.up * (body.center.y - body.height * 0.5f);
        if (!GroundFollower.TryFloor(feet, out Vector3 origin, out _, stairs: true)) return [];

        float radius = Mathf.Max(0.05f, body.radius - 0.025f);
        float height = Mathf.Max(body.height, radius * 2f);
        Vector3[] path = FindStairPath(origin, target, radius, height, allowsSegment);
        if (path.Length > 0) return path;

        // A capsule-safe stair lip can fall between samples on the origin-aligned grid.
        Vector3 toward = target - origin;
        Vector3 primary = Math.Abs(toward.x) > Math.Abs(toward.z) ? Vector3.right : Vector3.forward;
        if (Vector3.Dot(toward, primary) < 0f) primary = -primary;
        if (TryShiftedPath(primary, out path) || TryShiftedPath(-primary, out path)) return path;
        return [];

        bool TryShiftedPath(Vector3 direction, out Vector3[] shiftedPath)
        {
            shiftedPath = [];
            Vector3 shift = origin + direction * (StairStep * 0.5f);
            if (!GroundFollower.TryFloor(shift, out Vector3 shifted, out _, stairs: true) ||
                !allowsSegment(origin, shifted) || !CanWalkStair(origin, shifted, radius, height)) return false;
            Vector3[] remainder = FindStairPath(shifted, target, radius, height, allowsSegment);
            if (remainder.Length == 0) return false;
            shiftedPath = [shifted, .. remainder];
            return true;
        }
    }

    private static Vector3[] FindStairPath(Vector3 origin, Vector3 target, float radius, float height,
        Func<Vector3, Vector3, bool> allowsSegment)
    {
        const float range = 12f;
        const int maximumNodes = 1536;
        if ((origin - target).sqrMagnitude > range * range) return [];

        var nodes = new List<Node> { new(Vector2Int.zero, origin, -1) };
        var frontier = new List<int> { 0 };
        var discovered = new HashSet<(Vector2Int Cell, int Height)> { (Vector2Int.zero, HeightBand(origin)) };
        while (frontier.Count > 0)
        {
            int best = 0;
            for (int i = 1; i < frontier.Count; i++)
            {
                if ((nodes[frontier[i]].Floor - target).sqrMagnitude <
                    (nodes[frontier[best]].Floor - target).sqrMagnitude) best = i;
            }
            int index = frontier[best];
            frontier.RemoveAt(best);
            Node node = nodes[index];
            if ((node.Floor - target).sqrMagnitude <= StairStep * StairStep && allowsSegment(node.Floor, target) &&
                CanWalkStair(node.Floor, target, radius, height)) return Trace(nodes, index, target);

            foreach (Vector2Int direction in Directions)
            {
                if (nodes.Count >= maximumNodes) break;
                Vector2Int cell = node.Cell + direction;
                Vector3 point = new(origin.x + cell.x * StairStep, node.Floor.y, origin.z + cell.y * StairStep);
                if ((point - origin).sqrMagnitude > range * range) continue;
                foreach (float offset in StairSearchOffsets)
                {
                    if (nodes.Count >= maximumNodes) break;
                    if (!GroundFollower.TryFloor(point + Vector3.up * offset, out Vector3 floor, out _, stairs: true) ||
                        Math.Abs(floor.y - node.Floor.y) > StairStep + GroundFollower.StairLip) continue;
                    var key = (cell, HeightBand(floor));
                    if (discovered.Contains(key) || !allowsSegment(node.Floor, floor) ||
                        !CanWalkStair(node.Floor, floor, radius, height)) continue;
                    discovered.Add(key);
                    frontier.Add(nodes.Count);
                    nodes.Add(new Node(cell, floor, index));
                }
            }
        }
        return [];
    }

    private static int HeightBand(Vector3 floor) => Mathf.RoundToInt(floor.y * 10f);

    private static bool CanWalkStair(Vector3 from, Vector3 to, float radius, float height)
    {
        Vector3 horizontal = Vector3.ProjectOnPlane(to - from, Vector3.up);
        float length = horizontal.magnitude;
        int samples = Mathf.Max(1, Mathf.CeilToInt(length / 0.08f));
        float maxRise = length / samples + 0.02f;
        int mask = GroundFollower.WalkMask;
        Vector3 lower = Vector3.up * (radius + 0.075f);
        Vector3 upper = Vector3.up * (height - radius + 0.075f);
        Vector3 previous = from;
        Vector3 rim = length > 0.001f ? horizontal / length * radius : Vector3.zero;
        Vector3 priorClearance = StairClearance(previous, rim, radius);
        for (int i = 1; i <= samples; i++)
        {
            Vector3 expected = Vector3.Lerp(from, to, (float)i / samples);
            if (!GroundFollower.TryFloor(expected, out Vector3 floor, out Collider? support, stairs: true) ||
                Math.Abs(floor.y - expected.y) > GroundFollower.StairLip) return false;
            float rise = Math.Abs(floor.y - previous.y);
            if (rise > GroundFollower.StairLip || (rise > 0.04f &&
                (support == null || !GroundFollower.IsStair(support)) &&
                (!GroundFollower.TryFloor(previous, out _, out Collider? prior, stairs: true) ||
                 prior == null || !GroundFollower.IsStair(prior)))) return false;
            Vector3 clearance = StairClearance(floor, rim, radius);
            Vector3 measuredClearance = clearance;
            if (Physics.CheckCapsule(clearance + lower, clearance + upper, radius, mask, QueryTriggerInteraction.Ignore))
                return false;
            if (Math.Abs(clearance.y - priorClearance.y) > maxRise)
            {
                float top = Mathf.Max(priorClearance.y, clearance.y);
                priorClearance.y = top;
                Vector3 atTop = new(clearance.x, top, clearance.z);
                if (Physics.CheckCapsule(atTop + lower, atTop + upper, radius, mask, QueryTriggerInteraction.Ignore))
                    return false;
                clearance.y = top;
            }
            Vector3 delta = clearance - priorClearance;
            if (delta.sqrMagnitude > 0.000001f && Physics.CapsuleCastNonAlloc(priorClearance + lower, priorClearance + upper,
                    radius, delta.normalized, Hits, delta.magnitude, mask, QueryTriggerInteraction.Ignore) != 0)
                return false;
            previous = floor;
            priorClearance = measuredClearance;
        }
        return true;
    }

    private static Vector3 StairClearance(Vector3 floor, Vector3 rim, float radius)
    {
        floor.y = Mathf.Max(GroundFollower.StairSupport(floor + rim, floor.y, radius),
            GroundFollower.StairSupport(floor - rim, floor.y, radius));
        return floor;
    }

    internal static Vector3[] Find(CharacterController body, Vector3? destination,
        Func<Vector3, Vector3, bool> allowsSegment, bool fine = false)
    {
        Vector3 feet = body.transform.position + body.center - Vector3.up * (body.height * 0.5f);
        if (!GroundFollower.TryFloor(feet, out Vector3 origin)) return [];
        float step = fine ? StepSize * 0.5f : StepSize;
        float range = fine || !destination.HasValue ? WanderRange : 32f;
        Vector3 target = default;
        if (destination is { } goal && (!GroundFollower.TryFloor(goal, out target) ||
            Mathf.Abs(target.y - origin.y) > MaximumRise ||
            (target - origin).sqrMagnitude > range * range)) return [];

        float radius = Mathf.Max(0.05f, body.radius - 0.025f);
        float height = Mathf.Max(body.height, radius * 2f);
        int mask = GroundFollower.WalkMask;
        var nodes = new List<Node>(MaximumNodes) { new(Vector2Int.zero, origin, -1) };
        var discovered = new HashSet<Vector2Int> { Vector2Int.zero };
        var destinations = new List<int>();
        for (int index = 0; index < nodes.Count; index++)
        {
            Node node = nodes[index];
            float distance = (node.Floor - origin).sqrMagnitude;
            if (destination.HasValue)
            {
                if ((target - node.Floor).sqrMagnitude <= step * step &&
                    allowsSegment(node.Floor, target) && CanWalk(node.Floor, target, radius, height, mask))
                    return Trace(nodes, index, target);
            }
            else if (distance >= 2.25f)
            {
                destinations.Add(index);
            }

            foreach (Vector2Int direction in Directions)
            {
                if (nodes.Count >= MaximumNodes) break;
                Vector2Int cell = node.Cell + direction;
                Vector3 point = origin + new Vector3(cell.x * step, 0f, cell.y * step);
                if ((point - origin).sqrMagnitude > range * range ||
                    discovered.Contains(cell) || !GroundFollower.TryFloor(point, out Vector3 floor) ||
                    Mathf.Abs(origin.y - floor.y) > MaximumRise || !allowsSegment(node.Floor, floor) ||
                    !CanWalk(node.Floor, floor, radius, height, mask))
                    continue;
                discovered.Add(cell);
                nodes.Add(new Node(cell, floor, index));
            }
        }

        if (destinations.Count == 0) return [];
        int end = destinations[UnityEngine.Random.Range(0, destinations.Count)];
        return Trace(nodes, end, null);
    }

    private static bool CanWalk(Vector3 from, Vector3 to, float radius, float height, int mask)
    {
        if (Mathf.Abs(from.y - to.y) > MaximumRise) return false;
        Vector3 difference = to - from;
        difference.y = 0f;
        float length = difference.magnitude;
        if (length <= 0.01f) return true;
        float heightAboveFloor = Mathf.Max(from.y, to.y) + 0.04f;
        Vector3 start = new(from.x, heightAboveFloor, from.z);
        Vector3 end = new(to.x, heightAboveFloor, to.z);
        Vector3 middle = (start + end) * 0.5f;
        if (!GroundFollower.TryFloor(middle, out Vector3 floor) || Mathf.Abs(floor.y - from.y) > MaximumRise)
            return false;
        Vector3 lowerOffset = Vector3.up * radius;
        Vector3 upperOffset = Vector3.up * (height - radius);
        return !Physics.CheckCapsule(end + lowerOffset, end + upperOffset, radius, mask, QueryTriggerInteraction.Ignore) &&
            Physics.CapsuleCastNonAlloc(start + lowerOffset, start + upperOffset, radius,
                difference / length, Hits, length, mask, QueryTriggerInteraction.Ignore) == 0;
    }

    private static readonly RaycastHit[] Hits = new RaycastHit[1];

    private static Vector3[] Trace(List<Node> nodes, int index, Vector3? finish)
    {
        var path = new List<Vector3>();
        if (finish.HasValue) path.Add(finish.Value);
        while (nodes[index].Previous >= 0)
        {
            path.Add(nodes[index].Floor);
            index = nodes[index].Previous;
        }
        path.Reverse();
        return path.ToArray();
    }
}
