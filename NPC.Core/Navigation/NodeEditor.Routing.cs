using System.Collections.Generic;
using NPC.Core.Agents;
using UnityEngine;

namespace NPC.Core.Navigation
{
    internal sealed partial class NodeEditor
    {
        private static readonly Color ShipPointColor = new(0.27f, 0.44f, 1f);
        private static readonly Color UsableLinkColor = new(0.22f, 1f, 0.46f);
        private static readonly Color BlockedLinkColor = new(1f, 0.23f, 0.17f);

        private readonly List<NavGraph.ShipWaypoint> shipPoints = [];
        private readonly List<NavGraph.ShipLink> shipLinks = [];
        private string shipSummary = "";
        private GUIStyle? hudStyle;

        private void DrawRoutingOverlay(ref int markers, ref int lines)
        {
            NpcAgent? agent = NearestAgent();
            NavGraph.ReadShipOverlay(shipPoints, shipLinks, showConnections, agent);
            NavGraph.ShipWaypoint? nearest = null;
            float bestDistance = float.PositiveInfinity;
            foreach (NavGraph.ShipWaypoint point in shipPoints)
            {
                float distance = (point.Position - lastPlayerPos).sqrMagnitude;
                if (distance < bestDistance)
                {
                    nearest = point;
                    bestDistance = distance;
                }
                if (distance <= MaxDrawnNodePlayerDist * MaxDrawnNodePlayerDist)
                    DrawCross(ref markers, point.Position, 0.12f, ShipPointColor);
            }

            shipSummary = $"Generated ship waypoints: {shipPoints.Count} (blue crosses)";
            if (nearest is { } pointNear)
                shipSummary += $"\nNearest ship waypoint: {pointNear.Room} at {pointNear.Position:0.00}";

            if (showConnections) DrawShipLinks(ref lines, agent);
        }

        private void DrawShipLinks(ref int lines, NpcAgent? agent)
        {
            NavGraph.ShipLink? closest = null;
            float bestDistance = 3f * 3f;
            int drawn = 0;
            foreach (NavGraph.ShipLink link in shipLinks)
            {
                if (!LinkNearby(link)) continue;

                drawn++;
                Vector3 delta = link.To - link.From;
                float t = Mathf.Clamp01(Vector3.Dot(lastPlayerPos - link.From, delta) / Mathf.Max(delta.sqrMagnitude, 0.001f));
                float distance = (link.From + delta * t - lastPlayerPos).sqrMagnitude;
                if (distance >= bestDistance) continue;

                bestDistance = distance;
                closest = link;
            }

            foreach (NavGraph.ShipLink link in shipLinks)
            {
                if (!LinkNearby(link)) continue;

                Color color = link.Blocker == null ? UsableLinkColor : BlockedLinkColor;
                DrawConnection(ref lines, color, link.From, link.To);
            }

            shipSummary += $"\nShip links: {drawn} nearby (green usable, red blocked)";
            if (closest is { } selected)
            {
                shipSummary += $"\n{(selected.Dock ? "Dock link" : "Selected link")}: {selected.FromRoom} to {selected.ToRoom}" +
                               $"\n{selected.Blocker ?? "Usable"}";
            }
            if (agent == null) shipSummary += "\nUsing shared door knowledge. NPC permissions unavailable.";
        }

        private bool LinkNearby(NavGraph.ShipLink link) =>
            (link.From - lastPlayerPos).sqrMagnitude <= MaxDrawnEdgePlayerDist * MaxDrawnEdgePlayerDist &&
            (link.To - lastPlayerPos).sqrMagnitude <= MaxDrawnEdgePlayerDist * MaxDrawnEdgePlayerDist;

        private NpcAgent? NearestAgent()
        {
            NpcAgent? nearest = null;
            float best = MaxDrawnNodePlayerDist * MaxDrawnNodePlayerDist;
            foreach (INpc npc in NpcRegistry.All)
            {
                if (npc is not NpcAgent agent || agent == null || npc.IsDead || !npc.IsActive) continue;

                float distance = (npc.Transform.position - lastPlayerPos).sqrMagnitude;
                if (distance >= best) continue;

                nearest = agent;
                best = distance;
            }
            return nearest;
        }
    }
}
