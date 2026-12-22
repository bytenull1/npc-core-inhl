using NPC.Core.Agents;
using UnityEngine;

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

/// <summary>Thin editor facade over the shared cached <see cref="StationAutoNav"/> snapshot.</summary>
internal sealed class CampaignPreview
{
    internal StationAutoNav.Snapshot? Snapshot { get; private set; }
    internal StationAutoNav.Snapshot? ShipSnapshot { get; private set; }
    internal string Summary { get; private set; } = "";

    internal bool Compare(NpcAgent? acting = null)
    {
        SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        ShipSnapshot = ship != null ? StationAutoNav.EnsureFreshShip(ship, forceRebuild: false) : null;
        if (ShipSnapshot != null && ShipSnapshot.Available && acting != null)
        {
            StationAutoNav.RefreshDynamicDoors(ShipSnapshot, acting, force: false);
        }

        SpaceStation? station = NavGraph.PreviewStation();
        if (station != null)
        {
            Snapshot = StationAutoNav.EnsureFresh(station, forceRebuild: false, forPreview: true);
        }
        else
        {
            Snapshot = ShipSnapshot;
        }
        if (Snapshot != null && Snapshot.Available && acting != null)
        {
            StationAutoNav.RefreshDynamicDoors(Snapshot, acting, force: false);
        }
        Summary = Snapshot != null
            ? StationAutoNav.FormatSummary(Snapshot, acting)
            : "Station nav unavailable: No station docked";
        if (station != null && NavGraph.HasPlayerGraph(station.gameObject.name))
        {
            Summary += "\nPlayer fork preserved intact";
        }
        return Snapshot != null && Snapshot.Available;
    }
}
