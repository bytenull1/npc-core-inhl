using System;
using System.Collections.Generic;
using NPC.Core.World;
using UnityEngine;

namespace NPC.Core.Navigation
{
    public static partial class NavGraph
    {
        private readonly record struct TemplateCell(Vector3 Local, int PartIndex);
        private readonly record struct InstalledCell(CustomRoom Room, RoomPart? Part, Node Node);

        private static readonly Dictionary<string, TemplateCell[]> RoomTemplates = new(StringComparer.Ordinal);
        private static readonly List<Node> TemplateNodes = [];
        private static Airlock? _templateAirlock;
        private static Gate? _templateDockGate;
        private static Vector3 _airlockAxis;
        private static readonly HashSet<Gate> TemplateWallGates = [];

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
            var parts = room.RoomParts;
            bool hasHullSlots = name is "Corridor3x1_0" or "Corridor3x1_1";
            for (int i = 0; i < parts.Count; i++)
            {
                RoomPart part = parts[i];
                if (part == null) continue;
                // These corridors reserve two hidden cells for the hull outside the deck.
                if (hasHullSlots && part.ButtonPrefab == null) continue;

                points.Add(new TemplateCell(room.transform.InverseTransformPoint(part.transform.position), i));
            }

            // The bridge prefab has floor cells but no RoomPart components.
            if (name == "Bridge3x1_0" && points.Count == 0)
            {
                points.Add(new TemplateCell(Vector3.zero, -1));
                points.Add(new TemplateCell(new Vector3(0f, 0f, -3.75f), -1));
            }

            cells = points.ToArray();
            RoomTemplates.Add(name, cells);
            return cells;
        }

        private static void BuildShipTemplates(OwnerSnapshot owners, Dictionary<int, List<Edge>> edges)
        {
            foreach (Node node in TemplateNodes) LastKnownHover.Remove(node.Id);
            TemplateNodes.Clear();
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

                    Vector3 local = cell.Local;
                    if (room == chamber && inner != null && outer != null)
                    {
                        Vector3 middle = (inner.transform.position + outer.transform.position) * 0.5f;
                        local = child.InverseTransformPoint(middle);
                    }

                    while (NodesById.ContainsKey(nextId)) nextId--;
                    Node node = new()
                    {
                        Id = nextId--, Owner = ShipOwner, TemplateTransform = child,
                        LocalPos = local + Vector3.up * NodeHoverHeight
                    };
                    RoomPart? part = cell.PartIndex >= 0 ? room.RoomParts[cell.PartIndex] : null;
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
                if (!ReadBorder(wallA, gates) || !ReadBorder(wallB, gates)) return;

                Vector3 from = owners.WorldOf(a.Node);
                Vector3 to = owners.WorldOf(b.Node);
                if (a.Room == chamber || b.Room == chamber)
                {
                    if (inner == null || !NavProbe.CrossesPassagePlane(inner, from, to, _airlockAxis)) return;
                    if (!gates.Contains(inner)) gates.Add(inner);
                }
                else if (a.Room != b.Room && wallA == null && wallB == null)
                {
                    return;
                }

                if (a.Part == null && b.Part == null && !NavProbe.WalkLos(from, to, SameLevelDeltaY)) return;

                foreach (Gate gate in gates) TemplateWallGates.Add(gate);
                AddTemplateEdge(edges, a.Node, b.Node, Vector3.Distance(from, to), gates.ToArray());
            }
        }

        private static bool ReadBorder(RoomWall? wall, List<Gate> gates)
        {
            if (wall == null) return true;
            if (wall.Data == null) return false;
            if (wall.CurrentTypeWallsCount == 0) return true;

            WallScheme scheme = wall.CurrentScheme;
            if (scheme.solid && !scheme.door) return false;
            if (scheme.schemeObject != null)
            {
                foreach (Gate gate in scheme.schemeObject.GetComponentsInChildren<Gate>(true))
                {
                    if (!gates.Contains(gate)) gates.Add(gate);
                }
            }
            return !scheme.door || scheme.schemeObject != null;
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
        }

        private static bool TemplateEdgeBlocked(Edge edge)
        {
            if (edge.Dock != null && edge.Dock.DockedShip != GameManager.Instance.PlayerShip) return true;
            if (edge.Gates == null) return false;
            foreach (Gate gate in edge.Gates)
            {
                bool blocked = edge.Dock != null ? !PassageOpen(gate) :
                    gate == null || !gate.gameObject.activeInHierarchy || NpcDoors.BlocksRouting(gate);
                if (!blocked) continue;

                LastPathBlockedByDoor = true;
                return true;
            }
            return false;
        }

        private static bool PassageOpen(Gate gate) =>
            gate != null && gate.gameObject.activeInHierarchy && gate.FullyOpened;

        private static bool ShipBarrierBlocks(Vector3 a, Vector3 b)
        {
            if (_templateAirlock != null &&
                (ClosedAcross(_templateAirlock.InnerDoor) || ClosedAcross(_templateAirlock.OuterDoor))) return true;
            if (ClosedAcross(_templateDockGate)) return true;

            foreach (Gate gate in TemplateWallGates)
            {
                if (gate == null || (gate.gameObject.activeInHierarchy && !NpcDoors.BlocksRouting(gate))) continue;

                if (NavProbe.SegmentCrossesGate(gate, a, b, 0f)) return true;
            }
            return false;

            bool ClosedAcross(Gate? gate) => gate != null && !PassageOpen(gate) && NavProbe.CrossesPassagePlane(gate, a, b, _airlockAxis);
        }
    }
}
