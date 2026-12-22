using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using NPC.Core.Agents;
using NPC.Core.World;
using Space;
using UnityEngine;

namespace NPC.Core.Navigation;

/// <summary>
/// In-game node editor: pooled LineRenderers for the 3D overlay, IMGUI for the
/// panel. Toggle with 'node_editor' or the configured key (default F8); all keys
/// live in the BepInEx config section "NodeEditor". docs/reference.md §3
/// </summary>
internal sealed partial class NodeEditor : MonoBehaviour
{
    private int? selectedNode;
    private int? lastSelectedNode;
    private int? markedNode; // first node of a pending link
    private readonly StringBuilder hudText = new();
    private readonly GUIContent hudContent = new();
    private float lastPlaceTime = 0f;
    private float lastDeleteTime = 0f;
    private float visUpdateTimer = 0f;
    private bool active;
    private bool previewEnabled;
    private bool inspectPreview;
    private bool showLegacyOverlay;
    private CampaignPreview? preview;
    private bool showConnections = false;

    internal bool InspectPreview
    {
        get => inspectPreview;
        set
        {
            inspectPreview = value;
            visUpdateTimer = 0f;
        }
    }

    // Cached node positions (refreshed each frame while editor is active)
    private List<Vector3>? cachedNodes = null;
    private float cacheRefreshAt = 0f;
    private Vector3 lastPlayerPos = Vector3.zero;

    // Markers and edges only draw near the player, so a large graph does not paint
    // off-screen crosshairs and long-haul lines across the whole sector.
    private const float ConnectionWidth = 0.025f;
    private static readonly Vector3 ConnectionLift = Vector3.up * 0.5f;

    private const float MaxDrawnEdgePlayerDist = 80f;
    private const float MaxDrawnNodePlayerDist = 80f;

    private readonly List<LineRenderer> nodeVisLines = [];
    private readonly List<LineRenderer> connVisLines = [];
    // A node is drawn as a cross along these.
    private static readonly Vector3[] CrossAxes = [Vector3.up, Vector3.right, Vector3.forward];
    private readonly List<(Vector3 a, Vector3 b)> edgeLines = [];
    private Material? lrMaterial = null;

    /// <summary>
    /// Toggle the editor on/off.
    /// </summary>
    internal bool Active
    {
        get => active;
        set
        {
            if (active == value) return;
            active = value;
            if (active) OnEditorOpened();
        }
    }

    private void OnEditorOpened()
    {
        showLegacyOverlay = NpcCorePlugin.ConfigEditorShowLegacy != null && NpcCorePlugin.ConfigEditorShowLegacy.Value;
        if (AnyAgentUsesGeneratedNav()) previewEnabled = true;
        visUpdateTimer = 0f;
    }

    private static bool AnyAgentUsesGeneratedNav()
    {
        bool sawAny = false;
        foreach (INpc npc in NpcRegistry.All)
        {
            if (npc is not NpcAgent agent || agent == null || npc.IsDead || !npc.IsActive) continue;
            sawAny = true;
            if (agent.Settings.UseGeneratedStationNavigation) return true;
        }
        return !sawAny;
    }

    private bool DrawLegacyActive => !previewEnabled || showLegacyOverlay;

    private static bool KeyDown(ConfigEntry<KeyboardShortcut> entry)
    {
        KeyboardShortcut shortcut = entry.Value;
        return shortcut.MainKey != KeyCode.None && Input.GetKeyDown(shortcut.MainKey);
    }

    internal static string KeyName(ConfigEntry<KeyboardShortcut> entry)
    {
        KeyboardShortcut shortcut = entry.Value;
        return shortcut.MainKey != KeyCode.None ? shortcut.MainKey.ToString() : "<unset>";
    }

    // Draw-only panel, no GUILayout: docs/invariants.md#read-only-panels-build-on-repaint
    private void Awake() => useGUILayout = false;

    private void Update()
    {
        StationAutoNav.Tick();
        bool consoleOpen = NpcConsole.IsOpen;

        // Toggle key works even while the editor is closed (F8 by default).
        if (!consoleOpen && KeyDown(NpcCorePlugin.ConfigEditorToggleKey))
        {
            Active = !Active;
            NpcLog.Log.LogInfo("[editor] Editor " + (Active ? "opened" : "closed"));
        }

        Player? player = Active && GameManager.Instance != null && !consoleOpen ? NpcPlayer.Pilot : null;
        if (player == null || player.Controller == null)
        {
            if (!Active) previewEnabled = false;
            preview = null;
            ClearVisualization();
            return;
        }

        Vector3 playerPos = player.Controller.CachedTransform.position;
        lastPlayerPos = playerPos;

        bool drawLegacy = DrawLegacyActive;

        // Refresh cached legacy node positions only when the legacy overlay/editor is active.
        if (drawLegacy && (cachedNodes == null || Time.time >= cacheRefreshAt))
        {
            cachedNodes = NavGraph.GetAllNodesWorld();
            cacheRefreshAt = Time.time + 0.2f;

            // Nearest to the player on the same deck: without the height filter,
            // nodes a floor away steal the selection and Delete removes the wrong
            // one. docs/invariants.md#floor-to-floor
            selectedNode = null;
            float bestDistanceSquared = 3f * 3f;
            for (int i = 0; i < cachedNodes.Count; i++)
            {
                Vector3 p = cachedNodes[i];
                if (Mathf.Abs(p.y - playerPos.y) > 2.5f) continue;
                // A node in a room not built sits where that room will stand, often on top of a live one.
                if (!NavGraph.IsNodeActive(i)) continue;

                float distanceSquared = (p - playerPos).sqrMagnitude;
                if (distanceSquared < bestDistanceSquared)
                {
                    bestDistanceSquared = distanceSquared;
                    selectedNode = i;
                }
            }
        }
        else if (!drawLegacy)
        {
            selectedNode = null;
            markedNode = null;
        }

        if (drawLegacy)
        {
            // Key: Place (Insert by default, or Numpad0) a node at player position
            if ((KeyDown(NpcCorePlugin.ConfigEditorPlaceKey) || Input.GetKeyDown(KeyCode.Keypad0)) &&
                Time.time - lastPlaceTime > 0.3f)
            {
                lastPlaceTime = Time.time;
                NpcLog.Log.LogInfo("[editor] " + NavGraph.AddNode(playerPos));
                cachedNodes = NavGraph.GetAllNodesWorld();
            }

            // Key: Delete (by default) removes the nearest node
            if (KeyDown(NpcCorePlugin.ConfigEditorDeleteKey) && selectedNode is { } deleteIndex &&
                Time.time - lastDeleteTime > 0.3f)
            {
                lastDeleteTime = Time.time;
                Vector3 removed = NavGraph.GetNodeWorld(deleteIndex);
                string? removedOwner = NavGraph.GetNodeOwner(deleteIndex);
                NavGraph.RemoveNode(deleteIndex);
                cachedNodes = NavGraph.GetAllNodesWorld();
                selectedNode = null;
                NpcLog.Log.LogInfo($"[editor] Node removed at {removed.ToString("0.00", CultureInfo.InvariantCulture)} owner '{removedOwner}' (total {NavGraph.AuthoredNodeCount})");
            }

            // Key: L (by default) toggles connection line rendering
            if (KeyDown(NpcCorePlugin.ConfigEditorLinksKey))
            {
                showConnections = !showConnections;
                visUpdateTimer = 0f;
            }

            // Key: K (by default) - two-phase linking. First press marks the selected
            // node; the second press (at another node) creates or removes the link
            // between the marked and the currently selected node.
            HandleLinkKey(NpcCorePlugin.ConfigEditorForceLinkKey);

            // Key: U (by default) removes every link of the selected node in one go.
            if (KeyDown(NpcCorePlugin.ConfigEditorClearLinksKey) && selectedNode is { } clearIndex)
            {
                int cleared = NavGraph.ClearLinks(clearIndex);
                NpcLog.Log.LogInfo(cleared > 0
                    ? $"[editor] Node #{clearIndex}: {cleared} link(s) removed"
                    : $"[editor] Node #{clearIndex} has no links");
                UpdateVisualization();
            }

            // Key: T (by default) cycles the selected node's type Ground <-> Stair <-> Outdoor.
            if (KeyDown(NpcCorePlugin.ConfigEditorTypeKey) && selectedNode is { } typeIndex)
            {
                NodeType current = NavGraph.GetNodeType(typeIndex);
                NodeType next = current switch
                {
                    NodeType.Stair => NodeType.Outdoor,
                    NodeType.Outdoor => NodeType.Ground,
                    _ => NodeType.Stair,
                };
                NavGraph.SetNodeType(typeIndex, next);
                NpcLog.Log.LogInfo($"[editor] Node #{typeIndex} type: {next}");
                UpdateVisualization();
            }

            // Key: F6 (by default) saves. F5 is the game's QuickSave - never bind it here.
            if (KeyDown(NpcCorePlugin.ConfigEditorSaveKey))
            {
                NavGraph.Save();
                NpcLog.Log.LogInfo("[editor] Nodes saved (" + NavGraph.AuthoredNodeCount + " nodes)");
            }
        }

        if (KeyDown(NpcCorePlugin.ConfigEditorPreviewKey))
        {
            previewEnabled = !previewEnabled;
            if (!previewEnabled) preview = null;
            visUpdateTimer = 0f;
        }
        if (previewEnabled && KeyDown(NpcCorePlugin.ConfigEditorInspectKey))
        {
            inspectPreview = !inspectPreview;
            visUpdateTimer = 0f;
        }
        if (KeyDown(NpcCorePlugin.ConfigEditorLegacyKey))
        {
            showLegacyOverlay = !showLegacyOverlay;
            visUpdateTimer = 0f;
        }
        visUpdateTimer -= Time.unscaledDeltaTime;
        if (visUpdateTimer <= 0f || selectedNode != lastSelectedNode)
        {
            visUpdateTimer = 0.2f;
            lastSelectedNode = selectedNode;
            UpdateVisualization();
        }
    }

    /// <summary>
    /// Two-phase linking: mark a node, walk to another one, press again to link them
    /// (or to remove the link, if pressed at an already-linked pair).
    /// </summary>
    private void HandleLinkKey(ConfigEntry<KeyboardShortcut> entry)
    {
        if (!KeyDown(entry)) return;

        if (markedNode is not { } marked)
        {
            if (selectedNode is not { } toMark)
            {
                NpcLog.Log.LogWarning("[editor] No node selected - stand closer to one first");
                return;
            }
            markedNode = toMark;
            NpcLog.Log.LogInfo($"[editor] Marked node #{toMark} - now stand at another node and press {KeyName(entry)} to link (press on the same node to cancel)");
            UpdateVisualization();
            return;
        }

        if (selectedNode is not { } selected || selected == marked)
        {
            markedNode = null;
            NpcLog.Log.LogInfo("[editor] Link mark cancelled");
            UpdateVisualization();
            return;
        }

        bool created = NavGraph.ToggleLink(marked, selected);
        NpcLog.Log.LogInfo(!created
            ? $"[editor] Link removed between #{marked} and #{selected}"
            : $"[editor] Link created: #{marked} <-> #{selected}");
        markedNode = null;
        UpdateVisualization();
    }

    private void DrawCross(ref int index, Vector3 point, float size, Color color)
    {
        foreach (Vector3 axis in CrossAxes)
            DrawLine(nodeVisLines, index++, 0.05f, color, point - axis * size, point + axis * size);
    }

    private void DrawConnection(ref int index, Color color, Vector3 from, Vector3 to) =>
        DrawLine(connVisLines, index++, ConnectionWidth, color, from + ConnectionLift, to + ConnectionLift);

    private void DrawLine(List<LineRenderer> pool, int index, float width, Color color, Vector3 from, Vector3 to)
    {
        if (lrMaterial == null)
        {
            lrMaterial = new Material(Shader.Find("Sprites/Default"));
        }

        while (pool.Count <= index)
        {
            GameObject go = new("NPC.Core EditorLine")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            LineRenderer lr = go.AddComponent<LineRenderer>();
            go.transform.SetParent(transform, false);
            lr.sharedMaterial = lrMaterial;
            lr.useWorldSpace = true;
            pool.Add(lr);
        }

        LineRenderer result = pool[index];
        result.gameObject.SetActive(true);
        result.startWidth = width;
        result.endWidth = width;
        result.startColor = color;
        result.endColor = color;
        result.positionCount = 2;
        result.SetPosition(0, from);
        result.SetPosition(1, to);
    }

    private void HideUnusedLines(List<LineRenderer> pool, int usedCount)
    {
        for (int i = usedCount; i < pool.Count; i++)
        {
            if (pool[i] != null && pool[i].gameObject != null)
            {
                pool[i].gameObject.SetActive(false);
            }
        }
    }

    private static string NodeTypeLabel(NodeType type) => type switch
    {
        NodeType.Stair => ", stair",
        NodeType.Outdoor => ", outdoor",
        _ => "",
    };

    private Color NodeColor(int index)
    {
        if (index == markedNode) return new Color(1f, 0.4f, 1f); // magenta: marked for a link
        if (index == selectedNode) return Color.red;
        if (!NavGraph.IsNodeActive(index)) return new Color(0.45f, 0.45f, 0.45f); // inactive or unbuilt
        return NavGraph.GetNodeType(index) switch
        {
            NodeType.Stair => new Color(1f, 0.55f, 0.1f),
            NodeType.Outdoor => Color.cyan,
            _ => Color.green,
        };
    }

    private void OnDestroy()
    {
        if (lrMaterial != null) Destroy(lrMaterial);
    }

    private void ClearVisualization()
    {
        HideUnusedLines(nodeVisLines, 0);
        HideUnusedLines(connVisLines, 0);
        shipSummary = "";
        visUpdateTimer = 0f;
    }

    private void UpdateVisualization()
    {
        int nodeVisIndex = 0;
        int connVisIndex = 0;
        shipSummary = "";

        if (DrawLegacyActive)
        {
            for (int i = 0; cachedNodes != null && i < cachedNodes.Count; i++)
            {
                Vector3 p = cachedNodes[i];
                // Skip distant nodes, which would bloat the LineRenderer pool with
                // off-screen markers. Selected and marked nodes are always nearby.
                if ((p - lastPlayerPos).sqrMagnitude > MaxDrawnNodePlayerDist * MaxDrawnNodePlayerDist) continue;

                Color color = NodeColor(i);
                float size = i == selectedNode ? 0.25f : 0.12f;
                DrawCross(ref nodeVisIndex, p, size, color);
            }

            if (showConnections)
            {
                // Draw the actual graph. Edges are only drawn near the player - long-haul
                // connections to a station across the sector would otherwise paint lines
                // everywhere.
                edgeLines.Clear();
                NavGraph.GetEdgeVisuals(edgeLines);

                foreach ((Vector3 a, Vector3 b) in edgeLines)
                {
                    if ((a - lastPlayerPos).sqrMagnitude > MaxDrawnEdgePlayerDist * MaxDrawnEdgePlayerDist ||
                        (b - lastPlayerPos).sqrMagnitude > MaxDrawnEdgePlayerDist * MaxDrawnEdgePlayerDist)
                    {
                        continue;
                    }

                    DrawConnection(ref connVisIndex, Color.yellow, a, b);
                }
            }

            DrawRoutingOverlay(ref nodeVisIndex, ref connVisIndex);
        }

        if (previewEnabled) DrawPreview(ref nodeVisIndex, ref connVisIndex);
        HideUnusedLines(nodeVisLines, nodeVisIndex);
        HideUnusedLines(connVisLines, connVisIndex);
    }

    // ----------------------------------------------------------------
    // IMGUI overlay
    // ----------------------------------------------------------------

    private void DrawPreview(ref int markers, ref int lines)
    {
        try
        {
            NpcAgent? agent = NearestAgent();
            preview ??= new CampaignPreview();
            preview.Compare(agent);
            shipSummary = shipSummary.Length > 0 ? shipSummary + "\n" + preview.Summary : preview.Summary;
            StationAutoNav.Snapshot? snap = preview.Snapshot;
            StationAutoNav.Snapshot? shipSnap = preview.ShipSnapshot;
            Vector3 lift = Vector3.up * 0.35f;
            float maxNodeSqr = MaxDrawnNodePlayerDist * MaxDrawnNodePlayerDist;
            float maxEdgeSqr = MaxDrawnEdgePlayerDist * MaxDrawnEdgePlayerDist;
            Color activeRouteColor = new(0.55f, 1f, 0.25f);

            if (snap != null && snap.Available)
            {
                Transform? st = snap.IsShip
                    ? (snap.Ship != null ? snap.Ship.transform : null)
                    : (snap.Station != null ? snap.Station.transform : null);
                if (st != null) DrawPreviewSnapshot(snap, st, lift, maxNodeSqr, maxEdgeSqr, ref markers, ref lines);
            }

            if (shipSnap != null && shipSnap.Available && shipSnap != snap && shipSnap.Ship != null)
            {
                DrawPreviewSnapshot(shipSnap, shipSnap.Ship.transform, lift, maxNodeSqr, maxEdgeSqr, ref markers, ref lines);

                // Draw dock bridge link(s) between ship airlock chamber and docked station dock entries.
                if (snap != null && snap.Available && !snap.IsShip && snap.Station != null)
                {
                    SpaceStation station = snap.Station;
                    SpaceShip ship = shipSnap.Ship;
                    if (station.Docker != null && station.Docker.DockedShip == ship &&
                        station.Docker.Door != null && ship.Airlock != null && ship.Airlock.OuterDoor != null &&
                        shipSnap.DockEntries.Count > 0 && snap.DockEntries.Count > 0)
                    {
                        bool dockBlocked = !station.Docker.IsDocked ||
                            !ship.Airlock.OuterDoor.gameObject.activeInHierarchy ||
                            !ship.Airlock.OuterDoor.FullyOpened ||
                            !station.Docker.Door.gameObject.activeInHierarchy ||
                            !station.Docker.Door.FullyOpened;
                        Color bridgeColor = dockBlocked ? Color.red : Color.cyan;
                        Vector3 shipWorld = ship.transform.TransformPoint(shipSnap.Nodes[shipSnap.DockEntries[0]].LocalFeet) + lift;
                        for (int i = 0; i < snap.DockEntries.Count; i++)
                        {
                            Vector3 stationWorld = station.transform.TransformPoint(snap.Nodes[snap.DockEntries[i]].LocalFeet) + lift;
                            if ((shipWorld - lastPlayerPos).sqrMagnitude <= maxEdgeSqr &&
                                (stationWorld - lastPlayerPos).sqrMagnitude <= maxEdgeSqr)
                            {
                                DrawLine(connVisLines, lines++, ConnectionWidth, bridgeColor, shipWorld, stationWorld);
                            }
                        }
                    }
                }
            }

            // Draw nearest active NPC's current route on top so the live path is unmistakable.
            if (agent != null && agent.Plan is { Count: > 0 } plan)
            {
                int startIdx = Mathf.Clamp(agent.PlanIndex, 0, plan.Count - 1);
                for (int i = startIdx; i < plan.Count - 1; i++)
                {
                    Vector3 a = plan[i] + Vector3.up * 0.15f;
                    Vector3 b = plan[i + 1] + Vector3.up * 0.15f;
                    DrawLine(connVisLines, lines++, ConnectionWidth * 1.6f, activeRouteColor, a, b);
                }
            }
        }
        catch (System.Exception error)
        {
            previewEnabled = false;
            preview = null;
            NpcLog.Log.LogError($"[editor] Disabled campaign preview: {error}");
        }
    }

    private void DrawPreviewSnapshot(StationAutoNav.Snapshot snap, Transform st, Vector3 lift,
        float maxNodeSqr, float maxEdgeSqr, ref int markers, ref int lines)
    {
        Color violet = new(0.65f, 0.25f, 1f);
        Color rampColor = new(0.1f, 0.85f, 0.95f);
        Color stairColor = new(1f, 0.35f, 0.85f);
        Color dockColor = new(0.7f, 1f, 0.7f);
        Color outdoorColor = new(0.2f, 0.85f, 0.7f);
        Color unreachColor = new(0.45f, 0.25f, 0.25f);
        Color rejectColor = new(0.6f, 0.15f, 0.15f);

        for (int i = 0; i < snap.Nodes.Count; i++)
        {
            StationAutoNav.GeneratedNode node = snap.Nodes[i];
            StationNavLayout.ReachState state = i < snap.Reach.States.Length
                ? snap.Reach.States[i]
                : StationNavLayout.ReachState.Unreachable;
            if (state == StationNavLayout.ReachState.Unreachable && !inspectPreview) continue;

            Vector3 world = st.TransformPoint(node.LocalFeet) + lift;
            if ((world - lastPlayerPos).sqrMagnitude > maxNodeSqr) continue;

            Color color = state == StationNavLayout.ReachState.Unreachable ? unreachColor
                : state == StationNavLayout.ReachState.OutdoorUsable ? outdoorColor
                : node.Kind == StationAutoNav.NodeKind.DockEntry ? dockColor
                : node.Kind == StationAutoNav.NodeKind.Stair ? stairColor
                : node.Kind == StationAutoNav.NodeKind.Ramp ? rampColor
                : violet;
            float size = node.Kind is StationAutoNav.NodeKind.DockEntry or StationAutoNav.NodeKind.Stair ? 0.16f : 0.09f;
            DrawCross(ref markers, world, size, color);
        }

        for (int i = 0; i < snap.Links.Count; i++)
        {
            StationAutoNav.GeneratedLink link = snap.Links[i];
            StationNavLayout.ReachState stateA = link.A < snap.Reach.States.Length
                ? snap.Reach.States[link.A]
                : StationNavLayout.ReachState.Unreachable;
            StationNavLayout.ReachState stateB = link.B < snap.Reach.States.Length
                ? snap.Reach.States[link.B]
                : StationNavLayout.ReachState.Unreachable;
            if (stateA == StationNavLayout.ReachState.Unreachable &&
                stateB == StationNavLayout.ReachState.Unreachable &&
                !inspectPreview)
            {
                continue;
            }

            Vector3 worldA = st.TransformPoint(snap.Nodes[link.A].LocalFeet) + lift;
            Vector3 worldB = st.TransformPoint(snap.Nodes[link.B].LocalFeet) + lift;
            if ((worldA - lastPlayerPos).sqrMagnitude > maxEdgeSqr ||
                (worldB - lastPlayerPos).sqrMagnitude > maxEdgeSqr)
            {
                continue;
            }

            Color tint = link.Blocked ? Color.red
                : link.IsDoor ? Color.cyan
                : link.IsStair ? stairColor
                : link.IsRamp ? rampColor
                : stateA == StationNavLayout.ReachState.Unreachable || stateB == StationNavLayout.ReachState.Unreachable
                    ? unreachColor
                    : stateA == StationNavLayout.ReachState.OutdoorUsable || stateB == StationNavLayout.ReachState.OutdoorUsable
                        ? outdoorColor
                        : violet;
            DrawLine(connVisLines, lines++, ConnectionWidth, tint, worldA, worldB);
        }

        if (inspectPreview)
        {
            string? nearestReject = null;
            float bestRejectSqr = 3f * 3f;
            for (int i = 0; i < snap.Rejected.Count; i++)
            {
                StationAutoNav.RejectedCrossing rej = snap.Rejected[i];
                Vector3 worldA = st.TransformPoint(rej.LocalA) + lift;
                Vector3 worldB = st.TransformPoint(rej.LocalB) + lift;
                if ((worldA - lastPlayerPos).sqrMagnitude > maxEdgeSqr ||
                    (worldB - lastPlayerPos).sqrMagnitude > maxEdgeSqr)
                {
                    continue;
                }
                DrawLine(connVisLines, lines++, ConnectionWidth * 0.8f, rejectColor, worldA, worldB);
                Vector3 mid = (worldA + worldB) * 0.5f;
                float distSqr = (mid - lastPlayerPos).sqrMagnitude;
                if (distSqr < bestRejectSqr)
                {
                    bestRejectSqr = distSqr;
                    nearestReject = rej.Reason;
                }
            }
            if (nearestReject != null) shipSummary += "\nNearest rejected: " + nearestReject;
        }
    }

    private void OnGUI()
    {
        if (!Active || shipSummary.Length == 0) return;

        // Draw-only panel: docs/invariants.md#read-only-panels-build-on-repaint
        if (UnityEngine.Event.current.type != EventType.Repaint) return;

        bool drawLegacy = DrawLegacyActive;
        hudText.Clear();

        if (drawLegacy)
        {
            hudText.Append("Legacy saved nodes: ").Append(NavGraph.DescribeNodes());

            if (markedNode is { } marked)
                hudText.Append("\nMarked: #").Append(marked).Append(" (magenta) - select another node, then K");

            if (selectedNode is { } selected && cachedNodes != null && selected < cachedNodes.Count)
            {
                Player? player = NpcPlayer.Pilot;
                float dist = player != null && player.Controller != null
                    ? Vector3.Distance(player.Controller.CachedTransform.position, cachedNodes[selected])
                    : 0f;
                hudText.Append("\nNearest legacy: #").Append(selected)
                    .Append(" (").Append(dist.ToString("0.0", CultureInfo.CurrentCulture)).Append("m) [")
                    .Append(NavGraph.GetNodeOwner(selected))
                    .Append(NodeTypeLabel(NavGraph.GetNodeType(selected)))
                    .Append(']');
            }
            else
            {
                hudText.Append("\nNearest legacy: none (walk closer)");
            }

            hudText.Append("\n\n").Append(shipSummary)
                .Append('\n')
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorToggleKey)).Append(": Toggle overlay")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorPlaceKey)).Append("/Numpad0: Place legacy node")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorDeleteKey)).Append(": Remove nearest legacy node")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorLinksKey)).Append(": Legacy connections ").Append(showConnections ? "[ON]" : "[OFF]")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorForceLinkKey)).Append(": Link legacy nodes (2 presses)")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorClearLinksKey)).Append(": Clear legacy node's links")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorTypeKey)).Append(": Legacy node type ground/stair/outdoor")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorSaveKey)).Append(": Save legacy nodes")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorPreviewKey)).Append(": Generated navigation ")
                .Append(previewEnabled ? "[ON]" : "[OFF]");
            if (previewEnabled)
            {
                hudText.Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorInspectKey)).Append(": Inspect rejected/unreachable ")
                    .Append(inspectPreview ? "[ON]" : "[OFF]");
            }
            hudText.Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorLegacyKey)).Append(": Legacy manual/template overlay ")
                .Append(showLegacyOverlay ? "[ON]" : "[OFF]");
        }
        else
        {
            hudText.Append(shipSummary)
                .Append('\n')
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorToggleKey)).Append(": Toggle overlay")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorPreviewKey)).Append(": Generated navigation [ON]")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorInspectKey)).Append(": Inspect rejected/unreachable ")
                .Append(inspectPreview ? "[ON]" : "[OFF]")
                .Append('\n').Append(KeyName(NpcCorePlugin.ConfigEditorLegacyKey)).Append(": Legacy manual/template overlay [OFF]");
        }

        string title = previewEnabled
            ? (drawLegacy ? "Navigation Overlay (Generated + Legacy)" : "Navigation Overlay (Generated)")
            : "Node Editor (Legacy)";

        float boxW = Mathf.Min(490f, Screen.width - 20f);
        const float y = 10f;
        float x = Screen.width - boxW - 10f;
        hudStyle ??= new GUIStyle(GUI.skin.label) { wordWrap = true };
        hudContent.text = hudText.ToString();
        float textHeight = hudStyle.CalcHeight(hudContent, boxW - 20f);
        GUI.Box(new Rect(x, y, boxW, textHeight + 30f), title);
        GUI.Label(new Rect(x + 10f, y + 22f, boxW - 20f, textHeight), hudContent, hudStyle);
    }
}
