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
    private static readonly Vector2Int[] Directions =
        [new(1, 0), new(-1, 0), new(0, 1), new(0, -1)];

    private readonly record struct Node(Vector2Int Cell, Vector3 Floor, int Previous);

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
