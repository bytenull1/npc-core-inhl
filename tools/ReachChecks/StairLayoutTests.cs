using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Xunit;
using static NPC.Core.Navigation.StairLayout;

namespace ReachChecks;

public sealed class StairLayoutTests
{
    private static List<Flight> Flights(Vector3 origin, Vector3 forward, Vector3 side) =>
        Enumerable.Range(0, 5).Select(i => new Flight(Guid.NewGuid(),
            origin + Vector3.up * (i * Tile) + side * ((i % 2) * Tile), i % 2 == 0 ? forward : -forward)).ToList();

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void RotatedMirroredPlacementUsesLocalSockets(int sign)
    {
        Vector3 origin = new(102, 17, 84), forward = new(1, 0, 0), side = new(0, 0, sign);
        var flights = Flights(origin, forward, side);
        flights.Reverse();
        List<Point> points = [];
        Assert.Null(Build(flights, points));
        Assert.Equal(12, points.Count);
        Assert.Equal(origin - forward * 2.5f, points[0].Feet);
        Assert.Equal(origin + forward * Tile + side * 3.75f + Vector3.up * 6.25f, points[^1].Feet);
        Assert.Equal(12, points.Select(point => (point.Module, point.Socket)).Distinct().Count());
        for (int i = 0; i < 5; i++)
        {
            Flight flight = flights[i];
            Assert.Equal(new Point(flight.Id, Role.Foot, flight.Center - flight.Forward * Tile), points[2 * i + 1]);
            Assert.Equal(new Point(flight.Id, Role.Head, flight.Center + flight.Forward * Tile + Vector3.up * Tile),
                points[2 * i + 2]);
        }
        List<(Point, Point)> checkedLinks = [];
        Assert.Null(Validate(points, (a, b) => { checkedLinks.Add((a, b)); return null; }));
        Assert.Equal(22, checkedLinks.Count);
        for (int i = 1; i < points.Count; i++)
        {
            Assert.Contains((points[i], points[i - 1]), checkedLinks);
            Assert.Contains((points[i - 1], points[i]), checkedLinks);
        }
    }

    [Theory]
    [InlineData(0, 1, "overlap")]
    [InlineData(2, 3, "missing landing")]
    [InlineData(5, 6, "wall")]
    [InlineData(11, 10, "locked gate")]
    public void AnyRejectedDirectionVetoesWholeFlight(int from, int to, string reason)
    {
        List<Point> points = [];
        Assert.Null(Build(Flights(default, new(0, 0, 1), new(1, 0, 0)), points));
        Assert.Contains(reason, Validate(points, (a, b) => a == points[from] && b == points[to] ? reason : null));
    }

    [Theory]
    [InlineData("stock.floor.industrial", true)]
    [InlineData("shipyard.floor.arrow", true)]
    [InlineData("stock.floor.slope-bay", true)]
    [InlineData("stock.hull.dock-block", true)]
    [InlineData("original:floor/BlockFloorSlope[0]", true)]
    [InlineData("original:Airlocks[0]/BlockAirlock[0]", true)]
    [InlineData("stock.ceiling.slope", false)]
    [InlineData("shipyard.door.gate", false)]
    public void SelectsWalkingSurfaces(string asset, bool expected) =>
        Assert.Equal(expected, IsSurface(asset));

    [Theory]
    [InlineData(1.25f, 0, 0, false, true)]
    [InlineData(1.25f, 0.3125f, 0, false, false)]
    [InlineData(1.25f, 0.3125f, 0, true, true)]
    [InlineData(0, 1.25f, 1.25f, true, false)]
    [InlineData(1.25f, 0, 1.25f, false, false)]
    [InlineData(0, 0, 0, false, false)]
    public void RejectsCoincidentPointsCornersAndUnrelatedDecks(float x, float y, float z, bool ramp, bool expected)
    {
        Vector3 delta = new(x, y, z);
        Assert.Equal(expected, Adjacent(default, delta, ramp));
        Assert.Equal(expected, Adjacent(delta, default, ramp));
    }

    [Fact]
    public void OnlySupportedStockModulesSupplyGeometry()
    {
        Assert.Equal(Kind.Stairs, Classify("original:path/BlockStairs%20%288%29[0]"));
        Assert.Equal(Kind.Stairs, Classify("original:path/BlockStairs[0]"));
        Assert.Equal(Kind.Floor, Classify("original:path/BlockFloor[0]"));
        Assert.Equal(Kind.Other, Classify("original:path/BlockFloorSlope[0]"));
        Assert.Equal(Kind.Other, Classify("original:path/FenceShortStairs[0]"));
        Assert.Equal(Kind.Unsupported, Classify("custom:path/BlockStairs%20%288%29[0]"));
        Assert.Equal(Kind.Unsupported, Classify("original:path/SpiralStairs[0]"));
        Assert.Equal(Kind.Unsupported, Classify("stair"));
    }

    [Fact]
    public void OnlyOppositeCenteredDoorSidesOnTheSameDeckQualify()
    {
        Vector3 back = new(0, 0, -1), front = new(0, 0, 1);
        Assert.True(AcrossDoor(back, front, 0.2f));
        Assert.True(AcrossDoor(front, back, 0.2f));
        Assert.True(AcrossDoor(new(0.1f, 0.05f, 1), back, 0.2f));
        Assert.False(AcrossDoor(front * 0.325f, back, 0.2f));
        foreach (var other in new[] { back, default, front * 0.3f, new(0.2f, 0, 1), new(0, Tile, 1) })
        {
            Assert.False(AcrossDoor(back, other, 0.2f));
            Assert.False(AcrossDoor(other, back, 0.2f));
        }
    }

    [Fact]
    public void AdjacentRisesNeedOneTileOfLateralSeparation()
    {
        List<Point> points = [];
        foreach (Vector3 side in new Vector3[] { default, new(0, 0, 1), new(1.1f, 0, 0) })
        {
            Assert.Contains("misaligned", Build(Flights(default, new(0, 0, 1), side), points));
            Assert.Empty(points);
        }
    }

    [Fact]
    public void InvalidRevisionClearsPreviousSocketsAndRestoringPoseRecoversThem()
    {
        var flights = Flights(default, new(0, 0, 1), new(1, 0, 0));
        List<Point> points = [];
        Assert.Null(Build(flights, points));
        Point[] before = points.ToArray();
        Flight saved = flights[4];
        foreach (Flight invalid in new[]
        {
            saved with { Id = Guid.Empty }, saved with { Id = flights[0].Id },
            saved with { Center = saved.Center + Vector3.up * Tile },
            saved with { Center = saved.Center + saved.Forward }, saved with { Forward = -saved.Forward }
        })
        {
            flights[4] = invalid;
            Assert.False(string.IsNullOrEmpty(Build(flights, points)));
            Assert.Empty(points);
            flights[4] = saved;
            Assert.Null(Build(flights, points));
            Assert.Equal(before, points);
        }
        Assert.NotNull(Build([.. flights, .. flights], points));
        Assert.Empty(points);
        Assert.Contains("five-rise", Build(flights.Take(4).ToList(), points));
        Assert.Contains("No stairs", Build([], points));
    }

    [Fact]
    public void BuildRuns_SupportsStraightMultiFlightSingleFlightAndMultiStairLayouts()
    {
        // 3-flight straight loft staircase (like ShipyardStation) + 1 separate single-flight stair.
        Vector3 right = new(1, 0, 0);
        List<Flight> flights =
        [
            new(Guid.NewGuid(), new(6.25f, 0f, 25.625f), right),
            new(Guid.NewGuid(), new(7.50f, 1.25f, 25.625f), right),
            new(Guid.NewGuid(), new(8.75f, 2.50f, 25.625f), right),
            new(Guid.NewGuid(), new(-7.50f, -1.25f, 19.375f), right)
        ];
        List<List<Point>> runs = [];
        Assert.Null(BuildRuns(flights, runs));
        Assert.Equal(2, runs.Count);
        // Single-flight run sorted first by Y=-1.25: 2 points (Foot, Head).
        Assert.Equal(2, runs[0].Count);
        // 3-flight straight run: Foot + 2 chained midpoints + Head = 4 points.
        Assert.Equal(4, runs[1].Count);
        Assert.Equal(new Vector3(5.00f, 0f, 25.625f), runs[1][0].Feet);
        Assert.Equal(new Vector3(10.00f, 3.75f, 25.625f), runs[1][^1].Feet);

        // Classic 5-rise switchback still emits 12 points in a single run.
        Assert.Null(BuildRuns(Flights(Vector3.zero, new(0, 0, 1), right), runs));
        Assert.Single(runs);
        Assert.Equal(12, runs[0].Count);
    }
}
