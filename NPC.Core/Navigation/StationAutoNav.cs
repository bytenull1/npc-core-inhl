using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using BepInEx.Bootstrap;
using NPC.Core.Agents;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StationNavLayout;

namespace NPC.Core.Navigation;

/// <summary>
/// Shared, cached automatic navigation generator for docked Map Builder campaign stations.
/// Used identically by both the F8->P preview overlay and opt-in generated routing so what
/// is drawn always matches what an NPC can walk. Stores all coordinates in station-local space.
/// </summary>
internal sealed partial class StationAutoNav
{
    internal enum NodeKind : byte
    {
        Flat,
        Ramp,
        DoorApproach,
        DockEntry,
        Stair,
        Bridge
    }

    internal sealed class GeneratedNode
    {
        public int Index;
        public Guid ModuleId;
        public int Cell;
        public int RoomIndex; // -1 if outside authored room bounds
        public Vector3 LocalFeet;
        public Vector3 LocalNormal;
        public NodeKind Kind;
        public ClearanceRank Clearance;
        public bool Pinned;
        public bool IsOutdoor;
        public NavGraph.Node GraphNode = null!; // set when snapshot is finalized
    }

    internal sealed class GeneratedLink
    {
        public int A;
        public int B;
        public float Cost;
        public Gate[]? Gates;
        public bool IsDoor;
        public bool IsRamp;
        public bool IsStair;
        public bool IsAirlock;
        public bool Bidirectional;
        public bool Blocked;
        public string? BlockReason;
    }

    internal readonly record struct RejectedCrossing(Vector3 LocalA, Vector3 LocalB, string Reason);

    internal sealed class GateEntry
    {
        public Gate Gate = null!; // always set by its object initializer
        public Transform Frame = null!; // always set by its object initializer
        public Vector3 WorldOrigin;
        public Vector3 LocalOrigin;
        public Vector3 LocalForward;
        public Vector3 LocalRight;
        public float ClearHalfWidth;
        public bool Linked;
        public bool IsAirlock;
        public bool Accessible;
        public string? BlockReason;
    }

    internal sealed class RoomStatus
    {
        public Room? Room;
        public EntityId RoomId;
        public string Name = "";
        public bool LiveMeasured;
        public bool Provisional;
        public bool ReachableFromDock;
        public int NodeCount;
    }

    internal sealed class Snapshot
    {
        public SpaceStation? Station;
        public EntityId StationId;
        public string StationName = "";
        public int ModuleCount;
        public int GenerationRevision;
        public bool Available;
        public string Status = "No campaign station docked";
        public bool LastWasCacheHit;
        public double LastBuildMs;
        public double LastDynamicMs;
        public int RebuildCount;
        public int RoomRefineCount;
        public int RampCount;
        public int StairCount;
        public int DoorLinkCount;
        public int BlockedDoorLinkCount;
        public int BridgeNodeCount;
        public int PrunedNodeCount;
        public bool PendingRoomRefinements;
        public int LastDynamicFrame = -1;
        public int LastDynamicAgentId;
        public bool DockLinked;
        public string? StairSummary;
        public float WalkerRadius;
        public float WalkerHeight;
        public float WalkerStep;
        public float WalkerSlope;

        public readonly List<GeneratedNode> Nodes = [];
        public readonly Dictionary<int, GeneratedNode> NodesById = [];
        public readonly List<GeneratedLink> Links = [];
        public readonly List<List<ReachEdge>> Adjacency = [];
        public readonly List<GateEntry> Gates = [];
        public readonly List<int> DockEntries = [];
        public readonly List<int> OutdoorEntries = [];
        public readonly List<(Gate Gate, Vector3 LocalMid)> RejectedDoorMidpoints = [];
        public readonly List<RejectedCrossing> Rejected = [];
        public readonly List<RoomStatus> Rooms = [];
        public readonly HashSet<EntityId> PendingRooms = [];
        public readonly HashSet<EntityId> LiveMeasuredRooms = [];
        public readonly List<int> StructuralNodeIndices = [];
        public readonly List<int> UsableNodeIndices = [];
        public readonly List<int> OutdoorUsableNodeIndices = [];
        public readonly Dictionary<int, List<int>> UsableByRoom = [];
        public readonly Dictionary<string, RoomStatus> RoomByName = new(StringComparer.Ordinal);
        public ReachResult Reach = new();
        public float LastRejectedDoorProbeAt = -999f;

        public bool FitsWalker(CharacterController? controller) =>
            controller != null && controller.radius <= WalkerRadius + 0.001f &&
            controller.height <= WalkerHeight + 0.001f && controller.stepOffset >= WalkerStep - 0.001f &&
            controller.slopeLimit >= WalkerSlope - 0.001f;

        public void ClearData()
        {
            Nodes.Clear();
            NodesById.Clear();
            Links.Clear();
            Adjacency.Clear();
            Gates.Clear();
            DockEntries.Clear();
            OutdoorEntries.Clear();
            RejectedDoorMidpoints.Clear();
            Rejected.Clear();
            StructuralNodeIndices.Clear();
            UsableNodeIndices.Clear();
            OutdoorUsableNodeIndices.Clear();
            UsableByRoom.Clear();
            DockLinked = false;
            RampCount = 0;
            StairCount = 0;
            DoorLinkCount = 0;
            BlockedDoorLinkCount = 0;
            BridgeNodeCount = 0;
            PrunedNodeCount = 0;
            StairSummary = null;
        }
    }

    private delegate bool VisitModules(SpaceStation station, Action<Guid, string, Transform?, Gate?> read);

    private static VisitModules? _visit;
    private static bool _eventsBound;
    private static bool _mapBuilderMissingLogged;
    private static int _globalRevision;
    private static int _nextGeneratedId = -1;
    private static Snapshot? _current;
    private static readonly StationAutoNav Builder = new();
    private static readonly Stopwatch Timer = new();
    private static float _lastUnavailableLogAt = -999f;

    internal static int Revision => _globalRevision;
    internal static Snapshot? Current => _current;

    internal static void Invalidate(string reason)
    {
        if (_current != null)
        {
            _current.Station = null;
            _current.Available = false;
            _current.Status = reason;
            _current = null;
        }
        _globalRevision++;
        if (NpcLog.Level >= 2) NpcLog.Core.LogInfo("[autonav] Invalidated: " + reason);
    }

    internal static void ResetScene()
    {
        _eventsBound = false;
        _visit = null;
        Invalidate("Scene reset");
    }

    internal static void NotifyRoomLoaded(Room room)
    {
        Snapshot? snap = _current;
        if (snap == null || room == null) return;
        EntityId id = room.GetEntityId();
        if (snap.LiveMeasuredRooms.Contains(id)) return;

        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            RoomStatus status = snap.Rooms[i];
            if (status.Room != room || !status.Provisional) continue;
            if (snap.PendingRooms.Add(id))
            {
                snap.PendingRoomRefinements = true;
                if (NpcLog.Level >= 2)
                {
                    NpcLog.Core.LogInfo($"[autonav] Queued live refinement for room '{status.Name}' at '{snap.StationName}'");
                }
            }
            return;
        }
    }

    internal static void NotifyUndocked(Docker docker)
    {
        Snapshot? snap = _current;
        if (snap == null || snap.Station == null || docker == null) return;
        if (snap.Station.Docker == docker) Invalidate("Ship undocked from " + snap.StationName);
    }

    internal static bool TryEnsureMapBuilder(out string? unavailableReason)
    {
        unavailableReason = null;
        if (!Chainloader.PluginInfos.TryGetValue("com.bytenull1.mapbuilder", out var plugin) ||
            plugin.Instance == null)
        {
            unavailableReason = "Map Builder unavailable";
            if (!_mapBuilderMissingLogged && NpcLog.Level >= 2)
            {
                _mapBuilderMissingLogged = true;
                NpcLog.Core.LogInfo("[autonav] Map Builder not installed; automatic campaign navigation disabled");
            }
            return false;
        }

        _mapBuilderMissingLogged = false;
        Type? api = plugin.Instance.GetType().Assembly.GetType("MapBuilder.Api.MapBuilderApi");
        if (api == null)
        {
            unavailableReason = "MapBuilderApi type missing";
            return false;
        }

        _visit ??= api.GetMethod("TryVisitCampaignModulesV1")?.CreateDelegate(typeof(VisitModules)) as VisitModules;
        if (_visit == null)
        {
            unavailableReason = "Requires Map Builder API 1.1";
            return false;
        }

        BindMapBuilderEvents(api);
        return true;
    }

    private static void BindMapBuilderEvents(Type api)
    {
        if (_eventsBound) return;
        _eventsBound = true;
        try
        {
            EventInfo? restored = api.GetEvent("OnCampaignStationsRestored");
            if (restored != null && restored.AddMethod != null)
            {
                Action handler = OnCampaignStationsRestored;
                restored.AddMethod.Invoke(null, [handler]);
            }

            EventInfo? placed = api.GetEvent("OnStationPlaced");
            if (placed != null && placed.EventHandlerType != null && placed.AddMethod != null)
            {
                MethodInfo? callback = typeof(StationAutoNav).GetMethod(nameof(OnStationPlaced),
                    BindingFlags.NonPublic | BindingFlags.Static);
                if (callback != null)
                {
                    Delegate handler = Delegate.CreateDelegate(placed.EventHandlerType, callback);
                    placed.AddMethod.Invoke(null, [handler]);
                }
            }
        }
        catch (Exception ex)
        {
            NpcLog.Core.LogWarning("[autonav] Could not bind Map Builder placement events: " + ex.Message);
        }
    }

    private static void OnCampaignStationsRestored() => Invalidate("Campaign stations restored");
    private static void OnStationPlaced(object _) => Invalidate("New campaign station placed");

    internal static Snapshot EnsureFresh(SpaceStation? station, bool forceRebuild = false, bool forPreview = false)
    {
        if (station == null)
        {
            return EmptySnapshot("Dock at one campaign station");
        }

        if (!TryEnsureMapBuilder(out string? missing))
        {
            if (!forPreview && Time.unscaledTime >= _lastUnavailableLogAt + 30f && NpcLog.Level >= 1)
            {
                _lastUnavailableLogAt = Time.unscaledTime;
                NpcLog.Core.LogInfo("[autonav] " + (missing ?? "Map Builder unavailable"));
            }
            return EmptySnapshot(missing ?? "Map Builder unavailable");
        }

        EntityId stationId = station.GetEntityId();
        bool sameStation = _current != null && _current.Station == station && _current.StationId.Equals(stationId);

        if (station.Optimized)
        {
            if (sameStation) Invalidate("Station optimized (distant)");
            return EmptySnapshot("Station geometry is optimized (too far)");
        }

        if (sameStation && _current != null && !forceRebuild && !_current.PendingRoomRefinements && _current.Available)
        {
            _current.LastWasCacheHit = true;
            RefreshDynamicDoors(_current, NpcRegistry.ActingNpc as NpcAgent, force: false);
            return _current;
        }

        Snapshot snap = sameStation && _current != null ? _current : new Snapshot();
        bool wasRefine = sameStation && snap.PendingRoomRefinements && !forceRebuild && snap.Available;
        if (!sameStation)
        {
            snap.LiveMeasuredRooms.Clear();
            snap.Rooms.Clear();
            snap.RoomByName.Clear();
        }

        snap.Station = station;
        snap.StationId = stationId;
        snap.StationName = station.gameObject.name;
        snap.LastWasCacheHit = false;
        snap.PendingRoomRefinements = false;

        Timer.Restart();
        bool ok;
        try
        {
            ok = Builder.Build(station, snap, wasRefine);
        }
        catch (Exception ex)
        {
            snap.Available = false;
            snap.Status = "Generation error: " + ex.Message;
            NpcLog.Core.LogError("[autonav] Generation failed for '" + snap.StationName + "': " + ex);
            ok = false;
        }
        finally
        {
            Builder.ClearReferences();
        }
        Timer.Stop();

        snap.LastBuildMs = Timer.Elapsed.TotalMilliseconds;
        snap.RebuildCount++;
        if (wasRefine) snap.RoomRefineCount++;
        snap.GenerationRevision = ++_globalRevision;
        _current = snap;

        if (ok)
        {
            RefreshDynamicDoors(snap, NpcRegistry.ActingNpc as NpcAgent, force: true);
            if (NpcLog.Level >= 1)
            {
                NpcLog.Core.LogInfo(
                    $"[autonav] {(wasRefine ? "Refined" : "Built")} '{snap.StationName}' in {snap.LastBuildMs:0.0} ms: " +
                    $"{snap.Nodes.Count} nodes ({snap.Reach.UsableCount} usable, {snap.Reach.DoorGatedCount} door-gated, " +
                    $"{snap.Reach.UnreachableCount} unreachable), {snap.Links.Count} links, " +
                    $"{snap.Reach.StructuralComponentCount} components, dock={snap.DockLinked}, " +
                    $"ramps={snap.RampCount}, stairs={snap.StairCount}, bridges={snap.BridgeNodeCount}, pruned={snap.PrunedNodeCount}");
            }
        }
        return snap;
    }

    private static Snapshot EmptySnapshot(string reason) => new()
    {
        Available = false,
        Status = reason
    };

    /// <summary>
    /// Fast dynamic pass that re-evaluates gate lock/PIN/open permissions and recomputes
    /// dock-rooted usability without re-sampling geometry or rebuilding static topology.
    /// </summary>
    internal static void RefreshDynamicDoors(Snapshot snap, NpcAgent? acting, bool force)
    {
        if (!snap.Available) return;
        int agentId = acting != null ? acting.GetEntityId().GetHashCode() : 0;
        if (!force && snap.LastDynamicFrame == Time.frameCount && snap.LastDynamicAgentId == agentId) return;

        snap.LastDynamicFrame = Time.frameCount;
        snap.LastDynamicAgentId = agentId;

        double startTicks = Stopwatch.GetTimestamp();

        // Evaluate each unique gate once for this acting NPC.
        for (int i = 0; i < snap.Gates.Count; i++)
        {
            GateEntry entry = snap.Gates[i];
            if (entry.Gate == null || !entry.Gate.gameObject.activeInHierarchy)
            {
                entry.Accessible = false;
                entry.BlockReason = "gate missing or inactive";
                continue;
            }
            if (entry.IsAirlock)
            {
                entry.Accessible = false;
                entry.BlockReason = "airlock gate";
                continue;
            }
            string? reason = entry.Gate.Data == null
                ? "gate data missing"
                : NpcDoors.RoutingBlockReason(entry.Gate);
            entry.Accessible = reason == null;
            entry.BlockReason = reason;
        }

        Dictionary<Gate, GateEntry> gateMap = [];
        for (int i = 0; i < snap.Gates.Count; i++)
        {
            if (snap.Gates[i].Gate != null) gateMap[snap.Gates[i].Gate] = snap.Gates[i];
        }

        int doorLinks = 0;
        int blockedDoorLinks = 0;
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            bool blocked = false;
            string? reason = null;
            if (link.Gates != null && link.Gates.Length > 0)
            {
                for (int g = 0; g < link.Gates.Length; g++)
                {
                    Gate gate = link.Gates[g];
                    if (gate == null)
                    {
                        blocked = true;
                        reason = "gate missing";
                        break;
                    }
                    if (gateMap.TryGetValue(gate, out GateEntry? ge))
                    {
                        if (!ge.Accessible)
                        {
                            blocked = true;
                            reason = ge.BlockReason ?? "gate blocked";
                            break;
                        }
                    }
                    else
                    {
                        string? r = NpcDoors.RoutingBlockReason(gate);
                        if (r != null)
                        {
                            blocked = true;
                            reason = r;
                            break;
                        }
                    }
                }
            }
            link.Blocked = blocked;
            link.BlockReason = reason;
            if (link.IsDoor)
            {
                doorLinks++;
                if (blocked) blockedDoorLinks++;
            }
        }

        snap.DoorLinkCount = doorLinks;
        snap.BlockedDoorLinkCount = blockedDoorLinks;

        // Rebuild adjacency ReachEdge list cleanly in-place.
        for (int i = 0; i < snap.Adjacency.Count; i++) snap.Adjacency[i].Clear();
        for (int i = 0; i < snap.Links.Count; i++)
        {
            GeneratedLink link = snap.Links[i];
            bool accessible = !link.Blocked;
            snap.Adjacency[link.A].Add(new ReachEdge(link.B, link.Cost, link.IsDoor, accessible, link.IsAirlock));
            if (link.Bidirectional)
            {
                snap.Adjacency[link.B].Add(new ReachEdge(link.A, link.Cost, link.IsDoor, accessible, link.IsAirlock));
            }
        }

        ClassifyReachability(snap.Nodes.Count, snap.Adjacency, snap.DockEntries, snap.Reach, snap.OutdoorEntries);

        snap.StructuralNodeIndices.Clear();
        snap.UsableNodeIndices.Clear();
        snap.OutdoorUsableNodeIndices.Clear();
        snap.UsableByRoom.Clear();
        for (int i = 0; i < snap.Rooms.Count; i++) snap.Rooms[i].ReachableFromDock = false;

        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            ReachState state = snap.Reach.States[i];
            if (state == ReachState.Unreachable) continue;
            snap.StructuralNodeIndices.Add(i);

            GeneratedNode gn = snap.Nodes[i];
            if (state == ReachState.OutdoorUsable)
            {
                gn.IsOutdoor = true;
                gn.GraphNode.Type = NodeType.Outdoor;
                snap.OutdoorUsableNodeIndices.Add(i);
                continue;
            }

            if (state != ReachState.Usable) continue;
            int roomIdx = gn.RoomIndex;
            snap.UsableNodeIndices.Add(i);
            if (roomIdx >= 0 && roomIdx < snap.Rooms.Count)
            {
                snap.Rooms[roomIdx].ReachableFromDock = true;
                if (!snap.UsableByRoom.TryGetValue(roomIdx, out List<int>? list))
                {
                    list = [];
                    snap.UsableByRoom[roomIdx] = list;
                }
                list.Add(i);
            }
        }

        CheckRejectedDoorRecovery(snap);
        snap.LastDynamicMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
    }

    private static readonly Collider[] DoorRecoveryHits = new Collider[16];

    // If a linked interior doorway was blocked by movable/breakable obstacles during Build
    // (e.g. FuelStation crates), queue a refinement once the doorway midpoint clears.
    private static void CheckRejectedDoorRecovery(Snapshot snap)
    {
        if (snap.RejectedDoorMidpoints.Count == 0 || snap.Station == null || snap.PendingRoomRefinements) return;
        if (Time.unscaledTime < snap.LastRejectedDoorProbeAt + 1.0f) return;
        snap.LastRejectedDoorProbeAt = Time.unscaledTime;

        Transform st = snap.Station.transform;
        float radius = snap.WalkerRadius;
        float bottom = radius + 0.06f;
        float top = Mathf.Max(bottom + 0.05f, snap.WalkerHeight - radius + 0.02f);
        for (int i = 0; i < snap.RejectedDoorMidpoints.Count; i++)
        {
            var (gate, localMid) = snap.RejectedDoorMidpoints[i];
            if (gate == null || !gate.gameObject.activeInHierarchy) continue;
            Vector3 worldMid = st.TransformPoint(localMid);
            int count = Physics.OverlapCapsuleNonAlloc(worldMid + Vector3.up * bottom, worldMid + Vector3.up * top,
                radius, DoorRecoveryHits, NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
            if (count == DoorRecoveryHits.Length) continue;
            bool blocked = false;
            for (int j = 0; j < count; j++)
            {
                Collider c = DoorRecoveryHits[j];
                if (c is CharacterController || NpcRegistry.IsNpcBody(c.transform) ||
                    (NpcPlayer.Pilot != null && c.transform.IsChildOf(NpcPlayer.Pilot.transform)) ||
                    c.transform.IsChildOf(gate.transform))
                {
                    continue;
                }
                blocked = true;
                break;
            }
            if (!blocked)
            {
                snap.PendingRoomRefinements = true;
                if (NpcLog.Level >= 2)
                {
                    NpcLog.Core.LogInfo($"[autonav] Previously blocked doorway '{gate.name}' cleared; queued rebuild");
                }
                return;
            }
        }
    }

    internal static string FormatSummary(Snapshot snap, NpcAgent? acting)
    {
        if (!snap.Available) return "Station nav unavailable: " + snap.Status;

        int liveRooms = 0, provRooms = 0, reachRooms = 0;
        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            RoomStatus r = snap.Rooms[i];
            if (r.LiveMeasured) liveRooms++;
            else if (r.Provisional) provRooms++;
            if (r.ReachableFromDock) reachRooms++;
        }

        string source = acting != null ? NavGraph.DescribeNavigationSource(acting) : "overlay only";
        string cacheLabel = snap.LastWasCacheHit ? "cached" : (snap.RoomRefineCount > 0 ? "refined" : "rebuilt");
        StringBuilder sb = new(256);
        sb.Append($"Station auto-nav: {snap.Nodes.Count} nodes ({snap.Reach.UsableCount} usable, ")
          .Append(snap.Reach.OutdoorUsableCount > 0 ? $"{snap.Reach.OutdoorUsableCount} outdoor, " : "")
          .Append($"{snap.Reach.DoorGatedCount} door-gated, {snap.Reach.UnreachableCount} unreachable)")
          .Append($"\nLinks {snap.Links.Count}, components {snap.Reach.StructuralComponentCount} (usable {snap.Reach.UsableComponentCount}), ")
          .Append($"dock {(snap.DockLinked ? "ok" : "missing")}")
          .Append($"\nRooms {reachRooms}/{snap.Rooms.Count} reachable ({liveRooms} live, {provRooms} provisional)")
          .Append($"\nRamps {snap.RampCount}, stairs {snap.StairCount}, doors {snap.DoorLinkCount} (blocked {snap.BlockedDoorLinkCount}), bridges {snap.BridgeNodeCount}")
          .Append($"\nSource: {source} | {cacheLabel} ({snap.LastBuildMs:0.0} ms, dyn {snap.LastDynamicMs:0.00} ms)");
        if (!string.IsNullOrEmpty(snap.StairSummary)) sb.Append('\n').Append(snap.StairSummary);
        return sb.ToString();
    }

    internal static string FormatRooms(Snapshot snap)
    {
        if (!snap.Available) return "Unavailable: " + snap.Status;
        StringBuilder sb = new();
        sb.Append($"Rooms at {snap.StationName} ({snap.Rooms.Count}):");
        for (int i = 0; i < snap.Rooms.Count; i++)
        {
            RoomStatus r = snap.Rooms[i];
            string tag = r.LiveMeasured ? "live" : (r.Provisional ? "provisional" : "empty");
            sb.Append($"\n  {r.Name}: {r.NodeCount} nodes, {tag}, {(r.ReachableFromDock ? "reachable" : "unreached")}");
        }
        return sb.ToString();
    }

    internal static string FormatComponents(Snapshot snap)
    {
        if (!snap.Available) return "Unavailable: " + snap.Status;
        int[] sizes = new int[snap.Reach.StructuralComponentCount];
        bool[] hasDock = new bool[snap.Reach.StructuralComponentCount];
        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            int c = snap.Reach.StructuralComponent[i];
            if (c >= 0 && c < sizes.Length) sizes[c]++;
        }
        for (int i = 0; i < snap.DockEntries.Count; i++)
        {
            int c = snap.Reach.StructuralComponent[snap.DockEntries[i]];
            if (c >= 0 && c < hasDock.Length) hasDock[c] = true;
        }
        StringBuilder sb = new();
        sb.Append($"Components at {snap.StationName} ({sizes.Length}):");
        for (int i = 0; i < sizes.Length; i++)
        {
            sb.Append($"\n  #{i}: {sizes[i]} nodes{(hasDock[i] ? " [dock]" : "")}");
        }
        return sb.ToString();
    }

    internal static string FormatRejected(Snapshot snap, int maxCount = 20)
    {
        if (!snap.Available) return "Unavailable: " + snap.Status;
        int count = Mathf.Min(snap.Rejected.Count, maxCount);
        StringBuilder sb = new();
        sb.Append($"Rejected crossings at {snap.StationName} ({snap.Rejected.Count} recorded, showing {count}):");
        for (int i = 0; i < count; i++)
        {
            RejectedCrossing r = snap.Rejected[i];
            sb.Append($"\n  {r.LocalA:F2} -> {r.LocalB:F2}: {r.Reason}");
        }
        return sb.ToString();
    }

    private static int NextNodeId() => _nextGeneratedId--;
}
