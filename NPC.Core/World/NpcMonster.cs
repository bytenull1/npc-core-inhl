using System;

namespace NPC.Core.World;

/// <summary>
/// The Breathless as NPCs meet it: who it is grabbing, and the debug overrides of its AI and of every
/// NPC's (`ai_disable`, `ai_notarget`). The overrides gate game callbacks without changing save data.
/// docs/invariants.md#mod-state-never-enters-the-vanilla-save
/// </summary>
public static class NpcMonster
{
    private static INpc? _catching;

    /// <summary>
    /// `ai_disable npc`: every NPC mod switches its AI off while this is set.
    /// </summary>
    public static bool NpcsDisabled { get; internal set; }

    /// <summary>
    /// `ai_disable monster`: the Breathless neither roams nor hunts, and no NPC is caught.
    /// </summary>
    public static bool MonsterDisabled { get; internal set; }

    /// <summary>
    /// `ai_notarget`: the monster may not target the player.
    /// </summary>
    public static bool NoTarget { get; internal set; }

    internal static bool Any => NpcsDisabled || MonsterDisabled || NoTarget;

    /// <summary>
    /// The monster may not target the player. NPCs have their own catch checks, governed by
    /// <see cref="MonsterDisabled"/>.
    /// </summary>
    public static bool PlayerIgnored => MonsterDisabled || NoTarget;

    // ------------------------------------------------------------------
    // One catch at a time: docs/invariants.md#one-catch-at-a-time
    // ------------------------------------------------------------------

    /// <summary>
    /// The NPC the Breathless is grabbing, or null. Its animator follows one target at a time.
    /// </summary>
    public static INpc? Catching => NpcRegistry.IsGone(_catching) ? null : _catching;

    /// <summary>
    /// The monster is grabbing another NPC, still loaded: `me` must not start a catch now. A parked
    /// NPC's catch stopped with it.
    /// </summary>
    public static bool CatchingAnother(INpc me)
    {
        INpc? other = Catching;
        return other != null && other != me && other.IsActive;
    }

    /// <summary>
    /// `npc` is being grabbed. Pair it with <see cref="EndCatch"/> when the catch ends, the NPC dies or
    /// it is destroyed.
    /// </summary>
    public static void BeginCatch(INpc npc) => _catching = npc;

    public static void EndCatch(INpc npc)
    {
        if (_catching == npc) _catching = null;
    }

    internal static void ResetScene() => _catching = null;

    // ------------------------------------------------------------------
    // Debug overrides: docs/reference.md#2-console-commands
    // ------------------------------------------------------------------

    /// <summary>
    /// Release an ongoing player reaction when a debug override takes effect.
    /// </summary>
    internal static void Apply()
    {
        if (!PlayerIgnored) return;

        try
        {
            Breathless? breathless = GameManager.Instance != null ? GameManager.Instance.Breathless : null;
            if (breathless == null || !breathless.isActiveAndEnabled) return;

            BreathlessController controller = breathless.Controller;
            if (controller == null || !controller.isActiveAndEnabled) return;

            BreathlessState state = controller.State;
            if (state is BreathlessState.Pause or BreathlessState.Retreat or BreathlessState.Follow or
                BreathlessState.Stare or BreathlessState.Flee or BreathlessState.Attack or BreathlessState.Hug)
            {
                controller.PrepareForCommand();
                if (state == BreathlessState.Attack && breathless.ScreenAnimator != null)
                {
                    breathless.ScreenAnimator.gameObject.SetActive(false);
                }
            }
        }
        catch (Exception ex)
        {
            FailureLog.Report(nameof(Apply), "Breathless debug override", ex);
        }
    }

    internal static void ResetOverrides()
    {
        if (!Any) return;

        NpcLog.Core.LogInfo("[debug] AI overrides cleared by save load (were: " + Describe() + ")");
        NpcsDisabled = false;
        MonsterDisabled = false;
        NoTarget = false;
    }

    internal static string Describe()
    {
        return "NPC AI " + (NpcsDisabled ? "OFF" : "on") +
               ", monster AI " + (MonsterDisabled ? "OFF" : "on") +
               ", notarget " + (NoTarget ? "ON (player only - NPCs are still hunted)" : "off");
    }
}
