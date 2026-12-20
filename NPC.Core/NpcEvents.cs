using System;

namespace NPC.Core;

/// <summary>
/// The game's moments every NPC mod needs, raised by NPC.Core's own patches so no mod patches these
/// methods itself. A handler that throws is logged and skipped; the others still run.
/// docs/invariants.md#one-patch-per-game-hook
/// </summary>
public static class NpcEvents
{
    private static readonly object TickLock = new();
    private static Action? _tick;
    private static volatile Delegate[] _tickHandlers = [];

    /// <summary>
    /// Every GameManager.FixedUpdate, after NPC.Core's own upkeep: exactly while a game scene is loaded.
    /// </summary>
    public static event Action? Tick
    {
        add
        {
            lock (TickLock)
            {
                _tick += value;
                _tickHandlers = _tick?.GetInvocationList() ?? [];
            }
        }
        remove
        {
            lock (TickLock)
            {
                _tick -= value;
                _tickHandlers = _tick?.GetInvocationList() ?? [];
            }
        }
    }

    /// <summary>
    /// GameManager.Start, before the game wakes the player: true on a new game (worldTime 0), which is
    /// the game's own test. docs/game-model.md#a-new-game
    /// </summary>
    public static event Action<bool>? GameStarting;

    /// <summary>
    /// The accepted save's name, raised at GameManager.Start before GameStarting.
    /// </summary>
    public static event Action<string>? SaveLoaded;

    /// <summary>
    /// A new scene is coming: drop every scene cache. Raised before GameStarting and SaveLoaded.
    /// </summary>
    public static event Action? WorldReset;

    // The snapshot keeps order and lets a subscriber change the next tick without disturbing this one.
    internal static void RaiseTick() => Raise<Action>(_tickHandlers, nameof(Tick), static handler => handler());

    internal static void RaiseGameStarting(bool newGame) =>
        Raise(GameStarting, nameof(GameStarting), handler => handler(newGame));

    internal static void RaiseSaveLoaded(string saveName) =>
        Raise(SaveLoaded, nameof(SaveLoaded), handler => handler(saveName));

    internal static void RaiseWorldReset() => Raise(WorldReset, nameof(WorldReset), static handler => handler());

    /// <summary>
    /// Each handler on its own: one mod's exception must not starve the next mod's handler.
    /// docs/invariants.md#mod-code-never-throws-into-the-game
    /// </summary>
    private static void Raise<THandler>(THandler? multicast, string name, Action<THandler> invoke)
        where THandler : Delegate
    {
        if (multicast == null) return;
        Raise(multicast.GetInvocationList(), name, invoke);
    }

    private static void Raise<THandler>(Delegate[] handlers, string name, Action<THandler> invoke)
        where THandler : Delegate
    {
        foreach (Delegate handler in handlers)
        {
            try
            {
                invoke((THandler)handler);
            }
            catch (Exception ex)
            {
                FailureLog.Report(handler, $"{name} handler {handler.Method.DeclaringType?.FullName}.{handler.Method.Name}", ex);
            }
        }
    }
}
