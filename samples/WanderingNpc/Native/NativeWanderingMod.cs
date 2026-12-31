using System;
using System.Collections.Generic;
using NPC.Core.NativePrototype;
using Space;
using UnityEngine;
using Object = UnityEngine.Object;

namespace WanderingNpc;

public sealed class NativeWanderingMod : GameMod
{
    private const int Limit = 8;
    private const string Model = "Models/RainPlushie/RainPlushie";
    private readonly List<Walker> walkers = [];
    private bool waiting;
    private GameManager? game;

    private sealed class Walker(NativeNpcRuntime runtime, CharacterController body, GroundFollower movement)
    {
        internal CharacterController Body { get; } = body;
        internal GroundFollower Movement { get; } = movement;
        internal void Remove()
        {
            runtime.Unregister(Body);
            if (Body == null) return;
            Body.gameObject.SetActive(false);
            Object.Destroy(Body.gameObject);
        }
    }

    public override void OnLoad()
    {
        Context.RegisterCommand("wanderer_spawn", "wanderer_spawn [count]", "Spawn up to eight wanderers.", Spawn);
        Context.RegisterCommand("wanderer_clear", "wanderer_clear", "Remove all wanderers.", _ => Clear());
        Context.RegisterCommand("wanderer_wait", "wanderer_wait", "Tell the wanderers to wait.", _ => SetWaiting(true));
        Context.RegisterCommand("wanderer_walk", "wanderer_walk", "Tell the wanderers to walk.", _ => SetWaiting(false));
    }

    public override void OnGameLoaded(GameManager loaded) => game = loaded;

    public override void OnUpdate()
    {
        if (waiting) return;
        for (int i = walkers.Count - 1; i >= 0; i--)
        {
            Walker walker = walkers[i];
            try
            {
                if (walker.Body == null)
                {
                    walker.Remove();
                    walkers.RemoveAt(i);
                    continue;
                }
                walker.Movement.Wander(Time.deltaTime);
            }
            catch (Exception error)
            {
                walker.Remove();
                walkers.RemoveAt(i);
                Context.LogError(error);
            }
        }
    }

    public override void OnGameUnloaded()
    {
        Clear();
        game = null;
        waiting = false;
    }

    public override void OnUnload() => OnGameUnloaded();

    private string Spawn(string[] args)
    {
        var runtime = NativeNpcRuntime.Current;
        Player? pilot = Players.Local;
        if (game == null || runtime == null || pilot == null) return "Load a game first.";
        int requested = args.Length > 0 && int.TryParse(args[0], out int count) ? Mathf.Clamp(count, 1, Limit) : 1;
        int spawned = 0;
        Transform view = pilot.transform;
        Vector3 ahead = Vector3.ProjectOnPlane(view.forward, Vector3.up).normalized;
        for (int i = 0; i < requested && walkers.Count < Limit; i++)
        {
            Vector3 point = view.position + ahead * (1.2f + i * 0.65f);
            if (!GroundFollower.TryFloor(point, out Vector3 floor)) break;
            CharacterController? body = null;
            try
            {
                body = NativeWalkerBody.Create(game, "WanderingNpc Wanderer", floor + Vector3.up * 0.055f,
                    Quaternion.LookRotation(-ahead), false, out _);
                Vector3 feet = body.center - Vector3.up * (body.height * 0.5f);
                body.transform.position -= feet;
                GameObject root = body.gameObject;
                AddModel(root.transform, feet);
                walkers.Add(new Walker(runtime, body, runtime.Register(body, Context.Log, 2.5f, allowsOutside: true)));
                root.SetActive(true);
                spawned++;
            }
            catch (Exception error)
            {
                if (body != null)
                {
                    runtime.Unregister(body);
                    Object.Destroy(body.gameObject);
                }
                Context.LogError(error);
                break;
            }
        }
        return spawned > 0 ? $"Spawned {spawned} wanderer(s)." : "No space for another wanderer.";
    }

    private static void AddModel(Transform root, Vector3 feet)
    {
        GameObject prefab = Resources.Load<GameObject>(Model);
        if (prefab == null) throw new InvalidOperationException($"The stock plush at {Model} is unavailable.");
        GameObject model = Object.Instantiate(prefab, root, false);
        foreach (Collider collider in model.GetComponentsInChildren<Collider>(true))
            Object.DestroyImmediate(collider);
        MeshFilter mesh = model.GetComponentInChildren<MeshFilter>();
        if (mesh == null || mesh.sharedMesh == null) throw new InvalidOperationException("The plush has no mesh.");
        Bounds bounds = mesh.sharedMesh.bounds;
        float scale = Mathf.Min(1.1f / bounds.size.y, 0.8f / Mathf.Max(bounds.size.x, bounds.size.z));
        Quaternion rotation = Quaternion.Euler(0, 180f, 0);
        model.layer = 0;
        model.transform.localRotation = rotation;
        model.transform.localScale = Vector3.one * scale;
        model.transform.localPosition = feet - rotation * (new Vector3(bounds.center.x, bounds.min.y, bounds.center.z) * scale);
    }

    private string SetWaiting(bool value)
    {
        waiting = value;
        if (waiting)
        {
            foreach (Walker walker in walkers) walker.Movement.ClearRoute();
        }
        return waiting ? "Wanderers are waiting." : "Wanderers are walking.";
    }

    private string Clear()
    {
        foreach (Walker walker in walkers) walker.Remove();
        walkers.Clear();
        return "Wanderers cleared.";
    }
}
