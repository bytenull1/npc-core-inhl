using System.Collections.Generic;
using System.Globalization;
using NPC.Core.Navigation;
using NPC.Core.World;
using Space;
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
        NpcConsole.Register(Owner, "npc_node", Node, "<subcommand>",
            ["add", "count", "clear", "save", "list", "remove", "delete", "link", "unlink", "type", "bundled", "unfork",
                "migrate_fuelstation"]);
        NpcConsole.Register(Owner, "npc_station_nav", StationNav, "[status|rebuild|inspect|rooms|components|rejected]",
            ["status", "rebuild", "inspect", "rooms", "components", "rejected"]);
        NpcConsole.Register(Owner, "node_editor", _ =>
        {
            NodeEditor? editor = NpcCorePlugin.NodeEditor;
            if (editor == null)
            {
                NpcConsole.Print("Node editor not available");
                return;
            }
            editor.Active = !editor.Active;
            NpcConsole.Print($"Node editor: {(editor.Active ? "ON" : "OFF")} - " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorToggleKey)}=toggle, " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorPlaceKey)}/Numpad0=place, " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorDeleteKey)}=remove, " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorLinksKey)}=connections, " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorForceLinkKey)}=link (2 presses), " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorClearLinksKey)}=clear the node's links, " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorTypeKey)}=node type, " +
                             $"{NodeEditor.KeyName(NpcCorePlugin.ConfigEditorSaveKey)}=save");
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
            NodeEditor? editor = NpcCorePlugin.NodeEditor;
            if (editor == null)
            {
                NpcConsole.Print("Node editor unavailable");
                return;
            }
            bool on = NpcConsole.Toggle(args, 1, editor.InspectPreview);
            editor.InspectPreview = on;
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
            case "add":
                {
                    Player? player = NpcPlayer.Pilot;
                    if (player == null || player.Controller == null)
                    {
                        NpcConsole.Print("No player");
                        return;
                    }
                    NpcConsole.Print(NavGraph.AddNode(player.Controller.CachedTransform.position));
                    break;
                }
            case "count":
                NpcConsole.Print($"Nav nodes: {NavGraph.DescribeNodes()}");
                break;
            case "clear":
                NavGraph.Clear();
                NavGraph.Save();
                NpcConsole.Print("Nav graph cleared");
                break;
            case "save":
                NavGraph.Save();
                NpcConsole.Print($"Nav graph saved ({NavGraph.AuthoredNodeCount} nodes)");
                break;
            case "list":
                {
                    List<Vector3> nodes = NavGraph.GetAllNodesWorld();
                    NpcConsole.Print($"Nav nodes ({nodes.Count}):");
                    for (int i = 0; i < nodes.Count; i++)
                        NpcConsole.Print($"  #{i}: {nodes[i].ToString("0.00", CultureInfo.InvariantCulture)}");
                    break;
                }
            case "remove":
            case "delete":
                {
                    if (args.Length < 2 || !int.TryParse(args[1], out int idx))
                    {
                        NpcConsole.Print("Usage: npc_node remove <index>");
                        return;
                    }
                    NpcConsole.Print(NavGraph.RemoveNode(idx) ? $"Node #{idx} removed" : "Invalid node index");
                    break;
                }
            case "link":
                {
                    if (args.Length < 3 || !int.TryParse(args[1], out int aIdx) || !int.TryParse(args[2], out int bIdx))
                    {
                        NpcConsole.Print("Usage: npc_node link <a> <b>");
                        return;
                    }
                    if (aIdx < 0 || aIdx >= NavGraph.AuthoredNodeCount || bIdx < 0 || bIdx >= NavGraph.AuthoredNodeCount || aIdx == bIdx)
                    {
                        NpcConsole.Print("Invalid index");
                        return;
                    }
                    NpcConsole.Print(NavGraph.ToggleLink(aIdx, bIdx)
                        ? $"Link created: #{aIdx} <-> #{bIdx}"
                        : $"Link removed: #{aIdx} <-> #{bIdx}");
                    break;
                }
            case "unlink":
                {
                    if (args.Length < 2 || !int.TryParse(args[1], out int uIdx))
                    {
                        NpcConsole.Print("Usage: npc_node unlink <index> - remove every manual link of a node");
                        return;
                    }
                    if (uIdx < 0 || uIdx >= NavGraph.AuthoredNodeCount)
                    {
                        NpcConsole.Print("Invalid index");
                        return;
                    }
                    NpcConsole.Print($"Node #{uIdx}: {NavGraph.ClearLinks(uIdx)} link(s) removed");
                    break;
                }
            case "type":
                {
                    if (args.Length < 3 || !int.TryParse(args[1], out int tIdx))
                    {
                        NpcConsole.Print("Usage: npc_node type <index> <ground|stair>");
                        return;
                    }
                    NodeType? type = args[2].ToLowerInvariant() switch
                    {
                        "ground" => NodeType.Ground,
                        "stair" or "stairs" => NodeType.Stair,
                        _ => null
                    };
                    if (type is not { } nodeType)
                    {
                        NpcConsole.Print($"Unknown type '{args[2]}' (ground|stair)");
                        return;
                    }
                    if (tIdx < 0 || tIdx >= NavGraph.AuthoredNodeCount)
                    {
                        NpcConsole.Print("Invalid index");
                        return;
                    }
                    NavGraph.SetNodeType(tIdx, nodeType);
                    NpcConsole.Print($"Node #{tIdx} is now {nodeType}");
                    break;
                }
            case "bundled":
                NpcConsole.Print($"Nav graph sources: {NavGraph.DescribeBundle()}");
                break;
            case "migrate_fuelstation":
                NpcConsole.Print(NavGraph.MigrateFuelStation());
                break;
            case "unfork":
                if (args.Length < 2)
                {
                    NpcConsole.Print("Usage: npc_node unfork <owner> - drop your nodes for that ship or " +
                                     "station and go back to the ones shipped with NPC.Core");
                    return;
                }
                NpcConsole.Print(NavGraph.UnforkOwner(args[1])
                    ? $"'{args[1]}' handed back to the bundled graph - restart to load it"
                    : $"'{args[1]}' is not one of yours (see 'npc_node bundled')");
                break;
            default:
                NpcConsole.Print("Usage: npc_node add | count | clear | save | list | remove <index> | " +
                                 "link <a> <b> | unlink <index> | type <index> <ground|stair> | " +
                                 "bundled | unfork <owner> | migrate_fuelstation");
                break;
        }
    }
}
