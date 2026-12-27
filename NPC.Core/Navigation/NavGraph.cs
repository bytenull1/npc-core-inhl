using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem.Utilities;

namespace NPC.Core.Navigation;

/// <summary>
/// Runtime navigation graph backed by generated ship and docked-station snapshots.
/// Nodes are stored in their owner's local space so world positions stay valid across
/// flight, docking, and saves. See docs/navigation.md.
/// </summary>
public static partial class NavGraph
{
    /// <summary>
    /// "Does this straight stretch pass through a door no NPC can open?"
    /// Bound once at plugin load to NpcDoors, so the graph stays free of gameplay rules; null
    /// means no filter. docs/invariants.md#locked-doors-block-edges
    /// </summary>
    internal static Func<Vector3, Vector3, Gate?>? SegmentDoorBlocker;

    /// <summary>
    /// "Does this straight stretch cross an airlock's inner, outer or hatch gate?"
    /// Bound once at plugin load to NpcDoors. FindPath refuses a straight finish across one
    /// for a walk that may not go outside, or an NPC would step through an open outer door
    /// to a nearby goal without ever planning through an Outdoor node. null means no filter.
    /// </summary>
    internal static Func<Vector3, Vector3, bool>? SegmentCrossesAirlockGate;

    /// <summary>
    /// True when the last FindPath rejected something for a door it cannot open.
    /// Follow reads it to stand still instead of wandering off:
    /// docs/invariants.md#stand-still-when-door-blocked
    /// </summary>
    public static bool LastPathBlockedByDoor { get; private set; }

    /// <summary>
    /// A path search is running now, or ran this frame: the scene-cache prefetch keeps off both.
    /// </summary>
    internal static bool InSearch => _inFindPath;
    internal static bool SearchedThisFrame => _searchFrame == Time.frameCount;

    private static bool DoorBlocks(Vector3 a, Vector3 b)
    {
        if (ShipBarrierGate(a, b) == null && SegmentDoorBlocker?.Invoke(a, b) == null) return false;

        LastPathBlockedByDoor = true;
        return true;
    }

    /// <summary>
    /// The straight-walk shortcuts refuse a stretch across an airlock gate for a walk that
    /// may not go outside, whatever the gates' open state.
    /// </summary>
    private static bool AirlockBlocks(Vector3 a, Vector3 b, bool mayGoOutside)
    {
        return !mayGoOutside && SegmentCrossesAirlockGate != null && SegmentCrossesAirlockGate(a, b);
    }

    public const string ShipOwner = "ship";
    internal const string WorldOwner = "world";

    // How far off-level a Stair node may still be entered from, at its foot or head.
    private const float MaxStairDeltaY = 2.0f;

    internal sealed class Node
    {
        public int Id;
        public string Owner = null!; // always set by its object initializer
        public Vector3 LocalPos;
        public NodeType Type;
        public Transform? Root;
    }

    private readonly struct Edge(int to, float cost, Gate[]? gates = null, Docker? dock = null)
    {
        public readonly int To = to;
        public readonly float Cost = cost;
        public readonly Gate[]? Gates = gates;
        public readonly Docker? Dock = dock;
    }

    // A route entry candidate: its distance, its seed cost and the A* f it would enter with.
    private readonly struct SeedCandidate(int id, float dist, float g, float f) : IComparable<SeedCandidate>
    {
        public readonly int Id = id;
        public readonly float Dist = dist;
        public readonly float G = g;
        public readonly float F = f;

        public int CompareTo(SeedCandidate other) => F.CompareTo(other.F);
    }

    /// <summary>
    /// Height above the floor where a generated node's world position sits.
    /// docs/navigation.md#2-nodes-are-not-on-the-floor
    /// </summary>
    internal const float NodeHoverHeight = 1f;

    private static readonly List<EntityId> DockedStations = [];
    private static readonly List<EntityId> EdgeDocks = [];
    private static bool _edgesHadShip;

    // Scene cache of every SpaceObject (stations, derelicts) for owner resolution.
    private static readonly List<SpaceObject> SpaceObjects = [];
    private static readonly List<string?> SpaceObjectNames = [];
    private static float _spaceObjectsRefreshAt = 0f;
    private static bool _spaceObjectsValid = false;

    private static bool IsNodeLive(Node n) => n.Root != null && n.Root.gameObject.activeInHierarchy;

    private static Vector3 NodeWorld(Node n) => n.Root != null ? n.Root.TransformPoint(n.LocalPos) : n.LocalPos;

    // ----------------------------------------------------------------
    // Indexed node view (ship structural nodes, then station structural nodes)
    // ----------------------------------------------------------------

    /// <summary>
    /// Count of structural nodes in the active generated ship graph followed by the docked station graph.
    /// </summary>
    public static int NodeCount
    {
        get
        {
            EnsureContextFresh();
            int count = 0;
            if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? shipSnap))
                count += shipSnap.StructuralNodeIndices.Count;
            if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap))
                count += genSnap.StructuralNodeIndices.Count;
            return count;
        }
    }

    private static Node? ReadIndexedNode(int index)
    {
        if (index < 0) return null;

        EnsureContextFresh();
        int shipCount = 0;
        if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? shipSnap))
        {
            shipCount = shipSnap.StructuralNodeIndices.Count;
            if (index < shipCount) return GeneratedNodeAtIndex(shipSnap, index);
        }
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap))
            return GeneratedNodeAtIndex(genSnap, index - shipCount);
        return null;
    }

    // ----------------------------------------------------------------
    // Random sampling and active-node collectors
    // ----------------------------------------------------------------

    /// <summary>
    /// Returns a random node in world space, or Vector3.zero if no nodes exist.
    /// Only active usable nodes are considered. `owner` narrows it to one ship or station; null means any.
    /// Only Outdoor nodes when `outdoors`, only the others when not: an NPC picks on its own
    /// side of the airlocks. docs/invariants.md#an-airlock-is-crossed-by-its-cycle
    /// </summary>
    public static Vector3 RandomNode(string? owner = null, bool outdoors = false) => RandomNodeCore(owner, outdoors);

    /// <summary>
    /// The 1.0.0 signature, kept so mods built against it still load: docs/api.md#9-changing-the-api
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Vector3 RandomNode(string? owner) => RandomNodeCore(owner, false);

    private static readonly List<Node> RandomPoolScratch = [];

    private static Vector3 RandomNodeCore(string? owner, bool outdoors)
    {
        EnsureContextFresh();
        RandomPoolScratch.Clear();
        CollectLiveNodes(RandomPoolScratch, owner, outdoors, requiredType: null, static n => n);
        return RandomPoolScratch.Count == 0
            ? Vector3.zero
            : NodeWorld(RandomPoolScratch[UnityEngine.Random.Range(0, RandomPoolScratch.Count)]);
    }

    /// <summary>
    /// Returns a random node of `owner` in the live-accessible component of the node nearest to
    /// `from`, on the side of the airlocks `outdoors` names. A wander target: unlike
    /// <see cref="RandomNode(string?, bool)"/>, usable from the dock is not required. A locked door can leave
    /// the NPC in a fully walkable room the dock-rooted usable set does not reach.
    /// docs/invariants.md#a-wander-picks-from-the-npcs-own-component
    /// </summary>
    internal static Vector3 RandomReachableNode(Vector3 from, string? owner, bool outdoors)
    {
        EnsureContextFresh();
        StationAutoNav.Snapshot? nearest = null;
        float bestSqr = float.PositiveInfinity;
        int component = -1;
        if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? shipSnap) && (owner == null || owner == ShipOwner))
            ScanNearestComponent(shipSnap, from, outdoors, ref nearest, ref bestSqr, ref component);
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? stationSnap) &&
            (owner == null || owner == stationSnap.StationName))
        {
            ScanNearestComponent(stationSnap, from, outdoors, ref nearest, ref bestSqr, ref component);
        }
        if (nearest == null) return Vector3.zero;

        RandomPoolScratch.Clear();
        List<StationAutoNav.GeneratedNode> nodes = nearest.Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            StationAutoNav.GeneratedNode gn = nodes[i];
            if (!StationNavLayout.IsInUsableComponent(nearest.Reach, i, component, gn.IsOutdoor, outdoors)) continue;
            if (!IsNodeLive(gn.GraphNode)) continue;
            RandomPoolScratch.Add(gn.GraphNode);
        }
        return RandomPoolScratch.Count == 0
            ? Vector3.zero
            : NodeWorld(RandomPoolScratch[UnityEngine.Random.Range(0, RandomPoolScratch.Count)]);
    }

    private static void ScanNearestComponent(StationAutoNav.Snapshot snap, Vector3 from, bool outdoors,
        ref StationAutoNav.Snapshot? nearest, ref float bestSqr, ref int component)
    {
        List<StationAutoNav.GeneratedNode> nodes = snap.Nodes;
        for (int i = 0; i < nodes.Count; i++)
        {
            StationAutoNav.GeneratedNode gn = nodes[i];
            if (gn.IsOutdoor != outdoors || snap.Reach.States[i] == StationNavLayout.ReachState.Unreachable) continue;
            if (!IsNodeLive(gn.GraphNode)) continue;

            float sqr = (NodeWorld(gn.GraphNode) - from).sqrMagnitude;
            if (sqr >= bestSqr) continue;
            bestSqr = sqr;
            nearest = snap;
            component = snap.Reach.UsableComponent[i];
        }
    }

    private static void CollectLiveNodes<T>(List<T> into, string? owner, bool outdoors,
        NodeType? requiredType, Func<Node, T> select)
    {
        if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? shipSnap) && (owner == null || owner == ShipOwner))
            AppendLiveNodes(shipSnap, outdoors, requiredType, select, into);
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap) && (owner == null || owner == genSnap.StationName))
            AppendLiveNodes(genSnap, outdoors, requiredType, select, into);
    }

    private static void AppendLiveNodes<T>(StationAutoNav.Snapshot snap, bool outdoors,
        NodeType? requiredType, Func<Node, T> select, List<T> into)
    {
        List<int> pool = outdoors ? snap.OutdoorUsableNodeIndices : snap.UsableNodeIndices;
        for (int i = 0; i < pool.Count; i++)
        {
            Node gn = snap.Nodes[pool[i]].GraphNode;
            if (!IsNodeLive(gn)) continue;
            if (requiredType is { } expected && gn.Type != expected) continue;
            into.Add(select(gn));
        }
    }

    private static Node? FindNearestLiveNode(Vector3 worldPos, float maxDistSqr, bool structural)
    {
        Node? best = null;
        float bestSqr = maxDistSqr;
        if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? shipSnap))
            ScanNearest(shipSnap, structural, worldPos, ref best, ref bestSqr);
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap))
            ScanNearest(genSnap, structural, worldPos, ref best, ref bestSqr);
        return best;

        static void ScanNearest(StationAutoNav.Snapshot snap, bool useStructural, Vector3 target,
            ref Node? bestNode, ref float bestDistSqr)
        {
            List<int> pool = useStructural ? snap.StructuralNodeIndices : snap.UsableNodeIndices;
            for (int i = 0; i < pool.Count; i++)
            {
                Node node = snap.Nodes[pool[i]].GraphNode;
                if (!IsNodeLive(node)) continue;
                float sqr = (NodeWorld(node) - target).sqrMagnitude;
                if (sqr >= bestDistSqr) continue;
                bestDistSqr = sqr;
                bestNode = node;
            }
        }
    }

    /// <summary>
    /// The type of the node at a world position, or Ground when there is none.
    /// </summary>
    public static NodeType TypeAt(Vector3 worldPos)
    {
        return NodeAt(worldPos)?.Type ?? NodeType.Ground;
    }

    /// <summary>
    /// The owner of the nearest active node within maxDist, or null. Node owners come from
    /// room lists, floor owners from collider ancestry, and the two can name one place
    /// differently, so a wander picks its owner here.
    /// </summary>
    public static string? NearestActiveNodeOwner(Vector3 worldPos, float maxDist)
    {
        EnsureContextFresh();
        return FindNearestLiveNode(worldPos, maxDist * maxDist, structural: false)?.Owner;
    }

    /// <summary>
    /// Every active usable node in world space, into a list the caller owns and reuses.
    /// </summary>
    public static void CollectActiveNodes(List<Vector3> into)
    {
        EnsureContextFresh();
        into.Clear();
        CollectLiveNodes(into, owner: null, outdoors: false, requiredType: null, static n => NodeWorld(n));
    }

    /// <summary>
    /// Every active usable node of the given type (and owner, when non-null) in world space,
    /// into a caller-owned list. Includes generated ship and docked station nodes.
    /// </summary>
    public static void CollectActiveNodes(List<Vector3> into, string? owner, NodeType type)
    {
        EnsureContextFresh();
        into.Clear();
        CollectLiveNodes(into, owner, outdoors: type == NodeType.Outdoor, requiredType: type, static n => NodeWorld(n));
    }

    /// <summary>
    /// Distinct owners with at least one live indoor routing node, into a caller-owned list.
    /// </summary>
    public static void CollectActiveIndoorOwners(List<string> into)
    {
        EnsureContextFresh();
        into.Clear();
        if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? shipSnap) && shipSnap.UsableNodeIndices.Count > 0)
            into.Add(ShipOwner);
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap) && genSnap.UsableNodeIndices.Count > 0 &&
            !into.Contains(genSnap.StationName))
        {
            into.Add(genSnap.StationName);
        }
    }

    /// <summary>
    /// A live node as one query saw it: its position, its type, and its deck height on demand.
    /// </summary>
    internal readonly struct ActiveNode(Node node, Vector3 world)
    {
        internal readonly Vector3 World = world;

        internal NodeType Type => node.Type;
        internal int Id => node.Id;
        internal float FloorY => NodeFloorY(node, World);
    }

    /// <summary>
    /// Every active usable node with its type, into a list the caller owns and reuses.
    /// </summary>
    internal static void CollectActiveNodes(List<ActiveNode> into)
    {
        EnsureContextFresh();
        into.Clear();
        CollectLiveNodes(into, owner: null, outdoors: false, requiredType: null, static n => new ActiveNode(n, NodeWorld(n)));
    }

    /// <summary>
    /// Returns a single node in world space, or zero when the index is out of range.
    /// </summary>
    public static Vector3 GetNodeWorld(int index)
    {
        return ReadIndexedNode(index) is { } node ? NodeWorld(node) : Vector3.zero;
    }

    /// <summary>
    /// Every structural node the owner holds, index and world position.
    /// </summary>
    internal static List<(int Index, Vector3 World)> WorldNodesOf(string owner)
    {
        EnsureContextFresh();
        List<(int, Vector3)> result = [];
        int shipCount = 0;
        if (TryActiveGeneratedShip(out StationAutoNav.Snapshot? shipSnap))
        {
            shipCount = shipSnap.StructuralNodeIndices.Count;
            if (owner == ShipOwner)
            {
                for (int i = 0; i < shipCount; i++)
                {
                    StationAutoNav.GeneratedNode gn = shipSnap.Nodes[shipSnap.StructuralNodeIndices[i]];
                    result.Add((i, NodeWorld(gn.GraphNode)));
                }
                return result;
            }
        }
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap) && owner == genSnap.StationName)
        {
            for (int i = 0; i < genSnap.StructuralNodeIndices.Count; i++)
            {
                StationAutoNav.GeneratedNode gn = genSnap.Nodes[genSnap.StructuralNodeIndices[i]];
                result.Add((shipCount + i, NodeWorld(gn.GraphNode)));
            }
        }
        return result;
    }

    /// <summary>
    /// The station the player ship is docked to: the owner name its nodes carry, and its rooms.
    /// </summary>
    internal static bool TryDockedStation(out string owner, [NotNullWhen(true)] out Room[]? rooms)
    {
        owner = "";
        rooms = null;
        GameManager gm = GameManager.Instance;
        if (gm == null || gm.PlayerShip == null) return false;

        RefreshSpaceObjects();
        for (int i = 0; i < SpaceObjects.Count; i++)
        {
            SpaceObject so = SpaceObjects[i];
            string? name = SpaceObjectNames[i];
            if (so == null || name == null || so is not SpaceStation station) continue;

            Docker docker = station.Docker;
            if (docker == null || docker.DockedShip != gm.PlayerShip) continue;

            rooms = station.rooms;
            if (rooms == null) continue;

            owner = name;
            return true;
        }
        return false;
    }

    // ----------------------------------------------------------------
    // Node metadata (type / owner) for console and callers
    // ----------------------------------------------------------------

    public static NodeType GetNodeType(int index)
    {
        return ReadIndexedNode(index)?.Type ?? NodeType.Ground;
    }

    public static string? GetNodeOwner(int index)
    {
        return ReadIndexedNode(index)?.Owner;
    }

    /// <summary>
    /// True for a live generated ship or docked-station node.
    /// </summary>
    public static bool IsNodeActive(int index)
    {
        return ReadIndexedNode(index) is { } node && IsNodeLive(node);
    }

    // ----------------------------------------------------------------
    // Owners
    // ----------------------------------------------------------------

    /// <summary>
    /// The vessel a scene object belongs to: its nearest SpaceShip or SpaceObject ancestor,
    /// else the SpaceObject whose content container holds it - no station interior is
    /// under its station. docs/invariants.md#a-station-owns-its-interior-by-reference
    /// </summary>
    public static bool TryVesselOf(Transform? start, out SpaceShip? ship, out SpaceObject? spaceObject)
    {
        ship = null;
        spaceObject = null;
        for (Transform? t = start; t != null; t = t.parent)
        {
            ship = t.GetComponent<SpaceShip>();
            if (ship != null) return true;

            spaceObject = t.GetComponent<SpaceObject>();
            if (spaceObject != null) return true;
        }
        if (start == null) return false;

        RefreshSpaceObjects();
        foreach (SpaceObject so in SpaceObjects)
        {
            if (so == null) continue;

            GameObject? contentParent = so.contentParent;
            Transform? content = contentParent != null ? contentParent.transform : null;
            if (content == null || !start.IsChildOf(content)) continue;

            spaceObject = so;
            return true;
        }
        return false;
    }

    private static void RefreshSpaceObjects()
    {
        // A destroyed entry means a new scene, which the TTL alone would hide for 5 s.
        bool forced = !_spaceObjectsValid || HasDestroyedSpaceObject();
        if ((!forced && Time.time < _spaceObjectsRefreshAt) || !SceneScan.MayRescan(forced)) return;

        SpaceObjects.Clear();
        SpaceObjectNames.Clear();
        SpaceObjects.AddRange(UnityEngine.Object.FindObjectsByType<SpaceObject>());
        // Read once, so the owner scan never touches `.name`:
        // docs/invariants.md#unity-name-reads-allocate
        foreach (SpaceObject so in SpaceObjects) SpaceObjectNames.Add(so == null ? null : so.gameObject.name);
        _spaceObjectsRefreshAt = Time.time + 5f;
        _spaceObjectsValid = true;
    }

    private static bool HasDestroyedSpaceObject()
    {
        foreach (SpaceObject so in SpaceObjects)
        {
            if (so == null) return true;
        }
        return false;
    }

    // ----------------------------------------------------------------
    // Ship rooms - layout signature for editor-built ships
    // ----------------------------------------------------------------

    private static int _lastShipLayoutSig;
    private static int _shipLayoutSig;
    private static int _shipLayoutFrame = -1;

    internal static int ShipLayoutSignature()
    {
        if (_shipLayoutFrame == Time.frameCount) return _shipLayoutSig;

        _shipLayoutSig = ReadShipLayoutSignature();
        _shipLayoutFrame = Time.frameCount;
        return _shipLayoutSig;
    }

    private static int ReadShipLayoutSignature()
    {
        GameManager gm = GameManager.Instance;
        if (gm == null || gm.PlayerShip == null || gm.PlayerShip.RoomsParent == null) return 0;

        Transform rooms = gm.PlayerShip.RoomsParent;
        HashCode signature = new();
        signature.Add(rooms.GetEntityId());
        for (int i = 0; i < rooms.childCount; i++)
        {
            Transform child = rooms.GetChild(i);
            if (!child.TryGetComponent(out CustomRoom room) || !room.Enabled) continue;

            signature.Add(room.GetEntityId());
            signature.Add(child.localPosition);
            signature.Add(child.localRotation);
            signature.Add(child.localScale);
            ReadOnlyArray<RoomPart> parts = room.RoomParts;
            for (int partIndex = 0; partIndex < parts.Count; partIndex++)
            {
                RoomPart part = parts[partIndex];
                if (part == null) continue;

                ReadOnlyArray<RoomWall> walls = part.Walls;
                for (int wallIndex = 0; wallIndex < walls.Count; wallIndex++)
                {
                    RoomWall wall = walls[wallIndex];
                    if (wall == null || wall.Data == null) continue;

                    signature.Add(wall.CurrentID);
                    signature.Add(wall.Data.exposed);
                }
            }
        }
        int hash = signature.ToHashCode();
        return hash == 0 ? 1 : hash;
    }

    /// <summary>
    /// Reads the live dock membership in scene order. Only the value IDs survive the query.
    /// </summary>
    private static bool DockMembershipChanged(SpaceShip? ship)
    {
        DockedStations.Clear();
        if (ship == null) return _edgesHadShip;

        RefreshSpaceObjects();
        bool changed = !_edgesHadShip;
        foreach (SpaceObject so in SpaceObjects)
        {
            if (so is not SpaceStation station || station == null || station.Docker == null ||
                station.Docker.DockedShip != ship) continue;

            EntityId id = station.GetEntityId();
            int index = DockedStations.Count;
            changed |= index >= EdgeDocks.Count || !EdgeDocks[index].Equals(id);
            DockedStations.Add(id);
        }
        return changed || DockedStations.Count != EdgeDocks.Count;
    }

    private static void EnsureContextFresh()
    {
        GameManager gm = GameManager.Instance;
        SpaceShip? ship = gm != null ? gm.PlayerShip : null;
        bool dockChanged = DockMembershipChanged(ship);
        int layoutSig = ShipLayoutSignature();
        if (dockChanged || layoutSig != _lastShipLayoutSig)
        {
            // The dock context or the ship's rooms changed, so the scene's gate set may
            // have too - CanReachEntry probes geometry against it right after this check
            // and must not consult a stale list.
            NavProbe.InvalidateGates();
            EdgeDocks.Clear();
            EdgeDocks.AddRange(DockedStations);
            _edgesHadShip = ship != null;
            _lastShipLayoutSig = layoutSig;
            _genEdgesRev = -1;
            _shipBarriersDirty = true;
        }
    }

    // ----------------------------------------------------------------
    // Node floor heights - which deck a node belongs to
    // ----------------------------------------------------------------

    /// <summary>
    /// The deck a node stands on, which is not its own Y.
    /// All generated nodes sit exactly <see cref="NodeHoverHeight"/> above their measured floor.
    /// docs/invariants.md#floor-to-floor
    /// </summary>
    private static float NodeFloorY(Node? n, Vector3 worldPos) =>
        n != null ? worldPos.y - NodeHoverHeight : NavProbe.FloorHeight(worldPos);

    /// <summary>
    /// The deck under a node position, or a fresh probe for any other point.
    /// </summary>
    internal static float FloorAt(Vector3 worldPos) => NodeFloorY(NodeAt(worldPos), worldPos);

    // ----------------------------------------------------------------
    // A* Pathfinding over the generated edges
    // ----------------------------------------------------------------

    // How far from the NPC a node may sit and still be tried as a route entry.
    private const float MaxSeedDist = 60f;

    // How long the final straight walk to the goal may be - roughly one room wide.
    // Never the same number as MaxSeedDist:
    // docs/invariants.md#seed-radius-is-not-finish-length
    private const float MaxGoalFinishDist = 6f;

    // Anti-backtrack: a node the NPC just departed loses near-ties as the entry.
    private const float BacktrackRadius = 1.5f;
    // How near a position must be to count as that node, for avoidEntry - not
    // BacktrackRadius: docs/invariants.md#avoid-entry-bars-the-whole-search
    private const float AvoidEntryRadius = 0.5f;
    private const float BacktrackPenalty = 3f;
    // Same deck when the floors under two points are this close. The rule most often
    // deleted by accident: docs/invariants.md#entry-seeds-on-own-deck
    // Ceiling on the value: docs/invariants.md#same-level-tolerance-ceiling
    private const float SameLevelDeltaY = 0.5f;
    // The one exception: a Stair node may be entered off-level, but only from
    // right at its foot - not "I can see a tread from across the room".
    private const float StairSeedRadius = 2.5f;
    // ...and only over ground that does not break by more than this on the way.
    // docs/invariants.md#an-entry-must-be-walkable-not-merely-visible
    private const float StairEntryGroundStep = 0.8f;

    // Arm's-length entry with no line of sight: the chord to a node the NPC is
    // practically standing on is often broken by its own body. Measured flat,
    // because the marker can be a metre overhead and still be at its feet.
    private const float SeedCloseDist = 1.25f;
    private const float SeedCloseDeltaY = 0.5f;

    // Height is charged this many times its length when scoring how near a node is
    // to the goal. A node one deck below the player is not "close" just because it
    // sits under their feet - getting there still needs a staircase.
    private const float VerticalCostFactor = 4f;
    // Tie-break weight for route length when no node has a clear finish: pick the
    // node nearest the goal, preferring cheap routes among equally near ones.
    private const float ApproachRouteWeight = 0.1f;
    // How much nearer the goal such a node must get the NPC before the detour to
    // it is worth planning at all.
    private const float ApproachMinGain = 1.5f;

    // FindPathCore's working sets, cleared per call. Main thread only, and FindPath never calls itself (_inFindPath).
    private static readonly Dictionary<int, (Vector3 Position, float FloorY)> PathNodes = [];
    private static readonly HashSet<int> PathExcluded = [];
    private static readonly List<SeedCandidate> PathCandidates = [];
    private static readonly List<int> PathOpen = [];
    private static readonly HashSet<int> PathInOpen = [];
    private static readonly HashSet<int> PathClosed = [];
    private static readonly Dictionary<int, int> PathCameFrom = [];
    private static readonly Dictionary<int, float> PathG = [];
    private static readonly Dictionary<int, float> PathF = [];
    private static readonly List<int> PathChain = [];
    // Level-2 traces, built in one pass instead of a string per seed.
    private static readonly StringBuilder SeedTrace = new();
    private static readonly StringBuilder RejectTrace = new();
    private static bool _inFindPath;
    private static int _searchFrame = -1;
    private static bool _reentryWarned;

    /// <summary>
    /// "How near is this node to the goal", for the finish and the approach.
    /// Elevation-aware (VerticalCostFactor) and deck-to-deck, because raw Ys here
    /// come from three different bases. docs/invariants.md#floor-to-floor
    /// </summary>
    private static float GoalCost(Vector3 from, float fromFloorY, Vector3 to, float toFloorY)
    {
        float flat = new Vector2(to.x - from.x, to.z - from.z).magnitude;
        return flat + Mathf.Abs(toFloorY - fromFloorY) * VerticalCostFactor;
    }

    /// <summary>
    /// The rule for whether the NPC may walk straight at a route entry.
    /// Seeding and path commitment must both come through here:
    /// docs/invariants.md#one-entry-predicate
    /// </summary>
    public static bool CanReachEntry(Vector3 start, Vector3 waypoint)
    {
        EnsureContextFresh();
        Node? node = NodeAt(waypoint);
        // start is a floor point - re-probing it is how the caller's answer got
        // thrown away. docs/invariants.md#the-start-point-is-already-a-floor
        return CanReachEntry(start, start.y, waypoint, NodeFloorY(node, waypoint), node);
    }

    private static bool CanReachEntry(Vector3 start, float startFloorY, Vector3 waypoint,
        float waypointFloorY, Node? node)
    {
        if (IsWithinArmsReach(start, startFloorY, waypoint, waypointFloorY))
        {
            if (node == null) return true;
            StationAutoNav.Snapshot? closeSnap = FindGeneratedSnapshotForNode(node.Id);
            if (closeSnap == null) return true;
            return GeneratedEntryClear(closeSnap, start, new Vector3(waypoint.x, waypointFloorY, waypoint.z));
        }

        float allowedDeltaY = EntryDeltaYAllowance(start, startFloorY, waypoint, waypointFloorY, node);
        if (allowedDeltaY <= 0f || !NavProbe.ThinLos(start, waypoint, allowedDeltaY)) return false;

        // An off-level (stair) entry needs more than a sight line:
        // docs/invariants.md#an-entry-must-be-walkable-not-merely-visible
        if (Mathf.Abs(waypointFloorY - startFloorY) <= SameLevelDeltaY)
        {
            if (node == null) return true;
            StationAutoNav.Snapshot? genSnap = FindGeneratedSnapshotForNode(node.Id);
            if (genSnap == null) return true;
            return GeneratedEntryClear(genSnap, start, new Vector3(waypoint.x, waypointFloorY, waypoint.z));
        }
        // Two ways a stairwell defeats an eye-height sight line, and one test each:
        // an open well the line dips through, and a wall or railing it looks over.
        return NavProbe.GroundIsContinuous(start, waypoint, StairEntryGroundStep) &&
               NavProbe.WalkLos(start, waypoint, allowedDeltaY);
    }

    /// <summary>
    /// How much height change this entry may span, or 0 when the node is not on
    /// the NPC's deck and may not be entered directly.
    /// </summary>
    private static float EntryDeltaYAllowance(Vector3 start, float startFloorY, Vector3 waypoint,
        float waypointFloorY, Node? node)
    {
        float deltaY = Mathf.Abs(waypointFloorY - startFloorY);
        if (deltaY <= SameLevelDeltaY) return SameLevelDeltaY;

        // Standing at the foot (or head) of a flight of steps.
        if (node?.Type == NodeType.Stair && deltaY <= MaxStairDeltaY)
        {
            float flat = new Vector2(waypoint.x - start.x, waypoint.z - start.z).magnitude;
            if (flat <= StairSeedRadius) return MaxStairDeltaY;
        }
        return 0f;
    }

    /// <summary>
    /// The no-line-of-sight half of CanReachEntry, split out so the seeding loop can
    /// reuse the ThinLos result it already has instead of probing every candidate twice.
    /// </summary>
    private static bool IsWithinArmsReach(Vector3 start, float startFloorY, Vector3 waypoint,
        float waypointFloorY)
    {
        float flat = new Vector2(waypoint.x - start.x, waypoint.z - start.z).magnitude;
        return flat <= SeedCloseDist && Mathf.Abs(waypointFloorY - startFloorY) <= SeedCloseDeltaY;
    }

    /// <summary>
    /// Could the NPC step onto this waypoint's deck from where it is standing at
    /// all? Not "is the route clear" - just whether the two are within one flight of
    /// each other. A plan whose next waypoint fails this was made somewhere else.
    /// docs/invariants.md#a-stale-plan-is-worse-than-none
    /// </summary>
    public static bool WaypointIsOnAReachableDeck(Vector3 start, Vector3 waypoint)
    {
        return Mathf.Abs(NodeFloorY(NodeAt(waypoint), waypoint) - start.y) <= MaxStairDeltaY;
    }

    /// <summary>
    /// The active node standing at a world position (within half a metre), or null.
    /// Route waypoints are node positions, so this recovers a waypoint's node type.
    /// </summary>
    private static Node? NodeAt(Vector3 worldPos)
    {
        EnsureContextFresh();
        return FindNearestLiveNode(worldPos, 0.25f, structural: true);
    }

    /// <summary>
    /// True when a world position is one of the active graph's nodes, i.e. a route
    /// waypoint the NPC can meaningfully remember having left (as opposed to the
    /// plan's own inserted start point).
    /// </summary>
    internal static bool IsNodePosition(Vector3 worldPos) => NodeAt(worldPos) != null;

    /// <summary>
    /// Plans a route. cameFromPos penalizes entry near the node just departed;
    /// avoidEntry bars a waypoint from the whole search. docs/navigation.md §4,
    /// docs/invariants.md#avoid-entry-bars-the-whole-search. `mayGoOutside` is what lets the
    /// route enter <see cref="NodeType.Outdoor"/> nodes (or finish straight across an airlock
    /// gate); every default caller stays inside. docs/navigation.md#node-types
    /// </summary>
    public static NavPath? FindPath(Vector3 start, Vector3 end, Vector3? cameFromPos = null,
        Vector3? avoidEntry = null, bool mayGoOutside = false)
        => FindPathGuarded(start, end, cameFromPos, avoidEntry, mayGoOutside);

    /// <summary>
    /// The 1.0.0 signature, kept so mods built against it still load: docs/api.md#9-changing-the-api
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static NavPath? FindPath(Vector3 start, Vector3 end, Vector3? cameFromPos, Vector3? avoidEntry)
        => FindPathGuarded(start, end, cameFromPos, avoidEntry, false);

    private static NavPath? FindPathGuarded(Vector3 start, Vector3 end, Vector3? cameFromPos, Vector3? avoidEntry, bool mayGoOutside)
    {
        // The working sets are shared; a nested search would clear the outer one's.
        if (_inFindPath)
        {
            if (!_reentryWarned) NpcLog.Log.LogError("[nav] FindPath called from inside FindPath - no plan");
            _reentryWarned = true;
            return null;
        }
        _inFindPath = true;
        _searchFrame = Time.frameCount;
        try
        {
            NavPath? plan = FindPathCore(start, end, cameFromPos, avoidEntry, mayGoOutside);
            if (plan != null || avoidEntry is not { } barred) return plan;

            // No route around the barred waypoint: go through it rather than have no plan.
            // docs/invariants.md#a-barred-waypoint-is-a-preference-not-a-wall
            plan = FindPathCore(start, end, cameFromPos, null, mayGoOutside);
            if (plan != null && NpcLog.Level >= 2)
            {
                NpcLog.Log.LogInfo(
                    $"[nav] FindPath: no route avoids {barred:0.0} - going through it instead");
            }
            return plan;
        }
        finally
        {
            _inFindPath = false;
        }
    }

    private static NavPath? FindPathCore(Vector3 start, Vector3 end, Vector3? cameFromPos,
        Vector3? avoidEntry, bool mayGoOutside)
    {
        LastPathBlockedByDoor = false;
        EnsureContextFresh();

        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        StationAutoNav.Snapshot? shipSnap = TryActiveGeneratedShip(out StationAutoNav.Snapshot? activeShip)
            ? activeShip
            : null;
        if (genSnap == null && shipSnap == null) return null;

        EnsureGeneratedEdges(genSnap, shipSnap);
        if (GeneratedEdges.Count == 0) return null;

        bool debug = NpcLog.Level >= 2;

        // Fresh world positions each call
        // (docs/invariants.md#never-cache-node-world-positions), plus the deck each
        // node stands on - every height test below is made between floors.
        var pathNodes = PathNodes;
        pathNodes.Clear();
        if (shipSnap != null) AddSnapshotToPathNodes(shipSnap, pathNodes);
        if (genSnap != null) AddSnapshotToPathNodes(genSnap, pathNodes);

        // `start` is already a floor point; never re-probe it.
        // docs/invariants.md#the-start-point-is-already-a-floor
        float startFloorY = start.y;
        float endFloorY = NodeFloorY(NodeAt(end), end);
        Vector3 endFeet = new(end.x, endFloorY, end.z);
        StationAutoNav.Snapshot? generatedFinish = IsGeneratedStationGoal(genSnap, endFeet) ? genSnap : null;

        // A short, validated walk: take it. The finish leg's own predicate, anchored
        // at the NPC. docs/invariants.md#a-clear-short-goal-beats-the-graph. Not across
        // an airlock gate for a walk that may not go outside, or an NPC would step
        // through an open outer door to a nearby goal without the graph ever routing it.
        if ((start - end).sqrMagnitude <= MaxGoalFinishDist * MaxGoalFinishDist &&
            Mathf.Abs(endFloorY - startFloorY) <= SameLevelDeltaY &&
            !DoorBlocks(start, end) &&
            !AirlockBlocks(start, end, mayGoOutside) &&
            (generatedFinish == null || GeneratedFinishClear(generatedFinish, start, endFeet)) &&
            HasLineOfSight(start, end, SameLevelDeltaY))
        {
            if (debug)
            {
                NpcLog.Log.LogInfo(
                    $"[nav] FindPath: goal is {Vector3.Distance(start, end):0.0}m and clear - walking straight there");
            }

            return new NavPath([end], [false], [endFloorY]);
        }

        // Every node within MaxSeedDist is an entry candidate, probed only when A* would expand it
        // next, so one that cannot beat a finish already found is never probed. docs/navigation.md#4-a-findpath
        // avoidEntry is barred from the whole search: docs/invariants.md#avoid-entry-bars-the-whole-search
        HashSet<int>? excluded = null;
        if (avoidEntry is { } entryToAvoid)
        {
            foreach ((int id, var node) in pathNodes)
            {
                if ((node.Position - entryToAvoid).sqrMagnitude < AvoidEntryRadius * AvoidEntryRadius)
                {
                    if (excluded == null)
                    {
                        excluded = PathExcluded;
                        excluded.Clear();
                    }
                    excluded.Add(id);
                }
            }
        }

        List<SeedCandidate> candidates = PathCandidates;
        candidates.Clear();
        foreach ((int id, (Vector3 position, float floorY)) in pathNodes)
        {
            if (excluded != null && excluded.Contains(id)) continue;
            if (!mayGoOutside && NodeById(id)?.Type == NodeType.Outdoor) continue;

            float d = Vector3.Distance(start, position);
            if (d > MaxSeedDist) continue;

            float g = SeedCost(start, startFloorY, position, floorY, cameFromPos);
            candidates.Add(new SeedCandidate(id, d, g, g + Vector3.Distance(position, end)));
        }
        candidates.Sort();
        int nextCandidate = 0;
        int probed = 0;
        int seeds = 0;
        bool fellBack = false;
        StringBuilder seedTrace = SeedTrace.Clear();
        StringBuilder rejectTrace = RejectTrace.Clear();
        int rejectsShown = 0;

        List<int> openSet = PathOpen;
        HashSet<int> inOpen = PathInOpen;
        HashSet<int> closedSet = PathClosed;
        Dictionary<int, int> cameFrom = PathCameFrom;
        Dictionary<int, float> gScore = PathG;
        Dictionary<int, float> fScore = PathF;
        openSet.Clear();
        inOpen.Clear();
        closedSet.Clear();
        cameFrom.Clear();
        gScore.Clear();
        fScore.Clear();

        // The search does not stop at the first node that can see the goal - that
        // let a backward node with a lucky view steal the route from the forward one.
        int? goalId = null;
        float bestTotal = float.MaxValue;
        // Best-effort finish: the expanded node that gets nearest the goal without
        // a clear walk to it. The route ends there and the NPC replans on arrival.
        int? approachId = null;
        float bestApproach = float.MaxValue;
        float startGoalCost = GoalCost(start, startFloorY, end, endFloorY) - ApproachMinGain;
        while (true)
        {
            int currentIdx = -1;
            int currentId = 0;
            float currentF = float.MaxValue;
            for (int oi = 0; oi < openSet.Count; oi++)
            {
                int id = openSet[oi];
                float f = fScore[id];
                if (f < currentF)
                {
                    currentF = f;
                    currentId = id;
                    currentIdx = oi;
                }
            }

            // The next candidate would be expanded before `current`: probe it now.
            if (nextCandidate < candidates.Count && candidates[nextCandidate].F <= currentF)
            {
                SeedCandidate c = candidates[nextCandidate++];
                // Already reached at least as cheaply through the graph: the probe cannot change the route.
                if (closedSet.Contains(c.Id) || (gScore.TryGetValue(c.Id, out float known) && known <= c.G)) continue;

                probed++;
                (Vector3 candidateWorld, float candidateFloorY) = pathNodes[c.Id];
                string? reject = null;
                if (DoorBlocks(start, candidateWorld))
                {
                    reject = "door";
                }
                else if (!CanReachEntry(start, startFloorY, candidateWorld, candidateFloorY, NodeById(c.Id)))
                {
                    reject = Mathf.Abs(candidateFloorY - startFloorY) > SameLevelDeltaY ? "deck" : "los";
                }

                if (reject != null)
                {
                    if (debug && rejectsShown < 5)
                    {
                        rejectsShown++;
                        rejectTrace.Append($" #{c.Id}({c.Dist:0.0}m,")
                            .Append($"{candidateFloorY - startFloorY:+0.0;-0.0;0.0}y,{reject})");
                    }
                    continue;
                }

                seeds++;
                if (debug)
                {
                    seedTrace.Append($" #{c.Id}({c.Dist:0.0}m, {candidateFloorY - startFloorY:+0.0;-0.0;0.0}y)");
                }
                cameFrom.Remove(c.Id);
                gScore[c.Id] = c.G;
                fScore[c.Id] = c.F;
                if (inOpen.Add(c.Id)) openSet.Add(c.Id);
                continue;
            }

            if (currentIdx < 0)
            {
                if (seeds > 0 || fellBack) break;

                fellBack = true;
                if (debug) LogSeeds(candidates.Count, probed, seeds, startFloorY, seedTrace, rejectTrace);
                if (!TryFallbackEntry(start, startFloorY, cameFromPos, excluded, mayGoOutside, pathNodes, genSnap, shipSnap,
                        out int fallback, out float fallbackG))
                {
                    break;
                }

                if (debug)
                {
                    NpcLog.Log.LogInfo(
                        $"[nav] FindPath: no clear entry seed, falling back to nearest active node #{fallback}");
                }
                if (inOpen.Add(fallback)) openSet.Add(fallback);
                gScore[fallback] = fallbackG;
                fScore[fallback] = fallbackG + Vector3.Distance(pathNodes[fallback].Position, end);
                continue;
            }

            // Can we walk the last stretch directly from here? Probed and length capped.
            (Vector3 currentPosition, float currentFloorY) = pathNodes[currentId];
            float currentG = gScore[currentId];
            float currentGoalCost = GoalCost(currentPosition, currentFloorY, end, endFloorY);
            if ((currentPosition - end).sqrMagnitude <= MaxGoalFinishDist * MaxGoalFinishDist)
            {
                float total = currentG + currentGoalCost;
                if (total < bestTotal && !DoorBlocks(currentPosition, end) &&
                    !AirlockBlocks(currentPosition, end, mayGoOutside) &&
                    (generatedFinish == null || GeneratedFinishClear(generatedFinish,
                        new Vector3(currentPosition.x, currentFloorY, currentPosition.z), endFeet)) &&
                    HasLineOfSight(currentPosition, end, SameLevelDeltaY))
                {
                    bestTotal = total;
                    goalId = currentId;
                }
            }

            float approach = currentGoalCost + currentG * ApproachRouteWeight;
            if (approach < bestApproach && currentGoalCost < startGoalCost)
            {
                bestApproach = approach;
                approachId = currentId;
            }

            int lastIdx = openSet.Count - 1;
            openSet[currentIdx] = openSet[lastIdx];
            openSet.RemoveAt(lastIdx);
            inOpen.Remove(currentId);
            closedSet.Add(currentId);

            // Optimal stop: f is a lower bound for any route through an unexpanded
            // node or unprobed candidate, so once bestTotal is at or below every remaining f, nothing wins.
            if (bestTotal < float.MaxValue)
            {
                float minF = nextCandidate < candidates.Count ? candidates[nextCandidate].F : float.MaxValue;
                for (int oi = 0; oi < openSet.Count; oi++)
                {
                    float f = fScore[openSet[oi]];
                    if (f < minF) minF = f;
                }
                if (minF >= bestTotal) break;
            }

            if (!GeneratedEdges.TryGetValue(currentId, out List<Edge>? genEdges)) continue;

            for (int ei = 0; ei < genEdges.Count; ei++)
            {
                Edge e = genEdges[ei];
                if (closedSet.Contains(e.To) || !pathNodes.TryGetValue(e.To, out var destination)) continue;

                if (excluded != null && excluded.Contains(e.To)) continue;
                // Links are filtered too: their LOS exemption is about sight lines, and a
                // locked door is not one. docs/invariants.md#locked-doors-block-edges
                bool blocked = e.Gates != null
                    ? RejectGeneratedLink(currentId, e, currentPosition, destination.Position)
                    : DoorBlocks(currentPosition, destination.Position);
                if (blocked) continue;
                // An Outdoor node is entered only by a walk allowed outside.
                // docs/navigation.md#node-types
                if (!mayGoOutside && NodeById(e.To)?.Type == NodeType.Outdoor) continue;

                float tentative = currentG + e.Cost;
                if (gScore.TryGetValue(e.To, out float oldG) && tentative >= oldG) continue;

                cameFrom[e.To] = currentId;
                gScore[e.To] = tentative;
                fScore[e.To] = tentative + Vector3.Distance(destination.Position, end);
                if (inOpen.Add(e.To)) openSet.Add(e.To);
            }
        }
        if (debug && !fellBack) LogSeeds(candidates.Count, probed, seeds, startFloorY, seedTrace, rejectTrace);

        // Only a validated finish may append the goal as a waypoint; an approach
        // must not, or it recreates the beeline the finish cap exists to prevent.
        bool finishesAtGoal = goalId.HasValue;
        if ((finishesAtGoal ? goalId : approachId) is not { } targetGoalId)
        {
            if (debug)
            {
                NpcLog.Log.LogInfo(
                    "[nav] FindPath failed: no node reachable from the start");
            }

            return null;
        }

        // Reconstruct path as a node-id chain so we can look up edge kinds.
        List<int> nodeChain = PathChain;
        nodeChain.Clear();
        int cur = targetGoalId;
        nodeChain.Add(cur);
        while (cameFrom.TryGetValue(cur, out int prev))
        {
            cur = prev;
            nodeChain.Add(cur);
        }
        nodeChain.Reverse();
        if (genSnap != null && nodeChain.Count >= 2)
        {
            SmoothGeneratedNodeChain(genSnap, start, startFloorY, mayGoOutside, pathNodes, nodeChain);
        }

        if (debug)
        {
            StringBuilder chain = SeedTrace.Clear();
            foreach (int id in nodeChain)
            {
                chain.Append(chain.Length > 0 ? " -> " : "").Append('#').Append(id)
                    .Append(NodeById(id)?.Type == NodeType.Stair ? "(stair)" : "");
            }
            string cameFromText = cameFromPos is { } prevPos
                ? prevPos.ToString("0.0", CultureInfo.InvariantCulture)
                : "none";
            string avoidText = avoidEntry is { } avoided ? $", avoiding {avoided:0.0}" : "";
            NpcLog.Log.LogInfo(
                finishesAtGoal
                    ? $"[nav] FindPath: total {bestTotal:0.0}m via {chain} -> goal, cameFrom={cameFromText}{avoidText}"
                    : $"[nav] FindPath: no clear finish - approaching via {chain} " +
                      $"({GoalCost(pathNodes[targetGoalId].Position, pathNodes[targetGoalId].FloorY, end, endFloorY):0.0}m of goal cost left), " +
                      $"cameFrom={cameFromText}{avoidText}");
        }

        // Build waypoints and the parallel forced[] and deck arrays.
        // forced[i] = true when the edge arriving at waypoint i is a graph link.
        // Own the result's storage so later searches cannot change a plan the caller kept.
        bool includeStart = (start - pathNodes[nodeChain[0]].Position).sqrMagnitude > 0.25f;
        bool includeFinish = finishesAtGoal && (end - pathNodes[targetGoalId].Position).sqrMagnitude > 0.25f;
        int count = nodeChain.Count + (includeStart ? 1 : 0) + (includeFinish ? 1 : 0);
        List<Vector3> waypoints = new NavPath.SearchWaypoints(count, !finishesAtGoal);
        bool[] forced = new bool[count];
        float[] decks = new float[count];

        if (includeStart)
        {
            waypoints.Add(start);
            decks[0] = startFloorY;
        }

        for (int ni = 0; ni < nodeChain.Count; ni++)
        {
            int nodeId = nodeChain[ni];
            int index = waypoints.Count;
            (Vector3 position, float deck) = pathNodes[nodeId];
            waypoints.Add(position);
            decks[index] = deck;

            // Forced: a link arrives here (every graph edge is one), or this is an
            // off-level Stair entry the seeder already accepted.
            // docs/invariants.md#a-stair-entry-is-committed-once-taken
            forced[index] = ni > 0 ||
                            (NodeById(nodeId)?.Type == NodeType.Stair &&
                             Mathf.Abs(deck - startFloorY) > SameLevelDeltaY);
        }

        if (includeFinish)
        {
            waypoints.Add(end);
            decks[^1] = endFloorY;
        }

        return new NavPath(waypoints, forced, decks);
    }

    private static void LogSeeds(int candidateCount, int probed, int seeds, float startFloorY,
        StringBuilder seedTrace, StringBuilder rejectTrace)
    {
        NpcLog.Log.LogInfo(
            $"[nav] FindPath: {candidateCount} candidates in range, {probed} probed, {seeds} visible entry seeds " +
            $"(start floor {startFloorY:0.00}):{seedTrace}" +
            (rejectTrace.Length > 0 ? $" | rejected:{rejectTrace}" : ""));
    }

    private static void AddSnapshotToPathNodes(StationAutoNav.Snapshot snap,
        Dictionary<int, (Vector3 Position, float FloorY)> pathNodes)
    {
        for (int i = 0; i < snap.StructuralNodeIndices.Count; i++)
        {
            Node n = snap.Nodes[snap.StructuralNodeIndices[i]].GraphNode;
            if (!IsNodeLive(n)) continue;
            Vector3 w = NodeWorld(n);
            pathNodes[n.Id] = (w, w.y - NodeHoverHeight);
        }
    }

    /// <summary>
    /// A route entry's starting cost. Elevation-aware: charging the climb makes the NPC enter at
    /// the foot of the stairs instead of scrabbling at the tread beside it.
    /// </summary>
    private static float SeedCost(Vector3 start, float startFloorY, Vector3 nodeWorld, float nodeFloorY,
        Vector3? cameFromPos)
    {
        float cost = GoalCost(start, startFloorY, nodeWorld, nodeFloorY);
        // docs/invariants.md#fallback-respects-backtrack
        if (cameFromPos is { } previousPosition &&
            (nodeWorld - previousPosition).sqrMagnitude < BacktrackRadius * BacktrackRadius)
        {
            cost += BacktrackPenalty;
        }
        return cost;
    }

    /// <summary>
    /// No entry passed: the nearest active usable generated node within 6 m on the same deck.
    /// Ranked by GoalCost so the fallback cannot undo the level restriction seeding just applied.
    /// </summary>
    private static bool TryFallbackEntry(Vector3 start, float startFloorY, Vector3? cameFromPos,
        HashSet<int>? excluded, bool mayGoOutside, Dictionary<int, (Vector3 Position, float FloorY)> pathNodes,
        StationAutoNav.Snapshot? genSnap, StationAutoNav.Snapshot? shipSnap, out int nearest, out float cost)
    {
        bool found = false;
        nearest = 0;
        cost = float.MaxValue;
        foreach ((int id, (Vector3 position, float floorY)) in pathNodes)
        {
            Node? n = NodeById(id);
            if (n == null || !IsNodeLive(n)) continue;
            if (!mayGoOutside && n.Type == NodeType.Outdoor) continue;

            bool usable = (genSnap != null && IsUsableGeneratedNode(genSnap, n.Id, mayGoOutside)) ||
                          (shipSnap != null && IsUsableGeneratedNode(shipSnap, n.Id, mayGoOutside));
            if (!usable) continue;
            if (Mathf.Abs(floorY - startFloorY) > SameLevelDeltaY) continue;
            if ((position - start).sqrMagnitude > 6f * 6f) continue;

            if (excluded != null && excluded.Contains(id)) continue;

            if (DoorBlocks(start, position)) continue;

            float c = SeedCost(start, startFloorY, position, floorY, cameFromPos);
            if (c < cost)
            {
                cost = c;
                nearest = id;
                found = true;
            }
        }
        return found;
    }

    /// <summary>
    /// Valid after EnsureGeneratedEdges.
    /// </summary>
    private static Node? NodeById(int id) => GeneratedNodesById.GetValueOrDefault(id);

    /// <summary>
    /// Endpoint check, for the short clear goal and the finish leg: a climb cap, a thin line of sight,
    /// and a walkable line at knee height - an eye-height line flies over a railing.
    /// docs/invariants.md#an-endpoint-must-be-walkable-not-merely-visible
    /// </summary>
    private static bool HasLineOfSight(Vector3 a, Vector3 b, float maxDeltaY)
    {
        return NavProbe.ThinLos(a, b, maxDeltaY) && NavProbe.WalkLos(a, b, maxDeltaY);
    }
}
