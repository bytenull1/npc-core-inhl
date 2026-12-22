using NPC.Core.Agents;

namespace NPC.Core.Navigation;

public static partial class NavGraph
{
    internal static SpaceStation? PreviewStation()
    {
        GameManager game = GameManager.Instance;
        if (game == null || game.PlayerShip == null) return null;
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
        return Snapshot != null && Snapshot.Available;
    }
}
