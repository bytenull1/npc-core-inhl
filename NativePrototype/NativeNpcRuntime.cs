using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NPC.Core.NativePrototype;

/// <summary>One campaign-local movement service for mods that depend on native NPC.Core.</summary>
public sealed class NativeNpcRuntime
{
    private readonly GameManager game;
    internal CampaignNavigation Navigation { get; }
    private readonly Dictionary<CharacterController, GroundFollower> walkers = [];
    private Gate[] gates = [];
    private float scanAt;

    private float roomsAt;

    internal NativeNpcRuntime(GameManager game, Action<Exception> logError)
    {
        this.game = game;
        Navigation = new CampaignNavigation(game, logError);
        Navigation.Refresh(this);
    }

    public static NativeNpcRuntime? Current { get; internal set; }
    public int WalkerCount => walkers.Count;

    public uint? StationIdFor(Transform actor) => Navigation.StationIdFor(actor);

    public Transform? StationAnchor(uint id) => Navigation.StationAnchor(id);

    public GroundFollower Register(CharacterController body, Action<string> log, float speed = 1.8f) =>
        Register(body, log, speed, false);

    public GroundFollower Register(CharacterController body, Action<string> log, float speed, bool allowsOutside)
    {
        if (Current != this || game == null || body == null || !(body.gameObject.scene == game.gameObject.scene))
            throw new InvalidOperationException("The NPC body must belong to the active campaign.");
        if (walkers.ContainsKey(body)) throw new InvalidOperationException("The NPC body is already registered.");
        var walker = new GroundFollower(body, log, this, speed, allowsOutside);
        walkers.Add(body, walker);
        return walker;
    }

    public void Unregister(CharacterController body)
    {
        if (!ReferenceEquals(body, null)) walkers.Remove(body);
    }

    internal bool Owns(CharacterController body) => Current == this && walkers.ContainsKey(body);

    internal void Tick()
    {
        if (game == null) return;
        Navigation.Refresh(this);
        foreach (GroundFollower walker in walkers.Values) walker.UpdateLocation();
        if (Time.unscaledTime < roomsAt) return;
        roomsAt = Time.unscaledTime + 0.25f;
        Navigation.UpdateRooms(walkers.Values);
        Navigation.ReleaseRooms(walkers.Values);
    }

    internal void Cycle(Airlock airlock, bool outside)
    {
        foreach (GroundFollower walker in walkers.Values) walker.Cycled(airlock, outside);
    }

    internal Gate[] ActiveGates()
    {
        if (Time.time >= scanAt)
        {
            scanAt = Time.time + 1f;
            gates = Object.FindObjectsByType<Gate>();
        }
        return gates;
    }

    internal void Clear()
    {
        Navigation.Clear();
        walkers.Clear();
        gates = [];
    }
}
