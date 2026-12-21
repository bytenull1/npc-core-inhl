using System;
using System.Collections.Generic;
using BepInEx.Bootstrap;
using NPC.Core.World;
using UnityEngine;
using static NPC.Core.Navigation.StairLayout;

namespace NPC.Core.Navigation;

public static partial class NavGraph
{
    internal static SpaceStation? PreviewStation()
    {
        GameManager game = GameManager.Instance;
        if (!_loaded || game == null || game.PlayerShip == null) return null;
        RefreshSpaceObjects();
        SpaceStation? selected = null;
        foreach (SpaceObject item in SpaceObjects)
        {
            if (item == null || item is not SpaceStation station || station.Docker == null ||
                station.Docker.DockedShip != game.PlayerShip) continue;
            if (selected != null) return null;
            selected = station;
        }
        return selected;
    }

    internal static bool HasPlayerGraph(string owner) => ForkedOwners.Contains(owner);

    // Read the same graph the editor just drew. Keep the last NPC's diagnostics intact.
    internal static string Baseline(Vector3 start, Vector3 goal)
    {
        if (_inFindPath || !_loaded || _edgesDirty) return "graph busy";
        bool blocked = LastPathBlockedByDoor;
        try
        {
            _inFindPath = true;
            Vector3 marker = goal + Vector3.up;
            if (FindPathCore(start, marker, null, null, false, preview: true) is not { } path) return "none";
            if (path.IsPartial) return "partial";
            return path[path.Count - 1] == marker ? "exact plan" : "snapped";
        }
        finally
        {
            _inFindPath = false;
            LastPathBlockedByDoor = blocked;
        }
    }
}

/// <summary>Reusable editor buffers. Scene references last only for one synchronous comparison.</summary>
internal sealed partial class CampaignPreview
{
    private delegate bool Visit(SpaceStation station, Action<Guid, string, Transform?, Gate?> read);
    private static Visit? _visit;
    private readonly List<Flight> flights = [];
    private readonly Dictionary<Transform, Guid> stairs = [];
    private readonly Dictionary<Gate, Transform> doors = [];
    private readonly HashSet<Gate> gates = [];
    private readonly HashSet<Transform> floors = [];
    private readonly Collider[] overlaps = new Collider[32];
    private readonly RaycastHit[] support = new RaycastHit[16];
    private string? problem;

    internal List<Point> Points { get; } = [];
    internal string Summary { get; private set; } = "";

    internal bool Compare()
    {
        Points.Clear();
        Surfaces.Clear();
        Links.Clear();
        Summary = "";
        problem = null;
        try
        {
            return ReadPlacement();
        }
        finally
        {
            ClearReferences();
        }
    }

    private void ClearReferences()
    {
        Array.Clear(overlaps, 0, overlaps.Length);
        Array.Clear(support, 0, support.Length);
        flights.Clear();
        stairs.Clear();
        floors.Clear();
        slopes.Clear();
        tiles.Clear();
        frames.Clear();
        gates.Clear();
        doors.Clear();
    }

    private bool ReadPlacement()
    {
        SpaceStation? station = NavGraph.PreviewStation();
        if (station == null) return Reject("Dock at one campaign station");
        if (!Chainloader.PluginInfos.TryGetValue("com.bytenull1.mapbuilder", out var plugin) ||
            plugin.Instance == null) return Reject("Map Builder unavailable");

        _visit ??= plugin.Instance.GetType().Assembly.GetType("MapBuilder.Api.MapBuilderApi")?
            .GetMethod("TryVisitCampaignModulesV1")?.CreateDelegate(typeof(Visit)) as Visit;
        if (_visit == null) return Reject("Requires Map Builder API 1.1");
        if (!_visit(station, Read)) return Reject("No current Map Builder placement");
        CharacterController? body = NpcPlayer.Controller;
        if (body == null) return Reject("No walker");
        gates.UnionWith(NavProbe.Gates);
        gates.UnionWith(doors.Keys);
        Network(station, body);
        if (flights.Count == 0 && problem == null)
        {
            Summary += "\nNo stairs in this placement";
            return Surfaces.Count > 0;
        }
        problem ??= Build(flights, Points);
        if (problem != null) return Reject(problem);

        Vector3 bottom = Points[0].Feet, top = Points[^1].Feet;
        Summary += $"\nIndoor plans up/down, Core {NavGraph.Baseline(bottom, top)} / {NavGraph.Baseline(top, bottom)}";
        string? failure = Validate(Points, Check);
        if (failure != null) return Reject(failure);
        Summary += "\nPreview exact / exact (violet), travel untested";
        return true;
    }

    private bool Reject(string reason)
    {
        if (Summary.Length > 0) Summary += "\n";
        Summary += (Summary.Length == 0 ? "Preview unavailable: " : "Stairs skipped: ") + reason;
        return false;
    }

    private void Read(Guid id, string asset, Transform? module, Gate? door)
    {
        if (door != null && module != null)
        {
            doors.Add(door, module);
            frames.Add((id, module));
        }
        Kind kind = Classify(asset);
        if (IsSurface(asset))
        {
            if (module == null || !module.gameObject.activeInHierarchy) return;
            floors.Add(module);
            Transform normalized = module.Find("Normalized");
            if (normalized != null) floors.Add(normalized);
            tiles.Add((id, module));
            if (asset.Contains("slope", StringComparison.OrdinalIgnoreCase))
            {
                slopes.Add(module);
                if (normalized != null) slopes.Add(normalized);
            }
            return;
        }
        if (kind == Kind.Other) return;
        if (kind != Kind.Stairs ||
            module == null || !module.gameObject.activeInHierarchy ||
            (module.lossyScale - Vector3.one).magnitude > 0.001f ||
            (module.up - Vector3.up).magnitude > 0.001f || !stairs.TryAdd(module, id))
        {
            problem = "Unsupported, missing or duplicate stair module";
            return;
        }
        flights.Add(new(id, module.position, module.forward));
    }

    private string? Check(Point a, Point b)
    {
        CharacterController? body = NpcPlayer.Controller;
        if (body == null) return "No walker";
        Vector3 from = a.Feet, to = b.Feet;
        Gate? crossing = null;
        foreach (Gate gate in gates)
        {
            if (gate == null) continue;
            bool linked = doors.TryGetValue(gate, out Transform frame);
            Vector3 normal = linked ? frame.forward : gate.transform.forward;
            bool plane = NavProbe.CrossesPassagePlane(gate, from, to, normal);
            if (!plane && !NavProbe.SegmentCrossesGate(gate, from + Vector3.up * 0.5f,
                to + Vector3.up * 0.5f, body.radius)) continue;
            if (gate.Data == null || !gate.gameObject.activeInHierarchy || gate.Locked) return "Locked or unavailable gate";
            if (!linked || !plane || crossing != null || !Accessible(gate)) return "Unverified or inaccessible doorway";
            Vector3 start = frame.InverseTransformPoint(from), end = frame.InverseTransformPoint(to);
            if (!AcrossDoor(start, end, body.radius)) return "Wrong gate side or deck";
            crossing = gate;
        }

        bool rise = a.Module == b.Module && a.Socket is Role.Foot or Role.Head && b.Socket is Role.Foot or Role.Head;
        // An odd subdivision avoids sampling the shared face of adjacent tiles.
        int steps = Mathf.CeilToInt(Vector3.Distance(from, to) / 0.08f) | 1;
        for (int i = 0; i <= steps; i++)
        {
            Vector3 p = Vector3.Lerp(from, to, (float)i / steps);
            Guid ramp = Guid.Empty;
            if (rise)
            {
                // BlockStairs has a quarter-metre lip, a 45 degree face and a flat cap.
                float run = (from.y < to.y ? i : steps - i) * (2 * Tile / steps) - Tile * 0.5f;
                p.y = Mathf.Min(from.y, to.y) + (run < 0 ? 0 : Mathf.Min(Tile, run + 0.25f));
                if (run >= 0 && run <= Tile) ramp = a.Module;
            }
            string? reason = Sample(p, ramp, rise ? a.Module : Guid.Empty, body, crossing);
            if (reason != null) return $"{reason} at {p:F2}";
        }
        return null;
    }

    private string? Sample(Vector3 p, Guid ramp, Guid flight, CharacterController body, Gate? crossing)
    {
        int mask = NavProbe.ProbeLayers;
        int hits = Physics.RaycastNonAlloc(p + Vector3.up * 0.4f, Vector3.down, support, 0.47f, mask,
            QueryTriggerInteraction.Ignore);
        if (hits == support.Length) return "Ambiguous floor";
        int matches = 0;
        for (int i = 0; i < hits; i++)
        {
            RaycastHit hit = support[i];
            Transform t = hit.collider.transform;
            if (Mathf.Abs(hit.point.y - p.y) > 0.035f) continue;
            if (ramp == Guid.Empty ? floors.Contains(t) && hit.normal.y > 0.99f :
                stairs.TryGetValue(t, out Guid id) && id == ramp && hit.normal.y > 0.69f) matches++;
        }
        if (matches != 1) return matches == 0 ? "Missing landing or discontinuous stair" : "Ambiguous support";

        Vector3 low = p + Vector3.up * (body.radius + body.skinWidth);
        Vector3 high = p + Vector3.up * (body.height - body.radius + body.skinWidth);
        int count = Physics.OverlapCapsuleNonAlloc(low, high, body.radius, overlaps, mask, QueryTriggerInteraction.Ignore);
        if (count == overlaps.Length) return "Ambiguous clearance";
        for (int i = 0; i < count; i++)
        {
            Collider obstacle = overlaps[i];
            if (flight != Guid.Empty && stairs.TryGetValue(obstacle.transform, out Guid id) && id == flight) continue;
            // Only the linked movable leaf can open. The surrounding frame must still clear the capsule.
            if (crossing != null && !crossing.FullyOpened &&
                obstacle.transform.IsChildOf(crossing.transform)) continue;
            return "Body blocked by " + obstacle.name;
        }
        return null;
    }
}
