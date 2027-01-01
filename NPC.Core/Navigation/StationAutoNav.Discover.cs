using System;
using System.Collections.Generic;
using NPC.Core.World;
using UnityEngine;
using UnityEngine.InputSystem.Utilities;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    private static readonly HashSet<string> ExcludedSubtreeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SimplifiedParts",
        "Ceil",
        "Walls",
        "Windows",
        "Piles",
        "Deco",
        "SolarPanels",
        "AsteroidCluster",
        "Asteroids",
        "NavNodes"
    };

    private static readonly string[] NonFloorPrefixes =
    [
        "BlockWall", "BlockCeil", "Fence", "BlockBump", "BlockPile",
        "BlockStructure", "StructurePile", "Pipe", "HugeFuelTank",
        "StaicasePlayerCollision", "StaircasePlayerCollision"
    ];

    private static readonly string[] FloorPrefixes =
    [
        "BlockFloor", "BlockAirlock", "stock.floor.", "shipyard.floor.", "stock.hull.dock-"
    ];

    private readonly HashSet<Transform> roomContentRoots = [];
    private readonly HashSet<Transform> visitedTiles = [];
    private readonly Dictionary<Transform, bool> excludedCache = [];
    private readonly List<Transform> scanTransforms = [];
    private readonly List<Collider> scanColliders = [];
    private readonly List<Gate> stationGates = [];
    private readonly List<Gate> scanGates = [];

    private static bool StartsWithAny(string value, string[] prefixes)
    {
        for (int i = 0; i < prefixes.Length; i++)
        {
            if (value.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Discovers walkable floors, slopes, stairs, and passage doors for any station — using
    /// Map Builder's module visitor when available for a Map Builder placement, and falling back
    /// seamlessly to direct scene-geometry discovery for stock stations and custom layouts
    /// (works with or without Map Builder installed).
    /// </summary>
    private bool DiscoverStationGeometry(SpaceStation station)
    {
        // Docking can activate the interior after the last scene-wide gate sweep.
        // Freeze the station's live gate set alongside its floor geometry.
        station.GetComponentsInChildren(false, stationGates);
        if (station.contentParent != null)
        {
            station.contentParent.GetComponentsInChildren(false, scanGates);
            stationGates.AddRange(scanGates);
            scanGates.Clear();
        }

        // Try Map Builder module metadata first when Map Builder is installed and owns this station.
        if (TryEnsureMapBuilder(out _) && _visit != null && _visit(station, ReadModule) &&
            (tiles.Count > 0 || flights.Count > 0))
        {
            return true;
        }

        // Clear any partial state from an unsuccessful Map Builder visit and run general scene discovery.
        floors.Clear();
        slopes.Clear();
        tiles.Clear();
        flights.Clear();
        stairs.Clear();
        linkedDoors.Clear();
        frames.Clear();

        return DiscoverStationSceneGeometry(station);
    }

    private bool DiscoverStationSceneGeometry(SpaceStation station)
    {
        Transform st = station.transform;
        roomContentRoots.Clear();
        visitedTiles.Clear();
        excludedCache.Clear();

        for (int i = 0; i < station.Rooms.Count; i++)
        {
            Room? r = station.Rooms[i];
            if (r != null && r.ContentParent != null) roomContentRoots.Add(r.ContentParent);
        }

        int probeLayers = cachedProbeLayers;
        if (station.contentParent != null)
        {
            ScanStationRoot(station.contentParent.transform, st, probeLayers);
        }
        ScanStationRoot(st, st, probeLayers);

        // Discover all interior passage gates on this station (excluding dock collar and airlock doors).
        Gate? dockDoor = station.Docker != null ? station.Docker.Door : null;
        for (int i = 0; i < stationGates.Count; i++)
        {
            Gate gate = stationGates[i];
            if (gate == null || gate == dockDoor || NpcDoors.IsAirlockGate(gate)) continue;
            if (!NavProbe.IsPassageGate(gate)) continue;
            Transform frame = gate.transform;
            if (linkedDoors.TryAdd(gate, frame))
            {
                frames.Add((SyntheticId(st, frame.position, 2), frame, gate));
            }
        }

        roomContentRoots.Clear();
        visitedTiles.Clear();
        excludedCache.Clear();
        scanTransforms.Clear();
        scanColliders.Clear();
        return tiles.Count > 0 || flights.Count > 0;
    }

    private void ScanStationRoot(Transform root, Transform st, int probeLayers)
    {
        if (root == null || !root.gameObject.activeInHierarchy) return;

        // First discover BlockStairs transforms directly (stock FuelStation puts the ramp collider
        // on sibling StaicasePlayerCollision objects rather than on BlockStairs itself).
        scanTransforms.Clear();
        root.GetComponentsInChildren(false, scanTransforms);
        for (int i = 0; i < scanTransforms.Count; i++)
        {
            Transform t = scanTransforms[i];
            if (t == null || IsUnderExcludedSubtree(t, root)) continue;
            if (!t.name.StartsWith("BlockStairs", StringComparison.OrdinalIgnoreCase)) continue;
            if ((t.lossyScale - Vector3.one).magnitude <= 0.01f &&
                (t.up - Vector3.up).magnitude <= 0.01f &&
                stairs.TryAdd(t, SyntheticId(st, t.position, 3)))
            {
                flights.Add(new StairLayout.Flight(stairs[t], t.position, t.forward));
            }
        }

        scanColliders.Clear();
        root.GetComponentsInChildren(false, scanColliders);
        for (int i = 0; i < scanColliders.Count; i++)
        {
            Collider col = scanColliders[i];
            if (col == null || !col.enabled || col.isTrigger || col is CharacterController) continue;
            if ((probeLayers & (1 << col.gameObject.layer)) == 0) continue;

            Transform t = col.transform;
            if (IsUnderExcludedSubtree(t, root)) continue;

            string name = t.name;
            if (name.StartsWith("BlockStairs", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("StaicasePlayerCollision", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("StaircasePlayerCollision", StringComparison.OrdinalIgnoreCase))
            {
                // Associate stock FuelStation stair-ramp proxy colliders with the nearest flight.
                Guid nearestFlight = Guid.Empty;
                float bestSqr = 9f;
                for (int fi = 0; fi < flights.Count; fi++)
                {
                    float sqr = (flights[fi].Center - col.bounds.center).sqrMagnitude;
                    if (sqr < bestSqr) { bestSqr = sqr; nearestFlight = flights[fi].Id; }
                }
                if (nearestFlight != Guid.Empty) stairs.TryAdd(t, nearestFlight);
                else floors.Add(t);
                continue;
            }

            if (!IsStructuralFloor(col, t, name, root, out bool isSlope, out Transform tileRoot)) continue;

            floors.Add(t);
            if (tileRoot != t) floors.Add(tileRoot);
            if (isSlope)
            {
                slopes.Add(t);
                if (tileRoot != t) slopes.Add(tileRoot);
            }

            if (visitedTiles.Add(tileRoot))
            {
                tiles.Add((SyntheticId(st, tileRoot.position, 1), tileRoot));
            }
        }
    }

    private bool IsUnderExcludedSubtree(Transform t, Transform stopAt)
    {
        if (t == stopAt) return false;
        if (excludedCache.TryGetValue(t, out bool cached)) return cached;

        bool result = roomContentRoots.Contains(t) || ExcludedSubtreeNames.Contains(t.name);
        if (!result)
        {
            Transform? parent = t.parent;
            if (parent != null && parent != stopAt)
            {
                result = IsUnderExcludedSubtree(parent, stopAt);
            }
        }
        excludedCache[t] = result;
        return result;
    }

    private static bool IsStructuralFloor(Collider col, Transform t, string name, Transform root, out bool isSlope, out Transform tileRoot)
    {
        isSlope = false;
        tileRoot = t;

        // Exclude known non-floor structural elements (walls, ceilings, fences, bumps, piles, stairs).
        if (StartsWithAny(name, NonFloorPrefixes) || name.Contains("Asteroid", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (StartsWithAny(name, FloorPrefixes))
        {
            isSlope = name.Contains("Slope", StringComparison.OrdinalIgnoreCase) ||
                      name.Contains("Ramp", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        // Normalized child of a Map Builder module or BlockAirlock child collider.
        Transform? parent = t.parent;
        if (parent != null && parent != root)
        {
            string pname = parent.name;
            if (StartsWithAny(pname, FloorPrefixes))
            {
                tileRoot = parent;
                isSlope = pname.Contains("Slope", StringComparison.OrdinalIgnoreCase) ||
                          pname.Contains("Ramp", StringComparison.OrdinalIgnoreCase);
                return true;
            }
            if (pname.Equals("Floor", StringComparison.OrdinalIgnoreCase) &&
                col.bounds.size.x >= 0.4f && col.bounds.size.z >= 0.4f)
            {
                isSlope = name.Contains("Slope", StringComparison.OrdinalIgnoreCase) ||
                          name.Contains("Ramp", StringComparison.OrdinalIgnoreCase);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Discovers walkable floor geometry, interior doors, and airlock chambers on a player
    /// <see cref="SpaceShip"/> from its installed <see cref="CustomRoom"/> components.
    /// </summary>
    private bool DiscoverShipGeometry(SpaceShip ship)
    {
        if (ship == null || ship.RoomsParent == null) return false;
        Transform shipTr = ship.transform;
        Transform roomsParent = ship.RoomsParent;
        int probeLayers = NavProbe.ProbeLayers;

        roomContentRoots.Clear();
        visitedTiles.Clear();

        CustomRoom? airlockRoom = ship.Airlock != null ? ship.Airlock.GetComponent<CustomRoom>() : null;
        Gate? innerAl = ship.Airlock != null ? ship.Airlock.InnerDoor : null;
        Gate? outerAl = ship.Airlock != null ? ship.Airlock.OuterDoor : null;

        for (int i = 0; i < roomsParent.childCount; i++)
        {
            Transform child = roomsParent.GetChild(i);
            if (!child.TryGetComponent(out CustomRoom room) || !room.Enabled) continue;
            if (room.ContentParent != null) roomContentRoots.Add(room.ContentParent);

            // Register structural colliders inside this CustomRoom as walkable floors so GroundNear accepts them.
            scanColliders.Clear();
            room.GetComponentsInChildren(false, scanColliders);
            for (int ci = 0; ci < scanColliders.Count; ci++)
            {
                Collider col = scanColliders[ci];
                if (col == null || !col.enabled || col.isTrigger || col is CharacterController) continue;
                if ((probeLayers & (1 << col.gameObject.layer)) == 0) continue;
                if (room.ContentParent != null && col.transform.IsChildOf(room.ContentParent)) continue;
                if (col.GetComponentInParent<Gate>(true) != null || col.GetComponentInParent<Airlock>(true) != null) continue;
                floors.Add(col.transform);
            }

            // ShipAirlock is sampled explicitly by SampleShipAirlock (chamber + InnerDoor approach).
            if (room == airlockRoom) continue;

            // Use RoomParts centers as tile sampling anchors (or room bounds for Bridge3x1_0).
            ReadOnlyArray<RoomPart> parts = room.RoomParts;
            string cleanName = room.name.EndsWith("(Clone)", StringComparison.Ordinal)
                ? room.name[..^7]
                : room.name;
            bool hasHullSlots = cleanName is "Corridor3x1_0" or "Corridor3x1_1";
            int addedParts = 0;
            for (int p = 0; p < parts.Count; p++)
            {
                RoomPart part = parts[p];
                if (part == null) continue;
                if (hasHullSlots && part.ButtonPrefab == null) continue;
                if (visitedTiles.Add(part.transform))
                {
                    tiles.Add((SyntheticId(shipTr, part.transform.position, 4), part.transform));
                    addedParts++;
                }
            }
            if (addedParts == 0 && visitedTiles.Add(room.transform))
            {
                tiles.Add((SyntheticId(shipTr, room.transform.position, 4), room.transform));
            }
        }

        // Discover interior passage gates on the ship (excluding the ship airlock doors).
        IReadOnlyList<Gate> allGates = NavProbe.Gates;
        for (int i = 0; i < allGates.Count; i++)
        {
            Gate gate = allGates[i];
            if (gate == null || gate == innerAl || gate == outerAl || NpcDoors.IsAirlockGate(gate)) continue;
            if (!gate.transform.IsChildOf(shipTr)) continue;
            if (!NavProbe.IsPassageGate(gate)) continue;
            Transform frame = gate.transform;
            if (linkedDoors.TryAdd(gate, frame))
            {
                frames.Add((SyntheticId(shipTr, frame.position, 5), frame, gate));
            }
        }

        roomContentRoots.Clear();
        visitedTiles.Clear();
        scanColliders.Clear();
        return tiles.Count > 0 || ship.Airlock != null;
    }

    private static Guid SyntheticId(Transform root, Vector3 worldPos, byte tag)
    {
        Vector3 local = root.InverseTransformPoint(worldPos);
        int qx = Mathf.RoundToInt(local.x * 100f);
        int qy = Mathf.RoundToInt(local.y * 100f);
        int qz = Mathf.RoundToInt(local.z * 100f);
        Span<byte> bytes = stackalloc byte[16];
        BitConverter.TryWriteBytes(bytes[..4], qx);
        BitConverter.TryWriteBytes(bytes[4..8], qy);
        BitConverter.TryWriteBytes(bytes[8..12], qz);
        bytes[12] = tag;
        return new Guid(bytes);
    }
}
