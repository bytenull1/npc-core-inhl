using System;
using System.Collections.Generic;
using UnityEngine;

namespace NPC.Core.Navigation;

/// <summary>One switchback with an approach tile below and a three-tile exit above.</summary>
internal static class StairLayout
{
    internal const float Tile = 1.25f;
    internal readonly record struct Flight(Guid Id, Vector3 Center, Vector3 Forward);
    internal enum Role { Approach, Foot, Head, Exit }
    internal readonly record struct Point(Guid Module, Role Socket, Vector3 Feet);

    internal enum Kind { Other, Floor, Stairs, Unsupported }

    internal static Kind Classify(string asset)
    {
        int start = asset.LastIndexOf('/') + 1;
        bool original = asset.StartsWith("original:", StringComparison.Ordinal);
        if (original && (asset.IndexOf("BlockFloor%", start, StringComparison.Ordinal) == start ||
            asset.IndexOf("BlockFloor[", start, StringComparison.Ordinal) == start)) return Kind.Floor;
        if (original && asset.IndexOf("BlockStairs%", start, StringComparison.Ordinal) == start) return Kind.Stairs;
        if (asset.IndexOf("Fence", start, StringComparison.Ordinal) == start) return Kind.Other;
        return asset.IndexOf("Stair", start, StringComparison.OrdinalIgnoreCase) >= 0 ? Kind.Unsupported : Kind.Other;
    }

    internal static bool IsSurface(string asset) =>
        Classify(asset) == Kind.Floor || asset.StartsWith("stock.floor.", StringComparison.Ordinal) ||
        asset.StartsWith("shipyard.floor.", StringComparison.Ordinal) ||
        asset.StartsWith("stock.hull.dock-", StringComparison.Ordinal) ||
        asset.StartsWith("original:", StringComparison.Ordinal) &&
        (asset.Contains("/BlockFloorSlope", StringComparison.Ordinal) ||
         asset.Contains("/BlockAirlock", StringComparison.Ordinal));

    internal static bool Adjacent(Vector3 a, Vector3 b, bool ramp)
    {
        Vector3 delta = a - b;
        if (Math.Abs(delta.y) > (ramp ? 0.68f : 0.15f)) return false;
        delta.y = 0;
        return delta.sqrMagnitude is >= 0.01f and <= 2.1025f;
    }

    internal static bool AcrossDoor(Vector3 start, Vector3 end, float radius) =>
        Math.Min(Math.Abs(start.z), Math.Abs(end.z)) > radius + 0.125f && start.z * end.z < 0 &&
        Math.Max(Math.Abs(start.x), Math.Abs(end.x)) <= 0.1f && Math.Max(Math.Abs(start.y), Math.Abs(end.y)) <= 0.05f;

    internal static string? Build(List<Flight> flights, List<Point> points)
    {
        points.Clear();
        if (flights.Count == 0) return "No stairs in this placement";
        if (flights.Count != 5) return "Expected one five-rise staircase";

        flights.Sort((a, b) => a.Center.y.CompareTo(b.Center.y));
        Vector3 across = flights[1].Center - flights[0].Center;
        across.y = 0;
        for (int i = 0; i < flights.Count; i++)
        {
            Flight flight = flights[i];
            if (flight.Id == Guid.Empty || flights.FindIndex(f => f.Id == flight.Id) != i)
                return "Missing or duplicate stair ID";
            if (i == 0) continue;

            Flight previous = flights[i - 1];
            Vector3 delta = flight.Center - previous.Center;
            Vector3 expected = i % 2 == 1 ? across : -across;
            expected.y = Tile;
            if (Math.Abs(across.magnitude - Tile) > 0.01f ||
                Math.Abs(Vector3.Dot(across, flight.Forward)) > 0.01f ||
                (delta - expected).magnitude > 0.01f ||
                (flight.Forward + previous.Forward).magnitude > 0.01f)
                return "Non-adjacent decks or misaligned switchback";
        }

        Flight first = flights[0];
        points.Add(new(first.Id, Role.Approach, first.Center - first.Forward * (2 * Tile)));
        foreach (Flight flight in flights)
        {
            points.Add(new(flight.Id, Role.Foot, flight.Center - flight.Forward * Tile));
            points.Add(new(flight.Id, Role.Head, flight.Center + (flight.Forward + Vector3.up) * Tile));
        }
        points.Add(new(flights[^1].Id, Role.Exit, points[^1].Feet + across * 3));
        return null;
    }

    internal static string? Validate(List<Point> points, Func<Point, Point, string?> check)
    {
        for (int i = 1; i < points.Count; i++)
        {
            Point a = points[i - 1], b = points[i];
            string? failure = check(a, b) ?? check(b, a);
            if (failure != null) return $"{a.Socket} to {b.Socket} ({i}): {failure}";
        }
        return null;
    }
}
