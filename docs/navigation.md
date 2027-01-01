# Navigation - node graph, A\*, path following

Files: `Navigation/NavGraph.cs` (graph and search), `Navigation/NavProbe.cs` ([probes](probes.md)),
`Navigation/StationRooms.cs` (rooms by name). Following a plan is the agent's ([agent.md](agent.md)):
`Agents/NpcAgent.Navigation.cs` (walks and following) and `NpcAgent.Obstacles.cs` (steering and recovery).
Rules live in [invariants.md](invariants.md).

---

## 1. The model

NPC.Core navigates exclusively with unified generated ship and station navigation
([`StationAutoNav`](#generated-ship-and-station-navigation)). Every node is built in memory in its
owner's local space — never written to disk — and the **F8** overlay draws the exact same snapshot
that NPCs walk. The Breathless uses the game's own graph for patrol and pursuit; NPC.Core keeps its
own graph so station, ship, stair, door, and spacewalk rules continue to apply.

Every node has an `Owner`:

| Owner | Stored in | Active when |
|---|---|---|
| `"ship"` | player ship local space in memory | the ship is active |
| station name (e.g. `ShipyardStation`) | that station's local space in memory | the ship is docked to it |

Owner-local storage survives flight, docking and saves: the game moves the world around the ship
([never-cache-node-world-positions](invariants.md#never-cache-node-world-positions)).

### Node types

Nodes are `Ground`, `Stair` or `Outdoor`. `Stair` raises the
off-level entry cap (`MaxStairDeltaY`) and is the one exception to
[entry-seeds-on-own-deck](invariants.md#entry-seeds-on-own-deck).

An `Outdoor` node lies outside an airlock, under open sky - the chamber's own node included. Routing
enters one only for a walk whose `mayGoOutside` is set: every default `FindPath` caller stays inside,
and an agent passes its settings' `MayGoOutside` on follow, wander and goto - and hard `false` on
flee, hide and errand reach plans, so nothing flees or runs chores into vacuum. The straight "short
clear goal" walk is refused too when it would cross an airlock gate, or an NPC not allowed outside
would step through an open outer door without the graph ever routing it. YourBuddy sets the flag for
its suited buddy (its [EVA suit](https://github.com/bytenull1/yourbuddy-inhl/blob/main/docs/eva.md)).

Which side an NPC may walk on is a second question: a shut airlock door blocks routing, and
`RandomNode(owner, outdoors)` picks Outdoor nodes only when `outdoors`, the others only when not - an
agent passes its own `IsOutside`. The airlock is crossed by the player's cycle, never planned through
([an-airlock-is-crossed-by-its-cycle](invariants.md#an-airlock-is-crossed-by-its-cycle)).

### Ship nodes follow the ship's upgrades

The ship editor can sell, place and flip rooms and swap wall schemes
([game-model.md](game-model.md#the-players-ship-is-built-from-editor-rooms)).
Ship waypoints are generated in memory from the ship's live geometry and room layout.
When the layout signature or dock membership changes, the graph invalidates cached gate checks,
rebuilds the ship barriers (`_shipAirlock`, `_shipDockGate`, `ShipWallGates`), and updates the
bridged edges between the ship airlock chamber and the docked station's dock entries.
The [indexed read API](api.md#3-navigation---npccorenavigation) exposes ship structural nodes
first, followed by docked-station structural nodes.
See [a-ship-node-rides-its-room](invariants.md#a-ship-node-rides-its-room).

### Links

Generated links connect walkable nodes across both indoor rooms and exterior terrain, keeping
indoor and outdoor subgraphs separated across airlock gates. Every link and direct walk checks the
current gates with NPC.Core's door policy. The dock passage joins the ship airlock chamber to the
docked station's verified dock entries and is usable once both passage gates open. Undocking drops
routes that still cross the passage.

> **A link only acts while A\* traverses edges.** If one seems ignored, check the route chains at
> `debug_level 2`. A one-hop route (`via #99 -> goal`) never used an edge - that is a seeding
> problem ([entry-seeds-on-own-deck](invariants.md#entry-seeds-on-own-deck)).

### Rooms by name

`StationRooms` lists the docked station's rooms that hold a node, by the game's own room names, and
which nodes stand in each. A room has no volume, so a node belongs to the room whose furniture is
nearest. `TryResolve` matches free text ("go to the library", a shared prefix left out) to a room;
a mod passes its own filler words, such as what players call its NPC.

The list is rebuilt when the docked station or `StationAutoNav.Revision` changes. Otherwise it is
rebuilt every 60 s, to catch moved furniture, or every 3 s while the overlay is open.

---

<a id="map-builder-stair-preview"></a>

### Generated ship and station navigation

`StationAutoNav` (`Navigation/StationAutoNav.cs`, `StationAutoNav.Generate.cs`,
`StationAutoNav.Discover.cs`, `StationAutoNav.TimeSlice.cs`, `StationAutoNav.InactiveColliders.cs`,
`StationAutoNav.Links.cs`) and `StationNavLayout` (`Navigation/StationNavLayout.cs`)
build one cached, local-space navigation snapshot for any docked station (stock or Map Builder)
and for the player ship (`EnsureFreshShip`). The **F8** overlay and routing read the exact same
snapshot, so what is drawn always matches what an NPC can walk.

Dock at any station (or stand aboard the player ship) and open the overlay with **F8**.
Press **P** (`ViewerPreviewKey`) to toggle rendering of generated navigation and **I**
(`ViewerInspectKey`) to toggle inspection of unreachable nodes and rejected crossings (printing the
nearest rejection reason within 3 m). Generated navigation works with or without Map Builder
installed. Use `npc_station_nav [status|rebuild|inspect|rooms|components|rejected]` from the
console to inspect or force a rebuild without keeping the overlay open.

Violet crosses and lines mark reachable indoor nodes and links (including rooms behind closed
doors). Teal/cyan crosses and lines mark ramps; magenta marks stair flights; light green marks
dock entries; sea-green marks outdoor/exterior nodes and links. Cyan links cross passable doors
and red links failed door access or clearance checks. Lime draws the nearest active NPC's current
route. In inspect mode, dark red marks unreachable nodes and rejected crossings.

#### Generation and room streaming

1. **Tile centres and standing headroom.** A clear centre stays in place even when its clearance is
   tight. Blocked centres try cardinal and diagonal offsets inside the tile. Floor samples beneath
   low `BlockStairs` flights or low horizontal structural slabs/mid-landings (below 1.75 m standing
   headroom) are excluded so cramped under-stair pockets are not sampled. After initial linking, any
   isolated interior flat tile node tries alternate offsets in its tile to recover reachable corners
   around furniture. Modules and discovered scene geometry use a stable deterministic order.
2. **Explicit approaches.** Ramps try the adjacent on-grid landing first, then nearer and lateral
   fallbacks. A station build discovers gates in the station and its content hierarchy as it
   samples the geometry ([station-gates-come-from-the-build](invariants.md#station-gates-come-from-the-build)).
   Each linked interior door has a pair of threshold approaches. Neighboring tiles connect to the
   approach on their side, and the crossing between the two approaches carries the gate permission.
3. **Room streaming.** The clearance probe evaluates box, sphere, and capsule colliders under
   `ContentParent` analytically and creates temporary probe copies only for inactive `MeshCollider`s.
   It uses the same shapes when rooms are loaded or culled, so room streaming updates live status in
   place without triggering runtime geometry rebuilds
   ([room-streaming-inactive-colliders](invariants.md#room-streaming-inactive-colliders)).
4. **Cardinal-first links.** The generator connects neighbors along the station's X and Z axes
   first (including uphill, downhill, and lateral ramp links), then applies a narrow off-axis
   ramp-to-landing fallback only when a ramp tile has no cardinal link on its uphill or downhill
   side, and repairs cardinal gaps whose local route detours significantly. For non-cardinal
   pairs that are disconnected or have a local detour, it tests a verified direct short angled
   link before inserting a right-angle corner bridge, keeping open cardinal squares diagonal-free.
   Passage checks use floor continuity, the capsule, slope, step height and gate clearance in both
   directions, including along ramps and validated stair flights.
5. **Detour-bounded simplification and open-space diagonals.** Near-duplicate unpinned nodes
   within 0.45 m merge when the survivor can safely inherit every neighbor link. Open-grid centres
   stay in the graph: collapsing them would replace the diagonals around them with crossing
   cardinal chords, leaving a quad with neither its centre nor a diagonal. Narrow sliver-triangle
   chords and collinear overlapping edges are pruned
   before collinear runs and shallow aisle jogs collapse iteratively up to three tiles after a new
   bidirectional clearance check. The simplifier keeps genuine corners, dead ends, special
   approaches, room boundaries, and open-grid centres. Finally, `AddOpenSpaceDiagonals` adds clean,
   non-crossing octilinear diagonal links between non-blocked flat nodes on the same indoor/outdoor
   side. Full passage clearance is still required even when an endpoint is only `Strict`
   clearance, so wall- and prop-side quads are covered. A node accepts at most four added open
   diagonals and eight active links in total; existing links, including earlier angled shortcuts,
   count toward the degree limit. The crossing check admits at most one diagonal per quad, keeping
   zero diagonal X-webs and zero ramp/door clutter while ramps, stairs, and door approaches stay
   cardinal-first.
6. **Dock-rooted reachability, EVA airlocks, and outdoor separation.** Each EVA airlock links
   `indoor approach <-> airlock chamber (Ground) <-> exterior approach (Outdoor)` with its
   `InnerDoor` and `OuterDoor` gates attached, so `NpcDoors.BlocksRouting` and `NodeType.Outdoor`
   enforce [an-airlock-is-crossed-by-its-cycle](invariants.md#an-airlock-is-crossed-by-its-cycle)
   at runtime. Stair validation and stair-landing clearance exempt airlock gate colliders so open
   airlock door leaves cannot disconnect exterior staircases. `ClassifyReachability` runs one
   structural BFS across dock and airlock entries (classifying airlock chambers and
   airlock-separated indoor rooms as `DoorGated` instead of `Unreachable`), one live-accessible
   indoor BFS from verified dock entries (never picking the largest component or entering
   `Outdoor` nodes), and one exterior BFS from EVA airlock outer exits for `OutdoorUsable`
   (`NodeType.Outdoor`). Bounded exterior terrain discovery seeds only from ground-level exterior
   stair landings and airlock exterior exits, expands across the station's fenced exterior play
   area, validates each step with bidirectional passage clearance, and prunes any terrain nodes
   that cannot link back to the seed component.
7. **Route-time entry clearance and diagonal path smoothing.** `CanReachEntry` verifies walker-capsule
   clearance (`GeneratedEntryClear`) on generated entry stretches so thin sight rays cannot seed
   through narrow container-wall cracks that the NPC body cannot pass. `FindPath` string-pulls flat
   runs across live-loaded rooms whenever the direct shortcut passes full padded walker-capsule
   clearance, continuous flat floor, and door/airlock checks, without skipping doorway approaches,
   docks, ramps, or stairs.

`StationAutoNav.EnsureFresh` waits until `GameManager.Instance.SceneFullyLoaded` is true before
building or caching a snapshot, preventing mid-load cache corruption when saving/reloading with the
preview open. Gameplay builds run time-sliced across frames (2.5 ms budget per frame, double-buffered
so active routing keeps using the previous snapshot until the new one commits). The snapshot caches
until invalidated by station change, placement change, save load (`SceneLoader.LoadGame` /
`LoadScene`), undock (`Docker.Undock`), scene reset, feature disable, explicit
`NavGraph.InvalidateGeneratedStation`, or a debounced room-scoped rebuild when furniture
   (`Furniture.Move`/`Destroy`) moves or is removed inside the docked station's bounds (capturing the
   pre-move position in a `HarmonyPrefix` so cross-room moves rebuild both source and destination
   rooms, and re-sampling any EVA airlocks touching dirty rooms so `InnerDoor` / `OuterDoor` links stay
   connected). Room-scoped rebuilds run the same simplification and open-diagonal stages over the
   merged snapshot; inherited open diagonals keep counting toward their nodes' caps. `Grabbable`
   items and small, low jumpable floor props (`<= 0.45 m` tall, `<= 0.65 m`
footprint) are ignored during static sampling, link validation, and route smoothing, and never
trigger rebuilds. Between rebuilds, `RefreshDynamicDoors` evaluates gate states in place and skips
reachability BFS with zero allocations whenever no gate changed accessibility.

#### Generated routing at runtime

On any docked station (stock or Map Builder) and on the player ship (`EnsureFreshShip`),
`NavGraph.GeneratedStation.cs` serves the unified generated station and ship snapshots with
negative temporary node IDs and bridges the ship airlock chamber to the docked station's verified
dock entries across `[ship.Airlock.OuterDoor, station.Docker.Door]` (tagged with
`station.Docker`). The **F8** overlay draws both snapshots and shows the dock bridge in cyan when
passable and red when blocked, dropping cleanly on undock. The generated snapshot resolves its
walker envelope from standing defaults, the player's controller, and all registered NPC controllers
so crouching or seated players never shrink the envelope below standing NPCs. An agent whose
controller exceeds those clearance, step, or slope limits reports `unavailable (<reason>)` in
`NpcAgent.NavigationSource` and receives no generated route. Without an acting agent, snapshot
queries accept any valid generated snapshot. `Pursue` refuses unsafe direct beelines when
generated routing is active on the current station.

#### Stair comparison

The stair builder handles both the five-rise switchback layout (`BlockStairs`) and general single-
and multi-flight straight runs across single- and multi-stair stations. Each flight is validated
both ways against live floor or exterior terrain landings, stair treads, body clearance, and
linked door frames. Angled flights and missing or ambiguous support are skipped without hiding the
rest of the floor graph.

Each snapshot belongs to that save and placement only. Draft undo and redo affect the workspace.
A campaign placement keeps its own snapshot until replaced or invalidated. See
[preview ownership](invariants.md#preview-ownership).

## 2. Nodes are not on the floor

Nodes sit wherever the editor dropped them. In the shipped `ShipyardStation` graph:

| node | node Y | floor under it | hover |
|---|---|---|---|
| #95–#100 (lower walkway) | 1.00 | 0.00 | +1.00 |
| #101 (mid-ramp, `Stair`) | 1.27 | ~0.30 | ~+1.0 |
| #102–#104 (upper ledge) | 1.62 | 0.63 | ~+1.0 |

`AddNode` raises a new marker to `NodeHoverHeight` (1 m) over its floor, matching the shipped
graphs, however the player stood when placing it. Older graphs can still mix floor-level and
hovering markers - the fix is to probe each node's floor, not rewrite stored positions (which would
move the user's markers). Rule: [floor-to-floor](invariants.md#floor-to-floor).

---

## 3. Edge cache

`RebuildEdges` builds `_edges` (node id → outgoing edges) from saved links and ship templates: every
live node gets an entry, even an empty one, since `FindPath` treats `_edges.Keys` as the set of
nodes it may seed from or route through. It rebuilds when the graph is dirty or the dock or ship
layout changes, and clears the node hover cache.

Nearest-node queries use the same rebuild to group consecutive authored nodes by owner. The
query can skip inactive owners without changing the order used to settle equal distances.

Between rebuilds a node's hover is probed again once it is older than `NodeHoverTtl`, at most
`HoverReprobesPerFrame` nodes a frame; the rest keep their hover a frame longer. A node with no
hover yet always probes. A shared expiry made the next `FindPath` re-probe every live node at once.

A link needs no line of sight, height check or distance cap
([links-have-no-los](invariants.md#links-have-no-los)) - it is added exactly as drawn.

---

## 4. A\* (`FindPath`)

```
FindPath(start, end, cameFromPos?, avoidEntry?, mayGoOutside?)
    start = FloorUnderNpc()       a floor point - its Y is the start floor
    end   = player / target       a body point or node, so its floor is probed
```

`start.y` is never re-probed ([the-start-point-is-already-a-floor](invariants.md#the-start-point-is-already-a-floor)).

Each search samples live node positions and keeps each position with its deck height in the
search workspace. The returned `NavPath` owns its waypoints, forced-edge flags and deck heights.
A later search can reuse the workspace while the agent continues to follow its plan. Following code reads
`WaypointFloorY` from the plan to recognize [stair legs](#6a-stair-legs).

**Every candidate is eligible.** Every active node within `MaxSeedDist` is an entry candidate;
all that pass `CanReachEntry` are start nodes. Testing only the nearest few trapped the NPC when
its surroundings were blocked. A candidate is probed when A\* would expand it next (its seed cost
plus distance to the goal is the lowest left), so one that cannot beat a finish already found is
never probed. Without a finish, every candidate is probed. `CanReachEntry` ([one-entry-predicate](invariants.md#one-entry-predicate))
admits a node when either:

- it is within `SeedCloseDist` flat and on the same deck (arm's length, no line of sight needed); or
- the deck test passes ([entry-seeds-on-own-deck](invariants.md#entry-seeds-on-own-deck)) and
  `ThinLos` is clear.

**Entry cost includes height.** A seed starts at `GoalCost(start, node)`, so the NPC walks to the
*foot* of the stairs rather than scrabbling at a mid-tread.

> A flight longer than `StairSeedRadius` (2.5 m) has no seedable foot from partway along it. The
> commitment rule handles it
> ([a-stair-entry-is-committed-once-taken](invariants.md#a-stair-entry-is-committed-once-taken)),
> but a node placed mid-flight fixes it at the source.

**No seeds** → the single nearest active node by `GoalCost`, with the backtrack penalty
([fallback-respects-backtrack](invariants.md#fallback-respects-backtrack)).

**The search does not stop at the first node that sees the goal.** Each expanded node records its
total (route + validated finish); the best wins. It stops when the open set's minimum `f` can no
longer beat the best total.

**Two ways to end a route:**

| | Condition | Goal appended? |
|---|---|---|
| **Finish** | goal within `MaxGoalFinishDist`, same deck, `ThinLos` and knee-height `WalkLos` clear ([an-endpoint-must-be-walkable-not-merely-visible](invariants.md#an-endpoint-must-be-walkable-not-merely-visible)) | yes |
| **Approach** | no clear finish; the expanded node with the lowest `GoalCost`, if it beats standing still by `ApproachMinGain` | **no** |

Appending the goal after an approach would recreate the beeline
([seed-radius-is-not-finish-length](invariants.md#seed-radius-is-not-finish-length)). If nothing
beats standing still, `FindPath` returns null and Follow walks directly.

**A clear, short goal skips the graph** ([a-clear-short-goal-beats-the-graph](invariants.md#a-clear-short-goal-beats-the-graph)).

**A failed search does not keep an old plan** unless its waypoint is within one flight
([a-stale-plan-is-worse-than-none](invariants.md#a-stale-plan-is-worse-than-none)).

**Doors the NPC cannot open are rejected everywhere**, graph links included
([locked-doors-block-edges](invariants.md#locked-doors-block-edges)). The test comes in through the
`SegmentDoorBlocker` hook, and `LastPathBlockedByDoor` tells callers why a search failed
([doors.md §3](doors.md#3-routing-around-what-no-npc-can-open)).

`GoalCost(a, b)` = flat distance + `|Δfloor| × VerticalCostFactor` (4), so a node a deck below the
target is never "close".

---

## 5. Path commitment

`Pursue` replans at most every `NavPathRecalcInterval` (0.22 s). A plan survives while:

1. it is not exhausted;
2. on a stair leg, the NPC is still between the leg's decks
   ([off-the-flight-is-off-the-plan](invariants.md#off-the-flight-is-off-the-plan));
3. the goal has not moved more than `NavPathGoalDrift`;
4. the entry stretch is OK - forced, an off-level [stair entry](invariants.md#a-stair-entry-is-committed-once-taken),
   the NPC is [still on the route](invariants.md#commitment-skips-on-route), or `CanReachEntry` passes.

There is deliberately **no** "next stretch blocked" check
([links-have-no-los](invariants.md#links-have-no-los)).

### Recovery ladder

| Trigger | Response |
|---|---|
| feet leave the current stair leg's decks | replan at once (no index, no backtrack penalty); Wander drops the plan and steps off toward the leg's head |
| entry blocked `EntryBlockedAvoidAfter` times in `EntryBlockedWindow` | replan avoiding that waypoint; if nothing routes, retry without ([a-barred-waypoint-is-a-preference-not-a-wall](invariants.md#a-barred-waypoint-is-a-preference-not-a-wall)) |
| entry blocked `EntryBlockedStepOffAfter` times | drop the plan, step off, replan |
| moving but not getting closer | `UpdateGoalProgress` bars the waypoint for `UnreachableWaypointHold` |
| no progress for 3 cycles under a low ceiling | `EmergencyUnstick` ([a-low-ceiling-is-measured-from-the-body](invariants.md#a-low-ceiling-is-measured-from-the-body)) |
| no route because of a door it cannot open | stand still and log it ([stand-still-when-door-blocked](invariants.md#stand-still-when-door-blocked)) |
| no movement at all, above its own floor plane | step off ([idle-above-the-floor-plane-is-a-stall](invariants.md#idle-above-the-floor-plane-is-a-stall)) |

All rows but the last need `wantMove`. The last catches an NPC perched on furniture that produces
no movement at all.

---

## 5a. Wander pacing

Picking a destination and planning to it happen in one call (`TryStartWanderRoute`), trying up to
`WanderPickAttempts` nodes. Idle time is `WanderIdleMin`–`WanderIdleMax` after arriving and
`WanderRetryDelay` after a failure. Three failed rounds trigger the shared step-off
([step-off-applies-in-every-mode](invariants.md#step-off-applies-in-every-mode)).

The pool is the live nodes in the NPC's own usable component (`NavGraph.RandomReachableNode`), not
the dock-rooted `RandomNode` set:
[a-wander-picks-from-the-npcs-own-component](invariants.md#a-wander-picks-from-the-npcs-own-component).
A component with no target outside the brain's `avoid` turns is reported once per 10 s as
`No reachable wander target in this component` or `Every wander target in this component is turned
down` instead of retrying silently.

Counting: [escalate-over-a-window](invariants.md#escalate-over-a-window). Index:
[drop-the-index-on-a-blocked-entry](invariants.md#drop-the-index-on-a-blocked-entry).

---

## 6. Waypoint advance

Shared by Follow and Wander: [waypoint-advance-is-dual](invariants.md#waypoint-advance-is-dual).
Reaching a waypoint is not enough to leave it if its outgoing leg is a flight the NPC is off.

Passing a real node records it as `lastDepartedWaypoint`
([backtrack-memory-outlives-the-plan](invariants.md#backtrack-memory-outlives-the-plan)). A replan
that continues the old route keeps progress, mapped onto the new plan
([drop-the-index-on-a-blocked-entry](invariants.md#drop-the-index-on-a-blocked-entry)).

---

## 6a. Stair legs

A leg whose ends are on different decks is a flight of stairs
([a-stair-leg-is-walked-not-improvised](invariants.md#a-stair-leg-is-walked-not-improvised)):

| On a stair leg | Why |
|---|---|
| steer `StairLegLookahead` along the leg, not at its end | turning onto a flight doesn't clip the railing end |
| no whisker detours, stuck sidestep or auto-jump | whiskers see the flight overhead as a wall; a sidestep runs along the landing; a railing looks like furniture |
| a waypoint whose outgoing leg the NPC is on counts as reached | a mid-flight replan doesn't send it back up |
| a waypoint whose outgoing leg the NPC is *off* is never left | going down, the 3D advance reaches a marker from the flight above |
| leaving the leg's decks ends the plan | [off-the-flight-is-off-the-plan](invariants.md#off-the-flight-is-off-the-plan) |

Which legs exist is still decided by the user's links.

---

## 7. Reading a `FindPath` capture

At `debug_level 2`:

```
[nav] FindPath: 72 candidates in range, 9 probed, 2 visible entry seeds: #102(1,4m, +1,0y) #98(4,3m, +0,4y)
[nav] FindPath: total 9,5m via #98 -> goal, cameFrom=(-9.0, 1.6, 30.5)
[ai] Replanning (entry stretch blocked): (-8.7, 0.6, 29.2) to (-5.4, 0.6, 26.9), 3 waypoints, blocked entry x2 in 4s
```

- **`0 visible entry seeds`** on flat ground is a red flag: the deck test rejects everything.
- **`probed`** well below `candidates` is normal: the rest could not beat the route found.
- **`+N,Ny`** per seed - deck difference, floor to floor. ~0 on the NPC's own level.
- **the chain** - `#98 -> #99 -> #101(stair) -> goal` is healthy. A one-hop `via #98 -> goal`
  means no edge was used.
- **`cameFrom=none`** mid-burst means the backtrack memory was lost.
- **identical replans from the same point** suggest a commitment livelock
  ([one-entry-predicate](invariants.md#one-entry-predicate)).

### Log coordinates are world, stored ones are owner-local

A node's stored `LocalPos` is local to its owner (`NodeWorld` transforms it via
`Node.Root`); every log line prints world. **The offset between the two is not the one the
scene file was authored with** - captures taken at a station disagree with the authored placement,
and with each other. Never map a capture onto scene or node coordinates by assuming it.

Two ways to anchor a capture:

- **`npc_gates`** prints every gate's live **world** position. Any gate whose local position the
  scene gives you then fixes the offset for that moment.
- **the seed distances** - `#241(1,4m, -0,1y)` is `Vector3.Distance(start, world[id])`. Four or
  five seeds fix the start point in owner-local space from a capture you already have.

Better still, prefer conclusions that need no offset at all. Node-to-node distances, which wall a
leg crosses, and `total Xm via #A -> goal` (which decomposes as `dist(start, #A) +
GoalCost(#A, goal)`) are all frame-independent.

Stair legs add:

```
[ai] Walking the stair leg (-2.6, 2.3, 26.8) -> (-2.5, 1.0, 23.6) (decks 1,25 -> -0,05)     level 2, once per leg
[ai] Left the stair leg to (-2.5, 1.0, 23.6): feet 1,98 (probe floor 1,98) are outside -0,55..1,75 - replanning from here   level 1
  ... jumpArmed=False grounded=True stairLeg=True                                            level 3 obstacle report
```

`Left the stair leg` is a recovery. More than one per flight means something keeps pushing the
NPC off; the obstacle reports around it say what.

---

## 8. The OxygenStation stairwell

The hardest level change in the game and the reference test for the stair rules.

`OxygenStation` local coordinates (world z = local z + 20.62). Markers hover ~1.0 m above their deck.
Every step of the flight is a drawn link.

| Node | local (x, y, z) | deck | role |
|---|---|---|---|
| #399 | (−2.46, 1.00, 2.93) | 0.00 | bottom |
| #400 / #401 | (−2.60, 2.25, 6.15) / (−1.19, 2.25, 6.31) | 1.25 | landing pair |
| #402 / #403 | (−1.19, 3.50, 3.98) / (−2.57, 3.50, 3.70) | 2.50 | landing pair |
| #404 / #405 | (−2.53, 4.75, 6.26) / (−1.07, 4.75, 6.36) | 3.75 | landing pair |
| #406 / #408 | (−1.02, 6.00, 3.90) / (−2.63, 6.00, 3.71) | 5.00 | landing pair |
| #409 / #410 | (−2.53, 7.25, 6.23) / (0.97, 7.25, 6.25) | 6.25 | top |

Chain `399 → 400 → 401 → … → 408 → 409 → 410`. The bottom flight is 3.22 m long for 1.25 m of rise
(21°); the others 2.3–2.6 m (26–28°).

Rules that came out of this stairwell:
[walkable-ground-is-not-an-obstacle](invariants.md#walkable-ground-is-not-an-obstacle),
[a-stair-entry-is-committed-once-taken](invariants.md#a-stair-entry-is-committed-once-taken),
[avoid-entry-bars-the-whole-search](invariants.md#avoid-entry-bars-the-whole-search),
[an-entry-must-be-walkable-not-merely-visible](invariants.md#an-entry-must-be-walkable-not-merely-visible),
[a-detour-may-not-step-off-a-ledge](invariants.md#a-detour-may-not-step-off-a-ledge),
[a-grounded-NPC-stands-on-its-own-feet](invariants.md#a-grounded-npc-stands-on-its-own-feet),
[floors-ignore-the-gate-frame-rule](invariants.md#floors-ignore-the-gate-frame-rule),
[a-barred-waypoint-is-a-preference-not-a-wall](invariants.md#a-barred-waypoint-is-a-preference-not-a-wall),
[a-stale-plan-is-worse-than-none](invariants.md#a-stale-plan-is-worse-than-none),
[a-stair-leg-is-walked-not-improvised](invariants.md#a-stair-leg-is-walked-not-improvised),
[off-the-flight-is-off-the-plan](invariants.md#off-the-flight-is-off-the-plan),
[drop-the-index-on-a-blocked-entry](invariants.md#drop-the-index-on-a-blocked-entry).

Lesson: once the plan was right, the remaining faults were the steering layer applying flat-ground
logic on stairs. Moving nodes was never needed.
