using System;
using System.Collections.Generic;
using System.Diagnostics;
using NPC.Core.Agents;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StationNavLayout;

namespace NPC.Core.Navigation;

internal sealed partial class StationAutoNav
{
    internal const double DefaultFrameBudgetMs = 2.5;

    private enum BuildStage : byte
    {
        Discover,
        RoomColliders,
        DoorApproaches,
        SampleTiles,
        DockAndStairs,
        ExteriorTerrain,
        LinkInit,
        LinkCardinal,
        LinkSecondary,
        RecoverIsolated,
        SimplifyGrid,
        OpenDiagonals,
        Finalize,
        Done
    }

    private sealed class BuildJob(SpaceStation? station, Snapshot snap)
    {
        public readonly SpaceStation? Station = station;
        public readonly Snapshot Snap = snap;
        public bool IsRefinement;
        public HashSet<int>? DirtyRooms;
        public Snapshot? BaseSnapshot;
        public BuildStage Stage;
        public long MemStart;
        public double AccumulatedBuildMs;
        public double WorstSliceMs;
        public int SliceCount;

        // Cursors for resumable phases
        public int FrameCursor;
        public int TileCursor;
        public int LinkNodeCursor;
        public int SecondaryPhase;
        public int SecondaryCursor;
        public int SimplifySubStage;
        public int SimplifyCursor;
        public int SimplifyPass;
        public bool SimplifyChanged;
        public int DiagCursor;
        public int FirstNewNode;
        public bool RoomScopedCopied;

        // Intermediate state shared across resumable phases
        public List<NeighborPair> Gaps = [];
        public List<NeighborPair> Turns = [];
        public List<NeighborPair> RampFallbacks = [];
        public List<int>[]? Incident;
        public bool[]? Removed;
        public List<NeighborPair> DiagCandidates = [];
        public List<FlatSegment2D> ActiveEdges = [];
        public Dictionary<Vector2Int, List<int>> EdgeGrid = [];
        public int[]? DiagCount;
        public int[]? ActiveDegree;
        public readonly HashSet<int> CheckedEdges = [];

        // Terrain BFS state
        public bool TerrainInitialized;
        public readonly Queue<(int NodeIdx, Vector3 Local, int Depth)> TerrainQueue = new();
        public readonly HashSet<Vector2Int> TerrainAccepted = [];
        public readonly HashSet<Vector2Int> TerrainBlocked = [];
        public float TerrainMinX, TerrainMaxX, TerrainMinZ, TerrainMaxZ;
        public int TerrainAdded;
    }

    private static BuildJob? _activeJob;
    private static readonly HashSet<int> PendingDirtyRooms = [];
    private static bool _pendingFullObstacleRebuild;

    internal static bool HasPendingBuild => _activeJob != null;

    /// <summary>
    /// Called once per frame from <see cref="NodeViewer.Update"/> to advance any in-progress
    /// time-sliced navigation build within the frame budget, and to start debounced furniture
    /// rebuilds without stalling the main thread.
    /// </summary>
    internal static void Tick()
    {
        if (GameManager.Instance == null || !GameManager.Instance.SceneFullyLoaded ||
            (SceneLoader.Instance != null && SceneLoader.Instance.initializationStage))
        {
            return;
        }

        if (_pendingShipRebuildAt > 0f && Time.unscaledTime >= _pendingShipRebuildAt &&
            GameManager.Instance.PlayerShip != null)
        {
            _pendingShipRebuildAt = 0f;
            EnsureFreshShip(GameManager.Instance.PlayerShip, forceRebuild: true);
        }

        if (_activeJob != null)
        {
            StepPendingBuild(DefaultFrameBudgetMs);
            return;
        }

        if (_pendingObstacleRebuildAt > 0f && Time.unscaledTime >= _pendingObstacleRebuildAt &&
            _current != null && _current.Available && _current.Station != null && !_current.Station.Optimized)
        {
            _pendingObstacleRebuildAt = 0f;
            HashSet<int>? dirty = !_pendingFullObstacleRebuild && PendingDirtyRooms.Count > 0
                ? new HashSet<int>(PendingDirtyRooms)
                : null;
            PendingDirtyRooms.Clear();
            _pendingFullObstacleRebuild = false;
            StartBuildJob(_current.Station, isRefinement: false, dirtyRooms: dirty);
            StepPendingBuild(DefaultFrameBudgetMs);
        }
    }

    private static void CancelPendingJob()
    {
        if (_activeJob == null) return;
        Builder.ClearReferences();
        _activeJob = null;
    }

    private static void StartBuildJob(SpaceStation station, bool isRefinement, HashSet<int>? dirtyRooms)
    {
        CancelPendingJob();

        EntityId stationId = station.GetEntityId();
        bool sameStation = _current != null && _current.Station == station && _current.StationId.Equals(stationId);
        Snapshot snap = new()
        {
            Station = station,
            StationId = stationId,
            StationName = station.gameObject.name,
            LastWasCacheHit = false,
            PendingRoomRefinements = false,
            RebuildCount = sameStation && _current != null ? _current.RebuildCount : 0,
            RoomRefineCount = sameStation && _current != null ? _current.RoomRefineCount : 0
        };
        if (sameStation && _current != null)
        {
            foreach (EntityId liveId in _current.LiveMeasuredRooms) snap.LiveMeasuredRooms.Add(liveId);
        }

        _activeJob = new BuildJob(station, snap)
        {
            IsRefinement = isRefinement,
            DirtyRooms = dirtyRooms != null && sameStation && _current != null && _current.Available ? dirtyRooms : null,
            BaseSnapshot = dirtyRooms != null && sameStation && _current != null && _current.Available ? _current : null,
            Stage = BuildStage.Discover,
            MemStart = GC.GetTotalMemory(false)
        };
    }

    /// <summary>
    /// Advances the active build job by at most <paramref name="budgetMs"/> milliseconds.
    /// Returns true if a job completed during this call.
    /// </summary>
    internal static bool StepPendingBuild(double budgetMs = DefaultFrameBudgetMs)
    {
        BuildJob? job = _activeJob;
        if (job == null) return false;

        if (job.Station == null || job.Station.Optimized)
        {
            CancelPendingJob();
            return false;
        }

        long sliceStart = Stopwatch.GetTimestamp();
        bool completed = false;
        try
        {
            while (job.Stage != BuildStage.Done)
            {
                bool stageDone = Builder.StepJob(job, sliceStart, budgetMs);
                if (!stageDone) break;
                if (job.Stage != BuildStage.Done && ElapsedMs(sliceStart) >= budgetMs) break;
            }
            completed = job.Stage == BuildStage.Done;
        }
        catch (Exception ex)
        {
            job.Snap.Available = false;
            job.Snap.Status = "Generation error: " + ex.Message;
            NpcLog.Core.LogError("[autonav] Generation failed for '" + job.Snap.StationName + "': " + ex);
            Builder.ClearReferences();
            _activeJob = null;
            return false;
        }

        double sliceMs = ElapsedMs(sliceStart);
        job.AccumulatedBuildMs += sliceMs;
        job.SliceCount++;
        if (sliceMs > job.WorstSliceMs) job.WorstSliceMs = sliceMs;

        if (completed)
        {
            CommitCompletedJob(job);
            return true;
        }
        return false;
    }

    private static void CommitCompletedJob(BuildJob job)
    {
        Snapshot snap = job.Snap;
        snap.LastBuildMs = job.AccumulatedBuildMs;
        snap.Profile.TotalBuildMs = job.AccumulatedBuildMs;
        snap.Profile.WorstSliceMs = job.WorstSliceMs;
        snap.Profile.SliceCount = job.SliceCount;
        snap.Profile.BuildAllocBytes = Math.Max(0, GC.GetTotalMemory(false) - job.MemStart);
        snap.RebuildCount++;
        if (job.IsRefinement) snap.RoomRefineCount++;
        snap.GenerationRevision = ++_globalRevision;

        Builder.ClearReferences();
        _activeJob = null;
        _current = snap;

        if (snap.Available)
        {
            RefreshDynamicDoors(snap, NpcRegistry.ActingNpc as NpcAgent, force: true);
            snap.Profile.DynamicDoorsMs = snap.LastDynamicMs;
            if (NpcLog.Level >= 1)
            {
                string mode = job.DirtyRooms != null ? $"Updated {job.DirtyRooms.Count} room(s) in"
                    : (job.IsRefinement ? "Refined" : "Built");
                NpcLog.Core.LogInfo(
                    $"[autonav] {mode} '{snap.StationName}' in {snap.LastBuildMs:0.0} ms " +
                    $"({snap.Profile.SliceCount} slices, worst {snap.Profile.WorstSliceMs:0.0} ms): " +
                    $"{snap.Nodes.Count} nodes ({snap.Reach.UsableCount} usable, {snap.Reach.DoorGatedCount} door-gated, " +
                    $"{snap.Reach.UnreachableCount} unreachable), {snap.Links.Count} links, " +
                    $"{snap.Reach.StructuralComponentCount} components, dock={snap.DockLinked}, " +
                    $"ramps={snap.RampCount}, stairs={snap.StairCount}, bridges={snap.BridgeNodeCount}, pruned={snap.PrunedNodeCount}");
            }
        }
    }

    private bool StepJob(BuildJob job, long sliceStart, double budgetMs)
    {
        Snapshot snap = job.Snap;
        SpaceStation? station = job.Station;
        if (station == null)
        {
            job.Stage = BuildStage.Done;
            return true;
        }

        switch (job.Stage)
        {
            case BuildStage.Discover:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    snap.ClearData();
                    ClearReferences();
                    stationTransform = station.transform;
                    cachedProbeLayers = NavProbe.ProbeLayers;

                    ResolveWalkerDimensions(NpcPlayer.Controller);
                    snap.WalkerRadius = walkerRadius;
                    snap.WalkerHeight = walkerHeight;
                    snap.WalkerStep = walkerStep;
                    snap.WalkerSlope = Mathf.Acos(minWalkableNormalY) * Mathf.Rad2Deg;

                    if (!DiscoverStationGeometry(station))
                    {
                        snap.Status = "No walkable floor geometry found";
                        snap.Available = false;
                        job.Stage = BuildStage.Done;
                        return true;
                    }
                    snap.ModuleCount = tiles.Count + frames.Count + flights.Count;
                    snap.Profile.DiscoverMs = ElapsedMs(t0);

                    t0 = Stopwatch.GetTimestamp();
                    PrepareRooms(station, snap, job.IsRefinement);
                    BuildGateSpatialIndex(station, stationTransform, snap);
                    tiles.Sort(static (a, b) => a.Id.CompareTo(b.Id));
                    frames.Sort(static (a, b) => a.Id.CompareTo(b.Id));
                    snap.Profile.RoomsAndGatesMs = ElapsedMs(t0);

                    job.Stage = BuildStage.RoomColliders;
                    return true;
                }

            case BuildStage.RoomColliders:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    // Always index all rooms so boundary checks (e.g. doorways into adjacent rooms) stay exact.
                    roomColliders.Build(snap.Rooms, RequireStation(), cachedProbeLayers);
                    snap.Profile.RoomCollidersMs = ElapsedMs(t0);
                    snap.Profile.IndexedColliderCount = roomColliders.IndexedCount;
                    snap.Profile.CopiedMeshColliderCount = roomColliders.CopiedMeshCount;

                    t0 = Stopwatch.GetTimestamp();
                    if (roomColliders.CopiedMeshCount > 0) Physics.SyncTransforms();
                    snap.Profile.SyncTransformsMs = ElapsedMs(t0);

                    if (job.DirtyRooms != null && job.BaseSnapshot != null)
                    {
                        PrepareRoomScopedCopy(job);
                        job.Stage = BuildStage.DoorApproaches;
                        return true;
                    }

                    job.Stage = BuildStage.DoorApproaches;
                    return true;
                }

            case BuildStage.DoorApproaches:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool done = job.DirtyRooms != null
                        ? SampleDirtyDoorApproachesSliced(snap, job, sliceStart, budgetMs)
                        : SampleDoorApproachesSliced(snap, ref job.FrameCursor, sliceStart, budgetMs);
                    snap.Profile.DoorApproachesMs += ElapsedMs(t0);
                    if (done) job.Stage = BuildStage.SampleTiles;
                    return done;
                }

            case BuildStage.SampleTiles:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool done = job.DirtyRooms != null
                        ? SampleDirtyTilesSliced(snap, job, sliceStart, budgetMs)
                        : SampleTilesSliced(snap, ref job.TileCursor, sliceStart, budgetMs);
                    snap.Profile.SampleTilesMs += ElapsedMs(t0);
                    if (done)
                    {
                        if (job.DirtyRooms != null)
                        {
                            long tAl = Stopwatch.GetTimestamp();
                            SampleAirlockExteriors(station, snap, job.DirtyRooms);
                            snap.Profile.AirlocksMs = ElapsedMs(tAl);
                            job.Stage = BuildStage.LinkInit;
                        }
                        else
                        {
                            job.Stage = BuildStage.DockAndStairs;
                        }
                    }
                    return done;
                }

            case BuildStage.DockAndStairs:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    SampleDockEntry(station, snap);
                    snap.Profile.DockEntryMs = ElapsedMs(t0);

                    t0 = Stopwatch.GetTimestamp();
                    SampleStairs(snap);
                    snap.Profile.StairsMs = ElapsedMs(t0);

                    t0 = Stopwatch.GetTimestamp();
                    SampleAirlockExteriors(station, snap);
                    snap.Profile.AirlocksMs = ElapsedMs(t0);

                    job.Stage = BuildStage.ExteriorTerrain;
                    return true;
                }

            case BuildStage.ExteriorTerrain:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool done = SampleExteriorTerrainSliced(station, snap, job, sliceStart, budgetMs);
                    snap.Profile.TerrainMs += ElapsedMs(t0);
                    if (done) job.Stage = BuildStage.LinkInit;
                    return done;
                }

            case BuildStage.LinkInit:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    if (job.DirtyRooms != null && job.BaseSnapshot != null)
                    {
                        InitRoomScopedLinking(job);
                    }
                    else
                    {
                        InitLinking(snap);
                    }
                    snap.Profile.LinkNeighborsMs += ElapsedMs(t0);
                    job.Stage = BuildStage.LinkCardinal;
                    return true;
                }

            case BuildStage.LinkCardinal:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool done = LinkCardinalSliced(snap, job, sliceStart, budgetMs);
                    snap.Profile.LinkNeighborsMs += ElapsedMs(t0);
                    if (done) job.Stage = BuildStage.LinkSecondary;
                    return done;
                }

            case BuildStage.LinkSecondary:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool done = LinkSecondarySliced(snap, job, sliceStart, budgetMs);
                    snap.Profile.LinkNeighborsMs += ElapsedMs(t0);
                    if (done) job.Stage = BuildStage.RecoverIsolated;
                    return done;
                }

            case BuildStage.RecoverIsolated:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    RecoverIsolatedTileNodes(snap);
                    snap.Profile.RecoverIsolatedMs = ElapsedMs(t0);
                    job.Stage = BuildStage.SimplifyGrid;
                    return true;
                }

            case BuildStage.SimplifyGrid:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool done = SimplifyGridCoreSliced(snap, job, sliceStart, budgetMs);
                    snap.Profile.SimplifyGridMs += ElapsedMs(t0);
                    if (done) job.Stage = BuildStage.OpenDiagonals;
                    return done;
                }

            case BuildStage.OpenDiagonals:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool done = AddOpenSpaceDiagonalsSliced(snap, job, sliceStart, budgetMs);
                    snap.Profile.OpenDiagonalsMs += ElapsedMs(t0);
                    if (done) job.Stage = BuildStage.Finalize;
                    return done;
                }

            case BuildStage.Finalize:
                {
                    long t0 = Stopwatch.GetTimestamp();
                    bool[] removed = job.Removed ?? new bool[snap.Nodes.Count];
                    PruneDisconnectedTerrain(snap, removed);
                    PruneAndFinalize(snap, removed);
                    snap.Available = snap.Nodes.Count > 0;
                    snap.Status = snap.Available ? "OK" : "No walkable surface nodes found";
                    snap.Profile.FinalizeMs = ElapsedMs(t0);
                    job.Stage = BuildStage.Done;
                    return true;
                }

            default:
                job.Stage = BuildStage.Done;
                return true;
        }
    }

    private int[]? _roomScopedBaseToNew;

    private void PrepareRoomScopedCopy(BuildJob job)
    {
        if (job.BaseSnapshot == null || job.DirtyRooms == null) return;
        Snapshot baseSnap = job.BaseSnapshot;
        Snapshot snap = job.Snap;
        HashSet<int> dirty = job.DirtyRooms;

        int[] baseToNew = new int[baseSnap.Nodes.Count];
        Array.Fill(baseToNew, -1);
        for (int i = 0; i < baseSnap.Nodes.Count; i++)
        {
            GeneratedNode bn = baseSnap.Nodes[i];
            bool keep = bn.RoomIndex < 0 || !dirty.Contains(bn.RoomIndex) ||
                        bn.Kind is NodeKind.Stair or NodeKind.DockEntry || bn.IsOutdoor;
            if (!keep) continue;
            int ni = ForceInsertNode(snap, bn.ModuleId, bn.Cell, bn.RoomIndex, bn.LocalFeet,
                bn.LocalNormal, bn.Kind, bn.Clearance, bn.Pinned);
            snap.Nodes[ni].IsOutdoor = bn.IsOutdoor;
            snap.Nodes[ni].IsTerrain = bn.IsTerrain;
            baseToNew[i] = ni;
            if (bn.Kind == NodeKind.Ramp) snap.RampCount++;
            else if (bn.Kind == NodeKind.Stair) snap.StairCount++;
            else if (bn.Kind == NodeKind.Bridge) snap.BridgeNodeCount++;
        }
        foreach (int d in baseSnap.DockEntries)
        {
            if (d >= 0 && d < baseToNew.Length && baseToNew[d] >= 0) snap.DockEntries.Add(baseToNew[d]);
        }
        snap.DockLinked = snap.DockEntries.Count > 0;
        foreach (int o in baseSnap.OutdoorEntries)
        {
            if (o >= 0 && o < baseToNew.Length && baseToNew[o] >= 0) snap.OutdoorEntries.Add(baseToNew[o]);
        }
        snap.StairSummary = baseSnap.StairSummary;
        _roomScopedBaseToNew = baseToNew;
        job.FirstNewNode = snap.Nodes.Count;
        job.LinkNodeCursor = job.FirstNewNode;
        job.RoomScopedCopied = true;
    }

    private bool SampleDirtyDoorApproachesSliced(Snapshot snap, BuildJob job, long sliceStart, double budgetMs)
    {
        if (job.DirtyRooms == null) return true;
        HashSet<int> dirty = job.DirtyRooms;
        while (job.FrameCursor < frames.Count)
        {
            int idx = job.FrameCursor++;
            var (_, frame, _) = frames[idx];
            if (frame == null) continue;
            bool touchesDirty =
                dirty.Contains(FindRoomIndex(snap, frame.position + frame.forward * 0.75f)) ||
                dirty.Contains(FindRoomIndex(snap, frame.position - frame.forward * 0.75f)) ||
                dirty.Contains(FindRoomIndex(snap, frame.position + frame.forward * 1.25f)) ||
                dirty.Contains(FindRoomIndex(snap, frame.position - frame.forward * 1.25f)) ||
                dirty.Contains(FindRoomIndex(snap, frame.position + frame.right * 0.75f)) ||
                dirty.Contains(FindRoomIndex(snap, frame.position - frame.right * 0.75f));
            if (touchesDirty) SampleSingleDoorApproach(snap, idx);
            if (job.FrameCursor < frames.Count && ElapsedMs(sliceStart) >= budgetMs) return false;
        }
        return true;
    }

    private bool SampleDirtyTilesSliced(Snapshot snap, BuildJob job, long sliceStart, double budgetMs)
    {
        if (job.DirtyRooms == null) return true;
        HashSet<int> dirty = job.DirtyRooms;
        while (job.TileCursor < tiles.Count)
        {
            int idx = job.TileCursor++;
            var (_, tile) = tiles[idx];
            if (tile != null && TileOverlapsDirtyRoom(snap, tile, dirty))
            {
                SampleSingleTile(snap, idx);
                if (job.TileCursor < tiles.Count && ElapsedMs(sliceStart) >= budgetMs) return false;
            }
        }
        return true;
    }

    private void InitRoomScopedLinking(BuildJob job)
    {
        if (job.BaseSnapshot == null) return;
        Snapshot baseSnap = job.BaseSnapshot;
        Snapshot snap = job.Snap;
        int[]? baseToNew = _roomScopedBaseToNew;
        _roomScopedBaseToNew = null;

        ufParents.Clear();
        snap.Adjacency.Clear();
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            ufParents.Add(i);
            snap.Adjacency.Add([]);
        }
        if (baseToNew != null)
        {
            for (int i = 0; i < baseSnap.Links.Count; i++)
            {
                GeneratedLink bl = baseSnap.Links[i];
                int na = bl.A >= 0 && bl.A < baseToNew.Length ? baseToNew[bl.A] : -1;
                int nb = bl.B >= 0 && bl.B < baseToNew.Length ? baseToNew[bl.B] : -1;
                if (na < 0 || nb < 0) continue;
                AddLink(snap, na, nb, bl.Cost, bl.Gates, bl.IsDoor, bl.IsRamp, bl.IsStair, bl.IsAirlock, bl.Bidirectional,
                    bl.IsOpenDiagonal);
            }
        }
        for (int i = 0; i < airlockChains.Count; i++)
        {
            var (a, b, gate) = airlockChains[i];
            if (a < 0 || b < 0 || a == b || HasLink(snap, a, b)) continue;
            float cost = Vector3.Distance(snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet);
            AddLink(snap, a, b, cost, [gate], isDoor: true, isRamp: false, isStair: false, isAirlock: true, bidirectional: true);
        }
        foreach (var (door, (negative, positive)) in doorApproaches)
        {
            if (!NpcDoors.IsAirlockGate(door))
                TryLink(snap, negative, positive, door, reportRejection: true);
        }
    }

    private static bool HasLink(Snapshot snap, int a, int b)
    {
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            if ((link.A == a && link.B == b) || (link.A == b && link.B == a)) return true;
        }
        return false;
    }

    private static bool TileOverlapsDirtyRoom(Snapshot snap, Transform tile, HashSet<int> dirty)
    {
        Vector3 pos = tile.position;
        Vector3 scale = tile.lossyScale;
        int w = Mathf.Clamp(Mathf.RoundToInt(Mathf.Abs(scale.x)), 1, 64);
        int d = Mathf.Clamp(Mathf.RoundToInt(Mathf.Abs(scale.z)), 1, 64);
        if (w == 1 && d == 1)
        {
            return dirty.Contains(FindRoomIndex(snap, pos));
        }
        // Check corners + center for multi-tile slabs.
        if (dirty.Contains(FindRoomIndex(snap, pos))) return true;
        float hx = (w * Tile) * 0.5f;
        float hz = (d * Tile) * 0.5f;
        Vector3 rx = tile.right * hx;
        Vector3 rz = tile.forward * hz;
        return dirty.Contains(FindRoomIndex(snap, pos + rx + rz)) ||
               dirty.Contains(FindRoomIndex(snap, pos + rx - rz)) ||
               dirty.Contains(FindRoomIndex(snap, pos - rx + rz)) ||
               dirty.Contains(FindRoomIndex(snap, pos - rx - rz));
    }

    private void InitLinking(Snapshot snap)
    {
        ufParents.Clear();
        snap.Adjacency.Clear();
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            ufParents.Add(i);
            snap.Adjacency.Add([]);
        }
        for (int i = 0; i < stairChains.Count; i++)
        {
            var (a, b) = stairChains[i];
            if (a < 0 || b < 0 || a == b) continue;
            float cost = Vector3.Distance(snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet);
            Gate[]? gateArr = FindGatesBetween(snap, snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet, out bool isDoor, out bool isAirlock);
            AddLink(snap, a, b, cost, gateArr, isDoor, isRamp: false, isStair: true, isAirlock, bidirectional: true);
        }
        for (int i = 0; i < airlockChains.Count; i++)
        {
            var (a, b, gate) = airlockChains[i];
            if (a < 0 || b < 0 || a == b) continue;
            float cost = Vector3.Distance(snap.Nodes[a].LocalFeet, snap.Nodes[b].LocalFeet);
            AddLink(snap, a, b, cost, [gate], isDoor: true, isRamp: false, isStair: false, isAirlock: true, bidirectional: true);
        }
        foreach (var (door, (negative, positive)) in doorApproaches)
        {
            if (!NpcDoors.IsAirlockGate(door))
                TryLink(snap, negative, positive, door, reportRejection: true);
        }
    }
}
