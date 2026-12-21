using System;
using System.Collections.Generic;
using NPC.Core.Agents;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StationNavLayout;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    private const float BucketSize = 1.5f;
    private const float GateBucketSize = 3.0f;
    private const int MaxRejectedCrossings = 256;
    private const int MaxBridgeCandidatesChecked = 64;
    private const float DoorSampleRejectDistX = 0.85f;
    private const float DoorSampleRejectDistZ = 0.34f;
    private const float DedupSqrDist = 0.01f; // 0.10 m
    private const float MinWalkerRadius = 0.22f;
    private const float MaxWalkerRadius = 0.45f;

    private readonly List<StairLayout.Flight> flights = [];
    private readonly List<StairLayout.Point> stairPoints = [];
    private readonly Dictionary<Transform, Guid> stairs = [];
    private readonly Dictionary<Gate, Transform> linkedDoors = [];
    private readonly HashSet<Transform> floors = [];
    private readonly HashSet<Transform> slopes = [];
    private readonly List<(Guid Id, Transform Root)> tiles = [];
    private readonly List<(Guid Id, Transform Root)> frames = [];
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
    private readonly Dictionary<Room, int> roomIndexByRef = [];
    private readonly List<InactiveRoomColliders?> inactiveByRoom = [];
    private readonly Collider[] overlaps = new Collider[48];
    private readonly RaycastHit[] support = new RaycastHit[24];
    private readonly List<int> tempDoorLinks = [];
    private readonly HashSet<Gate> seenGates = [];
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
        stairPoints.Clear();
        stairs.Clear();
        linkedDoors.Clear();
        floors.Clear();
        slopes.Clear();
        tiles.Clear();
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
        roomIndexByRef.Clear();
        for (int i = 0; i < inactiveByRoom.Count; i++) inactiveByRoom[i]?.Clear();
        inactiveByRoom.Clear();
        tempDoorLinks.Clear();
        seenGates.Clear();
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

        if (_visit == null || !_visit(station, ReadModule))
        {
            snap.Status = "No current Map Builder placement";
            snap.Available = false;
            return false;
        }

        snap.ModuleCount = tiles.Count + frames.Count + flights.Count;
        if (tiles.Count == 0 && flights.Count == 0)
        {
            snap.Status = "No floor modules in placement";
            snap.Available = false;
            return false;
        }

        PrepareRooms(station, stationTransform, snap, isRefinement);
        BuildGateSpatialIndex(station, stationTransform, snap);

        // 1. Re-insert previously live-measured nodes for rooms that are currently unloaded.
        for (int r = 0; r < snap.Rooms.Count; r++)
        {
            RoomStatus rs = snap.Rooms[r];
            if (rs.Room == null || rs.Room.ContentEnabled || !rs.LiveMeasured || rs.SavedLiveNodes.Count == 0) continue;
            for (int n = 0; n < rs.SavedLiveNodes.Count; n++)
            {
                GeneratedNode saved = rs.SavedLiveNodes[n];
                int inserted = TryInsertNode(snap, saved.ModuleId, saved.Cell, r, saved.LocalFeet, saved.LocalNormal,
                    saved.Kind, saved.Clearance, saved.Pinned);
                if (inserted >= 0 && saved.Kind == NodeKind.Ramp) snap.RampCount++;
            }
        }

        // 2. Sample floor & slope tiles with adaptive multi-candidate offset selection.
        SampleTiles(snap);

        // 3. Explicit door approach nodes on both sides of every linked doorway frame.
        SampleDoorApproaches(snap);

        // 4. Verified dock entry point from the station's Docker.
        SampleDockEntry(station, snap);

        // 5. Validated staircase modules (StairLayout).
        int stairStartIndex = -1;
        int stairNodeCount = 0;
        if (flights.Count > 0 && stairProblem == null)
        {
            stairProblem = StairLayout.Build(flights, stairPoints);
            if (stairProblem == null)
            {
                string? failure = StairLayout.Validate(stairPoints, CheckStairSegment);
                if (failure == null)
                {
                    stairStartIndex = snap.Nodes.Count;
                    for (int i = 0; i < stairPoints.Count; i++)
                    {
                        StairLayout.Point sp = stairPoints[i];
                        Vector3 localFeet = stationTransform.InverseTransformPoint(sp.Feet);
                        int roomIdx = FindRoomIndex(snap, sp.Feet);
                        NodeKind kind = sp.Socket is StairLayout.Role.Foot or StairLayout.Role.Head
                            ? NodeKind.Stair
                            : NodeKind.Flat;
                        int idx = ForceInsertNode(snap, sp.Module, i, roomIdx, localFeet, Vector3.up,
                            kind, ClearanceRank.Preferred, pinned: true);
                        if (idx >= 0) stairNodeCount++;
                    }
                    snap.StairCount = stairNodeCount;
                    snap.StairSummary = $"Stairs: {stairNodeCount} nodes validated";
                }
                else
                {
                    snap.StairSummary = "Stairs skipped: " + failure;
                }
            }
            else
            {
                snap.StairSummary = "Stairs skipped: " + stairProblem;
            }
        }
        else if (stairProblem != null)
        {
            snap.StairSummary = "Stairs skipped: " + stairProblem;
        }

        // 6. Initialize union-find & adjacency for linking.
        ufParents.Clear();
        snap.Adjacency.Clear();
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            ufParents.Add(i);
            snap.Adjacency.Add([]);
        }

        // Add explicit validated stair chain links first.
        if (stairStartIndex >= 0 && stairNodeCount == stairPoints.Count)
        {
            for (int i = 1; i < stairPoints.Count; i++)
            {
                int a = stairStartIndex + i - 1;
                int b = stairStartIndex + i;
                float cost = Vector3.Distance(snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet);
                Gate[]? gateArr = FindGatesBetween(snap, snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet, out bool isDoor, out bool isAirlock);
                AddLink(snap, a, b, cost, gateArr, isDoor, isRamp: false, isStair: true, isAirlock, bidirectional: true);
            }
        }

        // 7. Connect adjacent walkable surface nodes (tested in both directions).
        LinkNeighbors(snap);

        // 8. Corner/turn refinement pass to reconnect nearby disconnected components.
        RefineDisconnectedCorners(snap);

        // 9. Populate temporary reach adjacency to determine which nodes can be safely pruned.
        for (int i = 0; i < snap.Adjacency.Count; i++) snap.Adjacency[i].Clear();
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            snap.Adjacency[link.A].Add(new ReachEdge(link.B, link.Cost, link.IsDoor, DoorAccessible: true, link.IsAirlock));
            if (link.Bidirectional)
            {
                snap.Adjacency[link.B].Add(new ReachEdge(link.A, link.Cost, link.IsDoor, DoorAccessible: true, link.IsAirlock));
            }
        }

        // 10. Conservative open-space pruning (preserves dock, door, ramp, stair, bridge, tight, dead ends, room coverage).
        PruneAndFinalize(snap);

        snap.Available = snap.Nodes.Count > 0;
        snap.Status = snap.Available ? "OK" : "No walkable surface nodes found";
        return snap.Available;
    }

    private void ResolveWalkerDimensions(CharacterController playerCc)
    {
        float radius = Mathf.Clamp(playerCc.radius, MinWalkerRadius, MaxWalkerRadius);
        float height = Mathf.Max(playerCc.height, 0.9f);
        float skin = Mathf.Clamp(playerCc.skinWidth, 0.01f, 0.1f);
        float step = Mathf.Clamp(playerCc.stepOffset, 0.1f, 0.5f);
        float slopeLimit = Mathf.Clamp(playerCc.slopeLimit, 25f, 50f);

        foreach (INpc npc in NpcRegistry.All)
        {
            if (npc is not NpcAgent agent || agent == null || agent.IsDead || agent.Controller == null) continue;
            CharacterController cc = agent.Controller;
            radius = Mathf.Max(radius, Mathf.Clamp(cc.radius, MinWalkerRadius, MaxWalkerRadius));
            height = Mathf.Max(height, cc.height);
            step = Mathf.Min(step, Mathf.Max(0.1f, cc.stepOffset));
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
                frames.Add((id, module));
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
            (module.lossyScale - Vector3.one).magnitude > 0.001f ||
            (module.up - Vector3.up).magnitude > 0.001f || !stairs.TryAdd(module, id))
        {
            stairProblem = "Unsupported, missing or duplicate stair module";
            return;
        }
        flights.Add(new StairLayout.Flight(id, module.position, module.forward));
    }

    private void PrepareRooms(SpaceStation station, Transform st, Snapshot snap, bool isRefinement)
    {
        int mask = NavProbe.ProbeLayers;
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
        roomIndexByRef.Clear();
        inactiveByRoom.Clear();

        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            RoomStatus status = snap.Rooms[i];
            status.NodeCount = 0;
            if (status.Room != null) roomIndexByRef[status.Room] = i;

            if (status.Room != null && !status.Room.ContentEnabled && !status.LiveMeasured)
            {
                InactiveRoomColliders colliders = new();
                colliders.Build(status.Room, st, mask);
                inactiveByRoom.Add(colliders.Count > 0 ? colliders : null);
            }
            else
            {
                inactiveByRoom.Add(null);
            }
        }
    }

    private void BuildGateSpatialIndex(SpaceStation station, Transform st, Snapshot snap)
    {
        seenGates.Clear();
        gateBuckets.Clear();
        snap.Gates.Clear();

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
            IsAirlock = NpcDoors.IsAirlockGate(gate)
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

    private void SampleTiles(Snapshot snap)
    {
        Transform st = RequireStation();
        for (int ti = 0; ti < tiles.Count; ti++)
        {
            var (id, tile) = tiles[ti];
            if (tile == null) continue;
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
                    int baseRoom = FindRoomIndex(snap, baseWorld);
                    if (IsUnloadedLiveRoom(snap, baseRoom)) continue;

                    Vector3 chosenWorld = Vector3.zero;
                    Vector3 chosenNormal = Vector3.up;
                    bool chosenSlope = false;
                    int chosenRoom = baseRoom;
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
                        int rIdx = FindRoomIndex(snap, candWorld);
                        if (IsUnloadedLiveRoom(snap, rIdx)) return default;

                        Vector3 candLocal = st.InverseTransformPoint(candWorld);
                        if (InsideDoorThreshold(snap, candLocal)) return default;

                        ClearanceRank rank = EvaluateClearance(candWorld, candLocal, rIdx, crossingGate: null);
                        if (rank == ClearanceRank.Blocked) return default;

                        if (offset.X == 0f && offset.Z == 0f || rank > chosenClearance ||
                            (rank == chosenClearance && offset.DistFromCenter < chosenDist - 1e-4f))
                        {
                            chosenWorld = candWorld;
                            chosenNormal = normal;
                            chosenSlope = isRamp || isSlopeTile && normal.y < FlatNormalMinY;
                            chosenRoom = rIdx;
                            chosenClearance = rank;
                            chosenDist = offset.DistFromCenter;
                        }
                        return new CandidateScore(true, rank, offset.DistFromCenter);
                    }, out CandidateScore bestScore);

                    if (bestOffset < 0) continue;

                    Vector3 localFeet = st.InverseTransformPoint(chosenWorld);
                    Vector3 localNormal = st.InverseTransformDirection(chosenNormal).normalized;
                    NodeKind kind = chosenSlope ? NodeKind.Ramp : NodeKind.Flat;
                    bool pinned = chosenSlope || chosenClearance == ClearanceRank.Strict;
                    int nodeIdx = TryInsertNode(snap, id, x * depth + z, chosenRoom, localFeet, localNormal,
                        kind, chosenClearance, pinned);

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
    }

    private void TryAddFirstValid(Snapshot snap, Guid moduleId, List<Vector3> localCandidates, NodeKind kind, bool pinned)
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
            if (IsUnloadedLiveRoom(snap, rIdx)) continue;
            Vector3 settledLocal = st.InverseTransformPoint(worldCand);
            if (InsideDoorThreshold(snap, settledLocal)) continue;
            ClearanceRank rank = EvaluateClearance(worldCand, settledLocal, rIdx, crossingGate: null);
            if (rank == ClearanceRank.Blocked) continue;
            Vector3 localNormal = st.InverseTransformDirection(normal).normalized;
            TryInsertNode(snap, moduleId, 9000 + i, rIdx, settledLocal, localNormal,
                isRamp ? NodeKind.Ramp : kind, rank, pinned);
            return;
        }
    }

    private void SampleDoorApproaches(Snapshot snap)
    {
        Transform st = RequireStation();
        for (int i = 0; i < frames.Count; i++)
        {
            var (id, frame) = frames[i];
            if (frame == null) continue;
            Vector3 localOrigin = st.InverseTransformPoint(frame.position);
            Vector3 localFwd = st.InverseTransformDirection(frame.forward);
            localFwd.y = 0f;
            if (localFwd.sqrMagnitude > 1e-6f) localFwd.Normalize();
            else localFwd = Vector3.forward;
            Vector3 localRight = new(localFwd.z, 0f, -localFwd.x);

            EmitDoorApproaches(localOrigin, localFwd, localRight, tempNeg, tempPos);
            TryAddFirstValid(snap, id, tempNeg, NodeKind.DoorApproach, pinned: true);
            TryAddFirstValid(snap, id, tempPos, NodeKind.DoorApproach, pinned: true);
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
                ClearanceRank rank = EvaluateClearance(worldCand, settledLocal, rIdx, crossingGate: null);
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

    private void LinkNeighbors(Snapshot snap)
    {
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            GeneratedNode a = snap.Nodes[i];
            Vector2Int key = Bucket(a.LocalFeet);
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                    for (int bi = 0; bi < bucket.Count; bi++)
                    {
                        int j = bucket[bi];
                        if (j <= i) continue;
                        GeneratedNode b = snap.Nodes[j];
                        bool rampPair = a.Kind is NodeKind.Ramp or NodeKind.Stair || b.Kind is NodeKind.Ramp or NodeKind.Stair;
                        if (a.Kind == NodeKind.Stair && b.Kind == NodeKind.Stair) continue;
                        if (!Adjacent(a.LocalFeet, b.LocalFeet, rampPair)) continue;

                        TestAndAddPair(snap, i, j, rampPair);
                    }
                }
            }
        }
    }

    private void TestAndAddPair(Snapshot snap, int i, int j, bool isRampPair)
    {
        GeneratedNode a = snap.Nodes[i];
        GeneratedNode b = snap.Nodes[j];
        bool ab = ValidateDirectedPassage(snap, a, b, out Gate[]? gatesAB, out bool doorAB, out bool airlockAB, out string? failAB);
        bool ba = ValidateDirectedPassage(snap, b, a, out Gate[]? gatesBA, out bool doorBA, out bool airlockBA, out string? failBA);

        if (!ab && !ba)
        {
            if (snap.Rejected.Count < MaxRejectedCrossings)
            {
                snap.Rejected.Add(new RejectedCrossing(a.LocalFeet, b.LocalFeet, failAB ?? failBA ?? "blocked"));
            }
            return;
        }

        float cost = Vector3.Distance(a.LocalFeet, b.LocalFeet);
        if (ab && ba)
        {
            AddLink(snap, i, j, cost, gatesAB ?? gatesBA, doorAB || doorBA, isRampPair, isStair: false,
                airlockAB || airlockBA, bidirectional: true);
        }
        else if (ab)
        {
            AddLink(snap, i, j, cost, gatesAB, doorAB, isRampPair, isStair: false, airlockAB, bidirectional: false);
        }
        else
        {
            AddLink(snap, j, i, cost, gatesBA, doorBA, isRampPair, isStair: false, airlockBA, bidirectional: false);
        }
    }

    private void RefineDisconnectedCorners(Snapshot snap)
    {
        Transform st = RequireStation();
        int bridgeProbes = 0;

        for (int i = 0; i < snap.Nodes.Count && bridgeProbes < MaxBridgeCandidatesChecked; i++)
        {
            int rootI = FindRoot(i);
            GeneratedNode a = snap.Nodes[i];
            Vector2Int key = Bucket(a.LocalFeet);

            for (int dx = -2; dx <= 2 && bridgeProbes < MaxBridgeCandidatesChecked; dx++)
            {
                for (int dz = -2; dz <= 2 && bridgeProbes < MaxBridgeCandidatesChecked; dz++)
                {
                    if (!nodeBuckets.TryGetValue(new Vector2Int(key.x + dx, key.y + dz), out List<int>? bucket)) continue;
                    for (int bi = 0; bi < bucket.Count && bridgeProbes < MaxBridgeCandidatesChecked; bi++)
                    {
                        int j = bucket[bi];
                        if (j <= i) continue;
                        if (FindRoot(j) == rootI) continue;
                        GeneratedNode b = snap.Nodes[j];
                        if (!CanTryBridge(a.LocalFeet, b.LocalFeet)) continue;

                        bridgeProbes++;
                        EmitBridgeCandidates(a.LocalFeet, b.LocalFeet, tempBridge);
                        for (int ci = 0; ci < tempBridge.Count; ci++)
                        {
                            Vector3 candLocal = tempBridge[ci];
                            Vector3 candWorld = st.TransformPoint(candLocal);
                            if (!GroundNear(candWorld, candWorld.y, 0.45f, 0.45f, out float hitY, out Vector3 normal, out bool isRamp))
                                continue;
                            candWorld.y = hitY;
                            int rIdx = FindRoomIndex(snap, candWorld);
                            if (IsUnloadedLiveRoom(snap, rIdx)) continue;
                            Vector3 settledLocal = st.InverseTransformPoint(candWorld);
                            if (InsideDoorThreshold(snap, settledLocal)) continue;
                            ClearanceRank rank = EvaluateClearance(candWorld, settledLocal, rIdx, crossingGate: null);
                            if (rank == ClearanceRank.Blocked) continue;

                            GeneratedNode probe = new()
                            {
                                LocalFeet = settledLocal,
                                RoomIndex = rIdx,
                                Kind = isRamp ? NodeKind.Ramp : NodeKind.Bridge
                            };
                            bool ok1 = ValidateDirectedPassage(snap, a, probe, out Gate[]? g1, out bool d1, out bool air1, out _);
                            if (!ok1) continue;
                            bool ok2 = ValidateDirectedPassage(snap, probe, b, out Gate[]? g2, out bool d2, out bool air2, out _);
                            if (!ok2) continue;
                            bool rev1 = ValidateDirectedPassage(snap, probe, a, out _, out _, out _, out _);
                            bool rev2 = ValidateDirectedPassage(snap, b, probe, out _, out _, out _, out _);

                            int newIdx = ForceInsertNode(snap, a.ModuleId, 9500 + ci, rIdx, settledLocal,
                                st.InverseTransformDirection(normal).normalized, probe.Kind, rank, pinned: true);
                            if (newIdx < 0) continue;

                            ufParents.Add(newIdx);
                            snap.Adjacency.Add([]);
                            snap.BridgeNodeCount++;
                            AddLink(snap, i, newIdx, Vector3.Distance(a.LocalFeet, settledLocal), g1, d1,
                                isRamp || a.Kind == NodeKind.Ramp, isStair: false, air1, bidirectional: rev1);
                            AddLink(snap, newIdx, j, Vector3.Distance(settledLocal, b.LocalFeet), g2, d2,
                                isRamp || b.Kind == NodeKind.Ramp, isStair: false, air2, bidirectional: rev2);
                            rootI = FindRoot(i);
                            break;
                        }
                    }
                }
            }
        }
    }

    private void PruneAndFinalize(Snapshot snap)
    {
        int count = snap.Nodes.Count;
        bool[] pinned = new bool[count];
        int[] roomIds = new int[count];
        Vector3[] positions = new Vector3[count];

        for (int i = 0; i < count; i++)
        {
            GeneratedNode n = snap.Nodes[i];
            pinned[i] = n.Pinned || n.Kind != NodeKind.Flat || n.Clearance != ClearanceRank.Preferred;
            roomIds[i] = n.RoomIndex;
            positions[i] = n.LocalFeet;
        }
        for (int i = 0; i < snap.DockEntries.Count; i++)
        {
            int idx = snap.DockEntries[i];
            if (idx >= 0 && idx < count) pinned[idx] = true;
        }

        bool[] removed = FindRedundantNodes(count, snap.Adjacency, pinned, roomIds, positions);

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
                Type = node.Kind == NodeKind.Stair ? NodeType.Stair : NodeType.Ground,
                Bundled = false,
                TemplateTransform = stationTransform
            };
            kept.Add(node);
        }

        List<GeneratedLink> keptLinks = new(snap.Links.Count);
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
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

        snap.Nodes.Clear();
        snap.Nodes.AddRange(kept);
        snap.NodesById.Clear();
        snap.Adjacency.Clear();
        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            snap.Rooms[i].NodeCount = 0;
            if (snap.Rooms[i].LiveMeasured) snap.Rooms[i].SavedLiveNodes.Clear();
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
                if (rs.LiveMeasured) rs.SavedLiveNodes.Add(n);
            }
        }
        snap.Links.Clear();
        snap.Links.AddRange(keptLinks);
        snap.DockEntries.Clear();
        snap.DockEntries.AddRange(keptDock);
        snap.PrunedNodeCount = pruned;
    }

    private bool ValidateDirectedPassage(Snapshot snap, GeneratedNode a, GeneratedNode b,
        out Gate[]? gates, out bool isDoor, out bool isAirlock, out string? failReason)
    {
        gates = null;
        isDoor = false;
        isAirlock = false;
        failReason = null;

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
            if (!ge.Linked || crossingGate != null)
            {
                failReason = "Unlinked or double doorway";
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

        if (tempCrossedGates.Count > 0) gates = tempCrossedGates.ToArray();

        float dist = Vector3.Distance(worldA, worldB);
        bool rampPair = a.Kind == NodeKind.Ramp || b.Kind == NodeKind.Ramp;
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
        int midRoom = FindRoomIndex(snap, midWorld);
        if (EvaluateClearance(midWorld, midLocal, midRoom, crossingGate) == ClearanceRank.Blocked)
        {
            failReason = "Blocked at midpoint";
            return false;
        }

        float stepSize = isDoor || rampPair ? 0.16f : 0.22f;
        int steps = Mathf.CeilToInt(dist / stepSize) | 1;
        float previousY = worldA.y;
        float maxStep = rampPair ? 0.18f : 0.15f;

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
            int pRoom = FindRoomIndex(snap, pWorld);
            if (EvaluateClearance(pWorld, pLocal, pRoom, crossingGate) == ClearanceRank.Blocked)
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
            if (!floors.Contains(t)) continue;
            float diff = Mathf.Abs(hit.point.y - expectedY);
            if (diff >= bestDiff) continue;
            bestDiff = diff;
            hitY = hit.point.y;
            normal = hit.normal;
            isRamp = slopes.Contains(t) || IsWalkableSlope(hit.normal, minWalkableNormalY);
            found = true;
        }
        return found;
    }

    private ClearanceRank EvaluateClearance(Vector3 worldPos, Vector3 localPos, int roomIndex, Gate? crossingGate)
    {
        if (IsBlockedByCapsule(worldPos, localPos, roomIndex, walkerRadius, crossingGate)) return ClearanceRank.Blocked;
        if (IsBlockedByCapsule(worldPos, localPos, roomIndex, walkerRadius + PreferredMargin, crossingGate))
            return ClearanceRank.Strict;
        return ClearanceRank.Preferred;
    }

    private bool IsBlockedByCapsule(Vector3 worldPos, Vector3 localPos, int roomIndex, float radius, Gate? crossingGate)
    {
        float bottomOffset = radius + Mathf.Min(walkerStep * 0.4f, 0.06f);
        float topOffset = Mathf.Max(bottomOffset + 0.05f, walkerHeight - radius + walkerSkin);
        Vector3 worldBottom = new(worldPos.x, worldPos.y + bottomOffset, worldPos.z);
        Vector3 worldTop = new(worldPos.x, worldPos.y + topOffset, worldPos.z);

        int count = Physics.OverlapCapsuleNonAlloc(worldBottom, worldTop, radius, overlaps,
            NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
        if (count == overlaps.Length) return true;
        for (int i = 0; i < count; i++)
        {
            Collider c = overlaps[i];
            if (c is CharacterController) continue;
            if (NpcRegistry.IsNpcBody(c.transform)) continue;
            if (NpcPlayer.Pilot != null && c.transform.IsChildOf(NpcPlayer.Pilot.transform)) continue;
            if (crossingGate != null && c.transform.IsChildOf(crossingGate.transform))
                continue;
            return true;
        }

        // Check provisional inactive room colliders (if the room has not been live-loaded yet).
        if (roomIndex >= 0 && roomIndex < inactiveByRoom.Count && inactiveByRoom[roomIndex] is { } inactive)
        {
            Vector3 localBottom = new(localPos.x, localPos.y + bottomOffset, localPos.z);
            Vector3 localTop = new(localPos.x, localPos.y + topOffset, localPos.z);
            if (inactive.IntersectsCapsule(localBottom, localTop, radius, out _)) return true;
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

    private int FindRoomIndex(Snapshot snap, Vector3 worldPos)
    {
        Vector3 check = worldPos + Vector3.up * 0.5f;
        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            Room? room = snap.Rooms[i].Room;
            if (room != null && room.Contains(check)) return i;
        }
        return -1;
    }

    private static bool IsUnloadedLiveRoom(Snapshot snap, int roomIdx)
    {
        if (roomIdx < 0 || roomIdx >= snap.Rooms.Count) return false;
        RoomStatus rs = snap.Rooms[roomIdx];
        return rs.Room != null && !rs.Room.ContentEnabled && rs.LiveMeasured;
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
            if (obstacle is CharacterController) continue;
            if (NpcRegistry.IsNpcBody(obstacle.transform)) continue;
            if (NpcPlayer.Pilot != null && obstacle.transform.IsChildOf(NpcPlayer.Pilot.transform)) continue;
            if (flight != Guid.Empty && stairs.TryGetValue(obstacle.transform, out Guid id) && id == flight) continue;
            if (crossing != null && obstacle.transform.IsChildOf(crossing.transform)) continue;
            return "Body blocked by " + obstacle.name;
        }
        return null;
    }

    private static Vector2Int Bucket(Vector3 localPos) =>
        new(Mathf.FloorToInt(localPos.x / BucketSize), Mathf.FloorToInt(localPos.z / BucketSize));

    private int TryInsertNode(Snapshot snap, Guid moduleId, int cell, int roomIndex,
        Vector3 localFeet, Vector3 localNormal, NodeKind kind, ClearanceRank clearance, bool pinned)
    {
        Vector2Int key = Bucket(localFeet);
        if (nodeBuckets.TryGetValue(key, out List<int>? list))
        {
            for (int i = 0; i < list.Count; i++)
            {
                GeneratedNode existing = snap.Nodes[list[i]];
                if ((existing.LocalFeet - localFeet).sqrMagnitude < DedupSqrDist)
                {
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
            LocalFeet = localFeet,
            LocalNormal = localNormal,
            Kind = kind,
            Clearance = clearance,
            Pinned = pinned
        };
        snap.Nodes.Add(node);
        Vector2Int key = Bucket(localFeet);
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
        if (!isAirlock && a < ufParents.Count && b < ufParents.Count)
        {
            int ra = FindRoot(a), rb = FindRoot(b);
            if (ra != rb) ufParents[ra] = rb;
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
