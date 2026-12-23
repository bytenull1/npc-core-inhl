using System.Collections.Generic;
using System.Globalization;
using NPC.Core.Navigation;
using NPC.Core.World;
using UnityEngine;

namespace NPC.Core;

using NavGraph = global::NPC.Core.Navigation.NavGraph;

/// <summary>
/// The console commands NPC.Core owns: the nav graph, the gate inventory, the node editor, the
/// shared debug level and the AI overrides. docs/reference.md#2-console-commands
/// </summary>
internal static class CoreCommands
{
    private const string Owner = "NPC.Core";

    internal static void Register()
    {
        // What the doorway carve-out decided for every gate, and from what. docs/probes.md
        NpcConsole.Register(Owner, "npc_gates", _ =>
        {
            foreach (string line in NavProbe.DescribeGates()) NpcConsole.Print(line);
        });
        NpcConsole.Register(Owner, "npc_node", Node, "<count|list>",
            ["count", "list"]);
        NpcConsole.Register(Owner, "npc_station_nav", StationNav, "[status|rebuild|inspect|rooms|components|rejected]",
            ["status", "rebuild", "inspect", "rooms", "components", "rejected"]);
        NpcConsole.Register(Owner, "node_viewer", _ =>
        {
            NodeViewer? viewer = NpcCorePlugin.NodeViewer;
            if (viewer == null)
            {
                NpcConsole.Print("Navigation overlay not available");
                return;
            }
            viewer.Active = !viewer.Active;
            NpcConsole.Print($"Navigation overlay: {(viewer.Active ? "ON" : "OFF")} - " +
                             $"{NodeViewer.KeyName(NpcCorePlugin.ConfigEditorToggleKey)}=toggle, " +
                             $"{NodeViewer.KeyName(NpcCorePlugin.ConfigEditorPreviewKey)}=generated nav, " +
                             $"{NodeViewer.KeyName(NpcCorePlugin.ConfigEditorInspectKey)}=inspect");
        });
        NpcConsole.Register(Owner, "debug_level", args =>
        {
            if (args.Length < 1 || !int.TryParse(args[0], out int level))
            {
                NpcConsole.Print($"Usage: debug_level <0-3> (current: {NpcLog.Level})");
                return;
            }
            NpcLog.Level = Mathf.Clamp(level, 0, 3);
            string label = NpcLog.Level switch
            {
                0 => " (quiet)",
                1 => " (normal)",
                2 => " (thinking)",
                _ => " (obstacle)",
            };
            NpcConsole.Print($"Debug level: {NpcLog.Level}{label}");
        }, "<0-3>", ["0", "1", "2", "3"]);

        // Debug only, and deliberately not persisted: docs/reference.md#2-console-commands
        NpcConsole.Register(Owner, "ai_disable", args =>
        {
            string target = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
            // "buddy" is what YourBuddy's players typed before NPC.Core owned the command.
            if (target == "buddy") target = "npc";
            if (target != "npc" && target != "monster" && target != "all")
            {
                NpcConsole.Print($"Usage: ai_disable [npc|monster|all] [on|off] - now: {NpcMonster.Describe()}");
                return;
            }

            bool wasOn = target == "monster" ? NpcMonster.MonsterDisabled
                : target == "npc" ? NpcMonster.NpcsDisabled
                : NpcMonster.NpcsDisabled && NpcMonster.MonsterDisabled;
            bool on = NpcConsole.Toggle(args, 1, wasOn);

            if (target != "monster") NpcMonster.NpcsDisabled = on;

            if (target != "npc") NpcMonster.MonsterDisabled = on;

            NpcMonster.Apply();
            NpcConsole.Print($"AI: {NpcMonster.Describe()}");
        }, "[npc|monster|all] [on|off]", ["npc", "monster", "all", "buddy"]);
        NpcConsole.Register(Owner, "ai_notarget", args =>
        {
            NpcMonster.NoTarget = NpcConsole.Toggle(args, 0, NpcMonster.NoTarget);
            NpcMonster.Apply();
            NpcConsole.Print($"AI: {NpcMonster.Describe()}");
        }, "[on|off]", ["on", "off"]);
    }

    private static void StationNav(string[] args)
    {
        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        SpaceStation? station = NavGraph.PreviewStation();
        if (sub == "inspect")
        {
            NodeViewer? viewer = NpcCorePlugin.NodeViewer;
            if (viewer == null)
            {
                NpcConsole.Print("Navigation overlay unavailable");
                return;
            }
            bool on = NpcConsole.Toggle(args, 1, viewer.InspectPreview);
            viewer.InspectPreview = on;
            NpcConsole.Print($"Station nav inspection overlay: {(on ? "ON" : "OFF")}");
            return;
        }

        if (station == null)
        {
            NpcConsole.Print("Station auto-nav: dock at one campaign station");
            return;
        }

        bool force = sub == "rebuild";
        StationAutoNav.Snapshot snap = StationAutoNav.EnsureFresh(station, forceRebuild: force, forPreview: true);
        switch (sub)
        {
            case "rooms":
                NpcConsole.Print(StationAutoNav.FormatRooms(snap));
                break;
            case "components":
                NpcConsole.Print(StationAutoNav.FormatComponents(snap));
                break;
            case "rejected":
                NpcConsole.Print(StationAutoNav.FormatRejected(snap));
                break;
            default:
                NpcConsole.Print(StationAutoNav.FormatSummary(snap, null));
                break;
        }
    }

    private static void Node(string[] args)
    {
        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        switch (sub)
        {
            case "count":
                {
                    int total = NavGraph.NodeCount;
                    Dictionary<string, int> byOwner = [];
                    int active = 0;
                    for (int i = 0; i < total; i++)
                    {
                        string owner = NavGraph.GetNodeOwner(i) ?? "?";
                        byOwner.TryGetValue(owner, out int count);
                        byOwner[owner] = count + 1;
                        if (NavGraph.IsNodeActive(i)) active++;
                    }
                    List<string> parts = [];
                    foreach (KeyValuePair<string, int> kv in byOwner) parts.Add($"{kv.Key} {kv.Value}");
                    NpcConsole.Print($"Nav nodes: {active}/{total} active ({string.Join(", ", parts)})");
                    break;
                }
            case "list":
                {
                    int total = NavGraph.NodeCount;
                    NpcConsole.Print($"Nav nodes ({total}):");
                    for (int i = 0; i < total; i++)
                    {
                        string owner = NavGraph.GetNodeOwner(i) ?? "?";
                        NodeType type = NavGraph.GetNodeType(i);
                        string pos = NavGraph.GetNodeWorld(i).ToString("0.00", CultureInfo.InvariantCulture);
                        NpcConsole.Print($"  #{i}: {pos} [{owner}, {type}]");
                    }
                    break;
                }
            default:
                NpcConsole.Print("Usage: npc_node count | list");
                break;
        }
    }
}
