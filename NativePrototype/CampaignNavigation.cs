using System;
using System.Collections.Generic;
using NPC.Core.Agents;
using Space;
using UnityEngine;
using UnityEngine.Events;
using Object = UnityEngine.Object;

namespace NPC.Core.NativePrototype;

/// <summary>Live room and doorway topology shared by all walkers in a campaign.</summary>
internal sealed class CampaignNavigation(GameManager game, Action<Exception> logError)
{
    private readonly List<EntryDetector> entrances = [];
    private readonly List<Docker> docks = [];
    private readonly List<SpaceObject> vessels = [];
    private readonly List<Room> rooms = [];
    private readonly List<(Room A, Room B, Gate Gate)> portals = [];
    private readonly Dictionary<Gate, Airlock> airlockGates = [];
    private readonly Dictionary<Airlock, (UnityAction Enter, UnityAction Exit)> cycles = [];
    private readonly Dictionary<Room, Gate> loadedRooms = [];
    private readonly Dictionary<Room, Gate> roomSearch = [];
    private readonly Queue<Room> frontier = new();
    private float scanAt;

    internal void Refresh(NativeNpcRuntime runtime)
    {
        if (Time.unscaledTime < scanAt) return;
        scanAt = Time.unscaledTime + 1f;
        Collect(entrances);
        Collect(docks);
        Collect(vessels);
        Collect(rooms);
        airlockGates.Clear();
        foreach (Airlock airlock in Object.FindObjectsByType<Airlock>(FindObjectsInactive.Include))
        {
            if (airlock == null || !(airlock.gameObject.scene == game.gameObject.scene)) continue;
            AddAirlockGate(airlock.InnerDoor, airlock);
            AddAirlockGate(airlock.OuterDoor, airlock);
            AddAirlockGate(airlock.hatch, airlock);
            if (cycles.ContainsKey(airlock)) continue;
            UnityAction enter = () => Cycle(runtime, airlock, false);
            UnityAction exit = () => Cycle(runtime, airlock, true);
            airlock.OnEnter.AddListener(enter);
            airlock.OnExit.AddListener(exit);
            cycles.Add(airlock, (enter, exit));
        }
        RefreshPortals();
    }

    private void RefreshPortals()
    {
        portals.Clear();
        foreach (EntryDetector entry in entrances)
        {
            if (entry != null && entry.gameObject.activeInHierarchy)
                AddPortal(entry.innerRoom, entry.outerRoom, entry.Door);
        }

        SpaceShip ship = game.PlayerShip;
        if (ship == null) return;
        foreach (Gate gate in ship.RoomsParent.GetComponentsInChildren<Gate>())
        {
            if (gate == null || airlockGates.ContainsKey(gate)) continue;
            Vector3 center = gate.transform.position + Vector3.up * 0.5f;
            Vector3 normal = Vector3.ProjectOnPlane(gate.transform.forward, Vector3.up).normalized;
            if (normal.sqrMagnitude < 0.5f) continue;
            Room? a = RoomAt(center + normal * 0.65f);
            Room? b = RoomAt(center - normal * 0.65f);
            if (a is CustomRoom && b is CustomRoom) AddPortal(a, b, gate);
        }
    }

    private void AddPortal(Room? a, Room? b, Gate gate)
    {
        if (a != null && b != null && a != b && gate != null) portals.Add((a, b, gate));
    }

    private void AddAirlockGate(Gate gate, Airlock airlock)
    {
        if (gate != null) airlockGates[gate] = airlock;
    }

    private void Collect<T>(List<T> items) where T : Component
    {
        items.Clear();
        foreach (T item in Object.FindObjectsByType<T>(FindObjectsInactive.Include))
        {
            if (item != null && item.gameObject.scene == game.gameObject.scene) items.Add(item);
        }
    }

    private void Cycle(NativeNpcRuntime runtime, Airlock airlock, bool outside)
    {
        try { runtime.Cycle(airlock, outside); }
        catch (Exception error) { logError(error); }
    }

    internal static bool InChamber(Airlock airlock, Vector3 point) =>
        airlock.objectDetector != null && airlock.objectDetector.Contains(point);

    internal Transform AnchorFor(Collider floor)
    {
        Transform surface = floor.transform;
        SpaceShip ship = game.PlayerShip;
        if (ship != null && surface.IsChildOf(ship.transform)) return ship.transform;
        foreach (SpaceObject vessel in vessels)
        {
            if (vessel == null || vessel.ContentParent == null) continue;
            Transform interior = vessel.ContentParent.transform;
            if (surface.IsChildOf(interior)) return interior;
            if (surface.IsChildOf(vessel.transform)) return vessel.transform;
        }
        return game.WorldAnchor;
    }

    internal uint? StationIdFor(Transform actor)
    {
        foreach (SpaceObject vessel in vessels)
        {
            if (vessel is SpaceStation station && station != null && station.ContentParent != null &&
                actor.IsChildOf(station.ContentParent.transform)) return station.ID;
        }
        return null;
    }

    internal Transform? StationAnchor(uint id)
    {
        GameObject found = game.FindObjectByID(id);
        if (found == null || !found.TryGetComponent(out SpaceStation station) || station.ContentParent == null)
            return null;
        return station.ContentParent.transform;
    }

    internal Room? RoomAt(Vector3 point)
    {
        foreach (Room room in rooms)
        {
            if (room != null && room.gameObject.activeInHierarchy && room.Contains(point)) return room;
        }
        if (GroundFollower.TryFloor(point, out _, out Collider? floor) && floor != null)
            return floor.GetComponentInParent<Room>();
        return null;
    }

    internal Gate? NextDoor(Room? source, Room? destination)
    {
        if (source == null || destination == null || source == destination) return null;
        roomSearch.Clear();
        frontier.Clear();
        frontier.Enqueue(destination);
        while (frontier.Count > 0)
        {
            Room room = frontier.Dequeue();
            foreach ((Room a, Room b, Gate gate) in portals)
            {
                if (gate == null || !gate.gameObject.activeInHierarchy || !CanUse(gate)) continue;
                Room? neighbor = a == room ? b : b == room ? a : null;
                if (neighbor == null || neighbor == destination || roomSearch.ContainsKey(neighbor)) continue;
                if (neighbor == source) return gate;
                roomSearch.Add(neighbor, gate);
                frontier.Enqueue(neighbor);
            }
        }
        return null;
    }

    internal bool TryDockPassage(Transform from, Transform to, out Gate[] passage)
    {
        passage = [];
        SpaceShip ship = game.PlayerShip;
        if (ship == null || from == to || (from != ship.transform && to != ship.transform)) return false;
        Transform stationAnchor = from == ship.transform ? to : from;
        foreach (Docker dock in docks)
        {
            if (dock == null || dock.DockedShip != ship || dock.Owner == null ||
                dock.Owner.ContentParent == null || dock.Owner.ContentParent.transform != stationAnchor) continue;
            if (!DockOpen(dock)) return true;
            Airlock airlock = ship.Airlock;
            passage = from == ship.transform
                ? [airlock.InnerDoor, airlock.OuterDoor, dock.Door]
                : [dock.Door, airlock.OuterDoor, airlock.InnerDoor];
            return true;
        }
        return false;
    }

    private bool DockOpen(Docker dock)
    {
        Airlock airlock = dock.DockedShip.Airlock;
        return airlock != null && airlock.InnerDoor != null && airlock.InnerDoor.FullyOpened &&
            airlock.OuterDoor != null && airlock.OuterDoor.FullyOpened && dock.Door != null && dock.Door.FullyOpened;
    }

    internal bool CanUse(Gate gate) => gate != null && (airlockGates.ContainsKey(gate) || IsDockGate(gate)
        ? gate.FullyOpened
        : !EntryDetector.RequiresSuit(gate) && (gate.FullyOpened || (gate.Enabled && gate.Powered && !gate.Locked)));

    internal bool CanOpen(Gate gate) => !airlockGates.ContainsKey(gate) && !IsDockGate(gate) && CanUse(gate);

    internal bool IsOverheadHatch(Gate gate) =>
        airlockGates.TryGetValue(gate, out Airlock airlock) && gate == airlock.hatch;

    private bool IsDockGate(Gate gate)
    {
        foreach (Docker dock in docks)
        {
            if (dock != null && dock.Door == gate) return true;
        }
        return false;
    }

    internal string BlockReason(Gate gate) => airlockGates.TryGetValue(gate, out Airlock airlock)
        ? $"controlled by airlock {airlock.name}"
        : IsDockGate(gate) ? "controlled by docking"
        : $"enabled={gate.Enabled}, powered={gate.Powered}, locked={gate.Locked}, suit={EntryDetector.RequiresSuit(gate)}";

    internal bool AllowsSegment(Vector3 from, Vector3 to, bool outsideAllowed)
    {
        foreach (var (_, _, gate) in portals)
        {
            if (gate != null && gate.gameObject.activeInHierarchy &&
                (!gate.FullyOpened || EntryDetector.RequiresSuit(gate)) && CrossesDoor(from, to, gate))
                return false;
        }
        foreach (KeyValuePair<Gate, Airlock> pair in airlockGates)
        {
            Gate gate = pair.Key;
            Airlock airlock = pair.Value;
            // Stock ceiling hatches have a horizontal forward axis, like the doors below them.
            if (gate == null || airlock == null || gate == airlock.hatch || !airlock.gameObject.activeInHierarchy ||
                (gate.FullyOpened && (gate == airlock.InnerDoor || (outsideAllowed && gate == airlock.OuterDoor) ||
                    (gate == airlock.OuterDoor && DockedAirlock(airlock))))) continue;
            if (CrossesDoor(from, to, gate)) return false;
        }
        foreach (Docker dock in docks)
        {
            if (dock != null && dock.DockedShip != null && dock.Door != null &&
                !DockOpen(dock) && CrossesDoor(from, to, dock.Door)) return false;
        }
        return true;
    }

    private static bool CrossesDoor(Vector3 from, Vector3 to, Gate gate)
    {
        // A horizontal hatch has no doorway plane in the walking surface.
        Vector3 normal = Vector3.ProjectOnPlane(gate.transform.forward, Vector3.up);
        return normal.sqrMagnitude > 0.01f &&
            DoorCloseState.SegmentCrossesOpening(from, to, gate.transform.position, normal.normalized);
    }

    private bool DockedAirlock(Airlock airlock)
    {
        foreach (Docker dock in docks)
        {
            if (dock != null && dock.DockedShip != null && dock.DockedShip.Airlock == airlock && DockOpen(dock))
                return true;
        }
        return false;
    }

    internal void OpenRooms(Gate gate)
    {
        foreach (EntryDetector entry in entrances)
        {
            if (entry == null || entry.Door != gate) continue;
            Load(entry.innerRoom, gate);
            Load(entry.outerRoom, gate);
        }
    }

    private void Load(Room room, Gate gate)
    {
        if (room == null || !room.gameObject.activeInHierarchy || room.ContentEnabled) return;
        loadedRooms[room] = gate;
        room.SetContentEnabled(true);
    }

    internal void UpdateRooms(IEnumerable<GroundFollower> walkers)
    {
        foreach (GroundFollower walker in walkers)
        {
            Room? room = walker.OccupiedRoom;
            if (room != null && !room.ContentEnabled && room.gameObject.activeInHierarchy)
                room.SetContentEnabled(true);
        }
    }

    internal void ReleaseRooms(IEnumerable<GroundFollower> walkers)
    {
        // Stock EntryDetector also loads in response to OnOpened. Only undo loads initiated here.
        foreach (Room room in new List<Room>(loadedRooms.Keys))
        {
            Gate gate = loadedRooms[room];
            if (room == null)
            {
                // A destroyed Unity object still has its managed dictionary key.
                loadedRooms.Remove(room!);
                continue;
            }
            if (!IsClosed(gate) || RoomStillNeeded(room, walkers)) continue;
            loadedRooms.Remove(room);
            if (room.gameObject.activeInHierarchy) room.SetContentEnabled(false);
        }
    }

    private bool RoomStillNeeded(Room room, IEnumerable<GroundFollower> walkers)
    {
        Player pilot = Players.Local;
        if (pilot != null && (pilot.CurrentRoom == room || room.Contains(pilot.transform.position))) return true;
        foreach (GroundFollower walker in walkers)
        {
            if (walker.OccupiedRoom == room) return true;
        }
        foreach (EntryDetector entry in entrances)
        {
            if (entry == null || (entry.innerRoom != room && entry.outerRoom != room)) continue;
            Gate gate = entry.Door;
            if (gate != null && gate.gameObject.activeInHierarchy && (!entry.optimize || !IsClosed(gate))) return true;
        }
        return false;
    }

    private static bool IsClosed(Gate gate) => gate == null || (!gate.Opened && gate.currentCoroutine == null);

    internal void Clear()
    {
        foreach (KeyValuePair<Airlock, (UnityAction Enter, UnityAction Exit)> pair in cycles)
        {
            if (pair.Key == null) continue;
            pair.Key.OnEnter.RemoveListener(pair.Value.Enter);
            pair.Key.OnExit.RemoveListener(pair.Value.Exit);
        }
        cycles.Clear();
    }
}
