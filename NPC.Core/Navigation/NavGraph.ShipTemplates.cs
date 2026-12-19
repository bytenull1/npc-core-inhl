using System;
using System.Collections.Generic;
using NPC.Core.Agents;
using NPC.Core.World;
using UnityEngine;
using UnityEngine.InputSystem.Utilities;

namespace NPC.Core.Navigation
{
    public static partial class NavGraph
    {
        private readonly record struct TemplateCell(Vector3 Local, int? PartIndex = null, Vector3 WalkOffset = default);
        private readonly record struct InstalledCell(CustomRoom Room, RoomPart? Part, Node Node);

        private static readonly Dictionary<string, TemplateCell[]> RoomTemplates = new(StringComparer.Ordinal);
        private static readonly List<Node> TemplateNodes = [];
        private static readonly List<(Node A, Node B, string Reason)> RejectedBorders = [];
        private static readonly Dictionary<(int A, int B), float> BlockedLinkLogAt = [];
        private static int _templateLinkCount;
        private static Airlock? _templateAirlock;
        private static Gate? _templateDockGate;
        private static Vector3 _airlockAxis;
        private static readonly HashSet<Gate> TemplateWallGates = [];

        internal readonly record struct ShipWaypoint(Vector3 Position, string Room);
        internal readonly record struct ShipLink(Vector3 From, Vector3 To, string FromRoom, string ToRoom,
            bool Dock, string? Blocker);

        internal static void ReadShipOverlay(List<ShipWaypoint> points, List<ShipLink> links, bool connections,
            NpcAgent? agent)
        {
            EnsureEdgesFresh();
            points.Clear();
            links.Clear();
            if (_edges == null) return;

            // Geometry and door rules as seen by this NPC; this never runs a search.
            using NpcRegistry.ActingScope _ = NpcRegistry.Acting(agent);
            OwnerSnapshot owners = new();
            foreach (Node node in TemplateNodes)
            {
                if (!owners.IsLive(node)) continue;

                Vector3 from = owners.WorldOf(node);
                string fromRoom = RoomLabel(node);
                points.Add(new ShipWaypoint(from, fromRoom));
                if (!connections || !_edges.TryGetValue(node.Id, out List<Edge> edges)) continue;

                foreach (Edge edge in edges)
                {
                    Node? to = NodeById(edge.To);
                    if (to == null || !owners.IsLive(to) ||
                        (to.TemplateTransform != null && node.Id < to.Id)) continue;

                    Vector3 end = owners.WorldOf(to);
                    links.Add(new ShipLink(from, end, fromRoom, RoomLabel(to), edge.Dock != null,
                        GeneratedLinkBlock(edge, from, end)?.ToString()));
                }
            }

            if (!connections) return;
            foreach ((Node a, Node b, string reason) in RejectedBorders)
            {
                if (!owners.IsLive(a) || !owners.IsLive(b)) continue;

                links.Add(new ShipLink(owners.WorldOf(a), owners.WorldOf(b), RoomLabel(a), RoomLabel(b), false, reason));
            }

            static string RoomLabel(Node node) => node.TemplateTransform != null ? node.TemplateTransform.name : node.Owner;
        }

        private static IEnumerable<Node> RoutingNodes()
        {
            foreach (Node node in Nodes) yield return node;
            foreach (Node node in TemplateNodes) yield return node;
        }

        private static TemplateCell[] TemplateOf(CustomRoom room)
        {
            const string suffix = "(Clone)";
            string name = room.name;
            if (name.EndsWith(suffix, StringComparison.Ordinal)) name = name[..^suffix.Length];
            if (RoomTemplates.TryGetValue(name, out TemplateCell[]? cells)) return cells;

            List<TemplateCell> points = [];
            ReadOnlyArray<RoomPart> parts = room.RoomParts;
            bool hasHullSlots = name is "Corridor3x1_0" or "Corridor3x1_1";
            for (int i = 0; i < parts.Count; i++)
            {
                RoomPart part = parts[i];
                if (part == null) continue;
                // These corridors reserve two hidden cells for the hull outside the deck.
                if (hasHullSlots && part.ButtonPrefab == null) continue;

                Vector3 local = room.transform.InverseTransformPoint(part.transform.position);
                // The cockpit center is inside the pilot chair. Keep the grid cell and use its entry landing.
                Vector3 offset = name == "Cabin2x1_0" && local.z < -1.875f
                    ? new Vector3(0f, 0.44f, 1.2f) : Vector3.zero;
                points.Add(new TemplateCell(local, i, offset));
            }

            // The bridge prefab has floor cells but no RoomPart components.
            if (name == "Bridge3x1_0" && points.Count == 0)
            {
                points.Add(new TemplateCell(Vector3.zero));
                points.Add(new TemplateCell(new Vector3(0f, 0f, -3.75f)));
            }

            cells = points.ToArray();
            RoomTemplates.Add(name, cells);
            return cells;
        }

        private static void BuildShipTemplates(OwnerSnapshot owners, Dictionary<int, List<Edge>> edges)
        {
            foreach (Node node in TemplateNodes) LastKnownHover.Remove(node.Id);
            TemplateNodes.Clear();
            RejectedBorders.Clear();
            BlockedLinkLogAt.Clear();
            _templateLinkCount = 0;
            TemplateWallGates.Clear();
            _templateAirlock = null;
            _templateDockGate = null;
            _airlockAxis = Vector3.zero;

            SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
            if (ship == null || ship.RoomsParent == null) return;

            _templateAirlock = ship.Airlock;
            CustomRoom? chamber = _templateAirlock != null ? _templateAirlock.GetComponent<CustomRoom>() : null;
            Gate? inner = _templateAirlock != null ? _templateAirlock.InnerDoor : null;
            Gate? outer = _templateAirlock != null ? _templateAirlock.OuterDoor : null;

            if (inner != null && outer != null)
            {
                _airlockAxis = outer.transform.position - inner.transform.position;
                _airlockAxis.y = 0;
            }

            Dictionary<GridPosition, InstalledCell> grid = [];
            int nextId = int.MaxValue;
            Node? chamberNode = null;
            Transform parent = ship.RoomsParent;
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (!child.TryGetComponent(out CustomRoom room) || !room.Enabled) continue;

                foreach (TemplateCell cell in TemplateOf(room))
                {
                    Vector3 position = parent.InverseTransformPoint(child.TransformPoint(cell.Local));
                    GridPosition key = new(Mathf.RoundToInt(-position.x / 2.875f),
                        Mathf.RoundToInt(position.z / 3.75f));
                    if (grid.ContainsKey(key)) continue;

                    Vector3 local = cell.Local + cell.WalkOffset;
                    if (room == chamber && inner != null && outer != null)
                    {
                        Vector3 middle = (inner.transform.position + outer.transform.position) * 0.5f;
                        local = child.InverseTransformPoint(middle);
                    }

                    while (NodesById.ContainsKey(nextId)) nextId--;
                    Node node = new()
                    {
                        Id = nextId--,
                        Owner = ShipOwner,
                        TemplateTransform = child,
                        LocalPos = local + Vector3.up * NodeHoverHeight
                    };
                    RoomPart? part = cell.PartIndex is { } partIndex ? room.RoomParts[partIndex] : null;
                    grid.Add(key, new InstalledCell(room, part, node));
                    TemplateNodes.Add(node);
                    NodesById.Add(node.Id, node);
                    edges.Add(node.Id, []);
                    if (room == chamber) chamberNode = node;
                }
            }

            foreach (KeyValuePair<GridPosition, InstalledCell> entry in grid)
            {
                LinkNeighbour(entry.Key, entry.Value, GridPosition.Right);
                LinkNeighbour(entry.Key, entry.Value, GridPosition.Up);
            }

            if (chamberNode != null && outer != null) AddDockLink(ship, owners, edges, chamberNode, outer);

            void LinkNeighbour(GridPosition key, InstalledCell a, GridPosition direction)
            {
                if (!grid.TryGetValue(key + direction, out InstalledCell b)) return;

                RoomWall? wallA = a.Part != null ? a.Part.GetWallGloballyFacedAt(direction, a.Room) : null;
                RoomWall? wallB = b.Part != null
                    ? b.Part.GetWallGloballyFacedAt(GridPosition.Zero - direction, b.Room) : null;
                List<Gate> gates = [];
                string? blocked = ReadBorder(wallA, gates) ?? ReadBorder(wallB, gates);
                if (blocked != null)
                {
                    RejectedBorders.Add((a.Node, b.Node, blocked));
                    return;
                }

                Vector3 from = owners.WorldOf(a.Node);
                Vector3 to = owners.WorldOf(b.Node);
                if (a.Room == chamber || b.Room == chamber)
                {
                    if (inner == null || !NavProbe.CrossesPassagePlane(inner, from, to, _airlockAxis))
                    {
                        RejectedBorders.Add((a.Node, b.Node, "outside the inner airlock passage"));
                        return;
                    }
                    if (!gates.Contains(inner)) gates.Add(inner);
                }
                else if (a.Room != b.Room && wallA == null && wallB == null)
                {
                    RejectedBorders.Add((a.Node, b.Node, "no shared border"));
                    return;
                }

                if (a.Part == null && b.Part == null && !NavProbe.WalkLos(from, to, SameLevelDeltaY))
                {
                    RejectedBorders.Add((a.Node, b.Node, "no clear walk between cells"));
                    return;
                }

                foreach (Gate gate in gates) TemplateWallGates.Add(gate);
                AddTemplateEdge(edges, a.Node, b.Node, Vector3.Distance(from, to), gates.ToArray());
            }
        }

        private static string? ReadBorder(RoomWall? wall, List<Gate> gates)
        {
            if (wall == null) return null;
            if (wall.Data == null) return "wall data missing";
            if (wall.CurrentTypeWallsCount == 0) return null;

            WallScheme scheme = wall.CurrentScheme;
            if (scheme.solid && !scheme.door) return "solid wall";
            if (scheme.schemeObject != null)
            {
                foreach (Gate gate in scheme.schemeObject.GetComponentsInChildren<Gate>(true))
                {
                    if (!gates.Contains(gate)) gates.Add(gate);
                }
            }
            return scheme.door && scheme.schemeObject == null ? "door object missing" : null;
        }

        private static void AddDockLink(SpaceShip ship, OwnerSnapshot owners, Dictionary<int, List<Edge>> edges,
            Node chamberNode, Gate outer)
        {
            if (!TryDockedStation(out string owner, out _) || FindOwnerObject(owner) is not SpaceStation station)
                return;

            Docker dock = station.Docker;
            if (dock == null || dock.DockedShip != ship || dock.Door == null) return;
            _templateDockGate = dock.Door;

            Vector3 chamber = owners.WorldOf(chamberNode);
            Vector3 door = dock.Door.transform.position;
            Vector3 outward = door - outer.transform.position;
            outward.y = 0;
            Node? entry = null;
            float best = 4f * 4f;
            foreach (Node node in Nodes)
            {
                if (node.Owner != owner || !edges.ContainsKey(node.Id) || node.Type == NodeType.Outdoor) continue;

                Vector3 point = owners.WorldOf(node);
                if (Vector3.Dot(point - door, outward) <= 0f) continue;
                float distance = (point - door).sqrMagnitude;
                if (distance >= best || !NavProbe.CrossesPassagePlane(dock.Door, chamber, point, outward) ||
                    !NavProbe.CrossesPassagePlane(outer, chamber, point, outward)) continue;

                entry = node;
                best = distance;
            }

            if (entry != null)
            {
                AddTemplateEdge(edges, chamberNode, entry, Vector3.Distance(chamber, owners.WorldOf(entry)),
                    [outer, dock.Door], dock);
            }
        }

        private static void AddTemplateEdge(Dictionary<int, List<Edge>> edges, Node a, Node b, float distance,
            Gate[] gates, Docker? dock = null)
        {
            edges[a.Id].Add(new Edge(b.Id, distance, gates, dock));
            edges[b.Id].Add(new Edge(a.Id, distance, gates, dock));
            _templateLinkCount++;
        }

        private readonly record struct LinkBlock(Gate? Gate, string Reason, bool DoorBlocked = true)
        {
            public override string ToString() => Gate != null ? $"{Gate.name}: {Reason}" : Reason;
        }

        private static LinkBlock? GeneratedLinkBlock(Edge edge, Vector3 from, Vector3 to)
        {
            if (edge.Dock != null && edge.Dock.DockedShip != GameManager.Instance.PlayerShip)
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
                    NpcLog.Log.LogInfo($"[nav] Ship link #{fromId} -> #{edge.To} ({from:0.00} to {to:0.00}) blocked by {block}");
                }
            }
            return true;
        }

        private static bool PassageOpen(Gate gate) =>
            gate != null && gate.gameObject.activeInHierarchy && gate.FullyOpened;

        private static Gate? ShipBarrierGate(Vector3 a, Vector3 b)
        {
            if (_templateAirlock != null)
            {
                if (ClosedAcross(_templateAirlock.InnerDoor)) return _templateAirlock.InnerDoor;
                if (ClosedAcross(_templateAirlock.OuterDoor)) return _templateAirlock.OuterDoor;
            }
            if (ClosedAcross(_templateDockGate)) return _templateDockGate;

            foreach (Gate gate in TemplateWallGates)
            {
                if (gate == null || (gate.gameObject.activeInHierarchy && !NpcDoors.BlocksRouting(gate))) continue;

                if (NavProbe.SegmentCrossesGate(gate, a, b, 0f)) return gate;
            }
            return null;

            bool ClosedAcross(Gate? gate) => gate != null && !PassageOpen(gate) && NavProbe.CrossesPassagePlane(gate, a, b, _airlockAxis);
        }
    }
}
