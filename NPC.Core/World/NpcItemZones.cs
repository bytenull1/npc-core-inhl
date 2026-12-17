using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace NPC.Core.World
{
    /// <summary>
    /// The game's item zones (ItemDetector: triggers such as the refill slot) forget an item only
    /// on OnTriggerExit, which Unity never sends for a collider switched off inside. Such an item stays
    /// listed, and the zone later acts on it wherever it is. docs/invariants.md#an-item-zone-lists-only-items-in-it
    /// </summary>
    public static class NpcItemZones
    {
        private static readonly ConditionalWeakTable<Grabbable, Func<Grabbable, bool>> DisposalGuards = new();
        internal static bool DisposalHookInstalled { private get; set; }

        /// <summary>Checks a held item again when a disposal slot is about to consume it.</summary>
        public static bool TryGuardDisposal(Grabbable item, Func<Grabbable, bool> permitted)
        {
            if (!DisposalHookInstalled || item == null) return false;

            DisposalGuards.Remove(item);
            DisposalGuards.Add(item, permitted);
            return true;
        }

        internal static void ClearDisposalGuard(Grabbable item) => DisposalGuards.Remove(item);

        internal static bool AllowDisposal(Collider other)
        {
            if (other == null || !other.TryGetComponent(out Grabbable item) ||
                !DisposalGuards.TryGetValue(item, out Func<Grabbable, bool>? permitted)) return true;

            return permitted(item);
        }

        /// <summary>
        /// Takes `item` off every zone's list, as its exit would have: call it before switching the
        /// item's colliders or object off. Returns how many zones listed it.
        /// </summary>
        public static int Leave(Grabbable item)
        {
            if (item == null) return 0;

            int left = 0;
            foreach (ItemDetector zone in UnityEngine.Object.FindObjectsByType<ItemDetector>(FindObjectsInactive.Include))
            {
                if (zone == null || !zone.Items.Contains(item)) continue;

                zone.ClearItem(item);
                left++;
            }
            if (left > 0 && NpcLog.Level >= 1)
            {
                NpcLog.Log.LogInfo($"[ai] '{item.gameObject.name}' left {left} item zone(s) it lay in");
            }
            return left;
        }
    }
}
