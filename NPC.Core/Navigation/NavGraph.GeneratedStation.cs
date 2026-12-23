using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NPC.Core.Agents;
using NPC.Core.World;
using UnityEngine;

namespace NPC.Core.Navigation;

public static partial class NavGraph
{
    private static readonly Dictionary<int, List<Edge>> GeneratedEdges = [];
    private static readonly Stack<List<Edge>> EdgeListPool = new();
    private static readonly Dictionary<int, Node> GeneratedNodesById = [];
    private static readonly Dictionary<(int A, int B), float> BlockedLinkLogAt = [];
    private static readonly HashSet<Gate> ShipWallGates = [];
    private static Airlock? _shipAirlock;
    private static Gate? _shipDockGate;
    private static Vector3 _airlockAxis;
    private static bool _shipBarriersDirty = true;
    private static int _genEdgesRev = -1;
    private static int _genEdgesShipRev = -1;
    private static int _genEdgesChamberId;
    private static EntityId _genEdgesStationId;
    private static bool _genEdgesDockLinked;
    private static readonly Collider[] GeneratedFinishHits = new Collider[32];
    private static readonly RaycastHit[] GeneratedSmoothFloorHits = new RaycastHit[16];
    private static readonly RaycastHit[] GeneratedSweepHits = new RaycastHit[16];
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
        int probeLayers = NavProbe.ProbeLayers;
        Transform? pilotTransform = NpcPlayer.Pilot != null ? NpcPlayer.Pilot.transform : null;
        int steps = Mathf.Max(2, Mathf.CeilToInt(dist / 0.22f));
        float previousY = feetA.y;

        for (int s = 1; s < steps; s++)
        {
            Vector3 p = Vector3.Lerp(feetA, feetB, (float)s / steps);
            int hits = Physics.RaycastNonAlloc(new Vector3(p.x, previousY + 0.35f, p.z), Vector3.down,
                GeneratedSmoothFloorHits, 0.70f, probeLayers, QueryTriggerInteraction.Ignore);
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
                    (pilotTransform != null && col.transform.IsChildOf(pilotTransform)))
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
                GeneratedFinishHits, probeLayers, QueryTriggerInteraction.Ignore);
            if (count == GeneratedFinishHits.Length) return false;
            for (int j = 0; j < count; j++)
            {
                Collider hit = GeneratedFinishHits[j];
                if (hit is CharacterController || NpcRegistry.IsNpcBody(hit.transform) ||
                    (pilotTransform != null && hit.transform.IsChildOf(pilotTransform)))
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
        int probeLayers = NavProbe.ProbeLayers;

        // Fast continuous PhysX sweep: if nothing touches the swept volume at all, skip discrete sampling.
        if (distance > 1e-4f)
        {
            Vector3 upBottom = Vector3.up * bottom;
            Vector3 upTop = Vector3.up * top;
            Vector3 dir = (goal - start) / distance;
            if (Physics.CapsuleCastNonAlloc(start + upBottom, start + upTop, radius, dir,
                GeneratedSweepHits, distance, probeLayers, QueryTriggerInteraction.Ignore) == 0)
            {
                return true;
            }
        }

        Transform? pilotTransform = NpcPlayer.Pilot != null ? NpcPlayer.Pilot.transform : null;
        float maxStepOffset = snap.WalkerStep + 0.02f;
        int samples = Mathf.Max(1, Mathf.CeilToInt(distance / (radius * 0.5f)));
        for (int i = 1; i <= samples; i++)
        {
            Vector3 feet = Vector3.Lerp(start, goal, (float)i / samples);
            int count = Physics.OverlapCapsuleNonAlloc(feet + Vector3.up * bottom, feet + Vector3.up * top, radius,
                GeneratedFinishHits, probeLayers, QueryTriggerInteraction.Ignore);
            if (count == GeneratedFinishHits.Length) return false;
            for (int j = 0; j < count; j++)
            {
                Collider hit = GeneratedFinishHits[j];
                if (hit is CharacterController || NpcRegistry.IsNpcBody(hit.transform) ||
                    (pilotTransform != null && hit.transform.IsChildOf(pilotTransform))) continue;
                if (hit.bounds.max.y <= feet.y + maxStepOffset) continue;
                Door? swing = hit.GetComponentInParent<Door>(true);
                if (swing != null && NpcDoors.IsSwingingGate(swing)) continue;
                if (StationAutoNav.IsSmallIgnorableObstacle(hit)) continue;
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Invalidates the cached generated station navigation graph so it rebuilds on next use.
    /// Safe to call at any time.
    /// </summary>
    public static void InvalidateGeneratedStation(string? reason = null)
    {
        StationAutoNav.Invalidate(reason ?? "manual invalidation");
        ReturnEdgeListsToPool();
        GeneratedNodesById.Clear();
        BlockedLinkLogAt.Clear();
        ShipWallGates.Clear();
        _shipAirlock = null;
        _shipDockGate = null;
        _airlockAxis = Vector3.zero;
        _shipBarriersDirty = true;
        _genEdgesRev = -1;
        _genEdgesShipRev = -1;
        _genEdgesChamberId = 0;
        _genEdgesDockLinked = false;
    }

    internal static bool IsGeneratedStationActiveFor(NpcAgent agent, Vector3 worldPos)
    {
        if (agent == null) return false;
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
        SpaceStation? station = PreviewStation();
        if (station == null) return false;
        StationAutoNav.Snapshot candidate = StationAutoNav.EnsureFresh(station, forceRebuild: false, forPreview: false);
        if (!candidate.Available || candidate.StructuralNodeIndices.Count == 0 || candidate.DockEntries.Count == 0)
            return false;
        if (NpcRegistry.ActingNpc is NpcAgent agent && agent != null && !candidate.FitsWalker(agent.Controller))
            return false;

        snap = candidate;
        return true;
    }

    internal static bool TryActiveGeneratedShip([NotNullWhen(true)] out StationAutoNav.Snapshot? shipSnap)
    {
        shipSnap = null;
        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (ship == null) return false;
        StationAutoNav.Snapshot candidate = StationAutoNav.EnsureFreshShip(ship, forceRebuild: false);
        if (!candidate.Available || candidate.StructuralNodeIndices.Count == 0 || candidate.DockEntries.Count == 0)
            return false;
        if (NpcRegistry.ActingNpc is NpcAgent agent && agent != null && !candidate.FitsWalker(agent.Controller))
            return false;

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

    internal static string DescribeNavigationSource(INpc? npc)
    {
        NpcAgent? agent = npc as NpcAgent;
        SpaceStation? station = PreviewStation();
        if (station == null)
        {
            SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
            if (ship == null) return "unavailable (no player ship)";
            using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
            return FormatNavigationSource(StationAutoNav.EnsureFreshShip(ship, forceRebuild: false), agent, "ship");
        }

        using (NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent))
        {
            return FormatNavigationSource(
                StationAutoNav.EnsureFresh(station, forceRebuild: false, forPreview: true),
                agent,
                station.gameObject.name);
        }
    }

    private static string FormatNavigationSource(StationAutoNav.Snapshot snap, NpcAgent? agent, string ownerLabel)
    {
        bool fits = agent == null || snap.FitsWalker(agent.Controller);
        if (fits && snap.Available && snap.StructuralNodeIndices.Count > 0 && snap.DockEntries.Count > 0)
        {
            return $"generated ({ownerLabel})";
        }
        string reason = snap.Available && !fits && agent != null
            ? snap.DescribeWalkerMismatch(agent.Controller)
            : snap.Status;
        return $"unavailable ({reason})";
    }

    private static void EnsureGeneratedEdges(StationAutoNav.Snapshot? stationSnap, StationAutoNav.Snapshot? shipSnap)
    {
        Node? shipChamberNode = shipSnap != null && shipSnap.DockEntries.Count > 0
            ? shipSnap.Nodes[shipSnap.DockEntries[0]].GraphNode
            : null;
        int chamberId = shipChamberNode != null ? shipChamberNode.Id : 0;
        int stationRev = stationSnap != null ? stationSnap.GenerationRevision : -1;
        int shipRev = shipSnap != null ? shipSnap.GenerationRevision : -1;
        EntityId stationId = stationSnap != null ? stationSnap.StationId : default;
        bool dockLinked = stationSnap != null && stationSnap.DockLinked;

        if (!_shipBarriersDirty &&
            _genEdgesRev == stationRev &&
            _genEdgesShipRev == shipRev &&
            _genEdgesChamberId == chamberId &&
            _genEdgesStationId.Equals(stationId) &&
            _genEdgesDockLinked == dockLinked &&
            GeneratedEdges.Count > 0)
        {
            return;
        }

        RefreshShipBarriers(shipSnap);
        ReturnEdgeListsToPool();
        GeneratedNodesById.Clear();
        BlockedLinkLogAt.Clear();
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
            Vector3 chamberWorld = NodeWorld(shipChamberNode);

            if (!GeneratedEdges.TryGetValue(shipChamberNode.Id, out List<Edge>? chamberEdges))
            {
                chamberEdges = RentEdgeList();
                GeneratedEdges[shipChamberNode.Id] = chamberEdges;
            }
            Gate[] dockGates = [outer, dockDoor];
            for (int i = 0; i < stationSnap.DockEntries.Count; i++)
            {
                StationAutoNav.GeneratedNode entry = stationSnap.Nodes[stationSnap.DockEntries[i]];
                if (!GeneratedEdges.TryGetValue(entry.GraphNode.Id, out List<Edge>? entryEdges)) continue;
                Vector3 entryWorld = st.TransformPoint(entry.GraphNode.LocalPos);
                float dist = Vector3.Distance(chamberWorld, entryWorld);
                chamberEdges.Add(new Edge(entry.GraphNode.Id, dist, dockGates, dock));
                entryEdges.Add(new Edge(shipChamberNode.Id, dist, dockGates, dock));
            }
        }
    }

    private static void RefreshShipBarriers(StationAutoNav.Snapshot? shipSnap)
    {
        _shipBarriersDirty = false;
        ShipWallGates.Clear();
        _shipAirlock = null;
        _shipDockGate = null;
        _airlockAxis = Vector3.zero;

        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (ship == null) return;

        _shipAirlock = ship.Airlock;
        Gate? inner = _shipAirlock != null ? _shipAirlock.InnerDoor : null;
        Gate? outer = _shipAirlock != null ? _shipAirlock.OuterDoor : null;
        if (inner != null && outer != null)
        {
            _airlockAxis = outer.transform.position - inner.transform.position;
            _airlockAxis.y = 0f;
        }

        SpaceStation? station = PreviewStation();
        if (station != null && station.Docker != null && station.Docker.DockedShip == ship)
        {
            _shipDockGate = station.Docker.Door;
        }

        if (shipSnap == null) return;
        for (int i = 0; i < shipSnap.Gates.Count; i++)
        {
            Gate? gate = shipSnap.Gates[i].Gate;
            if (gate != null && gate != inner && gate != outer)
            {
                ShipWallGates.Add(gate);
            }
        }
    }

    private static void ReturnEdgeListsToPool()
    {
        foreach (List<Edge> list in GeneratedEdges.Values)
        {
            list.Clear();
            EdgeListPool.Push(list);
        }
        GeneratedEdges.Clear();
    }

    private static List<Edge> RentEdgeList() => EdgeListPool.Count > 0 ? EdgeListPool.Pop() : [];

    private static void AppendSnapshotToGeneratedEdges(StationAutoNav.Snapshot snap)
    {
        for (int i = 0; i < snap.StructuralNodeIndices.Count; i++)
        {
            StationAutoNav.GeneratedNode gn = snap.Nodes[snap.StructuralNodeIndices[i]];
            GeneratedNodesById[gn.GraphNode.Id] = gn.GraphNode;
            GeneratedEdges[gn.GraphNode.Id] = RentEdgeList();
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

    private readonly record struct LinkBlock(Gate? Gate, string Reason, bool DoorBlocked = true)
    {
        public override string ToString() => Gate != null ? $"{Gate.name}: {Reason}" : Reason;
    }

    private static LinkBlock? GeneratedLinkBlock(Edge edge, Vector3 from, Vector3 to)
    {
        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (edge.Dock != null && edge.Dock.DockedShip != ship)
            return new LinkBlock(null, "ship undocked", false);

        if (edge.Gates != null)
        {
            foreach (Gate gate in edge.Gates)
            {
                if (gate == null) return new LinkBlock(null, "gate missing");
                if (!gate.gameObject.activeInHierarchy) return new LinkBlock(gate, "gate inactive");
                string? reason = edge.Dock != null
                    ? (PassageOpen(gate) ? null : "dock passage waiting for gate to open fully")
                    : NpcDoors.RoutingBlockReason(gate);
                if (reason != null) return new LinkBlock(gate, reason);
            }
        }

        Gate? barrier = ShipBarrierGate(from, to);
        if (barrier != null) return new LinkBlock(barrier, "ship passage blocked");

        Gate? crossing = SegmentDoorBlocker?.Invoke(from, to);
        return crossing != null
            ? new LinkBlock(crossing, NpcDoors.RoutingBlockReason(crossing) ?? "gate blocked in routing cache")
            : null;
    }

    private static bool RejectGeneratedLink(int fromId, Edge edge, Vector3 from, Vector3 to)
    {
        if (GeneratedLinkBlock(edge, from, to) is not { } block) return false;

        if (block.DoorBlocked) LastPathBlockedByDoor = true;
        if (NpcLog.Level >= 2)
        {
            var key = (Math.Min(fromId, edge.To), Math.Max(fromId, edge.To));
            if (!BlockedLinkLogAt.TryGetValue(key, out float nextLog) || Time.time >= nextLog)
            {
                BlockedLinkLogAt[key] = Time.time + 3f;
                NpcLog.Log.LogInfo($"[nav] Link #{fromId} -> #{edge.To} ({from:0.00} to {to:0.00}) blocked by {block}");
            }
        }
        return true;
    }

    private static bool PassageOpen(Gate gate) =>
        gate != null && gate.gameObject.activeInHierarchy && gate.FullyOpened;

    private static Gate? ShipBarrierGate(Vector3 a, Vector3 b)
    {
        if (_shipAirlock != null)
        {
            if (ClosedAcross(_shipAirlock.InnerDoor, a, b)) return _shipAirlock.InnerDoor;
            if (ClosedAcross(_shipAirlock.OuterDoor, a, b)) return _shipAirlock.OuterDoor;
        }
        if (ClosedAcross(_shipDockGate, a, b)) return _shipDockGate;

        if (ShipWallGates.Count == 0) return null;
        foreach (Gate gate in ShipWallGates)
        {
            if (gate == null || (gate.gameObject.activeInHierarchy && !NpcDoors.BlocksRouting(gate))) continue;

            if (NavProbe.SegmentCrossesGate(gate, a, b, 0f)) return gate;
        }
        return null;
    }

    private static bool ClosedAcross(Gate? gate, Vector3 a, Vector3 b) =>
        gate != null && !PassageOpen(gate) && NavProbe.CrossesPassagePlane(gate, a, b, _airlockAxis);

    private static bool IsUsableGeneratedNode(StationAutoNav.Snapshot snap, int nodeId, bool mayGoOutside)
    {
        if (!snap.NodesById.TryGetValue(nodeId, out StationAutoNav.GeneratedNode? gn)) return false;
        if (gn.Index < 0 || gn.Index >= snap.Reach.States.Length) return false;
        StationNavLayout.ReachState state = snap.Reach.States[gn.Index];
        return state == StationNavLayout.ReachState.Usable ||
               (mayGoOutside && state == StationNavLayout.ReachState.OutdoorUsable);
    }

    private static Node? GeneratedNodeAtIndex(StationAutoNav.Snapshot snap, int genIndex)
    {
        if (genIndex < 0 || genIndex >= snap.StructuralNodeIndices.Count) return null;
        return snap.Nodes[snap.StructuralNodeIndices[genIndex]].GraphNode;
    }
}
