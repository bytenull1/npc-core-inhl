using NPC.Core.Navigation;
using NPC.Core.World;
using UnityEngine;

namespace NPC.Core.Agents;

/// <summary>
/// Door interaction: open gates in the path, wait for them, close behind; room loading around doors. What
/// an NPC may open and what routing avoids is the shared door knowledge of NpcDoors: docs/doors.md
/// </summary>
public sealed partial class NpcAgent
{
    private float waitingGateSince = 0f;
    private float lastDoorRayTime = 0f;
    // Sample the hit and gate state now. The stall line formats it only when written.
    private readonly record struct DoorRay(string? HitName, float Distance, string? GateName, bool Open, bool Locked);
    private DoorRay? lastDoorRay;
    private float closedToPlayerLogAt = 0f;
    /// <summary>
    /// Fallback radius around a gate's transform searched for bodies before issuing
    /// a close, used only when the gate's own AntiCrasher volumes are unreachable.
    /// </summary>
    private const float DoorwayClearRadius = 1.2f;
    /// <summary>
    /// How near the gate the NPC has to be to count as blocking it itself.
    /// </summary>
    private const float DoorwaySelfRadius = 1.4f;
    /// <summary>
    /// After this long unable to close, close anyway and let the AntiCrasher
    /// arbitrate. A wait with no end is indistinguishable from a forgotten door.
    /// </summary>
    private const float DoorDeferGiveUp = 20f;
    private float doorwayStepOutCooldown = 0f;
    private float doorwayBlockLogAt = 0f;

    /// <summary>
    /// How near the NPC must get to a pin panel before it may enter the code.
    /// </summary>
    private const float PinPanelReachDist = 1.6f;
    private float pinPanelTryAt = 0f;

    /// <summary>
    /// Simple door handling: open closed room gates in front of the NPC, wait for
    /// our door to finish opening, walk through everything already open.
    /// </summary>
    private Vector3 HandleDoors(Vector3 desired, ref bool wantMove)
    {
        // A swinging gate it opened: stand clear of the leaf until it has swung.
        if (Time.time < swingingGateUntil)
        {
            wantMove = false;
            return Vector3.zero;
        }

        if (waitingGate != null)
        {
            if (waitingGate.FullyOpened)
            {
                waitingGate = null;
            }
            else if (Time.time - waitingGateSince > 5f)
            {
                NpcLog.Log.LogWarning("[ai] Timed out waiting for a door, moving on");
                waitingGate = null;
            }
            else
            {
                wantMove = false;
                return Vector3.zero;
            }
        }

        if (settings.CanOpenDoors && wantMove && Time.time >= lastDoorRayTime + 0.2f)
        {
            lastDoorRayTime = Time.time;

            Vector3 dir = new(desired.x, 0f, desired.z);
            if (dir.sqrMagnitude > 0.0001f)
            {
                dir.Normalize();
                Vector3 origin = GroundPos(0.9f);
                lastDoorRay = default(DoorRay);
                if (Physics.Raycast(origin, dir, out RaycastHit hit, 1.2f, ProbeLayers, QueryTriggerInteraction.Ignore))
                {
                    Gate gate = hit.collider.GetComponentInParent<Gate>();
                    lastDoorRay = gate == null
                        ? new DoorRay(hit.collider.name, hit.distance, null, false, false)
                        : new DoorRay(hit.collider.name, hit.distance, gate.name, gate.Opened, gate.Locked);
                    if (gate == null && TryOpenSwingingGate(hit.collider))
                    {
                        wantMove = false;
                        return Vector3.zero;
                    }
                    // ReSharper disable once MergeIntoPattern
                    if (gate != null && gate.gameObject.activeInHierarchy && !gate.Locked && !gate.Opened)
                    {
                        // A gate the NPC may not open itself is left alone; the
                        // path search already routes around it.
                        if (!NpcDoors.MayOpen(gate))
                        {
                            LogClosedToPlayerRefusal(gate);
                            return desired;
                        }

                        // A password door the NPC does know the code for is opened
                        // through its own panel, not by Gate.Open.
                        if (TryUnlockPasswordGate(gate)) return desired;

                        LoadRoomsAroundGate(gate);
                        gate.Open();
                        waitingGate = gate;
                        waitingGateSince = Time.time;
                        ArmDoorClose(gate);
                        NpcLog.Log.LogInfo("[ai] Opening door " + DescribeDoor(gate));
                    }
                }
            }
        }

        return desired;
    }

    private string DescribeDoorRay()
    {
        if (lastDoorRay is not { } ray) return "not cast yet";
        if (ray.HitName == null) return "nothing within 1.2m";

        return $"'{ray.HitName}' at {ray.Distance:0.00}m, " + (ray.GateName == null ? "not a gate"
            : $"gate '{ray.GateName}' {(ray.Open ? "open" : "shut")}{(ray.Locked ? ", locked" : "")}");
    }

    private float swingingGateUntil = 0f;
    /// <summary>
    /// How long a swinging gate's leaf takes to open: Door.openSpeed is 1.2 per second on the fence gates.
    /// </summary>
    private const float SwingingGateOpenSeconds = 1f;

    /// <summary>
    /// A shut walk-through gate that swings on a hinge (a <c>Door</c>, not a <c>Gate</c>): opened
    /// as the player's Interact does it, and left open. True when one was opened now.
    /// docs/doors.md#swinging-gates
    /// </summary>
    private bool TryOpenSwingingGate(Collider hit)
    {
        Door? door = hit.GetComponentInParent<Door>();
        if (door == null || door.Opened || !NpcDoors.IsSwingingGate(door)) return false;

        door.Open();
        swingingGateUntil = Time.time + SwingingGateOpenSeconds;
        NpcLog.Log.LogInfo("[ai] Opening gate '" + door.gameObject.name + "'");
        return true;
    }

    private void LogClosedToPlayerRefusal(Gate gate)
    {
        if (Time.time < closedToPlayerLogAt) return;

        string? why = NpcDoors.WhyClosedToPlayer(gate);
        if (why == null) return;

        closedToPlayerLogAt = Time.time + 5f;
        NpcLog.Log.LogInfo("[ai] Not opening '" + gate.gameObject.name + "' - " + why);
    }

    /// <summary>
    /// Enters a code the player gave the NPCs on the gate's own panel. Returns
    /// true when this gate is a password door, so the caller stops handling it -
    /// including while the NPC is still walking to the panel.
    /// </summary>
    private bool TryUnlockPasswordGate(Gate gate)
    {
        DoorPinCode? panel = NpcDoors.PinPanelFor(gate);
        if (panel == null) return false;

        if (Time.time < pinPanelTryAt) return true;

        // Out of arm's reach: keep walking, the route already leads past the panel.
        if ((transform.position - panel.transform.position).sqrMagnitude > PinPanelReachDist * PinPanelReachDist)
        {
            return true;
        }

        pinPanelTryAt = Time.time + 2f;
        LoadRoomsAroundGate(gate);
        // The panel's own OnValidated wiring opens the gate, so the door goes
        // through the game's path and the close-behind bookkeeping still applies.
        // Never PinCode.Interact(null) - that is the monster's random-guess branch.
        panel.ForceValidate();
        ArmDoorClose(gate);
        NpcLog.Log.LogInfo("[ai] Entered the password for '" + gate.gameObject.name + "'");
        return true;
    }

    /// <summary>
    /// Takes on an open door someone else opened, as if the NPC had opened it from where it stands: it
    /// shuts it behind itself once it has walked through and is clear of the doorway. False for a shut,
    /// locked, airlock or password door, or with doors not its to open. docs/doors.md
    /// </summary>
    public bool CloseBehind(Gate gate)
    {
        if (IsDead || gate == null || !gate.Opened || gate.Locked || !settings.CanOpenDoors) return false;

        if (NpcDoors.IsAirlockGate(gate) || NpcDoors.IsPasswordGate(gate)) return false;

        // ArmDoorClose resets an existing entry from where the agent stands now.
        ArmDoorClose(gate);
        return true;
    }

    /// <summary>
    /// For a body taken out of the world (hidden, put elsewhere), which will never walk through its doors:
    /// every close it owes counts as crossed, and the open door it stands in is taken on, whoever opened
    /// it. They close as usual, Asleep too, its body never in the way. Returns how many it owes.
    /// docs/doors.md#7-closing-behind-itself
    /// </summary>
    public int LeaveDoors()
    {
        if (IsDead || !settings.CanOpenDoors) return 0;

        Gate? stoodIn = DoorStoodIn();
        if (stoodIn != null && !pendingDoorCloses.Exists(p => p.Gate == stoodIn)) ArmDoorClose(stoodIn);

        foreach (PendingDoorClose pending in pendingDoorCloses)
        {
            pending.Crossed = true;
            pending.Left = true;
            pending.CloseAt = Mathf.Min(pending.CloseAt, Time.time + 0.5f);
        }
        if (pendingDoorCloses.Count > 0) NpcLog.Log.LogInfo($"[ai] Leaving {pendingDoorCloses.Count} door(s) to close behind it");

        return pendingDoorCloses.Count;
    }

    /// <summary>
    /// An open room door within DoorwaySelfRadius, as CloseBehind would take on; null when none.
    /// </summary>
    private Gate? DoorStoodIn()
    {
        foreach (EntryDetector detector in NpcDoors.Detectors)
        {
            if (detector == null) continue;
            Gate? gate = NpcDoors.DoorOf(detector);
            if (gate == null || !gate.Opened || gate.Locked) continue;

            if ((transform.position - gate.transform.position).sqrMagnitude >= DoorwaySelfRadius * DoorwaySelfRadius) continue;

            if (!NpcDoors.IsAirlockGate(gate) && !NpcDoors.IsPasswordGate(gate)) return gate;
        }
        return null;
    }

    /// <summary>
    /// Registers a door the NPC just opened, resetting every tracking field when re-armed for a new
    /// pass. `alreadyCrossed` is for a door it blocked rather than opened. docs/doors.md
    /// </summary>
    private void ArmDoorClose(Gate gate, bool alreadyCrossed = false)
    {
        Vector3 gatePos = gate.transform.position;
        Vector3 normal = DoorCloseState.FlatNormal(gate.transform.forward, transform.position, gatePos);
        float sideSign = alreadyCrossed ? 0f : DoorCloseState.SideSign(transform.position, gatePos, normal);

        foreach (PendingDoorClose existing in pendingDoorCloses)
        {
            if (existing.Gate == gate)
            {
                existing.CloseAt = Time.time + 3f;
                existing.ArmedAt = Time.time;
                existing.Attempts = 0;
                existing.DeferredSince = 0f;
                existing.OpenedSideSign = sideSign;
                existing.Crossed = alreadyCrossed;
                existing.Left = false;
                return;
            }
        }
        pendingDoorCloses.Add(new PendingDoorClose
        {
            Gate = gate,
            CloseAt = Time.time + 3f,
            ArmedAt = Time.time,
            Attempts = 0,
            DeferredSince = 0f,
            OpenedSideSign = sideSign,
            Crossed = alreadyCrossed,
            Left = false
        });
    }

    /// <summary>
    /// A close undone by the gate's own AntiCrasher, from the Gate.FailClose patch.
    /// The game never retries, so a door the NPC blocked is the NPC's to
    /// finish. docs/doors.md#4-closes-an-npc-blocked
    /// </summary>
    private void NoteCloseFailed(Gate gate)
    {
        if (IsDead || gate == null || !settings.CanOpenDoors) return;
        // Somebody else was in the way; not ours to finish.
        if ((transform.position - gate.transform.position).sqrMagnitude >= DoorwaySelfRadius * DoorwaySelfRadius)
        {
            return;
        }
        // Airlocks cycle themselves and password doors are not ours to touch.
        if (NpcDoors.IsAirlockGate(gate) || NpcDoors.IsPasswordGate(gate)) return;

        foreach (PendingDoorClose existing in pendingDoorCloses)
        {
            if (existing.Gate != gate) continue;
            // Already owed, and deliberately not re-armed:
            // docs/invariants.md#fail-close-must-not-rearm
            existing.CloseAt = Mathf.Max(existing.CloseAt, Time.time + 1.5f);
            StepOutOfDoorway(gate);
            return;
        }

        ArmDoorClose(gate, alreadyCrossed: true);
        NpcLog.Log.LogInfo("[ai] Blocked " + DescribeDoor(gate) +
                           " from closing - taking the close over");
        StepOutOfDoorway(gate);
    }

    /// <summary>
    /// True when the agent's next few planned legs pass through this doorway opening.
    /// </summary>
    private bool PlanCrossesGate(Vector3 gatePos, Vector3 flatNormal)
    {
        if (flatNormal.sqrMagnitude <= 0.0001f || navPlan is not { } plan || navPathIndex >= plan.Count)
        {
            return false;
        }

        Vector3 from = transform.position;
        int limit = Mathf.Min(plan.Count, navPathIndex + 3);
        for (int i = navPathIndex; i < limit; i++)
        {
            Vector3 to = plan[i];
            if (DoorCloseState.SegmentCrossesOpening(from, to, gatePos, flatNormal)) return true;

            from = to;
        }
        return false;
    }

    /// <summary>
    /// Closes the doors the NPC opened once it has crossed or walked away and the doorway is clear.
    /// Retries matter because a close issued into a blocker is undone by the door
    /// itself. Doors the NPC did not open are not tracked - see docs/doors.md.
    /// </summary>
    private void UpdateDoorCloseBehind(bool onlyLeft = false)
    {
        if (IsDead || pendingDoorCloses.Count == 0) return;

        for (int i = pendingDoorCloses.Count - 1; i >= 0; i--)
        {
            PendingDoorClose pending = pendingDoorCloses[i];
            Gate gate = pending.Gate;

            // Destroyed with its room, already shut, or no longer ours to close.
            if (gate == null || !gate.Opened || !settings.CanOpenDoors || gate.Locked)
            {
                pendingDoorCloses.RemoveAt(i);
                continue;
            }

            if (Time.time - pending.ArmedAt > 90f)
            {
                NpcLog.Log.LogWarning("[ai] Dropping open door " + DescribeDoor(gate) +
                                      " after 90s (crossed=" + pending.Crossed +
                                      ", attempts=" + pending.Attempts + ")");
                pendingDoorCloses.RemoveAt(i);
                continue;
            }

            // Record crossing on every slow door tick, not only after CloseAt, so a quick dip
            // through a doorway and back within 3 s is still seen.
            Vector3 gatePos = gate.transform.position;
            Vector3 normal = DoorCloseState.FlatNormal(gate.transform.forward, transform.position, gatePos);
            if (!pending.Crossed &&
                DoorCloseState.HasCrossedPlane(transform.position, gatePos, normal, pending.OpenedSideSign))
            {
                pending.Crossed = true;
            }

            if (Time.time < pending.CloseAt || (onlyLeft && !pending.Left)) continue;

            // Hold open only while still trying to walk through this door; once the agent has
            // crossed, stopped, or turned away, close it as soon as the doorway is clear.
            // docs/invariants.md#close-only-what-you-walked-through
            if (DoorCloseState.ShouldHoldOpenForApproach(
                    pending.Crossed,
                    pending.Left,
                    waitingGate == gate,
                    transform.position,
                    gatePos,
                    normal,
                    hasMoveTarget,
                    currentMoveTarget,
                    PlanCrossesGate(gatePos, normal)))
            {
                pending.CloseAt = Time.time + 1f;
                continue;
            }

            // Closing into a blocker just feeds the AntiCrasher, which re-opens the
            // door and burns an attempt. docs/doors.md
            bool selfBlocking = !pending.Left && (transform.position - gatePos).sqrMagnitude <
                                DoorwaySelfRadius * DoorwaySelfRadius;
            Collider? blocker = selfBlocking ? null : DoorwayBlocker(gate);

            if (selfBlocking || blocker != null)
            {
                if (pending.DeferredSince <= 0f) pending.DeferredSince = Time.time;

                if (selfBlocking)
                {
                    // Waiting alone is not enough: while the player stays close the
                    // NPC has no reason to move, so it can loiter in the doorway
                    // indefinitely. Push it clear instead.
                    StepOutOfDoorway(gate);
                }
                else
                {
                    // Not self-blocking, so the check above found a blocker.
                    LogDoorwayBlocked(gate, blocker!);
                }

                // docs/invariants.md#no-permanent-deferral, except when the NPC is
                // itself the blocker:
                // docs/invariants.md#never-force-a-close-into-the-npc
                if (selfBlocking || Time.time - pending.DeferredSince < DoorDeferGiveUp)
                {
                    pending.CloseAt = Time.time + (selfBlocking ? 1f : 1.5f);
                    continue;
                }
            }

            pending.DeferredSince = 0f;
            gate.Close();
            // Tell the EntryDetector patch this close was ours, so it does not let the game re-file
            // the player into whatever room this doorway leads to.
            NpcDoors.NoteClosedBy(gate, this);
            pending.Attempts++;
            NpcLog.Log.LogInfo("[ai] Closing door " + DescribeDoor(gate) +
                               " behind itself (attempt " + pending.Attempts + ")");

            if (pending.Attempts >= 10)
            {
                NpcLog.Log.LogWarning("[ai] Giving up on closing " +
                                      DescribeDoor(gate) + " after " + pending.Attempts + " attempts");
                pendingDoorCloses.RemoveAt(i);
            }
            else
            {
                pending.CloseAt = Time.time + 3f;
            }
        }
    }

    /// <summary>
    /// Walks the NPC out of a doorway it is holding open. Only when it is not
    /// already walking somewhere - a walk under way clears the doorway on its own.
    /// </summary>
    private void StepOutOfDoorway(Gate gate)
    {
        if (Time.time < followStepOffUntil || Time.time < doorwayStepOutCooldown) return;

        if (hasMoveTarget || !brain.Activity.LeavesDoorways) return;

        Vector3 away = transform.position - gate.transform.position;
        away.y = 0f;
        // Standing exactly in the threshold: any horizontal direction will do, so
        // use the way the NPC is facing.
        if (away.sqrMagnitude < 0.04f) away = transform.forward;

        away.y = 0f;
        if (away.sqrMagnitude < 0.001f) away = Vector3.forward;

        away.Normalize();

        followStepOffTarget = transform.position + away * 1.8f;
        followStepOffUntil = Time.time + 1.5f;
        doorwayStepOutCooldown = Time.time + 4f;
        NpcLog.Log.LogInfo("[ai] Standing in " + DescribeDoor(gate) +
                           " - stepping clear so it can close");
    }

    /// <summary>
    /// The collider standing in the doorway that would make a close fail, or null.
    /// Asks the gate's own AntiCrasher sensors rather than guessing at a shape:
    /// docs/invariants.md#occupancy-asks-the-anticrasher
    /// </summary>
    private Collider? DoorwayBlocker(Gate gate)
    {
        AntiCrasher[]? sensors = gate.antiCrashers;
        bool probedASensor = false;
        if (sensors != null)
        {
            foreach (AntiCrasher sensor in sensors)
            {
                if (sensor == null || !sensor.gameObject.activeInHierarchy) continue;
                // Normally on the sensor itself; tolerate a prefab that parks it on
                // a child rather than falling back to the crude radius.
                if (!sensor.TryGetComponent(out Collider volume))
                {
                    volume = sensor.GetComponentInChildren<Collider>();
                }
                if (volume == null) continue;

                probedASensor = true;

                Bounds bounds = volume.bounds;
                // The sensor's own layer row, not the NPC's: an AntiCrasher stops
                // for a dropped item, which a body walks straight through.
                int hits = Physics.OverlapBoxNonAlloc(bounds.center, bounds.extents, OverlapBuffer,
                    Quaternion.identity, NavProbe.CollisionMaskFor(volume.gameObject.layer),
                    QueryTriggerInteraction.Ignore);
                Collider? blocker = FirstDoorwayBlocker(gate, hits);
                if (blocker != null) return blocker;
            }
        }
        if (probedASensor) return null;

        // This prefab has no usable sensors: fall back to the old radius so the check
        // degrades rather than disappearing.
        int count = Physics.OverlapSphereNonAlloc(gate.transform.position, DoorwayClearRadius,
            OverlapBuffer, ProbeLayers, QueryTriggerInteraction.Ignore);
        return FirstDoorwayBlocker(gate, count);
    }

    /// <summary>
    /// First entry in OverlapBuffer that would trip the gate's AntiCrasher.
    /// Must be called before the buffer is reused.
    /// </summary>
    private Collider? FirstDoorwayBlocker(Gate gate, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Collider blocker = OverlapBuffer[i];
            if (blocker == null) continue;

            if (blocker.gameObject.layer == 0)
            {
                continue;               // static geometry
            }

            if (blocker.transform.IsChildOf(gate.transform))
            {
                continue; // the door leaves
            }

            if (blocker.transform.IsChildOf(transform))
            {
                continue;      // us; the distance check owns that
            }

            return blocker;
        }
        return null;
    }

    /// <summary>
    /// Names whatever is holding a door open, throttled. Without it a silently
    /// deferred door cannot be diagnosed from a capture. See docs/logging.md.
    /// </summary>
    private void LogDoorwayBlocked(Gate gate, Collider blocker)
    {
        if (NpcLog.Level < 1) return;

        if (Time.time < doorwayBlockLogAt) return;

        doorwayBlockLogAt = Time.time + 5f;
        NpcLog.Log.LogInfo("[ai] Waiting to close " + DescribeDoor(gate) +
                           ": '" + blocker.gameObject.name + "' (layer '" +
                           LayerMask.LayerToName(blocker.gameObject.layer) +
                           "') is in the doorway");
    }

    /// <summary>
    /// Formats a gate with the room pair its doorway joins when available, since every station door
    /// is named 'Door02'.
    /// </summary>
    private static string DescribeDoor(Gate gate)
    {
        foreach (EntryDetector detector in NpcDoors.Detectors)
        {
            if (detector == null || NpcDoors.DoorOf(detector) != gate) continue;

            NpcDoors.RoomsOf(detector, out Room? inner, out Room? outer);
            if (inner != null && outer != null)
            {
                return $"'{gate.gameObject.name}' ({inner.gameObject.name} <-> {outer.gameObject.name})";
            }
        }
        return $"'{gate.gameObject.name}'";
    }

    /// <summary>
    /// When the NPC opens a gate, immediately load the rooms on both sides.
    /// </summary>
    private void LoadRoomsAroundGate(Gate gate)
    {
        foreach (EntryDetector detector in NpcDoors.Detectors)
        {
            if (detector == null || NpcDoors.DoorOf(detector) != gate) continue;

            NpcDoors.RoomsOf(detector, out Room? innerRoom, out Room? outerRoom);
            LoadRoom(innerRoom, "opening the door to", outerRoom);
            LoadRoom(outerRoom, "opening the door to", innerRoom);
        }
    }
}
