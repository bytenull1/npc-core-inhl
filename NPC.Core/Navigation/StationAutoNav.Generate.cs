using System;
using System.Collections.Generic;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StationNavLayout;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    private const float BucketSize = 1.5f;
    private const float GateBucketSize = 3.0f;
    private const int MaxRejectedCrossings = 256;
    private const float DoorSampleRejectDistX = 0.85f;
    private const float DoorSampleRejectDistZ = 0.34f;
    private const float DedupSqrDist = 0.01f; // 0.10 m
    private const float MinWalkerRadius = 0.22f;
    private const float MaxWalkerRadius = 0.45f;

    private readonly record struct TileOrigin(int NodeIndex, Transform Tile, Vector3 BaseWorld, float CellW, float CellD, int ChosenOffset);

    private readonly List<StairLayout.Flight> flights = [];
    private readonly List<List<StairLayout.Point>> stairRuns = [];
    private readonly List<(int A, int B)> stairChains = [];
    private readonly List<(int A, int B, Gate Gate)> airlockChains = [];
    private readonly HashSet<int> airlockChambers = [];
    private readonly HashSet<int> airlockInners = [];
    private readonly List<int> exteriorStairLandings = [];
    private readonly Dictionary<Transform, Guid> stairs = [];
    private readonly Dictionary<Gate, Transform> linkedDoors = [];
    private readonly Dictionary<Gate, (int Negative, int Positive)> doorApproaches = [];
    private readonly HashSet<Transform> floors = [];
    private readonly HashSet<Transform> terrainFloors = [];
    private readonly HashSet<Transform> slopes = [];
    private readonly List<(Guid Id, Transform Root)> tiles = [];
    private readonly List<TileOrigin> tileOrigins = [];
    private readonly List<(Guid Id, Transform Root, Gate Door)> frames = [];
    private readonly Dictionary<Vector2Int, List<int>> nodeBuckets = [];
    private readonly Dictionary<Vector2Int, List<int>> gateBuckets = [];
    private readonly List<int> ufParents = [];
    private readonly List<Vector3> tempLower = [];
    private readonly List<Vector3> tempUpper = [];
    private readonly List<Vector3> tempNeg = [];
    private readonly List<Vector3> tempPos = [];
    private readonly List<Vector3> tempBridge = [];
    private readonly List<GateEntry> tempGatesNear = [];
    private readonly List<Gate> tempCrossedGates = [];
    private readonly RoomColliderIndex roomColliders = new();
    private readonly Collider[] overlaps = new Collider[48];
    private readonly RaycastHit[] support = new RaycastHit[24];
    private readonly HashSet<Gate> seenGates = [];
    private readonly HashSet<Gate> stationAirlockGates = [];
    private string? stairProblem;

    private Transform? stationTransform;
    private float walkerRadius = MinWalkerRadius;
    private float walkerHeight = 1.0f;
    private float walkerSkin = 0.05f;
    private float walkerStep = 0.3f;
    private float minWalkableNormalY = 0.707f;

    private void ClearReferences()
    {
        Array.Clear(overlaps, 0, overlaps.Length);
        Array.Clear(support, 0, support.Length);
        flights.Clear();
        stairRuns.Clear();
        stairChains.Clear();
        airlockChains.Clear();
        airlockChambers.Clear();
        airlockInners.Clear();
        exteriorStairLandings.Clear();
        stairs.Clear();
        linkedDoors.Clear();
        doorApproaches.Clear();
        floors.Clear();
        terrainFloors.Clear();
        slopes.Clear();
        tiles.Clear();
        tileOrigins.Clear();
        frames.Clear();
        nodeBuckets.Clear();
        gateBuckets.Clear();
        ufParents.Clear();
        tempLower.Clear();
        tempUpper.Clear();
        tempNeg.Clear();
        tempPos.Clear();
        tempBridge.Clear();
        tempGatesNear.Clear();
        tempCrossedGates.Clear();
        roomColliders.Clear();
        seenGates.Clear();
        stationAirlockGates.Clear();
        stationTransform = null;
        stairProblem = null;
    }

    private bool Build(SpaceStation station, Snapshot snap, bool isRefinement)
    {
        snap.ClearData();
        ClearReferences();

        stationTransform = station.transform;
        CharacterController? body = NpcPlayer.Controller;
        if (body == null)
        {
            snap.Status = "No walker controller";
            snap.Available = false;
            return false;
        }

        ResolveWalkerDimensions(body);
        snap.WalkerRadius = walkerRadius;
        snap.WalkerHeight = walkerHeight;
        snap.WalkerStep = walkerStep;
        snap.WalkerSlope = Mathf.Acos(minWalkableNormalY) * Mathf.Rad2Deg;

        long memBefore = GC.GetTotalMemory(false);
        snap.Profile = default;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!DiscoverStationGeometry(station))
        {
            snap.Status = "No walkable floor geometry found";
            snap.Available = false;
            return false;
        }
        snap.Profile.DiscoverMs = ElapsedMs(t0);

        snap.ModuleCount = tiles.Count + frames.Count + flights.Count;
        if (tiles.Count == 0 && flights.Count == 0)
        {
            snap.Status = "No floor modules in placement";
            snap.Available = false;
            return false;
        }

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        PrepareRooms(station, snap, isRefinement);
        BuildGateSpatialIndex(station, stationTransform, snap);
        snap.Profile.RoomsAndGatesMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        roomColliders.Build(snap.Rooms, stationTransform, NavProbe.ProbeLayers);
        snap.Profile.RoomCollidersMs = ElapsedMs(t0);
        snap.Profile.IndexedColliderCount = roomColliders.IndexedCount;
        snap.Profile.CopiedMeshColliderCount = roomColliders.CopiedMeshCount;

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (roomColliders.CopiedMeshCount > 0) Physics.SyncTransforms();
        snap.Profile.SyncTransformsMs = ElapsedMs(t0);

        // Stable placement precedence also gives coincident tile centers to doorway approaches.
        tiles.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        frames.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleDoorApproaches(snap);
        snap.Profile.DoorApproachesMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleTiles(snap);
        snap.Profile.SampleTilesMs = ElapsedMs(t0);

        // 4. Verified dock entry point from the station's Docker.
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleDockEntry(station, snap);
        snap.Profile.DockEntryMs = ElapsedMs(t0);

        // 5. Validated staircase modules (general single-flight, straight multi-flight, and switchback).
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleStairs(snap);
        snap.Profile.StairsMs = ElapsedMs(t0);

        // 5b. Exterior airlock exits and bounded exterior terrain (e.g. FuelStation asteroid surface).
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleAirlockExteriors(station, snap);
        snap.Profile.AirlocksMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleExteriorTerrain(station, snap);
        snap.Profile.TerrainMs = ElapsedMs(t0);

        // 6. Initialize union-find & adjacency for linking.
        ufParents.Clear();
        snap.Adjacency.Clear();
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            ufParents.Add(i);
            snap.Adjacency.Add([]);
        }

        // Add explicit validated stair chain links first.
        for (int i = 0; i < stairChains.Count; i++)
        {
            var (a, b) = stairChains[i];
            if (a < 0 || b < 0 || a == b) continue;
            float cost = Vector3.Distance(snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet);
            Gate[]? gateArr = FindGatesBetween(snap, snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet, out bool isDoor, out bool isAirlock);
            AddLink(snap, a, b, cost, gateArr, isDoor, isRamp: false, isStair: true, isAirlock, bidirectional: true);
        }

        // Add explicit EVA airlock links (indoor <-> chamber via InnerDoor, chamber <-> outdoor via OuterDoor).
        for (int i = 0; i < airlockChains.Count; i++)
        {
            var (a, b, gate) = airlockChains[i];
            if (a < 0 || b < 0 || a == b) continue;
            float cost = Vector3.Distance(snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet);
            AddLink(snap, a, b, cost, [gate], isDoor: true, isRamp: false, isStair: false, isAirlock: true, bidirectional: true);
        }

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        LinkNeighbors(snap);
        snap.Profile.LinkNeighborsMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        RecoverIsolatedTileNodes(snap);
        snap.Profile.RecoverIsolatedMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        bool[] removed = SimplifyGrid(snap);
        snap.Profile.SimplifyGridMs = ElapsedMs(t0) - snap.Profile.OpenDiagonalsMs;

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        PruneDisconnectedTerrain(snap, removed);
        PruneAndFinalize(snap, removed);
        snap.Profile.FinalizeMs = ElapsedMs(t0);
        snap.Profile.BuildAllocBytes = Math.Max(0, GC.GetTotalMemory(false) - memBefore);
        snap.Profile.SliceCount = 1;

        snap.Available = snap.Nodes.Count > 0;
        snap.Status = snap.Available ? "OK" : "No walkable surface nodes found";
        return snap.Available;
    }

    private static double ElapsedMs(long startTicks) =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    private void ResolveWalkerDimensions(CharacterController? playerCc)
    {
        // Use standing defaults so a crouched or seated player never shrinks the envelope below
        // standing NPC controllers, and fold in every registered NPC controller.
        float radius = MinWalkerRadius;
        float height = 1.0f;
        float skin = 0.02f;
        float step = 0.20f;
        float slopeLimit = 50f;

        if (playerCc != null)
        {
            radius = Mathf.Max(radius, Mathf.Clamp(playerCc.radius, MinWalkerRadius, MaxWalkerRadius));
            height = Mathf.Max(height, playerCc.height);
            skin = Mathf.Clamp(playerCc.skinWidth, 0.01f, 0.1f);
            step = Mathf.Clamp(playerCc.stepOffset, 0.1f, 0.5f);
            slopeLimit = Mathf.Clamp(playerCc.slopeLimit, 25f, 50f);
        }

        foreach (INpc npc in NpcRegistry.All)
        {
            if (npc == null || npc.Controller == null) continue;
            CharacterController cc = npc.Controller;
            radius = Mathf.Max(radius, Mathf.Clamp(cc.radius, MinWalkerRadius, MaxWalkerRadius));
            height = Mathf.Max(height, cc.height);
            skin = Mathf.Max(skin, Mathf.Clamp(cc.skinWidth, 0.01f, 0.1f));
            step = Mathf.Min(step, Mathf.Clamp(cc.stepOffset, 0.1f, 0.5f));
            slopeLimit = Mathf.Min(slopeLimit, Mathf.Clamp(cc.slopeLimit, 25f, 50f));
        }

        walkerRadius = radius;
        walkerHeight = height;
        walkerSkin = skin;
        walkerStep = step;
        minWalkableNormalY = Mathf.Cos(slopeLimit * Mathf.Deg2Rad);
    }

    private void ReadModule(Guid id, string asset, Transform? module, Gate? door)
    {
        if (door != null && module != null)
        {
            if (linkedDoors.TryAdd(door, module))
            {
                frames.Add((id, module, door));
            }
        }

        StairLayout.Kind kind = StairLayout.Classify(asset);
        if (StairLayout.IsSurface(asset))
        {
            if (module == null || !module.gameObject.activeInHierarchy) return;
            floors.Add(module);
            Transform normalized = module.Find("Normalized");
            if (normalized != null) floors.Add(normalized);
            if (asset.Contains("/BlockAirlock", StringComparison.Ordinal))
            {
                foreach (Collider c in module.GetComponentsInChildren<Collider>(false))
                {
                    if (c != null && !c.isTrigger) floors.Add(c.transform);
                }
            }
            tiles.Add((id, module));
            if (asset.Contains("slope", StringComparison.OrdinalIgnoreCase) ||
                asset.Contains("ramp", StringComparison.OrdinalIgnoreCase))
            {
                slopes.Add(module);
                if (normalized != null) slopes.Add(normalized);
            }
            return;
        }

        if (kind == StairLayout.Kind.Other) return;
        if (kind != StairLayout.Kind.Stairs ||
            module == null || !module.gameObject.activeInHierarchy ||
            (module.lossyScale - Vector3.one).magnitude > 0.01f ||
            (module.up - Vector3.up).magnitude > 0.01f || !stairs.TryAdd(module, id))
        {
            stairProblem ??= "Unsupported, missing or duplicate stair module";
            return;
        }
        flights.Add(new StairLayout.Flight(id, module.position, module.forward));
    }

    private static void PrepareRooms(SpaceStation station, Snapshot snap, bool isRefinement)
    {
        if (!isRefinement || snap.Rooms.Count == 0)
        {
            snap.Rooms.Clear();
            snap.RoomByName.Clear();
            for (int i = 0; i < station.Rooms.Count; i++)
            {
                Room room = station.Rooms[i];
                if (room == null) continue;
                string name = room.gameObject.name;
                RoomStatus status = new()
                {
                    Room = room,
                    RoomId = room.GetEntityId(),
                    Name = name,
                    LiveMeasured = room.ContentEnabled,
                    Provisional = !room.ContentEnabled
                };
                snap.Rooms.Add(status);
                snap.RoomByName[name] = status;
                if (status.LiveMeasured) snap.LiveMeasuredRooms.Add(status.RoomId);
            }
        }
        else
        {
            for (int i = 0; i < snap.Rooms.Count; i++)
            {
                RoomStatus status = snap.Rooms[i];
                if (status.Room == null) continue;
                if (status.Room.ContentEnabled || snap.LiveMeasuredRooms.Contains(status.RoomId))
                {
                    status.LiveMeasured = true;
                    status.Provisional = false;
                    snap.LiveMeasuredRooms.Add(status.RoomId);
                }
                else
                {
                    status.Provisional = true;
                }
            }
        }

        snap.PendingRooms.Clear();

        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            RoomStatus status = snap.Rooms[i];
            status.NodeCount = 0;
        }
    }

    private void BuildGateSpatialIndex(SpaceStation station, Transform st, Snapshot snap)
    {
        seenGates.Clear();
        stationAirlockGates.Clear();
        gateBuckets.Clear();
        snap.Gates.Clear();

        CollectStationAirlockGates(station.transform);
        if (station.contentParent != null) CollectStationAirlockGates(station.contentParent.transform);

        // Linked Map Builder doorway frames first (exact frame & module ID).
        foreach (var (gate, frame) in linkedDoors)
        {
            if (gate == null || frame == null || !seenGates.Add(gate)) continue;
            AddGateEntry(snap, st, gate, frame, linked: true);
        }

        // Include station-local gates discovered by NavProbe (dock collar, EVA airlocks, unlinked doors).
        IReadOnlyList<Gate> allGates = NavProbe.Gates;
        for (int i = 0; i < allGates.Count; i++)
        {
            Gate gate = allGates[i];
            if (gate == null || !seenGates.Add(gate)) continue;
            if (station.Docker != null && station.Docker.Door == gate)
            {
                AddGateEntry(snap, st, gate, gate.transform, linked: true);
                continue;
            }
            if (!IsGateOnStation(gate, station)) continue;
            AddGateEntry(snap, st, gate, gate.transform, linked: false);
        }
    }

    private void CollectStationAirlockGates(Transform root)
    {
        foreach (Airlock al in root.GetComponentsInChildren<Airlock>(true))
        {
            if (al == null) continue;
            if (al.InnerDoor != null) stationAirlockGates.Add(al.InnerDoor);
            if (al.OuterDoor != null) stationAirlockGates.Add(al.OuterDoor);
            if (al.hatch != null) stationAirlockGates.Add(al.hatch);
        }
    }

    private bool IsStationAirlockGate(Gate gate) =>
        stationAirlockGates.Contains(gate) ||
        gate.GetComponentInParent<Airlock>(true) != null ||
        NpcDoors.IsAirlockGate(gate);

    private static bool IsGateOnStation(Gate gate, SpaceStation station)
    {
        if (gate.transform.IsChildOf(station.transform)) return true;
        GameObject? content = station.contentParent;
        if (content != null && gate.transform.IsChildOf(content.transform)) return true;
        return false;
    }

    private void AddGateEntry(Snapshot snap, Transform st, Gate gate, Transform frame, bool linked)
    {
        Vector3 worldOrigin = frame.position;
        Vector3 localOrigin = st.InverseTransformPoint(worldOrigin);
        Vector3 localForward = st.InverseTransformDirection(frame.forward);
        localForward.y = 0f;
        if (localForward.sqrMagnitude > 1e-6f) localForward.Normalize();
        else localForward = Vector3.forward;
        Vector3 localRight = new(localForward.z, 0f, -localForward.x);

        GateEntry entry = new()
        {
            Gate = gate,
            Frame = frame,
            WorldOrigin = worldOrigin,
            LocalOrigin = localOrigin,
            LocalForward = localForward,
            LocalRight = localRight,
            ClearHalfWidth = NavProbe.GateClearHalfWidth(gate),
            Linked = linked,
            IsAirlock = IsStationAirlockGate(gate)
        };

        int index = snap.Gates.Count;
        snap.Gates.Add(entry);
        Vector2Int key = new(Mathf.FloorToInt(localOrigin.x / GateBucketSize), Mathf.FloorToInt(localOrigin.z / GateBucketSize));
        if (!gateBuckets.TryGetValue(key, out List<int>? list))
        {
            list = [];
            gateBuckets[key] = list;
        }
        list.Add(index);
    }

    private void GatherNearbyGates(Snapshot snap, Vector3 localPos, List<GateEntry> into)
    {
        into.Clear();
        Vector2Int key = new(Mathf.FloorToInt(localPos.x / GateBucketSize), Mathf.FloorToInt(localPos.z / GateBucketSize));
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!gateBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? list)) continue;
                for (int i = 0; i < list.Count; i++)
                {
                    GateEntry ge = snap.Gates[list[i]];
                    if (!into.Contains(ge)) into.Add(ge);
                }
            }
        }
    }

    private Transform RequireStation() => stationTransform != null
        ? stationTransform
        : throw new InvalidOperationException("Station transform not set");

    private bool SampleTilesSliced(Snapshot snap, ref int cursor, long sliceStart, double budgetMs)
    {
        while (cursor < tiles.Count)
        {
            SampleSingleTile(snap, cursor);
            cursor++;
            if (cursor < tiles.Count && (cursor & 3) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
        }
        return true;
    }

    private void SampleTiles(Snapshot snap)
    {
        for (int ti = 0; ti < tiles.Count; ti++)
        {
            SampleSingleTile(snap, ti);
        }
    }

    private void SampleSingleTile(Snapshot snap, int ti)
    {
        Transform st = RequireStation();
        var (id, tile) = tiles[ti];
        if (tile == null) return;
        Vector3 scale = tile.lossyScale;
        int width = Mathf.Clamp(Mathf.RoundToInt(Mathf.Abs(scale.x)), 1, 64);
        int depth = Mathf.Clamp(Mathf.RoundToInt(Mathf.Abs(scale.z)), 1, 64);
        float cellW = Tile * (Mathf.Abs(scale.x) / width);
        float cellD = Tile * (Mathf.Abs(scale.z) / depth);
        bool isSlopeTile = slopes.Contains(tile);

        for (int x = 0; x < width; x++)
        {
            for (int z = 0; z < depth; z++)
            {
                Vector3 localTilePos = new(((x + 0.5f) / width - 0.5f) * Tile, 0f,
                    ((z + 0.5f) / depth - 0.5f) * Tile);
                Vector3 baseWorld = tile.TransformPoint(localTilePos);

                Vector3 chosenWorld = Vector3.zero;
                Vector3 chosenNormal = Vector3.up;
                bool chosenSlope = false;
                ClearanceRank chosenClearance = ClearanceRank.Blocked;
                float chosenDist = float.PositiveInfinity;

                int bestOffset = PickBestTileOffset(offset =>
                {
                    Vector3 candWorld = offset.X == 0f && offset.Z == 0f
                        ? baseWorld
                        : baseWorld + tile.right * (offset.X * cellW) + tile.forward * (offset.Z * cellD);
                    float expectedY = baseWorld.y;
                    if (!GroundNear(candWorld, expectedY, 0.55f, 0.68f, out float hitY, out Vector3 normal, out bool isRamp))
                    {
                        return default;
                    }
                    candWorld.y = hitY;

                    Vector3 candLocal = st.InverseTransformPoint(candWorld);
                    if (InsideDoorThreshold(snap, candLocal)) return default;
                    if (IsUnderLowStair(candWorld)) return default;

                    ClearanceRank rank = EvaluateClearance(candWorld, candLocal, crossingGate: null);
                    if (rank == ClearanceRank.Blocked) return default;

                    if (offset.X == 0f && offset.Z == 0f || rank > chosenClearance ||
                        (rank == chosenClearance && offset.DistFromCenter < chosenDist - 1e-4f))
                    {
                        chosenWorld = candWorld;
                        chosenNormal = normal;
                        chosenSlope = isRamp || isSlopeTile && normal.y < FlatNormalMinY;
                        chosenClearance = rank;
                        chosenDist = offset.DistFromCenter;
                    }
                    return new CandidateScore(true, rank, offset.DistFromCenter);
                }, out _);

                if (bestOffset < 0) continue;

                Vector3 localFeet = st.InverseTransformPoint(chosenWorld);
                Vector3 localNormal = st.InverseTransformDirection(chosenNormal).normalized;
                NodeKind kind = chosenSlope ? NodeKind.Ramp : NodeKind.Flat;
                bool pinned = chosenSlope;
                int prevCount = snap.Nodes.Count;
                int nodeIdx = TryInsertNode(snap, id, x * depth + z, FindRoomIndex(snap, chosenWorld), localFeet, localNormal,
                    kind, chosenClearance, pinned);
                if (!chosenSlope && nodeIdx >= prevCount)
                {
                    tileOrigins.Add(new TileOrigin(nodeIdx, tile, baseWorld, cellW, cellD, bestOffset));
                }

                // For any ramp/slope tile, explicitly emit lower entry and upper landing nodes.
                if (chosenSlope && nodeIdx >= 0)
                {
                    snap.RampCount++;
                    EmitRampApproaches(localFeet, localNormal, tempLower, tempUpper);
                    TryAddFirstValid(snap, id, tempLower, NodeKind.Flat, pinned: true);
                    TryAddFirstValid(snap, id, tempUpper, NodeKind.Flat, pinned: true);
                }
            }
        }
    }

    private int TryAddFirstValid(Snapshot snap, Guid moduleId, List<Vector3> localCandidates, NodeKind kind, bool pinned)
    {
        Transform st = RequireStation();
        for (int i = 0; i < localCandidates.Count; i++)
        {
            Vector3 localCand = localCandidates[i];
            Vector3 worldCand = st.TransformPoint(localCand);
            if (!GroundNear(worldCand, worldCand.y, 0.45f, 0.45f, out float hitY, out Vector3 normal, out bool isRamp))
                continue;
            worldCand.y = hitY;
            int rIdx = FindRoomIndex(snap, worldCand);
            Vector3 settledLocal = st.InverseTransformPoint(worldCand);
            if (InsideDoorThreshold(snap, settledLocal)) continue;
            if (IsUnderLowStair(worldCand)) continue;
            ClearanceRank rank = EvaluateClearance(worldCand, settledLocal, crossingGate: null);
            if (rank == ClearanceRank.Blocked) continue;
            Vector3 localNormal = st.InverseTransformDirection(normal).normalized;
            return TryInsertNode(snap, moduleId, 9000 + i, rIdx, settledLocal, localNormal,
                kind == NodeKind.DoorApproach || !isRamp ? kind : NodeKind.Ramp, rank, pinned);
        }
        return -1;
    }

    private readonly List<(Vector3 Local, Vector3 Normal, int Room, ClearanceRank Rank)> tempDoorNeg = [];
    private readonly List<(Vector3 Local, Vector3 Normal, int Room, ClearanceRank Rank)> tempDoorPos = [];

    private bool SampleDoorApproachesSliced(Snapshot snap, ref int cursor, long sliceStart, double budgetMs)
    {
        while (cursor < frames.Count)
        {
            SampleSingleDoorApproach(snap, cursor);
            cursor++;
            if (cursor < frames.Count && ElapsedMs(sliceStart) >= budgetMs) return false;
        }
        return true;
    }

    private void SampleDoorApproaches(Snapshot snap)
    {
        for (int i = 0; i < frames.Count; i++)
        {
            SampleSingleDoorApproach(snap, i);
        }
    }

    private void SampleSingleDoorApproach(Snapshot snap, int i)
    {
        Transform st = RequireStation();
        var (id, frame, door) = frames[i];
        if (frame == null) return;
        Vector3 localOrigin = st.InverseTransformPoint(frame.position);
        Vector3 localFwd = st.InverseTransformDirection(frame.forward);
        localFwd.y = 0f;
        if (localFwd.sqrMagnitude > 1e-6f) localFwd.Normalize();
        else localFwd = Vector3.forward;
        Vector3 localRight = new(localFwd.z, 0f, -localFwd.x);

        EmitDoorApproaches(localOrigin, localFwd, localRight, tempNeg, tempPos);
        CollectValidDoorCandidates(snap, tempNeg, tempDoorNeg);
        CollectValidDoorCandidates(snap, tempPos, tempDoorPos);
        if (tempDoorNeg.Count == 0 || tempDoorPos.Count == 0)
        {
            if (tempDoorNeg.Count > 0)
            {
                var n0 = tempDoorNeg[0];
                TryInsertNode(snap, id, 9000, n0.Room, n0.Local, n0.Normal, NodeKind.DoorApproach, n0.Rank, pinned: true);
            }
            if (tempDoorPos.Count > 0)
            {
                var p0 = tempDoorPos[0];
                TryInsertNode(snap, id, 9010, p0.Room, p0.Local, p0.Normal, NodeKind.DoorApproach, p0.Rank, pinned: true);
            }
            return;
        }

        // Prefer the first (neg, pos) pair that actually passes doorway passage validation.
        int chosenNeg = 0, chosenPos = 0;
        bool foundClear = false;
        if (!NpcDoors.IsAirlockGate(door))
        {
            for (int ni = 0; ni < tempDoorNeg.Count && !foundClear; ni++)
            {
                GeneratedNode probeN = new() { LocalFeet = tempDoorNeg[ni].Local, Kind = NodeKind.DoorApproach };
                for (int pi = 0; pi < tempDoorPos.Count; pi++)
                {
                    GeneratedNode probeP = new() { LocalFeet = tempDoorPos[pi].Local, Kind = NodeKind.DoorApproach };
                    if (ValidateDirectedPassage(snap, probeN, probeP, out _, out _, out _, out _, door))
                    {
                        chosenNeg = ni;
                        chosenPos = pi;
                        foundClear = true;
                        break;
                    }
                }
            }
        }

        var neg = tempDoorNeg[chosenNeg];
        var pos = tempDoorPos[chosenPos];
        int negative = TryInsertNode(snap, id, 9000 + chosenNeg, neg.Room, neg.Local, neg.Normal,
            NodeKind.DoorApproach, neg.Rank, pinned: true);
        int positive = TryInsertNode(snap, id, 9010 + chosenPos, pos.Room, pos.Local, pos.Normal,
            NodeKind.DoorApproach, pos.Rank, pinned: true);
        if (negative >= 0 && positive >= 0)
        {
            doorApproaches[door] = (negative, positive);
        }
    }

    private void CollectValidDoorCandidates(Snapshot snap, List<Vector3> localCandidates,
        List<(Vector3 Local, Vector3 Normal, int Room, ClearanceRank Rank)> results)
    {
        results.Clear();
        Transform st = RequireStation();
        for (int i = 0; i < localCandidates.Count; i++)
        {
            Vector3 worldCand = st.TransformPoint(localCandidates[i]);
            if (!GroundNear(worldCand, worldCand.y, 0.45f, 0.45f, out float hitY, out Vector3 normal, out _))
                continue;
            worldCand.y = hitY;
            Vector3 settledLocal = st.InverseTransformPoint(worldCand);
            if (InsideDoorThreshold(snap, settledLocal)) continue;
            if (IsUnderLowStair(worldCand)) continue;
            ClearanceRank rank = EvaluateClearance(worldCand, settledLocal, crossingGate: null);
            if (rank == ClearanceRank.Blocked) continue;
            int rIdx = FindRoomIndex(snap, worldCand);
            results.Add((settledLocal, st.InverseTransformDirection(normal).normalized, rIdx, rank));
        }
    }

    private void SampleDockEntry(SpaceStation station, Snapshot snap)
    {
        Docker? docker = station.Docker;
        if (docker == null || docker.Door == null) return;
        Transform st = RequireStation();
        Gate dockDoor = docker.Door;
        Vector3 doorWorld = dockDoor.transform.position;
        Vector3 doorLocal = st.InverseTransformPoint(doorWorld);

        // Determine inward direction (from ship/outside into station interior).
        Vector3 inwardWorld = -station.transform.forward;
        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (ship != null && ship.Airlock != null && ship.Airlock.OuterDoor != null)
        {
            Vector3 delta = doorWorld - ship.Airlock.OuterDoor.transform.position;
            delta.y = 0f;
            if (delta.sqrMagnitude > 0.01f) inwardWorld = delta.normalized;
        }
        else if (docker.entryRoom != null)
        {
            Vector3 delta = docker.entryRoom.transform.position - doorWorld;
            delta.y = 0f;
            if (delta.sqrMagnitude > 0.01f) inwardWorld = delta.normalized;
        }

        Vector3 inwardLocal = st.InverseTransformDirection(inwardWorld);
        inwardLocal.y = 0f;
        if (inwardLocal.sqrMagnitude > 1e-6f) inwardLocal.Normalize();
        else inwardLocal = Vector3.forward;
        Vector3 rightLocal = new(inwardLocal.z, 0f, -inwardLocal.x);

        float[] depths = [0.85f, 1.15f, 1.45f, 1.85f];
        float[] laterals = [0f, 0.25f, -0.25f];
        for (int d = 0; d < depths.Length; d++)
        {
            for (int l = 0; l < laterals.Length; l++)
            {
                Vector3 localCand = doorLocal + inwardLocal * depths[d] + rightLocal * laterals[l];
                Vector3 worldCand = st.TransformPoint(localCand);
                if (!GroundNear(worldCand, doorWorld.y, 0.55f, 0.55f, out float hitY, out Vector3 normal, out _))
                    continue;
                worldCand.y = hitY;
                int rIdx = FindRoomIndex(snap, worldCand);
                Vector3 settledLocal = st.InverseTransformPoint(worldCand);
                ClearanceRank rank = EvaluateClearance(worldCand, settledLocal, crossingGate: null);
                if (rank == ClearanceRank.Blocked) continue;

                // Ensure this point is on the interior side of the dock door plane.
                if (Vector3.Dot(worldCand - doorWorld, inwardWorld) <= 0.2f) continue;

                int idx = ForceInsertNode(snap, Guid.Empty, 0, rIdx, settledLocal,
                    st.InverseTransformDirection(normal).normalized, NodeKind.DockEntry, rank, pinned: true);
                if (idx >= 0)
                {
                    snap.DockEntries.Add(idx);
                    snap.DockLinked = true;
                    return;
                }
            }
        }

        // Fallback: use the nearest valid node just inside the dock door.
        int bestIdx = -1;
        float bestSqr = 4.0f * 4.0f;
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            Vector3 world = st.TransformPoint(snap.Nodes[i].LocalFeet);
            if (Vector3.Dot(world - doorWorld, inwardWorld) <= 0.2f) continue;
            float sqr = (world - doorWorld).sqrMagnitude;
            if (sqr >= bestSqr) continue;
            bestSqr = sqr;
            bestIdx = i;
        }
        if (bestIdx >= 0)
        {
            snap.Nodes[bestIdx].Kind = NodeKind.DockEntry;
            snap.Nodes[bestIdx].Pinned = true;
            snap.DockEntries.Add(bestIdx);
            snap.DockLinked = true;
        }
    }

    private void SampleStairs(Snapshot snap)
    {
        if (flights.Count == 0)
        {
            if (stairProblem != null) snap.StairSummary = "Stairs skipped: " + stairProblem;
            return;
        }

        string? buildError = StairLayout.BuildRuns(flights, stairRuns);
        if (buildError != null)
        {
            snap.StairSummary = "Stairs skipped: " + buildError;
            return;
        }

        Transform st = RequireStation();
        int validatedNodes = 0;
        int validatedRuns = 0;
        string? lastFailure = null;
        HashSet<Guid> runFlights = [];

        bool classicSwitchback = stairRuns.Count == 1 && stairRuns[0].Count == 12 &&
                                 stairRuns[0][0].Socket == StairLayout.Role.Approach;
        if (classicSwitchback)
        {
            List<StairLayout.Point> run = stairRuns[0];
            string? failure = StairLayout.Validate(run, CheckStairSegment);
            if (failure == null)
            {
                int prevIdx = -1;
                for (int i = 0; i < run.Count; i++)
                {
                    StairLayout.Point sp = run[i];
                    Vector3 localFeet = st.InverseTransformPoint(sp.Feet);
                    int roomIdx = FindRoomIndex(snap, sp.Feet);
                    NodeKind kind = sp.Socket is StairLayout.Role.Foot or StairLayout.Role.Head
                        ? NodeKind.Stair
                        : NodeKind.Flat;
                    int idx = ForceInsertNode(snap, sp.Module, i, roomIdx, localFeet, Vector3.up,
                        kind, ClearanceRank.Preferred, pinned: true);
                    if (idx >= 0)
                    {
                        validatedNodes++;
                        if (prevIdx >= 0) stairChains.Add((prevIdx, idx));
                        prevIdx = idx;
                    }
                }
                snap.StairCount = validatedNodes;
                snap.StairSummary = $"Stairs: {validatedNodes} nodes validated";
            }
            else
            {
                snap.StairSummary = "Stairs skipped: " + failure;
            }
            return;
        }

        for (int ri = 0; ri < stairRuns.Count; ri++)
        {
            List<StairLayout.Point> run = stairRuns[ri];
            if (run.Count < 2) continue;

            runFlights.Clear();
            for (int i = 0; i < run.Count; i++) runFlights.Add(run[i].Module);

            Vector3[] worldPts = new Vector3[run.Count];
            for (int i = 0; i < run.Count; i++) worldPts[i] = run[i].Feet;

            // Snap bottom and top landings onto module floor or walkable exterior terrain.
            // If the full 1-tile landing crosses an airlock gate or misses floor (e.g. FuelStation
            // exterior stairs right outside AirlockMain/AirlockRefinery), pull back to 0.65 * Tile.
            StairLayout.Flight firstFlight = flights.Find(f => f.Id == run[0].Module);
            StairLayout.Flight lastFlight = flights.Find(f => f.Id == run[^1].Module);
            if (!TrySnapStairLanding(snap, worldPts[0], out worldPts[0]) ||
                CrossesAirlockBetween(snap, worldPts[0], firstFlight.Center))
            {
                Vector3 closer = firstFlight.Center - firstFlight.Forward * (Tile * 0.45f);
                if (!TrySnapStairLanding(snap, closer, out worldPts[0]))
                {
                    lastFailure = $"Missing lower landing at {st.InverseTransformPoint(worldPts[0]):F2}";
                    continue;
                }
            }
            if (!TrySnapStairLanding(snap, worldPts[^1], out worldPts[^1]) ||
                CrossesAirlockBetween(snap, lastFlight.Center + Vector3.up * Tile, worldPts[^1]))
            {
                Vector3 closer = lastFlight.Center + (lastFlight.Forward * 0.45f + Vector3.up) * Tile;
                if (!TrySnapStairLanding(snap, closer, out worldPts[^1]))
                {
                    lastFailure = $"Missing upper landing at {st.InverseTransformPoint(worldPts[^1]):F2}";
                    continue;
                }
            }

            string? runFail = null;
            for (int i = 1; i < worldPts.Length && runFail == null; i++)
            {
                runFail = CheckGeneralStairSegment(snap, worldPts[i - 1], worldPts[i], runFlights) ??
                          CheckGeneralStairSegment(snap, worldPts[i], worldPts[i - 1], runFlights);
            }
            if (runFail != null)
            {
                lastFailure = runFail;
                continue;
            }

            validatedRuns++;
            int prevIdx = -1;
            for (int i = 0; i < worldPts.Length; i++)
            {
                Vector3 localFeet = QuantizeFeet(st.InverseTransformPoint(worldPts[i]));
                int roomIdx = FindRoomIndex(snap, worldPts[i]);
                bool isLanding = i == 0 || i == worldPts.Length - 1;
                int idx = isLanding ? FindCoincidentNode(snap, localFeet, 0.30f, 0.25f) : -1;
                if (idx >= 0)
                {
                    snap.Nodes[idx].Pinned = true;
                }
                else
                {
                    idx = ForceInsertNode(snap, run[i].Module, 8000 + ri * 16 + i, roomIdx, localFeet, Vector3.up,
                        NodeKind.Stair, ClearanceRank.Preferred, pinned: true);
                }
                if (idx >= 0)
                {
                    validatedNodes++;
                    if (isLanding && (roomIdx < 0 || !RoomHasModuleFloorNodes(snap, roomIdx)) &&
                        !exteriorStairLandings.Contains(idx))
                    {
                        exteriorStairLandings.Add(idx);
                    }
                    if (prevIdx >= 0) stairChains.Add((prevIdx, idx));
                    prevIdx = idx;
                }
            }
        }

        snap.StairCount = validatedNodes;
        string failNote = validatedRuns < stairRuns.Count && lastFailure != null ? $" ({lastFailure})" : "";
        snap.StairSummary = validatedRuns > 0
            ? $"Stairs: {validatedNodes} nodes validated ({validatedRuns}/{stairRuns.Count} runs){failNote}"
            : "Stairs skipped: " + (lastFailure ?? stairProblem ?? "No valid stair runs");
    }

    private int FindCoincidentNode(Snapshot snap, Vector3 localPos, float maxXZ, float maxY)
    {
        float maxSqr = maxXZ * maxXZ;
        int best = -1;
        float bestSqr = maxSqr;
        Vector2Int key = Bucket(localPos);
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? list)) continue;
                foreach (int i in list)
                {
                    Vector3 d = snap.Nodes[i].LocalFeet - localPos;
                    if (Mathf.Abs(d.y) > maxY) continue;
                    d.y = 0f;
                    float sqr = d.sqrMagnitude;
                    if (sqr < bestSqr)
                    {
                        bestSqr = sqr;
                        best = i;
                    }
                }
            }
        }
        return best;
    }

    private bool TrySnapStairLanding(Snapshot snap, Vector3 worldPos, out Vector3 snapped)
    {
        snapped = worldPos;
        int count = Physics.RaycastNonAlloc(worldPos + Vector3.up * 0.45f, Vector3.down,
            support, 0.95f, NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        if (count == support.Length) return false;

        float bestDiff = float.PositiveInfinity;
        bool bestIsFloor = false;
        Transform? bestTransform = null;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = support[i];
            if (hit.normal.y < minWalkableNormalY) continue;
            Collider col = hit.collider;
            if (col is CharacterController || NpcRegistry.IsNpcBody(col.transform) ||
                (NpcPlayer.Pilot != null && col.transform.IsChildOf(NpcPlayer.Pilot.transform))) continue;
            if (col.name.StartsWith("Fence", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsAirlockGateCollider(snap, col)) continue;
            Transform t = col.transform;
            bool isFloor = floors.Contains(t);
            float diff = Mathf.Abs(hit.point.y - worldPos.y);
            if (!isFloor && diff > 0.40f) continue;
            if (isFloor && diff > 0.25f) continue;
            if (!found || (isFloor && !bestIsFloor) || (isFloor == bestIsFloor && diff < bestDiff))
            {
                bestDiff = diff;
                bestIsFloor = isFloor;
                bestTransform = t;
                snapped = new Vector3(worldPos.x, hit.point.y, worldPos.z);
                found = true;
            }
        }
        if (found && !bestIsFloor && bestTransform != null) terrainFloors.Add(bestTransform);
        return found;
    }

    private string? CheckGeneralStairSegment(Snapshot snap, Vector3 from, Vector3 to, HashSet<Guid> runFlights)
    {
        Gate? crossing = null;
        foreach (var (gate, frame) in linkedDoors)
        {
            if (gate == null || frame == null) continue;
            bool plane = NavProbe.CrossesPassagePlane(gate, from, to, frame.forward);
            if (!plane && !NavProbe.SegmentCrossesGate(gate, from + Vector3.up * 0.5f,
                to + Vector3.up * 0.5f, walkerRadius)) continue;
            if (gate.Data == null || !gate.gameObject.activeInHierarchy || gate.Locked)
                return "Locked or unavailable gate";
            if (!plane || crossing != null) return "Unverified or inaccessible doorway";
            crossing = gate;
        }

        int mask = NavProbe.ProbeLayers;
        float dist = Vector3.Distance(from, to);
        int steps = Mathf.Max(4, Mathf.CeilToInt(dist / 0.15f));
        Transform st = RequireStation();
        float prevY = from.y;
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            Vector3 p = Vector3.Lerp(from, to, t);
            int hits = Physics.RaycastNonAlloc(new Vector3(p.x, prevY + 0.75f, p.z), Vector3.down, support, 1.50f, mask,
                QueryTriggerInteraction.Ignore);
            if (hits == support.Length) return "Ambiguous stair support";
            bool supported = false;
            bool supportIsStair = false;
            float hitY = prevY;
            float bestDiff = float.PositiveInfinity;
            for (int h = 0; h < hits; h++)
            {
                RaycastHit rh = support[h];
                Transform tr = rh.collider.transform;
                bool isStair = stairs.TryGetValue(tr, out Guid fid) && runFlights.Contains(fid) && rh.normal.y >= 0.65f;
                bool isFloor = (floors.Contains(tr) || terrainFloors.Contains(tr)) && rh.normal.y >= minWalkableNormalY;
                if (!isStair && !isFloor) continue;
                float diff = Mathf.Abs(rh.point.y - prevY);
                if (diff > 0.60f) continue;
                // Prefer the stair tread over any floor deck running underneath the staircase.
                if (!supported || (isStair && !supportIsStair) || (isStair == supportIsStair && diff < bestDiff))
                {
                    bestDiff = diff;
                    hitY = rh.point.y;
                    supportIsStair = isStair;
                    supported = true;
                }
            }
            if (!supported) return $"Missing stair support at {st.InverseTransformPoint(p):F2}";
            prevY = hitY;
            p.y = hitY;

            Vector3 low = p + Vector3.up * (walkerRadius + Mathf.Max(walkerSkin, 0.08f));
            Vector3 high = p + Vector3.up * (walkerHeight - walkerRadius + walkerSkin);
            int count = Physics.OverlapCapsuleNonAlloc(low, high, walkerRadius, overlaps, mask, QueryTriggerInteraction.Ignore);
            if (count == overlaps.Length) return "Ambiguous stair clearance";
            for (int c = 0; c < count; c++)
            {
                Collider obstacle = overlaps[c];
                if (obstacle is CharacterController || roomColliders.Contains(obstacle)) continue;
                if (NpcRegistry.IsNpcBody(obstacle.transform)) continue;
                if (NpcPlayer.Pilot != null && obstacle.transform.IsChildOf(NpcPlayer.Pilot.transform)) continue;
                if (stairs.TryGetValue(obstacle.transform, out Guid fid) && runFlights.Contains(fid)) continue;
                if (obstacle.name.StartsWith("StaicasePlayerCollision", StringComparison.OrdinalIgnoreCase) ||
                    obstacle.name.StartsWith("StaircasePlayerCollision", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (crossing != null && obstacle.transform.IsChildOf(crossing.transform)) continue;
                if (IsAirlockGateCollider(snap, obstacle)) continue;
                Door? swing = obstacle.GetComponentInParent<Door>(true);
                if (swing != null && NpcDoors.IsSwingingGate(swing)) continue;
                if (RoomColliderIndex.IsSmallIgnorableObstacle(obstacle) || RoomColliderIndex.IsMovableCrate(obstacle)) continue;
                // Ignore walkable floor/terrain decks at or below step-height of the walker's feet on the stair.
                bool isFloorSlab = floors.Contains(obstacle.transform) || terrainFloors.Contains(obstacle.transform) ||
                                   (obstacle.transform.parent != null && floors.Contains(obstacle.transform.parent));
                if (isFloorSlab && (i == 0 || i == steps || obstacle.bounds.max.y <= p.y + walkerStep + 0.05f))
                    continue;
                return "Stair blocked by " + obstacle.name;
            }
            if (roomColliders.IntersectsCapsule(low, high, st.InverseTransformPoint(p), walkerRadius, crossing,
                ignoreCrates: true, ignoreAirlockGates: true))
                return $"Stair blocked by room content at {st.InverseTransformPoint(p):F2}";
        }
        return Mathf.Abs(prevY - to.y) <= 0.45f ? null : "Stair end elevation mismatch";
    }

    private void SampleAirlockExteriors(SpaceStation station, Snapshot snap, HashSet<int>? dirtyRooms = null)
    {
        Transform st = RequireStation();
        HashSet<Airlock> airlocks = [];
        foreach (Airlock al in station.GetComponentsInChildren<Airlock>(true))
        {
            if (al != null) airlocks.Add(al);
        }
        if (station.contentParent != null)
        {
            foreach (Airlock al in station.contentParent.GetComponentsInChildren<Airlock>(true))
            {
                if (al != null) airlocks.Add(al);
            }
        }

        Gate? dockDoor = station.Docker != null ? station.Docker.Door : null;
        float[] innerDepths = [0.55f, 0.80f, 1.05f, 1.35f];
        float[] outerDepths = [0.45f, 0.70f, 0.95f, 1.25f, 1.65f];
        float[] laterals = [0f, 0.25f, -0.25f];

        foreach (Airlock al in airlocks)
        {
            if (al.InnerDoor == null || al.OuterDoor == null || al.OuterDoor == dockDoor) continue;
            Vector3 innerWorld = al.InnerDoor.transform.position;
            Vector3 outerWorld = al.OuterDoor.transform.position;
            Vector3 outward = outerWorld - innerWorld;
            outward.y = 0f;
            if (outward.sqrMagnitude < 0.01f) continue;
            outward.Normalize();
            if (dirtyRooms != null && !AirlockTouchesDirtyRoom(snap, al, innerWorld, outward, dirtyRooms))
                continue;
            Vector3 right = new(outward.z, 0f, -outward.x);

            // 1. Airlock chamber node (NodeType.Ground, IsOutdoor = false): sits between InnerDoor and OuterDoor.
            Vector3 chamberWorld = NpcDoors.ChamberCenter(al);
            if (GroundNear(chamberWorld, innerWorld.y, 0.55f, 0.65f, out float chY, out Vector3 chNormal, out _))
            {
                chamberWorld.y = chY;
            }
            else if (ProbeExteriorTerrain(chamberWorld, innerWorld.y, 0.55f, 0.65f, out chY, out chNormal, out _))
            {
                chamberWorld.y = chY;
            }
            else
            {
                chamberWorld.y = innerWorld.y;
                chNormal = Vector3.up;
            }
            Vector3 chamberLocal = QuantizeFeet(st.InverseTransformPoint(chamberWorld));
            int chamberIdx = FindCoincidentNode(snap, chamberLocal, 0.40f, 0.30f);
            if (chamberIdx >= 0)
            {
                snap.Nodes[chamberIdx].Pinned = true;
                snap.Nodes[chamberIdx].Kind = NodeKind.DoorApproach;
                snap.Nodes[chamberIdx].IsOutdoor = false;
            }
            else
            {
                chamberIdx = ForceInsertNode(snap, Guid.Empty, 9490, FindRoomIndex(snap, chamberWorld), chamberLocal,
                    st.InverseTransformDirection(chNormal).normalized, NodeKind.DoorApproach, ClearanceRank.Preferred, pinned: true);
                snap.Nodes[chamberIdx].IsOutdoor = false;
            }

            if (chamberIdx >= 0)
            {
                airlockChambers.Add(chamberIdx);
            }
            // 2. Indoor approach node on the interior side of InnerDoor (NodeType.Ground, IsOutdoor = false).
            int innerIdx = -1;
            for (int d = 0; d < innerDepths.Length && innerIdx < 0; d++)
            {
                for (int l = 0; l < laterals.Length && innerIdx < 0; l++)
                {
                    Vector3 candWorld = innerWorld - outward * innerDepths[d] + right * laterals[l];
                    if (!GroundNear(candWorld, innerWorld.y, 0.55f, 0.65f, out float hitY, out Vector3 normal, out _))
                        continue;
                    candWorld.y = hitY;
                    Vector3 settledLocal = QuantizeFeet(st.InverseTransformPoint(candWorld));
                    ClearanceRank rank = EvaluateClearance(candWorld, settledLocal, crossingGate: al.InnerDoor);
                    if (rank == ClearanceRank.Blocked) continue;

                    int existing = FindCoincidentNode(snap, settledLocal, 0.55f, 0.30f);
                    if (existing >= 0)
                    {
                        snap.Nodes[existing].Pinned = true;
                        snap.Nodes[existing].IsOutdoor = false;
                        innerIdx = existing;
                    }
                    else
                    {
                        innerIdx = ForceInsertNode(snap, Guid.Empty, 9495, FindRoomIndex(snap, candWorld), settledLocal,
                            st.InverseTransformDirection(normal).normalized, NodeKind.DoorApproach, rank, pinned: true);
                        snap.Nodes[innerIdx].IsOutdoor = false;
                    }
                }
            }

            if (innerIdx >= 0)
            {
                airlockInners.Add(innerIdx);
            }
            // 3. Exterior approach node on the space side of OuterDoor (NodeType.Outdoor, IsOutdoor = true).
            int outerIdx = -1;
            for (int d = 0; d < outerDepths.Length && outerIdx < 0; d++)
            {
                for (int l = 0; l < laterals.Length && outerIdx < 0; l++)
                {
                    Vector3 candWorld = outerWorld + outward * outerDepths[d] + right * laterals[l];
                    bool hitFloor = GroundNear(candWorld, outerWorld.y, 0.55f, 0.65f, out float hitY, out Vector3 normal, out _);
                    if (!hitFloor)
                    {
                        if (!ProbeExteriorTerrain(candWorld, outerWorld.y, 0.55f, 0.85f, out hitY, out normal, out Transform? tCol))
                            continue;
                        if (tCol != null) terrainFloors.Add(tCol);
                    }

                    candWorld.y = hitY;
                    if (FindRoomIndex(snap, candWorld) >= 0) continue;
                    Vector3 settledLocal = QuantizeFeet(st.InverseTransformPoint(candWorld));
                    ClearanceRank rank = EvaluateClearance(candWorld, settledLocal, crossingGate: al.OuterDoor);
                    if (rank == ClearanceRank.Blocked) continue;

                    int existing = FindCoincidentNode(snap, settledLocal, 0.50f, 0.30f);
                    if (existing >= 0)
                    {
                        snap.Nodes[existing].Pinned = true;
                        snap.Nodes[existing].IsOutdoor = true;
                        if (!snap.OutdoorEntries.Contains(existing)) snap.OutdoorEntries.Add(existing);
                        outerIdx = existing;
                    }
                    else
                    {
                        outerIdx = ForceInsertNode(snap, Guid.Empty, 9500, -1, settledLocal,
                            st.InverseTransformDirection(normal).normalized, NodeKind.DoorApproach, rank, pinned: true);
                        snap.Nodes[outerIdx].IsOutdoor = true;
                        snap.OutdoorEntries.Add(outerIdx);
                    }
                }
            }

            // 4. Link indoor <-> chamber (InnerDoor) and chamber <-> exterior (OuterDoor).
            if (innerIdx >= 0 && chamberIdx >= 0 && innerIdx != chamberIdx)
            {
                airlockChains.Add((innerIdx, chamberIdx, al.InnerDoor));
            }
            if (chamberIdx >= 0 && outerIdx >= 0 && chamberIdx != outerIdx)
            {
                airlockChains.Add((chamberIdx, outerIdx, al.OuterDoor));
            }
        }

        // On stations with EVA airlocks, exterior walkways, exterior stairs, and landings sit outside
        // every indoor Room (RoomIndex < 0). Mark them IsOutdoor before SampleExteriorTerrain and linking
        // so regular links and ReachState.OutdoorUsable stay strictly separated from indoor rooms.
        if (dirtyRooms == null && snap.OutdoorEntries.Count > 0)
        {
            for (int i = 0; i < snap.Nodes.Count; i++)
            {
                GeneratedNode n = snap.Nodes[i];
                if (n.IsOutdoor || n.RoomIndex >= 0 || n.Kind == NodeKind.DockEntry) continue;
                if (airlockChambers.Contains(i) || airlockInners.Contains(i)) continue;
                n.IsOutdoor = true;
            }
        }
    }

    private static bool AirlockTouchesDirtyRoom(Snapshot snap, Airlock al, Vector3 innerWorld,
        Vector3 outward, HashSet<int> dirtyRooms)
    {
        return dirtyRooms.Contains(FindRoomIndex(snap, innerWorld)) ||
               dirtyRooms.Contains(FindRoomIndex(snap, innerWorld - outward * 0.65f)) ||
               dirtyRooms.Contains(FindRoomIndex(snap, innerWorld - outward * 1.25f)) ||
               dirtyRooms.Contains(FindRoomIndex(snap, NpcDoors.ChamberCenter(al)));
    }

    private bool SampleExteriorTerrainSliced(SpaceStation station, Snapshot snap, BuildJob job, long sliceStart, double budgetMs)
    {
        Transform st = RequireStation();
        if (!job.TerrainInitialized)
        {
            job.TerrainInitialized = true;
            float minSeedY = float.PositiveInfinity;
            for (int i = 0; i < exteriorStairLandings.Count; i++)
            {
                int idx = exteriorStairLandings[i];
                if (idx < 0 || idx >= snap.Nodes.Count) continue;
                GeneratedNode n = snap.Nodes[idx];
                if (n.LocalFeet.y < minSeedY) minSeedY = n.LocalFeet.y;
                Vector2Int cell = new(Mathf.FloorToInt(n.LocalFeet.x / Tile), Mathf.FloorToInt(n.LocalFeet.z / Tile));
                if (job.TerrainAccepted.Add(cell)) job.TerrainQueue.Enqueue((idx, n.LocalFeet, 0));
            }
            for (int i = 0; i < snap.OutdoorEntries.Count; i++)
            {
                int idx = snap.OutdoorEntries[i];
                if (idx < 0 || idx >= snap.Nodes.Count) continue;
                GeneratedNode n = snap.Nodes[idx];
                if (n.LocalFeet.y < minSeedY) minSeedY = n.LocalFeet.y;
                Vector2Int cell = new(Mathf.FloorToInt(n.LocalFeet.x / Tile), Mathf.FloorToInt(n.LocalFeet.z / Tile));
                if (job.TerrainAccepted.Add(cell)) job.TerrainQueue.Enqueue((idx, n.LocalFeet, 0));
            }
            if (job.TerrainQueue.Count == 0) return true;

            float fMinX = float.PositiveInfinity, fMaxX = float.NegativeInfinity;
            float fMinZ = float.PositiveInfinity, fMaxZ = float.NegativeInfinity;
            int fenceCount = 0;
            float fenceMaxY = minSeedY + 3.5f;
            EncapsulateFenceBounds(station.transform, st, fenceMaxY, ref fMinX, ref fMaxX, ref fMinZ, ref fMaxZ, ref fenceCount);
            if (station.contentParent != null)
            {
                EncapsulateFenceBounds(station.contentParent.transform, st, fenceMaxY, ref fMinX, ref fMaxX, ref fMinZ, ref fMaxZ, ref fenceCount);
            }
            if (fenceCount >= 4)
            {
                const float fenceMargin = 0.5f;
                job.TerrainMinX = fMinX - fenceMargin;
                job.TerrainMaxX = fMaxX + fenceMargin;
                job.TerrainMinZ = fMinZ - fenceMargin;
                job.TerrainMaxZ = fMaxZ + fenceMargin;
            }
            else
            {
                float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
                float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
                for (int i = 0; i < snap.Nodes.Count; i++)
                {
                    Vector3 p = snap.Nodes[i].LocalFeet;
                    if (p.x < minX) minX = p.x;
                    if (p.x > maxX) maxX = p.x;
                    if (p.z < minZ) minZ = p.z;
                    if (p.z > maxZ) maxZ = p.z;
                }
                const float expand = 12f;
                job.TerrainMinX = minX - expand;
                job.TerrainMaxX = maxX + expand;
                job.TerrainMinZ = minZ - expand;
                job.TerrainMaxZ = maxZ + expand;
            }
        }

        const int maxTerrainNodes = 650;
        const int maxDepth = 40;
        (int dx, int dz)[] dirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        int popped = 0;

        while (job.TerrainQueue.Count > 0 && job.TerrainAdded < maxTerrainNodes)
        {
            var (curIdx, curLocal, depth) = job.TerrainQueue.Dequeue();
            popped++;
            if (depth >= maxDepth) continue;
            GeneratedNode curNode = snap.Nodes[curIdx];

            for (int d = 0; d < dirs.Length && job.TerrainAdded < maxTerrainNodes; d++)
            {
                Vector3 nextLocal = new(curLocal.x + dirs[d].dx * Tile, curLocal.y, curLocal.z + dirs[d].dz * Tile);
                if (nextLocal.x < job.TerrainMinX || nextLocal.x > job.TerrainMaxX ||
                    nextLocal.z < job.TerrainMinZ || nextLocal.z > job.TerrainMaxZ) continue;
                Vector2Int cell = new(Mathf.FloorToInt(nextLocal.x / Tile), Mathf.FloorToInt(nextLocal.z / Tile));
                if (job.TerrainAccepted.Contains(cell) || job.TerrainBlocked.Contains(cell)) continue;

                Vector3 candWorld = st.TransformPoint(nextLocal);
                if (!ProbeExteriorTerrain(candWorld, candWorld.y, 0.55f, 0.55f, out float hitY, out Vector3 normal, out Transform? tCol))
                    continue;
                if (tCol == null || floors.Contains(tCol)) continue;

                candWorld.y = hitY;
                int hitRoom = FindRoomIndex(snap, candWorld);
                if (hitRoom >= 0 && RoomHasModuleFloorNodes(snap, hitRoom)) { job.TerrainBlocked.Add(cell); continue; }
                if (IsUnderLowStair(candWorld)) { job.TerrainBlocked.Add(cell); continue; }
                Vector3 hitLocal = QuantizeFeet(st.InverseTransformPoint(candWorld));
                if (Mathf.Abs(hitLocal.y - curLocal.y) > 0.45f) continue;
                if (FindCoincidentNode(snap, hitLocal, 0.75f, 0.65f) >= 0) { job.TerrainBlocked.Add(cell); continue; }

                ClearanceRank rank = EvaluateClearance(candWorld, hitLocal, crossingGate: null);
                if (rank == ClearanceRank.Blocked) { job.TerrainBlocked.Add(cell); continue; }

                terrainFloors.Add(tCol);
                GeneratedNode probe = new() { LocalFeet = hitLocal, Kind = NodeKind.Flat, IsOutdoor = true, IsTerrain = true };
                if (!CanWalkBothWays(snap, curNode, probe)) continue;

                job.TerrainAccepted.Add(cell);
                int idx = ForceInsertNode(snap, Guid.Empty, 9600 + job.TerrainAdded, -1, hitLocal,
                    st.InverseTransformDirection(normal).normalized, NodeKind.Flat, rank, pinned: false);
                snap.Nodes[idx].IsOutdoor = true;
                snap.Nodes[idx].IsTerrain = true;
                job.TerrainAdded++;
                job.TerrainQueue.Enqueue((idx, hitLocal, depth + 1));
            }

            if ((popped & 3) == 0 && ElapsedMs(sliceStart) >= budgetMs) return false;
        }
        return true;
    }

    private void SampleExteriorTerrain(SpaceStation station, Snapshot snap)
    {
        // Seed only from ground-level exterior stair landings and airlock exterior entries
        // (never from elevated walkway/balcony tiles above terrain).
        Queue<(int NodeIdx, Vector3 Local, int Depth)> queue = new();
        HashSet<Vector2Int> accepted = [];
        HashSet<Vector2Int> cellBlocked = [];

        float minSeedY = float.PositiveInfinity;
        for (int i = 0; i < exteriorStairLandings.Count; i++)
        {
            int idx = exteriorStairLandings[i];
            if (idx < 0 || idx >= snap.Nodes.Count) continue;
            GeneratedNode n = snap.Nodes[idx];
            if (n.LocalFeet.y < minSeedY) minSeedY = n.LocalFeet.y;
            Vector2Int cell = new(Mathf.FloorToInt(n.LocalFeet.x / Tile), Mathf.FloorToInt(n.LocalFeet.z / Tile));
            if (accepted.Add(cell)) queue.Enqueue((idx, n.LocalFeet, 0));
        }
        for (int i = 0; i < snap.OutdoorEntries.Count; i++)
        {
            int idx = snap.OutdoorEntries[i];
            if (idx < 0 || idx >= snap.Nodes.Count) continue;
            GeneratedNode n = snap.Nodes[idx];
            if (n.LocalFeet.y < minSeedY) minSeedY = n.LocalFeet.y;
            Vector2Int cell = new(Mathf.FloorToInt(n.LocalFeet.x / Tile), Mathf.FloorToInt(n.LocalFeet.z / Tile));
            if (accepted.Add(cell)) queue.Enqueue((idx, n.LocalFeet, 0));
        }
        if (queue.Count == 0) return;

        Transform st = RequireStation();
        float fMinX = float.PositiveInfinity, fMaxX = float.NegativeInfinity;
        float fMinZ = float.PositiveInfinity, fMaxZ = float.NegativeInfinity;
        int fenceCount = 0;
        float fenceMaxY = minSeedY + 3.5f;
        EncapsulateFenceBounds(station.transform, st, fenceMaxY, ref fMinX, ref fMaxX, ref fMinZ, ref fMaxZ, ref fenceCount);
        if (station.contentParent != null)
        {
            EncapsulateFenceBounds(station.contentParent.transform, st, fenceMaxY, ref fMinX, ref fMaxX, ref fMinZ, ref fMaxZ, ref fenceCount);
        }

        float minX, maxX, minZ, maxZ;
        if (fenceCount >= 4)
        {
            // Keep terrain BFS inside the fenced play area (tiny margin for fence-adjacent tiles).
            const float fenceMargin = 0.5f;
            minX = fMinX - fenceMargin;
            maxX = fMaxX + fenceMargin;
            minZ = fMinZ - fenceMargin;
            maxZ = fMaxZ + fenceMargin;
        }
        else
        {
            minX = float.PositiveInfinity;
            maxX = float.NegativeInfinity;
            minZ = float.PositiveInfinity;
            maxZ = float.NegativeInfinity;
            for (int i = 0; i < snap.Nodes.Count; i++)
            {
                Vector3 p = snap.Nodes[i].LocalFeet;
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.z > maxZ) maxZ = p.z;
            }
            const float expand = 12f;
            minX -= expand;
            maxX += expand;
            minZ -= expand;
            maxZ += expand;
        }

        const int maxTerrainNodes = 650;
        const int maxDepth = 40;
        int added = 0;
        (int dx, int dz)[] dirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];

        while (queue.Count > 0 && added < maxTerrainNodes)
        {
            var (curIdx, curLocal, depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;
            GeneratedNode curNode = snap.Nodes[curIdx];

            for (int d = 0; d < dirs.Length && added < maxTerrainNodes; d++)
            {
                Vector3 nextLocal = new(curLocal.x + dirs[d].dx * Tile, curLocal.y, curLocal.z + dirs[d].dz * Tile);
                if (nextLocal.x < minX || nextLocal.x > maxX || nextLocal.z < minZ || nextLocal.z > maxZ) continue;
                Vector2Int cell = new(Mathf.FloorToInt(nextLocal.x / Tile), Mathf.FloorToInt(nextLocal.z / Tile));
                if (accepted.Contains(cell) || cellBlocked.Contains(cell)) continue;

                Vector3 candWorld = st.TransformPoint(nextLocal);
                if (!ProbeExteriorTerrain(candWorld, candWorld.y, 0.55f, 0.55f, out float hitY, out Vector3 normal, out Transform? tCol))
                {
                    continue;
                }
                if (tCol == null || floors.Contains(tCol)) continue;

                candWorld.y = hitY;
                int hitRoom = FindRoomIndex(snap, candWorld);
                if (hitRoom >= 0 && RoomHasModuleFloorNodes(snap, hitRoom)) { cellBlocked.Add(cell); continue; }
                if (IsUnderLowStair(candWorld)) { cellBlocked.Add(cell); continue; }
                Vector3 hitLocal = QuantizeFeet(st.InverseTransformPoint(candWorld));
                if (Mathf.Abs(hitLocal.y - curLocal.y) > 0.45f) continue;
                if (FindCoincidentNode(snap, hitLocal, 0.75f, 0.65f) >= 0) { cellBlocked.Add(cell); continue; }

                ClearanceRank rank = EvaluateClearance(candWorld, hitLocal, crossingGate: null);
                if (rank == ClearanceRank.Blocked) { cellBlocked.Add(cell); continue; }

                // Register terrain collider before passage validation so GroundNear recognizes it,
                // then require a walkable bidirectional step (blocks fences, cliffs, and drops).
                // Do not mark the cell permanently blocked when only the edge from curNode failed
                // (e.g. a support pillar between curNode and this cell); another neighbor may reach it.
                terrainFloors.Add(tCol);
                GeneratedNode probe = new() { LocalFeet = hitLocal, Kind = NodeKind.Flat, IsOutdoor = true, IsTerrain = true };
                if (!CanWalkBothWays(snap, curNode, probe)) continue;

                accepted.Add(cell);
                int idx = ForceInsertNode(snap, Guid.Empty, 9600 + added, -1, hitLocal,
                    st.InverseTransformDirection(normal).normalized, NodeKind.Flat, rank, pinned: false);
                snap.Nodes[idx].IsOutdoor = true;
                snap.Nodes[idx].IsTerrain = true;
                added++;
                queue.Enqueue((idx, hitLocal, depth + 1));
            }
        }
    }

    private static void EncapsulateFenceBounds(Transform root, Transform st, float maxLocalY,
        ref float minX, ref float maxX, ref float minZ, ref float maxZ, ref int count)
    {
        foreach (Collider col in root.GetComponentsInChildren<Collider>(false))
        {
            if (col == null || col.isTrigger) continue;
            if (!col.name.StartsWith("Fence", StringComparison.OrdinalIgnoreCase)) continue;
            Vector3 local = st.InverseTransformPoint(col.bounds.center);
            if (local.y > maxLocalY) continue;
            if (local.x < minX) minX = local.x;
            if (local.x > maxX) maxX = local.x;
            if (local.z < minZ) minZ = local.z;
            if (local.z > maxZ) maxZ = local.z;
            count++;
        }
    }

    private static void PruneDisconnectedTerrain(Snapshot snap, bool[] removed)
    {
        bool hasTerrain = false;
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            if (!removed[i] && snap.Nodes[i].IsTerrain) { hasTerrain = true; break; }
        }
        if (!hasTerrain) return;

        int count = snap.Nodes.Count;
        List<int>[] adj = new List<int>[count];
        for (int i = 0; i < count; i++) adj[i] = [];
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            if (link.A < 0 || link.B < 0 || removed[link.A] || removed[link.B]) continue;
            adj[link.A].Add(link.B);
            adj[link.B].Add(link.A);
        }

        bool[] reached = new bool[count];
        Queue<int> q = new();
        for (int i = 0; i < count; i++)
        {
            if (removed[i] || snap.Nodes[i].IsTerrain) continue;
            reached[i] = true;
            q.Enqueue(i);
        }
        while (q.Count > 0)
        {
            int cur = q.Dequeue();
            foreach (int next in adj[cur])
            {
                if (reached[next]) continue;
                reached[next] = true;
                q.Enqueue(next);
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (!removed[i] && snap.Nodes[i].IsTerrain && !reached[i]) removed[i] = true;
        }
    }

    private bool CrossesAirlockBetween(Snapshot snap, Vector3 worldA, Vector3 worldB)
    {
        for (int i = 0; i < snap.Gates.Count; i++)
        {
            GateEntry ge = snap.Gates[i];
            if (!ge.IsAirlock || ge.Gate == null || ge.Frame == null) continue;
            if (NavProbe.CrossesPassagePlane(ge.Gate, worldA, worldB, ge.Frame.forward)) return true;
        }
        return false;
    }

    private static bool RoomHasModuleFloorNodes(Snapshot snap, int roomIndex)
    {
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            GeneratedNode n = snap.Nodes[i];
            if (n.RoomIndex == roomIndex && n.Kind is NodeKind.Flat or NodeKind.DoorApproach or NodeKind.DockEntry && !n.IsOutdoor)
                return true;
        }
        return false;
    }

    private bool ProbeExteriorTerrain(Vector3 worldPos, float expectedY, float upMargin, float downMargin,
        out float hitY, out Vector3 normal, out Transform? hitTransform)
    {
        hitY = expectedY;
        normal = Vector3.up;
        hitTransform = null;

        int count = Physics.RaycastNonAlloc(new Vector3(worldPos.x, expectedY + upMargin, worldPos.z), Vector3.down,
            support, upMargin + downMargin, NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        if (count == support.Length) return false;

        float bestDiff = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = support[i];
            if (hit.normal.y < minWalkableNormalY) continue;
            Collider col = hit.collider;
            if (col is CharacterController || NpcRegistry.IsNpcBody(col.transform) ||
                (NpcPlayer.Pilot != null && col.transform.IsChildOf(NpcPlayer.Pilot.transform))) continue;
            if (col.name.StartsWith("Fence", StringComparison.OrdinalIgnoreCase)) continue;
            float diff = Mathf.Abs(hit.point.y - expectedY);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                hitY = hit.point.y;
                normal = hit.normal;
                hitTransform = col.transform;
                found = true;
            }
        }
        return found;
    }

    private void PruneAndFinalize(Snapshot snap, bool[] removed)
    {
        int count = snap.Nodes.Count;
        int[] remap = new int[count];
        List<GeneratedNode> kept = new(count);
        int pruned = 0;
        for (int i = 0; i < count; i++)
        {
            if (removed[i])
            {
                remap[i] = -1;
                pruned++;
                continue;
            }
            remap[i] = kept.Count;
            GeneratedNode node = snap.Nodes[i];
            node.Index = kept.Count;
            node.GraphNode = new NavGraph.Node
            {
                Id = NextNodeId(),
                Owner = snap.StationName,
                LocalPos = node.LocalFeet + Vector3.up * NavGraph.NodeHoverHeight,
                Type = node.IsOutdoor ? NodeType.Outdoor : (node.Kind == NodeKind.Stair ? NodeType.Stair : NodeType.Ground),
                Bundled = false,
                TemplateTransform = stationTransform
            };
            kept.Add(node);
        }

        List<GeneratedLink> keptLinks = new(snap.Links.Count);
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            if (link.A < 0 || link.B < 0) continue;
            int na = remap[link.A];
            int nb = remap[link.B];
            if (na < 0 || nb < 0 || na == nb) continue;
            link.A = na;
            link.B = nb;
            keptLinks.Add(link);
        }

        List<int> keptDock = [];
        for (int i = 0; i < snap.DockEntries.Count; i++)
        {
            int nd = remap[snap.DockEntries[i]];
            if (nd >= 0 && !keptDock.Contains(nd)) keptDock.Add(nd);
        }
        List<int> keptOutdoor = [];
        for (int i = 0; i < snap.OutdoorEntries.Count; i++)
        {
            int no = remap[snap.OutdoorEntries[i]];
            if (no >= 0 && !keptOutdoor.Contains(no)) keptOutdoor.Add(no);
        }

        snap.Nodes.Clear();
        snap.Nodes.AddRange(kept);
        snap.NodesById.Clear();
        snap.Adjacency.Clear();
        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            snap.Rooms[i].NodeCount = 0;
        }
        for (int i = 0; i < kept.Count; i++)
        {
            GeneratedNode n = kept[i];
            snap.NodesById[n.GraphNode.Id] = n;
            snap.Adjacency.Add([]);
            if (n.RoomIndex >= 0 && n.RoomIndex < snap.Rooms.Count)
            {
                RoomStatus rs = snap.Rooms[n.RoomIndex];
                rs.NodeCount++;
            }
        }
        snap.Links.Clear();
        snap.Links.AddRange(keptLinks);
        snap.DockEntries.Clear();
        snap.DockEntries.AddRange(keptDock);
        snap.OutdoorEntries.Clear();
        snap.OutdoorEntries.AddRange(keptOutdoor);
        snap.PrunedNodeCount = pruned;

        if (kept.Count > 0)
        {
            Vector3 min = kept[0].LocalFeet;
            Vector3 max = min;
            for (int i = 1; i < kept.Count; i++)
            {
                min = Vector3.Min(min, kept[i].LocalFeet);
                max = Vector3.Max(max, kept[i].LocalFeet);
            }
            for (int i = 0; i < snap.Gates.Count; i++)
            {
                Vector3 g = snap.Gates[i].LocalOrigin;
                min = Vector3.Min(min, g);
                max = Vector3.Max(max, g);
            }
            snap.BoundsMinLocal = min;
            snap.BoundsMaxLocal = max;
            snap.HasBounds = true;
        }
    }

    private bool ValidateDirectedPassage(Snapshot snap, GeneratedNode a, GeneratedNode b,
        out Gate[]? gates, out bool isDoor, out bool isAirlock, out string? failReason, Gate? doorway = null)
    {
        gates = null;
        isDoor = false;
        isAirlock = false;
        failReason = null;

        if (a.IsOutdoor != b.IsOutdoor)
        {
            failReason = "Crosses indoor/outdoor boundary";
            return false;
        }

        Transform st = RequireStation();
        Vector3 worldA = st.TransformPoint(a.LocalFeet);
        Vector3 worldB = st.TransformPoint(b.LocalFeet);

        tempCrossedGates.Clear();
        GatherNearbyGates(snap, (a.LocalFeet + b.LocalFeet) * 0.5f, tempGatesNear);
        Gate? crossingGate = null;

        for (int i = 0; i < tempGatesNear.Count; i++)
        {
            GateEntry ge = tempGatesNear[i];
            if (ge.Gate == null) continue;
            bool plane = NavProbe.CrossesPassagePlane(ge.Gate, worldA, worldB, ge.Frame.forward);
            if (!plane)
            {
                if (!ge.Linked && NavProbe.SegmentCrossesGate(ge.Gate, worldA + Vector3.up * 0.5f,
                    worldB + Vector3.up * 0.5f, walkerRadius))
                {
                    failReason = "Clips unlinked gate " + ge.Gate.name;
                    return false;
                }
                continue;
            }
            if (ge.IsAirlock)
            {
                isAirlock = true;
                failReason = "Crosses airlock gate";
                return false;
            }
            isDoor = true;
            if (ge.Gate != doorway || crossingGate != null)
            {
                failReason = "Use the doorway approaches";
                return false;
            }
            Vector3 localStart = ge.Frame.InverseTransformPoint(worldA);
            Vector3 localEnd = ge.Frame.InverseTransformPoint(worldB);
            if (!AcrossDoor(localStart, localEnd, walkerRadius, ge.ClearHalfWidth))
            {
                failReason = "Doorway off-center or grazing jamb";
                return false;
            }
            crossingGate = ge.Gate;
            tempCrossedGates.Add(ge.Gate);
        }

        if (doorway != null && crossingGate != doorway)
        {
            failReason = "Door approaches do not cross the doorway";
            return false;
        }

        if (tempCrossedGates.Count > 0) gates = tempCrossedGates.ToArray();

        float dist = Vector3.Distance(worldA, worldB);
        bool rampPair = a.Kind == NodeKind.Ramp || b.Kind == NodeKind.Ramp || a.IsOutdoor || b.IsOutdoor;
        bool stairLandingPair = a.Kind == NodeKind.Stair || b.Kind == NodeKind.Stair;
        // Fast midpoint check first to reject wall-piercing edges cheaply.
        Vector3 midWorld = (worldA + worldB) * 0.5f;
        float midExpectedY = rampPair ? (worldA.y + worldB.y) * 0.5f : midWorld.y;
        if (!GroundNear(midWorld, midExpectedY, 0.30f, 0.30f, out float midY, out _, out _))
        {
            failReason = "Missing floor at midpoint";
            return false;
        }
        midWorld.y = midY;
        Vector3 midLocal = st.InverseTransformPoint(midWorld);
        if (IsBlockedByCapsule(snap, midWorld, midLocal, walkerRadius, crossingGate,
            ignoreCrates: stairLandingPair, ignoreAirlockGates: stairLandingPair))
        {
            failReason = "Blocked at midpoint";
            return false;
        }

        float stepSize = isDoor || rampPair ? 0.16f : 0.22f;
        int steps = Mathf.CeilToInt(dist / stepSize) | 1;
        float previousY = worldA.y;
        float maxStep = rampPair ? Mathf.Max(0.24f, walkerStep + 0.05f) : 0.15f;

        for (int i = 1; i < steps; i++)
        {
            float t = (float)i / steps;
            Vector3 pWorld = Vector3.Lerp(worldA, worldB, t);
            float expectedY = rampPair ? Mathf.Lerp(worldA.y, worldB.y, t) : previousY;
            if (!GroundNear(pWorld, expectedY, 0.28f, 0.28f, out float py, out _, out _))
            {
                failReason = "Missing floor";
                return false;
            }
            if (Mathf.Abs(py - previousY) > maxStep)
            {
                failReason = "Step too high";
                return false;
            }
            pWorld.y = py;
            Vector3 pLocal = st.InverseTransformPoint(pWorld);
            if (IsBlockedByCapsule(snap, pWorld, pLocal, walkerRadius, crossingGate,
                ignoreCrates: stairLandingPair, ignoreAirlockGates: stairLandingPair))
            {
                failReason = "Body blocked";
                return false;
            }
            previousY = py;
        }

        if (Mathf.Abs(worldB.y - previousY) > maxStep)
        {
            failReason = "Final step too high";
            return false;
        }
        return true;
    }

    private Gate[]? FindGatesBetween(Snapshot snap, Vector3 localA, Vector3 localB, out bool isDoor, out bool isAirlock)
    {
        isDoor = false;
        isAirlock = false;
        Transform st = RequireStation();
        Vector3 worldA = st.TransformPoint(localA);
        Vector3 worldB = st.TransformPoint(localB);
        tempCrossedGates.Clear();
        GatherNearbyGates(snap, (localA + localB) * 0.5f, tempGatesNear);
        for (int i = 0; i < tempGatesNear.Count; i++)
        {
            GateEntry ge = tempGatesNear[i];
            if (ge.Gate == null) continue;
            if (!NavProbe.CrossesPassagePlane(ge.Gate, worldA, worldB, ge.Frame.forward)) continue;
            if (ge.IsAirlock) isAirlock = true;
            else isDoor = true;
            tempCrossedGates.Add(ge.Gate);
        }
        return tempCrossedGates.Count > 0 ? tempCrossedGates.ToArray() : null;
    }

    private bool GroundNear(Vector3 worldPos, float expectedY, float upMargin, float downMargin,
        out float hitY, out Vector3 normal, out bool isRamp)
    {
        hitY = expectedY;
        normal = Vector3.up;
        isRamp = false;

        float originY = expectedY + upMargin;
        float distance = upMargin + downMargin;
        int count = Physics.RaycastNonAlloc(new Vector3(worldPos.x, originY, worldPos.z), Vector3.down,
            support, distance, NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        if (count == support.Length) return false;

        float bestDiff = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = support[i];
            if (hit.normal.y < minWalkableNormalY) continue;
            Transform t = hit.collider.transform;
            if (!floors.Contains(t) && !terrainFloors.Contains(t)) continue;
            float diff = Mathf.Abs(hit.point.y - expectedY);
            bool ramp = slopes.Contains(t) || IsWalkableSlope(hit.normal, minWalkableNormalY);
            if (diff > bestDiff || diff == bestDiff &&
                (hit.normal.y < normal.y || hit.normal.y == normal.y && (!ramp || isRamp))) continue;
            bestDiff = diff;
            hitY = hit.point.y;
            normal = hit.normal;
            isRamp = ramp;
            found = true;
        }
        if (found) return true;

        // Fallback for chamfered corner-window slabs or tile seams at the exact expected deck height.
        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = support[i];
            if (hit.normal.y < FlatNormalMinY) continue;
            Collider col = hit.collider;
            if (col is CharacterController || NpcRegistry.IsNpcBody(col.transform) ||
                (NpcPlayer.Pilot != null && col.transform.IsChildOf(NpcPlayer.Pilot.transform))) continue;
            if (col.name.StartsWith("Fence", StringComparison.OrdinalIgnoreCase)) continue;
            float diff = Mathf.Abs(hit.point.y - expectedY);
            if (diff > 0.08f || diff >= bestDiff) continue;
            bestDiff = diff;
            hitY = hit.point.y;
            normal = hit.normal;
            isRamp = false;
            found = true;
        }
        return found;
    }

    private ClearanceRank EvaluateClearance(Vector3 worldPos, Vector3 localPos, Gate? crossingGate)
    {
        // Test preferred radius first: most open tiles pass in a single physics overlap query.
        if (!IsBlockedByCapsule(null, worldPos, localPos, walkerRadius + PreferredMargin, crossingGate))
            return ClearanceRank.Preferred;
        return IsBlockedByCapsule(null, worldPos, localPos, walkerRadius, crossingGate)
            ? ClearanceRank.Blocked
            : ClearanceRank.Strict;
    }

    private bool IsBlockedByCapsule(Snapshot? snap, Vector3 worldPos, Vector3 localPos, float radius, Gate? crossingGate,
        bool ignoreCrates = false, bool ignoreAirlockGates = false)
    {
        // Stay below walkerStep so 0.06 m carpets/thresholds and gentle terrain curvature do not read as walls.
        float bottomOffset = radius + Mathf.Clamp(walkerStep * 0.65f, 0.10f, 0.15f);
        float topOffset = Mathf.Max(bottomOffset + 0.05f, walkerHeight - radius + walkerSkin);
        Vector3 worldBottom = new(worldPos.x, worldPos.y + bottomOffset, worldPos.z);
        Vector3 worldTop = new(worldPos.x, worldPos.y + topOffset, worldPos.z);

        int count = Physics.OverlapCapsuleNonAlloc(worldBottom, worldTop, radius, overlaps,
            NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        if (count == overlaps.Length) return true;
        for (int i = 0; i < count; i++)
        {
            Collider c = overlaps[i];
            if (c is CharacterController || roomColliders.Contains(c)) continue;
            if (NpcRegistry.IsNpcBody(c.transform)) continue;
            if (NpcPlayer.Pilot != null && c.transform.IsChildOf(NpcPlayer.Pilot.transform)) continue;
            if (crossingGate != null && c.transform.IsChildOf(crossingGate.transform))
                continue;
            if (ignoreAirlockGates && IsAirlockGateCollider(snap, c)) continue;
            Door? swing = c.GetComponentInParent<Door>(true);
            if (swing != null && NpcDoors.IsSwingingGate(swing)) continue;
            if (RoomColliderIndex.IsSmallIgnorableObstacle(c)) continue;
            if (ignoreCrates && RoomColliderIndex.IsMovableCrate(c)) continue;
            // A floor deck whose top is within walkerStep of the feet is a walkable step, not a wall.
            if (floors.Contains(c.transform) && c.bounds.max.y <= worldPos.y + walkerStep + 0.02f) continue;
            return true;
        }

        return roomColliders.IntersectsCapsule(worldBottom, worldTop, localPos, radius, crossingGate, ignoreCrates, ignoreAirlockGates);
    }

    private bool IsAirlockGateCollider(Snapshot? snap, Collider col)
    {
        Transform t = col.transform;
        if (t.GetComponentInParent<Airlock>(true) != null) return true;
        Gate? parentGate = t.GetComponentInParent<Gate>(true);
        if (parentGate != null && IsStationAirlockGate(parentGate)) return true;
        if (snap == null) return false;
        for (int i = 0; i < snap.Gates.Count; i++)
        {
            GateEntry ge = snap.Gates[i];
            if (!ge.IsAirlock || ge.Gate == null) continue;
            if (t.IsChildOf(ge.Gate.transform)) return true;
        }
        return false;
    }

    private bool IsUnderLowStair(Vector3 worldFeet)
    {
        float headroom = Mathf.Max(walkerHeight + 0.75f, 1.75f);
        for (int i = 0; i < flights.Count; i++)
        {
            StairLayout.Flight f = flights[i];
            if (StationNavLayout.IsUnderLowStair(worldFeet, f.Center, f.Forward, headroom, walkerRadius))
                return true;
        }

        // General overhead standing-headroom check: reject cramped pockets under low horizontal
        // stair mid-landings or slabs (e.g. y = 1.25 m) while clearing 1.81 m ship ceilings.
        const float headRadius = 0.12f;
        Vector3 headLow = new(worldFeet.x, worldFeet.y + 1.05f, worldFeet.z);
        Vector3 headHigh = new(worldFeet.x, worldFeet.y + headroom - headRadius, worldFeet.z);
        int count = Physics.OverlapCapsuleNonAlloc(headLow, headHigh, headRadius, overlaps,
            NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            Collider c = overlaps[i];
            if (c is CharacterController || roomColliders.Contains(c)) continue;
            if (NpcRegistry.IsNpcBody(c.transform)) continue;
            if (NpcPlayer.Pilot != null && c.transform.IsChildOf(NpcPlayer.Pilot.transform)) continue;
            if (c.GetComponentInParent<Gate>() != null || c.GetComponentInParent<Airlock>() != null ||
                c.GetComponentInParent<Docker>() != null) continue;
            Door? swing = c.GetComponentInParent<Door>();
            if (swing != null && NpcDoors.IsSwingingGate(swing)) continue;
            if (RoomColliderIndex.IsMovableCrate(c)) continue;
            // Only structural overhead slabs/stairs/ceilings (outside Room.ContentParent furniture).
            if (floors.Contains(c.transform) || stairs.ContainsKey(c.transform) ||
                (c.transform.parent != null && (floors.Contains(c.transform.parent) || stairs.ContainsKey(c.transform.parent))) ||
                c.name.StartsWith("BlockFloor", StringComparison.OrdinalIgnoreCase) ||
                c.name.StartsWith("BlockStairs", StringComparison.OrdinalIgnoreCase) ||
                c.name.StartsWith("BlockCeil", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private bool InsideDoorThreshold(Snapshot snap, Vector3 localPos)
    {
        GatherNearbyGates(snap, localPos, tempGatesNear);
        for (int i = 0; i < tempGatesNear.Count; i++)
        {
            GateEntry ge = tempGatesNear[i];
            if (!ge.Linked || ge.Gate == null) continue;
            Vector3 d = localPos - ge.LocalOrigin;
            if (Mathf.Abs(d.y) > 1.0f) continue;
            float along = Vector3.Dot(d, ge.LocalForward);
            float across = Vector3.Dot(d, ge.LocalRight);
            if (Mathf.Abs(along) < DoorSampleRejectDistZ && Mathf.Abs(across) < DoorSampleRejectDistX) return true;
        }
        return false;
    }

    private static int FindRoomIndex(Snapshot snap, Vector3 worldPos)
    {
        Vector3 check = worldPos + Vector3.up * 0.5f;
        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            Room? room = snap.Rooms[i].Room;
            if (room != null && room.Contains(check)) return i;
        }
        return -1;
    }

    private string? CheckStairSegment(StairLayout.Point a, StairLayout.Point b)
    {
        CharacterController? body = NpcPlayer.Controller;
        if (body == null) return "No walker";
        Vector3 from = a.Feet, to = b.Feet;
        Gate? crossing = null;
        foreach (var (gate, frame) in linkedDoors)
        {
            if (gate == null || frame == null) continue;
            bool plane = NavProbe.CrossesPassagePlane(gate, from, to, frame.forward);
            if (!plane && !NavProbe.SegmentCrossesGate(gate, from + Vector3.up * 0.5f,
                to + Vector3.up * 0.5f, walkerRadius)) continue;
            if (gate.Data == null || !gate.gameObject.activeInHierarchy || gate.Locked)
                return "Locked or unavailable gate";
            if (!plane || crossing != null) return "Unverified or inaccessible doorway";
            Vector3 start = frame.InverseTransformPoint(from), end = frame.InverseTransformPoint(to);
            if (!AcrossDoor(start, end, walkerRadius, NavProbe.GateClearHalfWidth(gate)))
                return "Wrong gate side or deck";
            crossing = gate;
        }

        bool rise = a.Module == b.Module &&
                    a.Socket is StairLayout.Role.Foot or StairLayout.Role.Head &&
                    b.Socket is StairLayout.Role.Foot or StairLayout.Role.Head;
        int steps = Mathf.CeilToInt(Vector3.Distance(from, to) / 0.08f) | 1;
        for (int i = 0; i <= steps; i++)
        {
            Vector3 p = Vector3.Lerp(from, to, (float)i / steps);
            Guid ramp = Guid.Empty;
            if (rise)
            {
                float run = (from.y < to.y ? i : steps - i) * (2 * Tile / steps) - Tile * 0.5f;
                p.y = Mathf.Min(from.y, to.y) + (run < 0 ? 0 : Mathf.Min(Tile, run + 0.25f));
                if (run >= 0 && run <= Tile) ramp = a.Module;
            }
            string? reason = SampleStair(p, ramp, rise ? a.Module : Guid.Empty, crossing);
            if (reason != null) return $"{reason} at {p:F2}";
        }
        return null;
    }

    private string? SampleStair(Vector3 p, Guid ramp, Guid flight, Gate? crossing)
    {
        int mask = NavProbe.ProbeLayers;
        int hits = Physics.RaycastNonAlloc(p + Vector3.up * 0.4f, Vector3.down, support, 0.47f, mask,
            QueryTriggerInteraction.Ignore);
        if (hits == support.Length) return "Ambiguous floor";
        int matches = 0;
        for (int i = 0; i < hits; i++)
        {
            RaycastHit hit = support[i];
            Transform t = hit.collider.transform;
            if (Mathf.Abs(hit.point.y - p.y) > 0.035f) continue;
            if (ramp == Guid.Empty
                ? floors.Contains(t) && hit.normal.y > 0.99f
                : stairs.TryGetValue(t, out Guid id) && id == ramp && hit.normal.y > 0.69f)
            {
                matches++;
            }
        }
        if (matches != 1) return matches == 0 ? "Missing landing or discontinuous stair" : "Ambiguous support";

        Vector3 low = p + Vector3.up * (walkerRadius + walkerSkin);
        Vector3 high = p + Vector3.up * (walkerHeight - walkerRadius + walkerSkin);
        int count = Physics.OverlapCapsuleNonAlloc(low, high, walkerRadius, overlaps, mask, QueryTriggerInteraction.Ignore);
        if (count == overlaps.Length) return "Ambiguous clearance";
        for (int i = 0; i < count; i++)
        {
            Collider obstacle = overlaps[i];
            if (obstacle is CharacterController || roomColliders.Contains(obstacle)) continue;
            if (NpcRegistry.IsNpcBody(obstacle.transform)) continue;
            if (NpcPlayer.Pilot != null && obstacle.transform.IsChildOf(NpcPlayer.Pilot.transform)) continue;
            if (flight != Guid.Empty && stairs.TryGetValue(obstacle.transform, out Guid id) && id == flight) continue;
            if (crossing != null && obstacle.transform.IsChildOf(crossing.transform)) continue;
            return "Body blocked by " + obstacle.name;
        }
        return roomColliders.IntersectsCapsule(low, high, RequireStation().InverseTransformPoint(p), walkerRadius, crossing)
            ? "Body blocked by room content"
            : null;
    }

    // Remove world-to-local roundoff while retaining sub-millimeter clearance precision.
    private static Vector3 QuantizeFeet(Vector3 p) =>
        new(Mathf.Round(p.x * 10000f) / 10000f, Mathf.Round(p.y * 10000f) / 10000f, Mathf.Round(p.z * 10000f) / 10000f);

    private static Vector2Int Bucket(Vector3 localPos) =>
        new(Mathf.FloorToInt(localPos.x / BucketSize), Mathf.FloorToInt(localPos.z / BucketSize));

    private int TryInsertNode(Snapshot snap, Guid moduleId, int cell, int roomIndex,
        Vector3 localFeet, Vector3 localNormal, NodeKind kind, ClearanceRank clearance, bool pinned)
    {
        Vector2Int key = Bucket(localFeet);
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? list)) continue;
                foreach (int i in list)
                {
                    GeneratedNode existing = snap.Nodes[i];
                    if ((existing.LocalFeet - localFeet).sqrMagnitude >= DedupSqrDist) continue;
                    if (pinned) existing.Pinned = true;
                    return existing.Index;
                }
            }
        }
        return ForceInsertNode(snap, moduleId, cell, roomIndex, localFeet, localNormal, kind, clearance, pinned);
    }

    private int ForceInsertNode(Snapshot snap, Guid moduleId, int cell, int roomIndex,
        Vector3 localFeet, Vector3 localNormal, NodeKind kind, ClearanceRank clearance, bool pinned)
    {
        int index = snap.Nodes.Count;
        GeneratedNode node = new()
        {
            Index = index,
            ModuleId = moduleId,
            Cell = cell,
            RoomIndex = roomIndex,
            LocalFeet = QuantizeFeet(localFeet),
            LocalNormal = localNormal,
            Kind = kind,
            Clearance = clearance,
            Pinned = pinned
        };
        snap.Nodes.Add(node);
        Vector2Int key = Bucket(node.LocalFeet);
        if (!nodeBuckets.TryGetValue(key, out List<int>? list))
        {
            list = [];
            nodeBuckets[key] = list;
        }
        list.Add(index);
        return index;
    }

    private void AddLink(Snapshot snap, int a, int b, float cost, Gate[]? gates, bool isDoor,
        bool isRamp, bool isStair, bool isAirlock, bool bidirectional)
    {
        snap.Links.Add(new GeneratedLink
        {
            A = a,
            B = b,
            Cost = cost,
            Gates = gates,
            IsDoor = isDoor,
            IsRamp = isRamp,
            IsStair = isStair,
            IsAirlock = isAirlock,
            Bidirectional = bidirectional
        });
        if (bidirectional && !isDoor && !isAirlock)
        {
            snap.Adjacency[a].Add(new ReachEdge(b, cost, IsDoor: false, DoorAccessible: true, IsAirlock: false));
            snap.Adjacency[b].Add(new ReachEdge(a, cost, IsDoor: false, DoorAccessible: true, IsAirlock: false));
            int ra = FindRoot(a), rb = FindRoot(b);
            if (ra != rb) ufParents[ra] = rb;
        }
    }

    private bool BuildShip(SpaceShip ship, Snapshot snap)
    {
        snap.ClearData();
        ClearReferences();

        stationTransform = ship.transform;
        ResolveWalkerDimensions(NpcPlayer.Controller);
        snap.WalkerRadius = walkerRadius;
        snap.WalkerHeight = walkerHeight;
        snap.WalkerStep = walkerStep;
        snap.WalkerSlope = Mathf.Acos(minWalkableNormalY) * Mathf.Rad2Deg;

        long memBefore = GC.GetTotalMemory(false);
        snap.Profile = default;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!DiscoverShipGeometry(ship))
        {
            snap.Status = "No walkable ship floor geometry found";
            snap.Available = false;
            return false;
        }
        snap.ModuleCount = tiles.Count + frames.Count;
        snap.Profile.DiscoverMs = ElapsedMs(t0);

        // Index ship rooms and interior gates.
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        PrepareShipRooms(ship, snap);
        seenGates.Clear();
        stationAirlockGates.Clear();
        gateBuckets.Clear();
        snap.Gates.Clear();
        if (ship.Airlock != null)
        {
            if (ship.Airlock.InnerDoor != null) stationAirlockGates.Add(ship.Airlock.InnerDoor);
            if (ship.Airlock.OuterDoor != null) stationAirlockGates.Add(ship.Airlock.OuterDoor);
            if (ship.Airlock.hatch != null) stationAirlockGates.Add(ship.Airlock.hatch);
        }
        foreach (var (gate, frame) in linkedDoors)
        {
            if (gate == null || frame == null || !seenGates.Add(gate)) continue;
            AddGateEntry(snap, stationTransform, gate, frame, linked: true);
        }
        if (ship.Airlock != null)
        {
            if (ship.Airlock.InnerDoor != null && seenGates.Add(ship.Airlock.InnerDoor))
                AddGateEntry(snap, stationTransform, ship.Airlock.InnerDoor, ship.Airlock.InnerDoor.transform, linked: true);
            if (ship.Airlock.OuterDoor != null && seenGates.Add(ship.Airlock.OuterDoor))
                AddGateEntry(snap, stationTransform, ship.Airlock.OuterDoor, ship.Airlock.OuterDoor.transform, linked: true);
        }
        snap.Profile.RoomsAndGatesMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        roomColliders.Build(snap.Rooms, stationTransform, NavProbe.ProbeLayers);
        snap.Profile.RoomCollidersMs = ElapsedMs(t0);
        snap.Profile.IndexedColliderCount = roomColliders.IndexedCount;
        snap.Profile.CopiedMeshColliderCount = roomColliders.CopiedMeshCount;
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (roomColliders.CopiedMeshCount > 0) Physics.SyncTransforms();
        snap.Profile.SyncTransformsMs = ElapsedMs(t0);

        tiles.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        frames.Sort(static (a, b) => a.Id.CompareTo(b.Id));

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleDoorApproaches(snap);
        snap.Profile.DoorApproachesMs = ElapsedMs(t0);

        // Sample a multi-cell grid over each ship RoomPart (2.875m x 3.75m).
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleShipParts(snap);
        snap.Profile.SampleTilesMs = ElapsedMs(t0);

        // Seed ship airlock chamber as the dock entry root.
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        SampleShipAirlock(ship, snap);
        snap.Profile.AirlocksMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        InitLinking(snap);
        LinkNeighbors(snap);
        snap.Profile.LinkNeighborsMs = ElapsedMs(t0);

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        bool[] removed = SimplifyGrid(snap);
        snap.Profile.SimplifyGridMs = ElapsedMs(t0) - snap.Profile.OpenDiagonalsMs;

        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        PruneAndFinalize(snap, removed);
        snap.Profile.FinalizeMs = ElapsedMs(t0);
        snap.Profile.BuildAllocBytes = Math.Max(0, GC.GetTotalMemory(false) - memBefore);
        snap.Profile.SliceCount = 1;

        snap.Available = snap.Nodes.Count > 0;
        snap.Status = snap.Available ? "OK" : "No walkable ship surface nodes found";
        return snap.Available;
    }

    private static void PrepareShipRooms(SpaceShip ship, Snapshot snap)
    {
        snap.Rooms.Clear();
        snap.RoomByName.Clear();
        if (ship.RoomsParent == null) return;
        for (int i = 0; i < ship.RoomsParent.childCount; i++)
        {
            Transform child = ship.RoomsParent.GetChild(i);
            if (!child.TryGetComponent(out CustomRoom room) || !room.Enabled) continue;
            string name = room.gameObject.name;
            RoomStatus status = new()
            {
                Room = room,
                RoomId = room.GetEntityId(),
                Name = name,
                LiveMeasured = room.ContentEnabled,
                Provisional = !room.ContentEnabled
            };
            snap.Rooms.Add(status);
            snap.RoomByName[name] = status;
            if (status.LiveMeasured) snap.LiveMeasuredRooms.Add(status.RoomId);
        }
    }

    private void SampleShipParts(Snapshot snap)
    {
        Transform st = RequireStation();
        float[] xs = [-0.85f, 0f, 0.85f];
        float[] zs = [-1.25f, 0f, 1.25f];
        for (int ti = 0; ti < tiles.Count; ti++)
        {
            var (id, part) = tiles[ti];
            if (part == null) continue;
            string cleanName = part.name.EndsWith("(Clone)", StringComparison.Ordinal)
                ? part.name[..^7]
                : part.name;
            float[] partZOffsets = cleanName == "Bridge3x1_0" ? [0f, -3.75f] : [0f];
            for (int pzi = 0; pzi < partZOffsets.Length; pzi++)
            {
                float zBase = partZOffsets[pzi];
                for (int xi = 0; xi < xs.Length; xi++)
                {
                    for (int zi = 0; zi < zs.Length; zi++)
                    {
                        Vector3 baseWorld = part.TransformPoint(new Vector3(xs[xi], 0f, zBase + zs[zi]));
                        // Cast downward from 0.75 m above the cell origin so rays start strictly below
                        // the 1.81 m single-mesh CustomRoom ceiling and resolve the interior deck.
                        if (!GroundNear(baseWorld, baseWorld.y, 0.75f, 0.65f, out float hitY, out Vector3 normal, out _))
                            continue;
                        baseWorld.y = hitY;
                        Vector3 localFeet = st.InverseTransformPoint(baseWorld);
                        if (InsideDoorThreshold(snap, localFeet)) continue;
                        ClearanceRank rank = EvaluateClearance(baseWorld, localFeet, crossingGate: null);
                        if (rank == ClearanceRank.Blocked) continue;
                        int roomIdx = FindRoomIndex(snap, baseWorld);
                        TryInsertNode(snap, id, pzi * 16 + xi * 4 + zi, roomIdx, localFeet,
                            st.InverseTransformDirection(normal).normalized, NodeKind.Flat, rank, pinned: false);
                    }
                }
            }
        }
    }

    private void SampleShipAirlock(SpaceShip ship, Snapshot snap)
    {
        if (ship.Airlock == null || ship.Airlock.InnerDoor == null || ship.Airlock.OuterDoor == null) return;
        Transform st = RequireStation();
        Airlock al = ship.Airlock;
        Vector3 innerWorld = al.InnerDoor.transform.position;
        Vector3 outerWorld = al.OuterDoor.transform.position;
        Vector3 outward = outerWorld - innerWorld;
        outward.y = 0f;
        if (outward.sqrMagnitude < 0.01f) return;
        outward.Normalize();
        Vector3 right = new(outward.z, 0f, -outward.x);

        Vector3 chamberWorld = NpcDoors.ChamberCenter(al);
        if (GroundNear(chamberWorld, innerWorld.y, 0.75f, 0.65f, out float chY, out Vector3 chNormal, out _))
            chamberWorld.y = chY;
        else
        {
            chamberWorld.y = innerWorld.y;
            chNormal = Vector3.up;
        }

        Vector3 chamberLocal = QuantizeFeet(st.InverseTransformPoint(chamberWorld));
        int chamberIdx = ForceInsertNode(snap, Guid.Empty, 9490, FindRoomIndex(snap, chamberWorld), chamberLocal,
            st.InverseTransformDirection(chNormal).normalized, NodeKind.DockEntry, ClearanceRank.Preferred, pinned: true);
        snap.DockEntries.Add(chamberIdx);
        snap.DockLinked = true;

        float[] innerDepths = [0.65f, 0.95f, 1.25f, 1.55f];
        float[] laterals = [0f, 0.25f, -0.25f];
        for (int d = 0; d < innerDepths.Length; d++)
        {
            for (int l = 0; l < laterals.Length; l++)
            {
                Vector3 candWorld = innerWorld - outward * innerDepths[d] + right * laterals[l];
                if (!GroundNear(candWorld, innerWorld.y, 0.75f, 0.65f, out float hitY, out Vector3 normal, out _))
                    continue;
                candWorld.y = hitY;
                Vector3 settledLocal = QuantizeFeet(st.InverseTransformPoint(candWorld));
                ClearanceRank rank = EvaluateClearance(candWorld, settledLocal, crossingGate: al.InnerDoor);
                if (rank == ClearanceRank.Blocked) continue;
                int existing = FindCoincidentNode(snap, settledLocal, 0.45f, 0.30f);
                int innerIdx;
                if (existing >= 0 && existing != chamberIdx)
                {
                    snap.Nodes[existing].Pinned = true;
                    innerIdx = existing;
                }
                else
                {
                    innerIdx = ForceInsertNode(snap, Guid.Empty, 9495, FindRoomIndex(snap, candWorld), settledLocal,
                        st.InverseTransformDirection(normal).normalized, NodeKind.DoorApproach, rank, pinned: true);
                }
                airlockChains.Add((innerIdx, chamberIdx, al.InnerDoor));
                return;
            }
        }
    }

    private int FindRoot(int idx)
    {
        while (ufParents[idx] != idx)
        {
            ufParents[idx] = ufParents[ufParents[idx]];
            idx = ufParents[idx];
        }
        return idx;
    }
}
