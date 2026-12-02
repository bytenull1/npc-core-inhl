using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace NPC.Core.Navigation
{
    public static partial class NavGraph
    {
        private const string FuelStationOwner = "FuelStation";
        private const float FuelStationAnchorShift = 21.25f;
        private static readonly Vector3 FuelStationShift = new(FuelStationAnchorShift, 0f, FuelStationAnchorShift);

        private static void CheckFuelStationAnchor(NodeGraphFile user, NodeGraphFile? bundle)
        {
            if (user.FuelStationAnchorUpdated) return;

            List<NodeFile> nodes = ReadFuelStationNodes(user);
            if (nodes.Count == 0) return;

            Dictionary<int, NodeFile> reference = [];
            foreach (NodeFile node in ReadFuelStationNodes(bundle)) reference.TryAdd(node.Id, node);

            bool legacy = false, current = false;
            foreach (NodeFile node in nodes)
            {
                if (!reference.TryGetValue(node.Id, out NodeFile? shipped) ||
                    node.P is not { } p || shipped.P is not { } q) continue;
                const float tolerance = .01f;
                if (Math.Abs(q[1] - p[1]) > tolerance) continue;

                float dx = q[0] - p[0], dz = q[2] - p[2];
                current |= Math.Abs(dx) <= tolerance && Math.Abs(dz) <= tolerance;
                legacy |= Math.Abs(dx - FuelStationAnchorShift) <= tolerance &&
                          Math.Abs(dz - FuelStationAnchorShift) <= tolerance;
            }
            _fuelStationAnchorKnown = legacy != current;
            if (!_fuelStationAnchorKnown)
            {
                NpcLog.Log.LogWarning("[nav] FuelStation fork has no clear coordinate version. " +
                    "If all its points were placed before 0.9.0, run 'npc_node migrate_fuelstation' before editing.");
                return;
            }
            if (!legacy) return;

            foreach (NodeFile node in nodes)
            {
                // ReadFuelStationNodes only returns nodes with three coordinates.
                float[] p = node.P!;
                p[0] += FuelStationAnchorShift;
                p[2] += FuelStationAnchorShift;
            }
            MarkFuelStationMigrated(nodes.Count);
        }

        private static List<NodeFile> ReadFuelStationNodes(NodeGraphFile? data)
        {
            List<NodeFile> nodes = [];
            if (data?.Graphs == null) return nodes;

            foreach (GraphFile? graph in data.Graphs)
            {
                if (graph?.Entries == null || OwnerNameOf(graph) != FuelStationOwner) continue;

                foreach (NodeFile? node in graph.Entries)
                {
                    if (node?.P is { Length: >= 3 }) nodes.Add(node);
                }
            }
            return nodes;
        }

        internal static string MigrateFuelStation()
        {
            EnsureLoaded();
            if (_fuelStationAnchorKnown) return "FuelStation has no unresolved coordinate migration";

            int moved = 0;
            foreach (Node node in Nodes)
            {
                if (node.Owner != FuelStationOwner || node.Bundled) continue;

                node.LocalPos += FuelStationShift;
                moved++;
            }
            MarkFuelStationMigrated(moved);
            return $"Moved {moved} FuelStation nodes to the 0.9.0 anchor. Use 'npc_node save' to write the graph.";
        }

        private static void MarkFuelStationMigrated(int moved)
        {
            _fuelStationAnchorKnown = true;
            _needsFuelStationBackup = true;
            _dirty = true;
            _edgesDirty = true;
            NpcLog.Log.LogInfo($"[nav] Moved {moved} FuelStation nodes to the 0.9.0 dock anchor");
        }

        private static void BackupGraph(string label)
        {
            string backup = Path.ChangeExtension(GraphPath, label + ".json");
            if (File.Exists(backup)) backup = Path.ChangeExtension(GraphPath, $"{label}-{Guid.NewGuid():N}.json");
            File.Copy(GraphPath, backup);
            NpcLog.Log.LogInfo($"[nav] Backed up your graph to {backup}");
        }
    }
}
