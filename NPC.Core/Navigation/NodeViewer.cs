using System;
using System.Collections.Generic;
using System.Text;
using BepInEx.Configuration;
using NPC.Core.Agents;
using NPC.Core.World;
using Space;
using UnityEngine;
using UnityEngine.InputSystem;
using InputKeyboard = UnityEngine.InputSystem.Keyboard;

namespace NPC.Core.Navigation;

/// <summary>
/// In-game generated navigation overlay: pooled LineRenderers for the 3D overlay and
/// IMGUI for the summary panel. Toggle with 'node_viewer' or the configured key (default F8);
/// keys live in the BepInEx config section "NodeViewer". docs/reference.md#3-node-editor
/// </summary>
internal sealed class NodeViewer : MonoBehaviour
{
    private readonly StringBuilder hudText = new();
    private readonly GUIContent hudContent = new();
    private float visUpdateTimer = 0f;
    private bool active;
    private bool previewEnabled;
    private bool inspectPreview;
    private CampaignPreview? preview;
    private Vector3 lastPlayerPos = Vector3.zero;
    private string shipSummary = "";
    private GUIStyle? hudStyle;

    internal bool InspectPreview
    {
        get => inspectPreview;
        set
        {
            inspectPreview = value;
            visUpdateTimer = 0f;
        }
    }

    private const float ConnectionWidth = 0.025f;
    private const float MaxDrawnEdgePlayerDist = 80f;
    private const float MaxDrawnNodePlayerDist = 80f;

    private readonly List<LineRenderer> nodeVisLines = [];
    private readonly List<LineRenderer> connVisLines = [];
    private static readonly Vector3[] CrossAxes = [Vector3.up, Vector3.right, Vector3.forward];
    private static readonly Dictionary<KeyCode, Key> ViewerKeys = [];
    private Material? lrMaterial = null;

    /// <summary>
    /// Toggle the overlay on/off.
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
        previewEnabled = true;
        visUpdateTimer = 0f;
    }

    private static bool KeyDown(ConfigEntry<KeyboardShortcut> entry)
    {
        InputKeyboard? keyboard = InputKeyboard.current;
        KeyCode configured = entry.Value.MainKey;
        if (keyboard == null || configured == KeyCode.None) return false;

        if (!ViewerKeys.TryGetValue(configured, out Key key))
        {
            string name = configured switch
            {
                >= KeyCode.Alpha0 and <= KeyCode.Alpha9 => $"Digit{configured - KeyCode.Alpha0}",
                >= KeyCode.Keypad0 and <= KeyCode.KeypadEquals => configured.ToString().Replace("Keypad", "Numpad"),
                KeyCode.Return => nameof(Key.Enter),
                KeyCode.LeftControl => nameof(Key.LeftCtrl),
                KeyCode.RightControl => nameof(Key.RightCtrl),
                KeyCode.LeftCommand => nameof(Key.LeftMeta),
                KeyCode.RightCommand => nameof(Key.RightMeta),
                KeyCode.LeftWindows => nameof(Key.LeftMeta),
                KeyCode.RightWindows => nameof(Key.RightMeta),
                KeyCode.Menu => nameof(Key.ContextMenu),
                KeyCode.Print => nameof(Key.PrintScreen),
                _ => configured.ToString(),
            };
            Enum.TryParse(name, out key);
            ViewerKeys.Add(configured, key);
        }

        return key > Key.None && (int)key <= keyboard.allKeys.Count && keyboard[key].wasPressedThisFrame;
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

        if (!consoleOpen && KeyDown(NpcCorePlugin.ConfigViewerToggleKey))
        {
            Active = !Active;
            NpcLog.Log.LogInfo("[editor] Overlay " + (Active ? "opened" : "closed"));
        }

        Player? player = Active && GameManager.Instance != null && !consoleOpen ? NpcPlayer.Pilot : null;
        if (player == null || player.Controller == null)
        {
            if (!Active) previewEnabled = false;
            preview = null;
            ClearVisualization();
            return;
        }

        lastPlayerPos = player.Controller.CachedTransform.position;

        if (KeyDown(NpcCorePlugin.ConfigViewerPreviewKey))
        {
            previewEnabled = !previewEnabled;
            if (!previewEnabled) preview = null;
            visUpdateTimer = 0f;
        }
        if (previewEnabled && KeyDown(NpcCorePlugin.ConfigViewerInspectKey))
        {
            inspectPreview = !inspectPreview;
            visUpdateTimer = 0f;
        }

        visUpdateTimer -= Time.unscaledDeltaTime;
        if (visUpdateTimer <= 0f)
        {
            visUpdateTimer = 0.2f;
            UpdateVisualization();
        }
    }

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

    private void DrawCross(ref int index, Vector3 point, float size, Color color)
    {
        foreach (Vector3 axis in CrossAxes)
            DrawLine(nodeVisLines, index++, 0.05f, color, point - axis * size, point + axis * size);
    }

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
            shipSummary = preview.Summary;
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
            NpcLog.Log.LogError($"[editor] Disabled navigation overlay: {error}");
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
        if (!Active) return;

        // Draw-only panel: docs/invariants.md#read-only-panels-build-on-repaint
        if (UnityEngine.Event.current.type != EventType.Repaint) return;

        hudText.Clear();
        if (shipSummary.Length > 0) hudText.Append(shipSummary).Append("\n\n");
        hudText.Append(KeyName(NpcCorePlugin.ConfigViewerToggleKey)).Append(": Toggle overlay")
            .Append('\n').Append(KeyName(NpcCorePlugin.ConfigViewerPreviewKey)).Append(": Generated navigation ")
            .Append(previewEnabled ? "[ON]" : "[OFF]");
        if (previewEnabled)
        {
            hudText.Append('\n').Append(KeyName(NpcCorePlugin.ConfigViewerInspectKey)).Append(": Inspect rejected/unreachable ")
                .Append(inspectPreview ? "[ON]" : "[OFF]");
        }

        float boxW = Mathf.Min(490f, Screen.width - 20f);
        const float y = 10f;
        float x = Screen.width - boxW - 10f;
        hudStyle ??= new GUIStyle(GUI.skin.label) { wordWrap = true };
        hudContent.text = hudText.ToString();
        float textHeight = hudStyle.CalcHeight(hudContent, boxW - 20f);
        GUI.Box(new Rect(x, y, boxW, textHeight + 30f), "Navigation Overlay");
        GUI.Label(new Rect(x + 10f, y + 22f, boxW - 20f, textHeight), hudContent, hudStyle);
    }
}
