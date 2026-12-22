using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NPC.Core.Agents;
using NPC.Core.World;
using UnityEngine;

namespace NPC.Core.Navigation;

public static partial class NavGraph
{
    private static readonly Dictionary<int, List<Edge>> GeneratedEdges = [];
    private static readonly Dictionary<int, Node> GeneratedNodesById = [];
    private static int _genEdgesRev = -1;
    private static int _genEdgesChamberId;
    private static EntityId _genEdgesStationId;
    private static bool _genEdgesDockLinked;
    private static readonly Collider[] GeneratedFinishHits = new Collider[32];

    private static bool IsGeneratedStationGoal(StationAutoNav.Snapshot? snap, Vector3 feet)
    {
        if (snap?.Station == null) return false;
        Vector3 point = feet + Vector3.up * 0.5f;
        foreach (Room room in snap.Station.Rooms)
        {
            if (room != null && room.Contains(point)) return true;
        }
        return false;
    }

    // Keep an unlinked finish local to the graph. The existing knee and sight rays can pass
    // beside a container or conduit when there is too little room for the controller.
    private static bool GeneratedFinishClear(StationAutoNav.Snapshot snap, Vector3 start, Vector3 goal)
    {
        float distance = Vector3.Distance(start, goal);
        if (distance > StationNavLayout.Tile * 2.0f) return false;
        float radius = snap.WalkerRadius;
        float bottom = radius + 0.06f;
        float top = Mathf.Max(bottom + 0.05f, snap.WalkerHeight - radius);
        int samples = Mathf.Max(1, Mathf.CeilToInt(distance / (radius * 0.5f)));
        for (int i = 1; i <= samples; i++)
        {
            Vector3 feet = Vector3.Lerp(start, goal, (float)i / samples);
            int count = Physics.OverlapCapsuleNonAlloc(feet + Vector3.up * bottom, feet + Vector3.up * top, radius,
                GeneratedFinishHits, NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
            if (count == GeneratedFinishHits.Length) return false;
            for (int j = 0; j < count; j++)
            {
                Collider hit = GeneratedFinishHits[j];
                if (hit is CharacterController || NpcRegistry.IsNpcBody(hit.transform) ||
                    (NpcPlayer.Pilot != null && hit.transform.IsChildOf(NpcPlayer.Pilot.transform))) continue;
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Invalidates the cached generated station navigation graph so it rebuilds on next use.
    /// Safe to call at any time; never modifies player graphs or nodegraph.json.
    /// </summary>
    public static void InvalidateGeneratedStation(string? reason = null)
    {
        StationAutoNav.Invalidate(reason ?? "manual invalidation");
        GeneratedEdges.Clear();
        GeneratedNodesById.Clear();
        _genEdgesRev = -1;
        _genEdgesChamberId = 0;
        _genEdgesDockLinked = false;
    }

    internal static bool UseGeneratedStationForCaller() =>
        NpcRegistry.ActingNpc is NpcAgent agent && agent != null && agent.Settings.UseGeneratedStationNavigation;

    internal static bool IsGeneratedStationActiveFor(NpcAgent agent, Vector3 worldPos)
    {
        if (agent == null || !agent.Settings.UseGeneratedStationNavigation) return false;
        using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
        if (!TryActiveGeneratedStation(out StationAutoNav.Snapshot? snap) || snap.Station == null) return false;
        if (NpcVessels.FloorOwner(worldPos, out string? owner, out _) == FloorOwnership.Elsewhere && owner == snap.StationName)
            return true;
        foreach (Room room in snap.Station.Rooms)
        {
            if (room != null && room.Contains(worldPos + Vector3.up * 0.5f)) return true;
        }
        return false;
    }

    internal static bool HasUnsafeDirectLine(Vector3 start, Vector3 goal) =>
        DoorBlocks(start, goal) ||
        AirlockBlocks(start, goal, NpcRegistry.ActingNpc is NpcAgent a && a != null && a.Settings.MayGoOutside) ||
        !HasLineOfSight(start, goal, SameLevelDeltaY);

    internal static bool TryActiveGeneratedStation([NotNullWhen(true)] out StationAutoNav.Snapshot? snap)
    {
        snap = null;
        if (!UseGeneratedStationForCaller()) return false;
        return TryBuildActiveGeneratedSnapshot(out snap);
    }

    private static bool TryBuildActiveGeneratedSnapshot([NotNullWhen(true)] out StationAutoNav.Snapshot? snap)
    {
        snap = null;
        SpaceStation? station = PreviewStation();
        if (station == null) return false;
        StationAutoNav.Snapshot candidate = StationAutoNav.EnsureFresh(station, forceRebuild: false, forPreview: false);
        if (!candidate.Available || candidate.StructuralNodeIndices.Count == 0 || candidate.DockEntries.Count == 0 ||
            NpcRegistry.ActingNpc is not NpcAgent agent || !candidate.FitsWalker(agent.Controller))
            return false;

        snap = candidate;
        return true;
    }

    internal static string DescribeNavigationSource(INpc? npc)
    {
        EnsureLoaded();
        if (npc is not NpcAgent agent || agent == null) return "authored/bundled";

        SpaceStation? station = PreviewStation();
        if (station == null) return "ship templates";

        string stationName = station.gameObject.name;
        if (agent.Settings.UseGeneratedStationNavigation)
        {
            using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
            StationAutoNav.Snapshot snap = StationAutoNav.EnsureFresh(station, forceRebuild: false, forPreview: true);
            bool fits = snap.FitsWalker(agent.Controller);
            if (fits && snap.Available && snap.StructuralNodeIndices.Count > 0 && snap.DockEntries.Count > 0)
            {
                return $"generated ({stationName})";
            }
            string fallback = HasPlayerGraph(stationName) ? "player fork" : "fallback";
            string reason = snap.Available && !fits ? "controller exceeds the generated walker envelope" : snap.Status;
            return $"{fallback} ({stationName}; generated unavailable: {reason})";
        }

        if (HasPlayerGraph(stationName)) return $"player fork ({stationName})";
        bool hasBundled = false;
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Owner == stationName && Nodes[i].Bundled)
            {
                hasBundled = true;
                break;
            }
        }
        return hasBundled ? $"bundled ({stationName})" : $"none ({stationName})";
    }

    private static void EnsureGeneratedEdges(StationAutoNav.Snapshot snap)
    {
        Node? chamberNode = FindShipChamberNode();
        int chamberId = chamberNode != null ? chamberNode.Id : 0;
        if (_genEdgesRev == snap.GenerationRevision &&
            _genEdgesChamberId == chamberId &&
            _genEdgesStationId.Equals(snap.StationId) &&
            _genEdgesDockLinked == snap.DockLinked &&
            GeneratedEdges.Count > 0)
        {
            return;
        }

        GeneratedEdges.Clear();
        GeneratedNodesById.Clear();
        _genEdgesRev = snap.GenerationRevision;
        _genEdgesChamberId = chamberId;
        _genEdgesStationId = snap.StationId;
        _genEdgesDockLinked = snap.DockLinked;

        for (int i = 0; i < snap.StructuralNodeIndices.Count; i++)
        {
            StationAutoNav.GeneratedNode gn = snap.Nodes[snap.StructuralNodeIndices[i]];
            GeneratedNodesById[gn.GraphNode.Id] = gn.GraphNode;
            GeneratedEdges[gn.GraphNode.Id] = [];
        }

        for (int i = 0; i < snap.Links.Count; i++)
        {
            StationAutoNav.GeneratedLink link = snap.Links[i];
            if (link.IsAirlock) continue;
            StationAutoNav.GeneratedNode a = snap.Nodes[link.A];
            StationAutoNav.GeneratedNode b = snap.Nodes[link.B];
            if (!GeneratedEdges.TryGetValue(a.GraphNode.Id, out List<Edge>? edgesA) ||
                !GeneratedEdges.TryGetValue(b.GraphNode.Id, out List<Edge>? edgesB))
            {
                continue;
            }
            edgesA.Add(new Edge(b.GraphNode.Id, link.Cost, link.Gates));
            if (link.Bidirectional) edgesB.Add(new Edge(a.GraphNode.Id, link.Cost, link.Gates));
        }

        // Bridge ship airlock chamber to the station's verified dock entry nodes.
        SpaceStation? station = snap.Station;
        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (chamberNode != null && station != null && ship != null &&
            ship.Airlock != null && ship.Airlock.OuterDoor != null &&
            station.Docker != null && station.Docker.DockedShip == ship && station.Docker.Door != null)
        {
            Docker dock = station.Docker;
            Gate outer = ship.Airlock.OuterDoor;
            Gate dockDoor = dock.Door;
            Transform st = station.transform;
            Vector3 chamberWorld = chamberNode.TemplateTransform != null
                ? chamberNode.TemplateTransform.TransformPoint(chamberNode.LocalPos)
                : chamberNode.LocalPos;

            List<Edge> chamberEdges = [];
            GeneratedEdges[chamberNode.Id] = chamberEdges;
            for (int i = 0; i < snap.DockEntries.Count; i++)
            {
                StationAutoNav.GeneratedNode entry = snap.Nodes[snap.DockEntries[i]];
                if (!GeneratedEdges.TryGetValue(entry.GraphNode.Id, out List<Edge>? entryEdges)) continue;
                Vector3 entryWorld = st.TransformPoint(entry.GraphNode.LocalPos);
                float dist = Vector3.Distance(chamberWorld, entryWorld);
                Gate[] gates = [outer, dockDoor];
                chamberEdges.Add(new Edge(entry.GraphNode.Id, dist, gates, dock));
                entryEdges.Add(new Edge(chamberNode.Id, dist, gates, dock));
            }
        }
    }

    private static Node? FindShipChamberNode()
    {
        if (_templateAirlock == null) return null;
        CustomRoom? chamber = _templateAirlock.GetComponent<CustomRoom>();
        if (chamber == null) return null;
        Transform chamberTransform = chamber.transform;
        for (int i = 0; i < TemplateNodes.Count; i++)
        {
            Node n = TemplateNodes[i];
            if (n.TemplateTransform == chamberTransform) return n;
        }
        return null;
    }

    private static bool IsUsableGeneratedNode(StationAutoNav.Snapshot snap, int nodeId)
    {
        if (!snap.NodesById.TryGetValue(nodeId, out StationAutoNav.GeneratedNode? gn)) return false;
        return gn.Index >= 0 && gn.Index < snap.Reach.States.Length &&
               snap.Reach.States[gn.Index] == StationNavLayout.ReachState.Usable;
    }

    private static Node? GeneratedNodeAtIndex(StationAutoNav.Snapshot snap, int genIndex)
    {
        if (genIndex < 0 || genIndex >= snap.StructuralNodeIndices.Count) return null;
        return snap.Nodes[snap.StructuralNodeIndices[genIndex]].GraphNode;
    }
}
