using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using HarmonyLib;
using NPC.Core.Agents;
using NPC.Core.Interaction;
using NPC.Core.Navigation;
using NPC.Core.Saves;
using NPC.Core.World;
using Space;
using Space.Data;
using UnityEngine;
// ReSharper disable InconsistentNaming - this breaks Harmony patches.

namespace NPC.Core;

using NavGraph = global::NPC.Core.Navigation.NavGraph;

/// <summary>
/// Every Harmony patch NPC.Core applies, one nested class per feature, so a game update that breaks
/// one target disables only that feature (NpcCorePlugin.ApplyPatches). Each game method is patched
/// here once for every NPC mod: docs/invariants.md#one-patch-per-game-hook
/// </summary>
/// <remarks>
/// A patch method holds a guard and calls into NPC.Core, never a game member: a game update that removes
/// one then fails inside the guard. docs/invariants.md#mod-code-never-throws-into-the-game
/// </remarks>
internal static class Patches
{
    private static void Failed(Exception ex, [CallerMemberName] string patch = "") =>
        FailureLog.Report(patch, $"Patch {patch}", ex);

    [HarmonyPatch, Description("the shared tick: nav-graph autosave, registry upkeep, body collision pairs, the airlocks, the trail outside, NpcEvents.Tick")]
    internal static class Tick
    {
        /// <summary>
        /// Runs exactly while a game scene is loaded.
        /// </summary>
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.FixedUpdate))]
        [HarmonyPostfix]
        public static void GameManager_FixedUpdate_Postfix()
        {
            try
            {
                Upkeep();
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void Upkeep()
        {
            NpcRegistry.PruneDestroyed();
            ShipRebuild.CheckLayout();
            NavGraph.TickSave();
            CoreSidecar.Tick();
            if (NpcMonster.PlayerIgnored) NpcMonster.Apply();
            NpcLifecare.Tick();
            NpcRegistry.KeepBodiesApart();
            NpcAirlocks.Tick();
            NpcTrail.Tick();
            NpcTalkWindow.Ensure();
            NpcCorePlugin.EnsureNodeEditor();
            NpcCorePlugin.CheckForMergedCopies();
            NpcEvents.RaiseTick();
        }
    }

    [HarmonyPatch, Description("scene reset, NpcEvents.SaveLoaded and NpcEvents.GameStarting")]
    internal static class GameStart
    {
        /// <summary>
        /// Before GameManager.Start puts the player in a cryo pod and advances worldTime, which is
        /// the game's own new-game test.
        /// </summary>
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.Start))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void GameManager_Start_Prefix(bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                StartScene();
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        [HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.LoadGame))]
        [HarmonyPrefix]
        public static void SceneLoader_LoadGame_Prefix()
        {
            try
            {
                StationAutoNav.Invalidate("Loading save");
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        [HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.LoadScene))]
        [HarmonyPrefix]
        public static void SceneLoader_LoadScene_Prefix()
        {
            try
            {
                StationAutoNav.Invalidate("Loading scene");
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void StartScene()
        {
            SaveData? save = SceneLoader.Instance != null ? SceneLoader.Instance.SaveData : null;
            NavProbe.InvalidateGates();
            NpcMonster.ResetOverrides();
            ResetScene();
            if (save != null && !string.IsNullOrEmpty(save.fileName))
            {
                NpcLog.Core.LogInfo($"[save] Starting scene for save '{save.fileName}'");
                NpcEvents.RaiseSaveLoaded(save.fileName);
            }
            NpcEvents.RaiseGameStarting(save is { worldTime: 0 });
        }
    }

    /// <summary>
    /// A new scene: every shared scene cache refills on first use.
    /// </summary>
    private static void ResetScene()
    {
        ShipRebuild.Reset();
        NpcDoors.ResetScene();
        NpcAirlocks.ResetScene();
        NpcTrail.ResetScene();
        NpcMonster.ResetScene();
        NpcRegistry.ResetScene();
        StationAutoNav.ResetScene();
        NpcEvents.RaiseWorldReset();
    }

    [HarmonyPatch, Description("console commands of every NPC mod")]
    internal static class ConsoleCommands
    {
        [HarmonyPatch(typeof(ConsoleMenu), nameof(ConsoleMenu.Init))]
        [HarmonyPostfix]
        public static void ConsoleMenu_Init_Postfix(ConsoleMenu __instance)
        {
            try
            {
                Attach(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void Attach(ConsoleMenu console)
        {
            if (console != null) NpcConsole.Attach(console);
        }
    }

    [HarmonyPatch, Description("door closes by NPCs: the player's room and blocked-close retries")]
    internal static class Doors
    {
        [ThreadStatic]
        private static Player? _keepRoomFor;

        [ThreadStatic]
        private static bool _optimizingDoorRooms;

        [HarmonyPatch(typeof(EntryDetector), nameof(EntryDetector.ClaimContents))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void EntryDetector_ClaimContents_Prefix(EntryDetector __instance, bool __runOriginal,
            out Player? __state)
        {
            __state = _keepRoomFor;
            if (!__runOriginal) return;

            try
            {
                if (ClosedAwayFromPlayer(__instance, out _, out Player? player) ||
                    PlayerBetweenDoorRooms(__instance, player))
                {
                    _keepRoomFor = player;
                }
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        [HarmonyPatch(typeof(EntryDetector), nameof(EntryDetector.ClaimContents))]
        [HarmonyFinalizer]
        public static void EntryDetector_ClaimContents_Finalizer(Player? __state) => _keepRoomFor = __state;

        [HarmonyPatch(typeof(Player), nameof(Player.SetCurrentRoom))]
        [HarmonyPrefix]
        public static bool Player_SetCurrentRoom_Prefix(Player __instance) => !ReferenceEquals(__instance, _keepRoomFor);

        [HarmonyPatch(typeof(EntryDetector), nameof(EntryDetector.Optimize))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static bool EntryDetector_Optimize_Prefix(EntryDetector __instance, bool __runOriginal, out bool __state)
        {
            __state = _optimizingDoorRooms;
            if (!__runOriginal) return true;

            _optimizingDoorRooms = true;
            try
            {
                // The closer releases both sides after the game's item and furniture claims.
                return !ClosedAwayFromPlayer(__instance, out _, out _);
            }
            catch (Exception ex)
            {
                Failed(ex);
                return true;
            }
        }

        [HarmonyPatch(typeof(EntryDetector), nameof(EntryDetector.Optimize))]
        [HarmonyFinalizer]
        public static void EntryDetector_Optimize_Finalizer(bool __state) => _optimizingDoorRooms = __state;

        internal static bool OptimizingDoorRooms => _optimizingDoorRooms;

        private static bool PlayerBetweenDoorRooms(EntryDetector detector, Player? player)
        {
            if (player == null) return false;

            NpcDoors.RoomsOf(detector, out Room? inner, out Room? outer);
            if (inner == null || outer == null || (player.CurrentRoom != inner && player.CurrentRoom != outer))
                return false;

            Vector3 position = player.transform.position;
            return inner.Contains(position) && outer.Contains(position);
        }

        [HarmonyPatch(typeof(EntryDetector), nameof(EntryDetector.ClaimContents))]
        [HarmonyPostfix]
        public static void EntryDetector_ClaimContents_Postfix(EntryDetector __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                DoorChecked(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void DoorChecked(EntryDetector detector)
        {
            if (!ClosedAwayFromPlayer(detector, out INpc? closer, out _) || closer is not INpcDoorUser user) return;

            using NpcRegistry.ActingScope scope = NpcRegistry.Acting(closer);
            user.OnDoorClosedAway(detector);
        }

        private static bool ClosedAwayFromPlayer(EntryDetector detector, out INpc? closer, out Player? player)
        {
            player = NpcPlayer.Pilot;
            closer = null;
            Gate? gate = detector.door;
            return gate != null && NpcDoors.WasClosedByNpc(gate, out closer) &&
                (player == null || player.Controller == null || !NpcDoors.PlayerAtDoorway(player, gate));
        }

        /// <summary>
        /// A gate's AntiCrasher just undid a close, and nothing in the game will ever retry it. The NPC
        /// standing in it owns the fix: docs/doors.md#4-closes-an-npc-blocked
        /// </summary>
        [HarmonyPatch(typeof(Gate), nameof(Gate.FailClose))]
        [HarmonyPostfix]
        public static void Gate_FailClose_Postfix(Gate __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                CloseFailed(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void CloseFailed(Gate gate)
        {
            // Each ignores a gate it is not standing in, so only the one in the way takes the close over.
            foreach (INpc npc in NpcRegistry.Snapshot())
            {
                if (npc is not INpcDoorUser user || NpcRegistry.IsGone(npc)) continue;

                using NpcRegistry.ActingScope _ = NpcRegistry.Acting(npc);
                user.OnCloseFailed(gate);
            }
        }
    }

    [HarmonyPatch, Description("rooms the mods keep loaded")]
    internal static class KeptRooms
    {
        /// <summary>
        /// No one switches off a room a keeper holds, the game's own doorway, dock and airlock unloads
        /// included. docs/invariants.md#a-kept-room-stays-loaded
        /// </summary>
        [HarmonyPatch(typeof(Room), nameof(Room.SetContentEnabled))]
        [HarmonyPrefix]
        public static bool Room_SetContentEnabled_Prefix(Room __instance, bool state, bool __runOriginal)
        {
            if (!__runOriginal) return true;

            try
            {
                return NpcRooms.AllowSwitch(__instance, state, Doors.OptimizingDoorRooms);
            }
            catch (Exception ex)
            {
                Failed(ex);
                return true;
            }
        }

        [HarmonyPatch(typeof(Room), nameof(Room.SetContentEnabled))]
        [HarmonyPostfix]
        public static void Room_SetContentEnabled_Postfix(Room __instance, bool state, bool __runOriginal)
        {
            if (!__runOriginal || !state) return;

            try
            {
                StationAutoNav.NotifyRoomLoaded(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }
    }

    [HarmonyPatch, Description("every NPC mod's save sidecars")]
    internal static class Saves
    {
        // The writer passes the save here only after writing its JSON. A preview refresh passes null.
        [HarmonyPatch(typeof(SaveParser), nameof(SaveParser.SyncSavePreviews), typeof(SaveData))]
        [HarmonyPrefix]
        public static void SaveParser_SyncSavePreviews_Prefix(SaveData? writtenSave)
        {
            try
            {
                WriteSidecars(writtenSave);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void WriteSidecars(SaveData? save)
        {
            if (save != null) NpcSaves.WriteAll(save.fileName);
        }

        /// <summary>
        /// The only single-save delete path, and it runs after the player confirms - the call site is
        /// inside ConfirmationPopUp's callback, so patching SaveMenu instead would delete on cancel too.
        /// </summary>
        [HarmonyPatch(typeof(SaveParser), nameof(SaveParser.DeleteSaveFile))]
        [HarmonyPostfix]
        public static void SaveParser_DeleteSaveFile_Postfix(string fileName, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                NpcSaves.DeleteAll(fileName);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        /// <summary>
        /// The bulk wipe. Scene-wired with no C# caller, like Gate.InvokeOpen.
        /// </summary>
        [HarmonyPatch(typeof(SaveParser), nameof(SaveParser.ClearSaveFiles))]
        [HarmonyPostfix]
        public static void SaveParser_ClearSaveFiles_Postfix(bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                NpcSaves.PruneOrphans();
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        /// <summary>
        /// Prune orphaned sidecars when the preview list is refreshed, including after a save write.
        /// </summary>
        [HarmonyPatch(typeof(SaveParser), nameof(SaveParser.SyncSavePreviews), typeof(SaveData))]
        [HarmonyPostfix]
        public static void SaveParser_SyncSavePreviews_Postfix()
        {
            try
            {
                NpcSaves.PruneOrphans();
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }
    }

    [HarmonyPatch, Description("commit-time safety checks for NPC item disposal")]
    internal static class Disposal
    {
        [HarmonyPatch(typeof(ItemDestroyer), nameof(ItemDestroyer.OnTriggerEnter))]
        [HarmonyPrefix]
        public static bool ItemDestroyer_OnTriggerEnter_Prefix(Collider other, bool __runOriginal)
        {
            if (!__runOriginal) return true;

            try
            {
                return NpcItemZones.AllowDisposal(other);
            }
            catch (Exception ex)
            {
                FailureLog.Report(nameof(ItemDestroyer_OnTriggerEnter_Prefix), "Disposal guard (item destruction vetoed)", ex);
                return false;
            }
        }
    }

    [HarmonyPatch, Description("Breathless AI and NPC catches")]
    internal static class MonsterController
    {
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.Update))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.FixedUpdate))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.DetectObject))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.OnTriggerEnter))]
        [HarmonyPrefix]
        public static bool RunController(BreathlessController __instance)
        {
            if (NpcMonster.MonsterDisabled) return false;

            try
            {
                var npc = NpcMonster.Catching as NpcAgent;
                if (npc == null || !npc.IsBeingCaught || !npc.isActiveAndEnabled) return true;
                return GameManager.Instance == null || __instance.Owner != GameManager.Instance.Breathless;
            }
            catch (Exception ex)
            {
                Failed(ex);
                return true;
            }
        }
    }

    [HarmonyPatch, Description("the Breathless player-targeting override")]
    internal static class MonsterDebug
    {
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.PlayerEntered))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.TryAttack))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.TryHug))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.ReactToHeldItem))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.TryGift))]
        [HarmonyPatch(typeof(BreathlessAggressor), nameof(BreathlessAggressor.FixedUpdate))]
        [HarmonyPrefix]
        public static bool TargetPlayer() => !NpcMonster.PlayerIgnored;

        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.TryPossess))]
        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.PlayerTooClose))]
        [HarmonyPrefix]
        public static bool SensePlayer(ref bool __result)
        {
            if (!NpcMonster.PlayerIgnored) return true;

            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(BreathlessHead), nameof(BreathlessHead.CanSee))]
        [HarmonyPrefix]
        public static bool SeePlayer(ref bool __result, ref Vector3 target)
        {
            if (!NpcMonster.PlayerIgnored) return true;

            __result = false;
            target = Vector3.zero;
            return false;
        }

        [HarmonyPatch(typeof(BreathlessController), nameof(BreathlessController.FinishAttack))]
        [HarmonyPrefix]
        public static bool FinishAttack(Player player, Player ___heldPlayer, ref bool ___angerCooldown)
        {
            // The vanilla timer still fires after PrepareForCommand releases the player.
            if (player != null && player == ___heldPlayer && !NpcMonster.PlayerIgnored) return true;

            ___angerCooldown = false;
            return false;
        }

        [HarmonyPatch(typeof(BreathlessAggressor), nameof(BreathlessAggressor.DetectItem))]
        [HarmonyPrefix]
        public static bool DetectScriptedTarget(GameObject detectedObject)
        {
            if (NpcMonster.MonsterDisabled) return false;
            if (!NpcMonster.NoTarget) return true;

            try
            {
                return detectedObject == null || detectedObject.GetComponent<Player>() == null;
            }
            catch (Exception ex)
            {
                Failed(ex);
                return true;
            }
        }
    }

    [HarmonyPatch, Description("the lifecare terminal counting NPCs")]
    internal static class Lifecare
    {
        [HarmonyPatch(typeof(LifecareDisplay), nameof(LifecareDisplay.UpdatePlayerIcon))]
        [HarmonyPrefix]
        public static void LifecareDisplay_UpdatePlayerIcon_Prefix(ref bool enabled, bool __runOriginal)
        {
            if (!__runOriginal) return;

            bool asked = enabled;
            try
            {
                NpcLifecare.FixPlayerIcon(ref enabled);
            }
            catch (Exception ex)
            {
                enabled = asked;
                Failed(ex);
            }
        }

        [HarmonyPatch(typeof(LifecareDisplay), nameof(LifecareDisplay.UpdateLifeformsCount))]
        [HarmonyPostfix]
        public static void LifecareDisplay_UpdateLifeformsCount_Postfix(LifecareDisplay __instance)
        {
            try
            {
                NpcLifecare.RecountLifeforms(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }
    }

    [HarmonyPatch, Description("a hiding spot an NPC is inside")]
    internal static class Hiding
    {
        /// <summary>
        /// An NPC is not a Player, so the game would happily mount you into the closet it is already in.
        /// </summary>
        [HarmonyPatch(typeof(HidingSpot), nameof(HidingSpot.Interact))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static bool HidingSpot_Interact_Prefix(HidingSpot __instance, bool __runOriginal)
        {
            if (!__runOriginal) return true;

            try
            {
                return MayMount(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
                return true;
            }
        }

        private static bool MayMount(HidingSpot spot)
        {
            if (!NpcHiding.OccupiedByNpc(spot)) return true;

            if (MessagePopUp.Instance != null) MessagePopUp.Instance.Show("Occupied");

            return false;
        }
    }

    [HarmonyPatch, Description("NPCs undocking with the ship")]
    internal static class Docking
    {
        /// <summary>
        /// The agents in the undocking collar, judged before the station's content (and every
        /// collider in it) is switched off. Null when nothing was docked: Undock is then a no-op, and
        /// moving an NPC for it would be a teleport out of nowhere.
        /// </summary>
        [HarmonyPatch(typeof(Docker), nameof(Docker.Undock))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void Docker_Undock_Prefix(Docker __instance, bool __runOriginal, out List<NpcAgent>? __state)
        {
            __state = null;
            if (!__runOriginal) return;

            try
            {
                __state = InCollar(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static List<NpcAgent>? InCollar(Docker docker)
        {
            if (docker == null || !docker.IsDocked) return null;

            List<NpcAgent> collar = [];
            foreach (INpc npc in NpcRegistry.All)
            {
                if (NpcRegistry.IsGone(npc) || npc is not NpcAgent agent) continue;

                if (!agent.gameObject.activeInHierarchy) continue;

                try
                {
                    using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
                    agent.OnDockPassageClosing(docker);
                }
                catch (Exception ex)
                {
                    Failed(ex);
                }

                if (NavProbe.TryFloorCollider(agent.transform.position, out Collider? floor) && floor != null &&
                    floor.GetComponentInParent<Docker>() == docker)
                {
                    collar.Add(agent);
                }
            }
            return collar;
        }

        /// <summary>
        /// An agent with no floor of its own, in the collar, or floating outside, goes aboard as the
        /// game's own NPC does (Docker.Undock); one elsewhere on the station is parked with it.
        /// docs/invariants.md#an-npc-rides-its-own-floor
        /// </summary>
        [HarmonyPatch(typeof(Docker), nameof(Docker.Undock))]
        [HarmonyPostfix]
        public static void Docker_Undock_Postfix(Docker __instance, SpaceShip ship, List<NpcAgent>? __state, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                StationAutoNav.NotifyUndocked(__instance);
                Undocked(ship, __state);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void Undocked(SpaceShip ship, List<NpcAgent>? collar)
        {
            if (collar == null || ship == null || ship.Airlock == null) return;

            foreach (INpc npc in NpcRegistry.Snapshot())
            {
                if (NpcRegistry.IsGone(npc) || npc is not NpcAgent agent || agent.IsDead) continue;

                if (!collar.Contains(agent))
                {
                    if (!agent.gameObject.activeInHierarchy) continue;

                    NpcVessels.FloorOwner(agent.transform.position, out string? owner, out _);
                    // docs/invariants.md#an-npc-rides-its-own-floor
                    if (owner != null && !agent.Floating) continue;
                }
                using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
                agent.PullAboard(ship.Airlock.transform.position, "Undocked with nothing underfoot");
            }
        }
    }

    [HarmonyPatch, Description("NPC routes and floors during ship editor changes")]
    internal static class ShipRebuild
    {
        private static int _layout;

        internal static void Reset() => _layout = 0;

        internal static void CheckLayout()
        {
            int layout = NavGraph.ShipLayoutSignature();
            int previous = _layout;
            _layout = layout;
            if (previous == 0 || layout == 0 || previous == layout) return;

            foreach (INpc npc in NpcRegistry.Snapshot())
            {
                if (NpcRegistry.IsGone(npc) || npc is not NpcAgent agent || agent.IsDead ||
                    !agent.isActiveAndEnabled || !agent.IsAboardPlayerShip()) continue;

                using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
                agent.OnShipLayoutChanged(true);
            }
        }

        [HarmonyPatch(typeof(ShipEditor), nameof(ShipEditor.DestroyRoomSafely))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void ShipEditor_DestroyRoomSafely_Prefix(CustomRoom room, bool __runOriginal,
            out List<NpcAgent>? __state)
        {
            __state = null;
            if (!__runOriginal) return;

            try
            {
                __state = OnRoomFloor(room);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static List<NpcAgent>? OnRoomFloor(CustomRoom room)
        {
            SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
            if (ship == null || room == null || room.transform.parent != ship.RoomsParent || !room.Enabled) return null;

            List<NpcAgent>? aboard = null;
            foreach (INpc npc in NpcRegistry.All)
            {
                if (NpcRegistry.IsGone(npc) || npc is not NpcAgent agent || agent.IsDead || !agent.isActiveAndEnabled) continue;

                if (NavProbe.TryFloorCollider(agent.transform.position, out Collider? floor) &&
                    floor != null && floor.GetComponentInParent<CustomRoom>() == room)
                {
                    (aboard ??= []).Add(agent);
                }
            }
            return aboard;
        }

        [HarmonyPatch(typeof(ShipEditor), nameof(ShipEditor.DestroyRoomSafely))]
        [HarmonyPostfix]
        public static void ShipEditor_DestroyRoomSafely_Postfix(CustomRoom room, List<NpcAgent>? __state,
            bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                MoveOffSoldFloor(room, __state);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void MoveOffSoldFloor(CustomRoom room, List<NpcAgent>? aboard)
        {
            if (aboard == null || room == null || room.Enabled) return;

            SpaceShip? ship = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
            if (ship == null || ship.Airlock == null) return;

            foreach (NpcAgent agent in aboard)
            {
                if (agent == null || agent.IsDead) continue;

                using NpcRegistry.ActingScope scope = NpcRegistry.Acting(agent);
                agent.OnShipLayoutChanged(false);
                agent.PullAboard(NpcDoors.ChamberCenter(ship.Airlock), $"Ship editor removed '{room.name}' under {agent.Name}");
            }
        }
    }

    [HarmonyPatch, Description("parking NPCs with an unloaded ship")]
    internal static class ShipContent
    {
        /// <summary>
        /// An undocked ship unloading (a spacewalk) parks every agent aboard until it loads again.
        /// Prefix: before the rooms fire OnContentStateChanged. docs/invariants.md#an-unloaded-ship-parks-the-npc
        /// </summary>
        [HarmonyPatch(typeof(SpaceShip), nameof(SpaceShip.SetContentEnabled))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        public static void SpaceShip_SetContentEnabled_Prefix(SpaceShip __instance, bool value, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                ParkOrWake(__instance, value);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void ParkOrWake(SpaceShip ship, bool value)
        {
            GameManager gm = GameManager.Instance;
            if (gm == null || ship != gm.PlayerShip) return;

            // Docked, the Autopilot trigger unloads nothing, so agents aboard stay awake.
            if (!value && !string.IsNullOrEmpty(ship.Autopilot.DockedStation))
            {
                if (NpcLog.Level >= 1) NpcLog.Log.LogInfo("[ai] Player ship unloaded while docked - agents aboard stay awake");
                return;
            }

            foreach (INpc npc in NpcRegistry.Snapshot())
            {
                if (NpcRegistry.IsGone(npc) || npc is not NpcAgent agent) continue;

                using NpcRegistry.ActingScope _ = NpcRegistry.Acting(agent);
                if (value) agent.UnparkFromShip();
                else agent.ParkWithShip();
            }
        }
    }

    [HarmonyPatch, Description("automatic station navigation invalidation when furniture or crates move")]
    internal static class StationObstacles
    {
        [HarmonyPatch(typeof(Furniture), nameof(Furniture.Move))]
        [HarmonyPostfix]
        public static void Furniture_Move_Postfix(Furniture __instance, Vector3 position, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                NotifyFurniture(__instance, position);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        [HarmonyPatch(typeof(Furniture), nameof(Furniture.Destroy))]
        [HarmonyPostfix]
        public static void Furniture_Destroy_Postfix(Furniture __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                NotifyFurniture(__instance, null);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        [HarmonyPatch(typeof(Grabbable), nameof(Grabbable.Grab))]
        [HarmonyPatch(typeof(Grabbable), nameof(Grabbable.Release))]
        [HarmonyPatch(typeof(Grabbable), nameof(Grabbable.Carry))]
        [HarmonyPatch(typeof(Grabbable), nameof(Grabbable.Uncarry))]
        [HarmonyPatch(typeof(Grabbable), nameof(Grabbable.Destroy))]
        [HarmonyPostfix]
        public static void Grabbable_Changed_Postfix(Grabbable __instance, bool __runOriginal)
        {
            if (!__runOriginal) return;

            try
            {
                NotifyGrabbable(__instance);
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }

        private static void NotifyFurniture(Furniture furniture, Vector3? destination)
        {
            if (furniture == null) return;
            StationAutoNav.NotifyObstacleChanged(furniture.transform.position, furniture.gameObject);
            if (destination.HasValue) StationAutoNav.NotifyObstacleChanged(destination.Value, furniture.gameObject);
        }

        private static void NotifyGrabbable(Grabbable item)
        {
            if (item == null) return;
            StationAutoNav.NotifyObstacleChanged(item.transform.position, item.gameObject);
        }
    }
}
