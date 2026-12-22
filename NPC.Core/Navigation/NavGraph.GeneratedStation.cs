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
    private static int _genEdgesShipRev = -1;
    private static int _genEdgesChamberId;
    private static EntityId _genEdgesStationId;
    private static bool _genEdgesDockLinked;
    private static readonly Collider[] GeneratedFinishHits = new Collider[32];
    private static readonly RaycastHit[] GeneratedSmoothFloorHits = new RaycastHit[16];
    private static readonly List<int> SmoothedChain = [];
    private const float MaxSmoothShortcutDist = 18f;
    private const float SmoothClearancePadding = 0.04f;
    private const int MaxSmoothLookahead = 12;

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

    private static bool IsNodeRoomLive(StationAutoNav.Snapshot snap, StationAutoNav.GeneratedNode gn)
    {
        if (gn.RoomIndex < 0) return true;
        if (gn.RoomIndex >= snap.Rooms.Count) return false;
        Room? room = snap.Rooms[gn.RoomIndex].Room;
        return room != null && room.ContentEnabled;
    }

    private static bool IsSmoothEndpoint(StationAutoNav.NodeKind kind) =>
        kind is StationAutoNav.NodeKind.Flat or StationAutoNav.NodeKind.Bridge
            or StationAutoNav.NodeKind.DoorApproach or StationAutoNav.NodeKind.DockEntry;

    private static bool IsSmoothSkippable(StationAutoNav.NodeKind kind) =>
        kind is StationAutoNav.NodeKind.Flat or StationAutoNav.NodeKind.Bridge;

    private static void SmoothGeneratedNodeChain(
        StationAutoNav.Snapshot snap,
        Vector3 start,
        float startFloorY,
        bool mayGoOutside,
        Dictionary<int, (Vector3 Position, float FloorY)> pathNodes,
        List<int> nodeChain)
    {
        if (nodeChain.Count < 2) return;

        SmoothedChain.Clear();
        int i = 0;
        SmoothedChain.Add(nodeChain[0]);
        while (i < nodeChain.Count - 1)
        {
            int next = i + 1;
            int idA = nodeChain[i];
            if (idA < 0 && snap.NodesById.TryGetValue(idA, out StationAutoNav.GeneratedNode? gnA) &&
                IsSmoothEndpoint(gnA.Kind) && IsNodeRoomLive(snap, gnA))
            {
                (Vector3 posA, float floorA) = pathNodes[idA];
                Vector3 feetA = new(posA.x, floorA, posA.z);
                bool outdoorA = gnA.GraphNode.Type == NodeType.Outdoor;

                // Find furthest valid candidate j > i + 1 whose intermediate nodes are all flat/bridge in live rooms.
                int maxJ = Mathf.Min(nodeChain.Count - 1, i + MaxSmoothLookahead);
                int furthestValid = i + 1;
                for (int k = i + 1; k < maxJ; k++)
                {
                    int idK = nodeChain[k];
                    if (idK >= 0 || !snap.NodesById.TryGetValue(idK, out StationAutoNav.GeneratedNode? gnK) ||
                        !IsSmoothSkippable(gnK.Kind) || !IsNodeRoomLive(snap, gnK) ||
                        (gnK.GraphNode.Type == NodeType.Outdoor) != outdoorA ||
                        Mathf.Abs(pathNodes[idK].FloorY - floorA) > StationNavLayout.MaxFlatDeltaY)
                    {
                        break;
                    }
                    furthestValid = k + 1;
                }

                for (int j = furthestValid; j > i + 1; j--)
                {
                    int idB = nodeChain[j];
                    if (idB >= 0 || !snap.NodesById.TryGetValue(idB, out StationAutoNav.GeneratedNode? gnB) ||
                        !IsSmoothEndpoint(gnB.Kind) || !IsNodeRoomLive(snap, gnB) ||
                        (gnB.GraphNode.Type == NodeType.Outdoor) != outdoorA)
                    {
                        continue;
                    }
                    (Vector3 posB, float floorB) = pathNodes[idB];
                    if (Mathf.Abs(floorB - floorA) > StationNavLayout.MaxFlatDeltaY) continue;
                    Vector3 feetB = new(posB.x, floorB, posB.z);
                    if ((feetB - feetA).sqrMagnitude > MaxSmoothShortcutDist * MaxSmoothShortcutDist) continue;
                    if (GeneratedShortcutClear(snap, feetA, feetB, mayGoOutside))
                    {
                        next = j;
                        break;
                    }
                }
            }

            SmoothedChain.Add(nodeChain[next]);
            i = next;
        }

        // Also let the NPC skip the first flat/bridge node if it can walk straight to the next waypoint.
        for (int drop = 0; drop < 2 && SmoothedChain.Count >= 2; drop++)
        {
            int firstId = SmoothedChain[0];
            int secondId = SmoothedChain[1];
            if (firstId >= 0 || secondId >= 0) break;
            if (!snap.NodesById.TryGetValue(firstId, out StationAutoNav.GeneratedNode? gnFirst) ||
                !snap.NodesById.TryGetValue(secondId, out StationAutoNav.GeneratedNode? gnSecond))
            {
                break;
            }
            if (!IsSmoothSkippable(gnFirst.Kind) || !IsSmoothEndpoint(gnSecond.Kind) ||
                !IsNodeRoomLive(snap, gnFirst) || !IsNodeRoomLive(snap, gnSecond) ||
                gnFirst.GraphNode.Type != gnSecond.GraphNode.Type)
            {
                break;
            }
            (Vector3 posFirst, float floorFirst) = pathNodes[firstId];
            (Vector3 posSecond, float floorSecond) = pathNodes[secondId];
            if (Mathf.Abs(floorFirst - startFloorY) > StationNavLayout.MaxFlatDeltaY ||
                Mathf.Abs(floorSecond - startFloorY) > StationNavLayout.MaxFlatDeltaY)
            {
                break;
            }
            Vector3 feetSecond = new(posSecond.x, floorSecond, posSecond.z);
            if ((feetSecond - start).sqrMagnitude > MaxSmoothShortcutDist * MaxSmoothShortcutDist) break;
            if (!GeneratedShortcutClear(snap, start, feetSecond, mayGoOutside) ||
                !CanReachEntry(start, startFloorY, posSecond, floorSecond, gnSecond.GraphNode))
            {
                break;
            }
            SmoothedChain.RemoveAt(0);
        }

        nodeChain.Clear();
        nodeChain.AddRange(SmoothedChain);
    }

    private static bool GeneratedShortcutClear(StationAutoNav.Snapshot snap, Vector3 feetA, Vector3 feetB, bool mayGoOutside)
    {
        float dist = Vector3.Distance(feetA, feetB);
        if (dist < 0.05f || dist > MaxSmoothShortcutDist) return false;

        Vector3 midA = feetA + Vector3.up * 0.5f;
        Vector3 midB = feetB + Vector3.up * 0.5f;
        if (DoorBlocks(midA, midB) || AirlockBlocks(midA, midB, mayGoOutside)) return false;

        float radius = snap.WalkerRadius + SmoothClearancePadding;
        for (int i = 0; i < snap.Gates.Count; i++)
        {
            StationAutoNav.GateEntry ge = snap.Gates[i];
            if (ge.Gate == null || ge.Frame == null) continue;
            if (NavProbe.CrossesPassagePlane(ge.Gate, feetA, feetB, ge.Frame.forward) ||
                NavProbe.SegmentCrossesGate(ge.Gate, midA, midB, radius))
            {
                return false;
            }
        }

        float bottom = radius + 0.06f;
        float top = Mathf.Max(bottom + 0.05f, snap.WalkerHeight - radius + 0.02f);
        float minNormalY = Mathf.Cos(snap.WalkerSlope * Mathf.Deg2Rad);
        int steps = Mathf.Max(2, Mathf.CeilToInt(dist / 0.22f));
        float previousY = feetA.y;

        for (int s = 1; s < steps; s++)
        {
            Vector3 p = Vector3.Lerp(feetA, feetB, (float)s / steps);
            int hits = Physics.RaycastNonAlloc(new Vector3(p.x, previousY + 0.35f, p.z), Vector3.down,
                GeneratedSmoothFloorHits, 0.70f, NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
            if (hits == GeneratedSmoothFloorHits.Length) return false;

            float bestDiff = float.PositiveInfinity;
            float hitY = previousY;
            bool foundFloor = false;
            for (int h = 0; h < hits; h++)
            {
                RaycastHit rh = GeneratedSmoothFloorHits[h];
                if (rh.normal.y < minNormalY) continue;
                Collider col = rh.collider;
                if (col is CharacterController || NpcRegistry.IsNpcBody(col.transform) ||
                    (NpcPlayer.Pilot != null && col.transform.IsChildOf(NpcPlayer.Pilot.transform)))
                {
                    continue;
                }
                float diff = Mathf.Abs(rh.point.y - previousY);
                if (diff <= 0.15f && diff < bestDiff)
                {
                    bestDiff = diff;
                    hitY = rh.point.y;
                    foundFloor = true;
                }
            }
            if (!foundFloor || Mathf.Abs(hitY - feetA.y) > StationNavLayout.MaxFlatDeltaY) return false;
            p.y = hitY;

            int count = Physics.OverlapCapsuleNonAlloc(p + Vector3.up * bottom, p + Vector3.up * top, radius,
                GeneratedFinishHits, NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore);
            if (count == GeneratedFinishHits.Length) return false;
            for (int j = 0; j < count; j++)
            {
                Collider hit = GeneratedFinishHits[j];
                if (hit is CharacterController || NpcRegistry.IsNpcBody(hit.transform) ||
                    (NpcPlayer.Pilot != null && hit.transform.IsChildOf(NpcPlayer.Pilot.transform)))
                {
                    continue;
                }
                Door? swing = hit.GetComponentInParent<Door>(true);
                if (swing != null && NpcDoors.IsSwingingGate(swing)) continue;
                if (StationAutoNav.IsSmallIgnorableObstacle(hit)) continue;
                return false;
            }
            previousY = hitY;
        }

        return Mathf.Abs(feetB.y - previousY) <= 0.15f;
    }

    // Keep an unlinked finish local to the graph. The existing knee and sight rays can pass
    // beside a container or conduit when there is too little room for the controller.
    private static bool GeneratedFinishClear(StationAutoNav.Snapshot snap, Vector3 start, Vector3 goal)
    {
        float distance = Vector3.Distance(start, goal);
        if (distance > StationNavLayout.Tile * 2.0f) return false;
        return GeneratedCapsuleSweepClear(snap, start, goal, distance);
    }

    // Require walker-capsule clearance on generated entry stretches so ThinLos cannot seed
    // through narrow container-wall cracks that the NPC's body cannot squeeze through.
    private static bool GeneratedEntryClear(StationAutoNav.Snapshot snap, Vector3 start, Vector3 entryFeet)
    {
        float distance = Vector3.Distance(start, entryFeet);
        if (distance <= 0.25f) return true;
        return GeneratedCapsuleSweepClear(snap, start, entryFeet, distance);
    }

    private static bool GeneratedCapsuleSweepClear(StationAutoNav.Snapshot snap, Vector3 start, Vector3 goal, float distance)
    {
        float radius = snap.WalkerRadius;
        float bottom = radius + Mathf.Clamp(snap.WalkerStep * 0.65f, 0.10f, 0.15f);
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
                Door? swing = hit.GetComponentInParent<Door>(true);
                if (swing != null && NpcDoors.IsSwingingGate(swing)) continue;
                if (StationAutoNav.IsSmallIgnorableObstacle(hit)) continue;
                if (hit.bounds.max.y <= feet.y + snap.WalkerStep + 0.02f) continue;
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
        _genEdgesShipRev = -1;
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

    internal static bool TryActiveGeneratedShip([NotNullWhen(true)] out StationAutoNav.Snapshot? shipSnap)
    {
        shipSnap = null;
        if (!UseGeneratedStationForCaller()) return false;
        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (ship == null) return false;
        StationAutoNav.Snapshot candidate = StationAutoNav.EnsureFreshShip(ship, forceRebuild: false);
        if (!candidate.Available || candidate.StructuralNodeIndices.Count == 0 || candidate.DockEntries.Count == 0 ||
            NpcRegistry.ActingNpc is not NpcAgent agent || !candidate.FitsWalker(agent.Controller))
        {
            return false;
        }
        shipSnap = candidate;
        return true;
    }

    internal static StationAutoNav.Snapshot? FindGeneratedSnapshotForNode(int nodeId)
    {
        if (nodeId >= 0) return null;
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? st) && st.NodesById.ContainsKey(nodeId)) return st;
        if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? sh) && sh.NodesById.ContainsKey(nodeId)) return sh;
        return null;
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
        if (station == null)
        {
            if (agent.Settings.UseGeneratedStationNavigation &&
                GameManager.Instance != null && GameManager.Instance.PlayerShip != null)
            {
                using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
                StationAutoNav.Snapshot shipSnap = StationAutoNav.EnsureFreshShip(GameManager.Instance.PlayerShip, forceRebuild: false);
                bool fits = shipSnap.FitsWalker(agent.Controller);
                if (fits && shipSnap.Available && shipSnap.StructuralNodeIndices.Count > 0 && shipSnap.DockEntries.Count > 0)
                {
                    return "generated (ship)";
                }
                string reason = shipSnap.Available && !fits ? shipSnap.DescribeWalkerMismatch(agent.Controller) : shipSnap.Status;
                return $"legacy ship templates (generated unavailable: {reason})";
            }
            return "legacy ship templates";
        }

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
            string reason = snap.Available && !fits ? snap.DescribeWalkerMismatch(agent.Controller) : snap.Status;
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

    private static void EnsureGeneratedEdges(StationAutoNav.Snapshot? stationSnap, StationAutoNav.Snapshot? shipSnap)
    {
        Node? shipChamberNode = shipSnap != null && shipSnap.DockEntries.Count > 0
            ? shipSnap.Nodes[shipSnap.DockEntries[0]].GraphNode
            : FindShipChamberNode();
        int chamberId = shipChamberNode != null ? shipChamberNode.Id : 0;
        int stationRev = stationSnap != null ? stationSnap.GenerationRevision : -1;
        int shipRev = shipSnap != null ? shipSnap.GenerationRevision : -1;
        EntityId stationId = stationSnap != null ? stationSnap.StationId : default;
        bool dockLinked = stationSnap != null && stationSnap.DockLinked;

        if (_genEdgesRev == stationRev &&
            _genEdgesShipRev == shipRev &&
            _genEdgesChamberId == chamberId &&
            _genEdgesStationId.Equals(stationId) &&
            _genEdgesDockLinked == dockLinked &&
            GeneratedEdges.Count > 0)
        {
            return;
        }

        GeneratedEdges.Clear();
        GeneratedNodesById.Clear();
        _genEdgesRev = stationRev;
        _genEdgesShipRev = shipRev;
        _genEdgesChamberId = chamberId;
        _genEdgesStationId = stationId;
        _genEdgesDockLinked = dockLinked;

        if (stationSnap != null) AppendSnapshotToGeneratedEdges(stationSnap);
        if (shipSnap != null) AppendSnapshotToGeneratedEdges(shipSnap);

        // Bridge ship airlock chamber to the docked station's verified dock entry nodes.
        SpaceStation? station = stationSnap?.Station;
        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (stationSnap != null && shipChamberNode != null && station != null && ship != null &&
            ship.Airlock != null && ship.Airlock.OuterDoor != null &&
            station.Docker != null && station.Docker.DockedShip == ship && station.Docker.Door != null)
        {
            Docker dock = station.Docker;
            Gate outer = ship.Airlock.OuterDoor;
            Gate dockDoor = dock.Door;
            Transform st = station.transform;
            Vector3 chamberWorld = shipChamberNode.TemplateTransform != null
                ? shipChamberNode.TemplateTransform.TransformPoint(shipChamberNode.LocalPos)
                : shipChamberNode.LocalPos;

            if (!GeneratedEdges.TryGetValue(shipChamberNode.Id, out List<Edge>? chamberEdges))
            {
                chamberEdges = [];
                GeneratedEdges[shipChamberNode.Id] = chamberEdges;
            }
            for (int i = 0; i < stationSnap.DockEntries.Count; i++)
            {
                StationAutoNav.GeneratedNode entry = stationSnap.Nodes[stationSnap.DockEntries[i]];
                if (!GeneratedEdges.TryGetValue(entry.GraphNode.Id, out List<Edge>? entryEdges)) continue;
                Vector3 entryWorld = st.TransformPoint(entry.GraphNode.LocalPos);
                float dist = Vector3.Distance(chamberWorld, entryWorld);
                Gate[] gates = [outer, dockDoor];
                chamberEdges.Add(new Edge(entry.GraphNode.Id, dist, gates, dock));
                entryEdges.Add(new Edge(shipChamberNode.Id, dist, gates, dock));
            }
        }
    }

    private static void AppendSnapshotToGeneratedEdges(StationAutoNav.Snapshot snap)
    {
        for (int i = 0; i < snap.StructuralNodeIndices.Count; i++)
        {
            StationAutoNav.GeneratedNode gn = snap.Nodes[snap.StructuralNodeIndices[i]];
            GeneratedNodesById[gn.GraphNode.Id] = gn.GraphNode;
            GeneratedEdges[gn.GraphNode.Id] = [];
        }

        for (int i = 0; i < snap.Links.Count; i++)
        {
            StationAutoNav.GeneratedLink link = snap.Links[i];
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
