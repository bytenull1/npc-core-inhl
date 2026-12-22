using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.InputSystem.Utilities;

namespace NPC.Core.Navigation;

/// <summary>
/// Hand-placed navigation nodes, stored per owner ("ship", "world", or a station
/// name) in that owner's local space, which is what keeps them valid across
/// flight, docking and saves. See docs/navigation.md.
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
        /// <summary>
        /// Came from the graph shipped inside the DLL, so it is not written to the
        /// user's file and a mod update may replace it. docs/navigation.md
        /// </summary>
        public bool Bundled;
        public Transform? TemplateTransform;
    }

    private sealed class ManualLink(int a, int b)
    {
        public readonly int A = a;
        public readonly int B = b;
    }

    private readonly struct Edge(int to, float cost, Gate[]? gates = null, Docker? dock = null)
    {
        public readonly int To = to;
        public readonly float Cost = cost;
        public readonly Gate[]? Gates = gates;
        public readonly Docker? Dock = dock;
    }

    // A route entry candidate: its distance, its seed cost and the A* f it would enter with.
    private readonly struct SeedCandidate(int id, float dist, float g, float f)
    {
        public readonly int Id = id;
        public readonly float Dist = dist;
        public readonly float G = g;
        public readonly float F = f;
    }

    private static readonly List<Node> Nodes = [];
    private static readonly List<ManualLink> ManualLinks = [];
    private static readonly Dictionary<string, uint> OwnerIds = [];
    /// <summary>
    /// Owners the player has taken over from the bundled graph.
    /// </summary>
    private static readonly HashSet<string> ForkedOwners = [];
    /// <summary>
    /// Every node id in the graph, so the two files cannot end up sharing one.
    /// </summary>
    private static readonly HashSet<int> UsedIds = [];
    private static bool _hasBundledNodes;
    /// <summary>
    /// New user nodes are numbered from here, so a later bundle update can add ids
    /// of its own without ever colliding with something the player placed.
    /// </summary>
    private const int UserIdBase = 100000;
    private static int _nextId = 1;
    private static bool _loaded = false;
    private static bool _needsLegacyShipBackup;
    private static bool _needsFuelStationBackup;
    private static bool _fuelStationAnchorKnown = true;
    private static bool _dirty = false;
    private static float _lastSaveAt = 0f;

    // Cached adjacency lists over active nodes (node id -> outgoing edges).
    private static Dictionary<int, List<Edge>>? _edges = null;
    // Node id -> node, rebuilt with the edge cache. A duplicated id resolves to the first
    // node, as the linear scan this replaced did.
    private static readonly Dictionary<int, Node> NodesById = [];
    private static readonly List<(string Owner, int Start, int End)> AuthoredNodeRuns = [];
    private static bool _edgesDirty = true;
    private static readonly List<EntityId> DockedStations = [];
    private static readonly List<EntityId> EdgeDocks = [];
    private static bool _edgesHadShip;

    // Node id -> how far the marker floats above the floor underneath it, and when that was taken.
    // See NodeFloorY for why the hover is cached rather than the floor height.
    private static readonly Dictionary<int, HoverSample> NodeHover = [];
    /// <summary>
    /// Survives the TTL and every edge rebuild: the last hover actually measured for
    /// a node, used when the floor under it cannot be probed at all.
    /// </summary>
    private static readonly Dictionary<int, float> LastKnownHover = [];
    private static float _typicalHover;
    private static int _typicalHoverAt = -1;
    // Per node: older than this, the hover is probed again, at most HoverReprobesPerFrame a frame.
    private const float NodeHoverTtl = 3f;
    private const int HoverReprobesPerFrame = 16;
    private static int _reprobeFrame = -1;
    private static int _reprobes;

    private readonly struct HoverSample(float hover, float at)
    {
        public readonly float Hover = hover;
        public readonly float At = at;
    }

    // Scene cache of every SpaceObject (stations, derelicts) for owner resolution.
    private static readonly List<SpaceObject> SpaceObjects = [];
    private static readonly List<string?> SpaceObjectNames = [];
    private static float _spaceObjectsRefreshAt = 0f;
    private static bool _spaceObjectsValid = false;

    private static string RoutesDir => Path.Combine(BepInEx.Paths.ConfigPath, "NPC.Core");
    /// <summary>
    /// Where YourBuddy kept the graph before NPC.Core existed; read once, never written or deleted.
    /// </summary>
    private static string LegacyGraphPath => Path.Combine(BepInEx.Paths.ConfigPath, "YourBuddyRoutes", "nodegraph.json");
    /// <summary>
    /// The player's own graph. Only F6 and the autosave ever write it.
    /// </summary>
    private static string GraphPath => Path.Combine(RoutesDir, "nodegraph.json");
    /// <summary>
    /// A cache of the graph inside the DLL, rewritten whenever the mod ships a newer
    /// one. Never user data - editing it is pointless, it is overwritten.
    /// </summary>
    private static string BundledGraphPath => Path.Combine(RoutesDir, "nodegraph.bundled.json");
    private const string BundledResourceName = "NPC.Core.Resources.nodegraph.bundled.json";

    /// <summary>Authored nodes followed by the current generated ship waypoints.</summary>
    public static int NodeCount
    {
        get
        {
            EnsureLoaded();
            RefreshIndexedShipWaypoints();
            int count = Nodes.Count + TemplateNodes.Count;
            if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap))
                count += genSnap.StructuralNodeIndices.Count;
            return count;
        }
    }

    internal static int AuthoredNodeCount
    {
        get { EnsureLoaded(); return Nodes.Count; }
    }

    private static Node? ReadIndexedNode(int index)
    {
        if (index < 0) return null;

        EnsureLoaded();
        if (index < Nodes.Count) return Nodes[index];

        RefreshIndexedShipWaypoints();
        int templateIndex = index - Nodes.Count;
        if (templateIndex < TemplateNodes.Count) return TemplateNodes[templateIndex];
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap))
            return GeneratedNodeAtIndex(genSnap, templateIndex - TemplateNodes.Count);
        return null;
    }

    private static void RefreshIndexedShipWaypoints()
    {
        // The indexed view depends on ship layout, so graph readers can loop without scanning docks.
        if (ShipLayoutSignature() != _lastShipLayoutSig) EnsureEdgesFresh();
    }

    private static bool ValidIndex(int index)
    {
        return index >= 0 && index < Nodes.Count;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;

        _loaded = true;

        ImportLegacyGraph();
        NodeGraphFile? user = ReadGraphFile(GraphPath, "nodegraph.json");
        // An owner the user has nodes for counts as forked even without the marker,
        // so a graph written before the bundle existed is never merged into.
        if (user != null)
        {
            if (user.Forked != null) ForkedOwners.UnionWith(user.Forked);

            if (user.Graphs != null)
            {
                foreach (GraphFile? g in user.Graphs)
                {
                    if (g?.Entries is { Count: > 0 })
                    {
                        ForkedOwners.Add(OwnerNameOf(g));
                    }
                }
            }
            // Ship waypoints are generated in memory from installed rooms, never saved or forked.
            _needsLegacyShipBackup = ForkedOwners.Remove(ShipOwner);
        }

        NodeGraphFile? bundled = LoadBundled();
        if (user != null) CheckFuelStationAnchor(user, bundled);
        if (bundled != null && NpcCorePlugin.UseBundledGraph) Ingest(bundled, true);

        if (user != null) Ingest(user, false);

        // Keep links to shipped station nodes even while BundledGraph is disabled, so toggling
        // it off does not strip valid cross-links on save.
        // An unreadable bundle cannot prove that an endpoint has been retired.
        int dropped = bundled != null ? PruneDanglingLinks(bundled) : 0;
        if (dropped > 0)
        {
            NpcLog.Log.LogInfo($"[nav] Dropped {dropped} dangling link(s) to removed nodes");
        }

        _edgesDirty = true;
    }

    /// <summary>
    /// A player who edited the graph under YourBuddy keeps their nodes: the old file is copied here
    /// once, while this folder has none. docs/navigation.md#where-the-nodes-come-from
    /// </summary>
    private static void ImportLegacyGraph()
    {
        try
        {
            if (File.Exists(GraphPath) || !File.Exists(LegacyGraphPath)) return;

            Directory.CreateDirectory(RoutesDir);
            File.Copy(LegacyGraphPath, GraphPath);
            NpcLog.Log.LogInfo("[nav] Copied your node graph from " + LegacyGraphPath + " to " + GraphPath +
                               "; the old file is left as it was");
        }
        catch (Exception ex)
        {
            NpcLog.Log.LogWarning("[nav] Could not copy your node graph from " + LegacyGraphPath + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Owners come out of the file as names; an empty one is the world container.
    /// </summary>
    private static string OwnerNameOf(GraphFile g) =>
        string.IsNullOrEmpty(g.Owner) ? WorldOwner : g.Owner;

    private static NodeGraphFile? ReadGraphFile(string path, string label)
    {
        try
        {
            if (!File.Exists(path)) return null;

            NodeGraphFile? data = ParseGraphFile(File.ReadAllText(path));
            if (data == null)
            {
                NpcLog.Log.LogWarning(
                    "[nav] " + label + " is corrupt or a legacy (v3) file - ignored. " +
                    "Delete the file to start a fresh graph.");
                return null;
            }
            return data;
        }
        catch (Exception ex)
        {
            NpcLog.Log.LogWarning("[nav] Load of " + label + " failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Adds one file's graphs to the in-memory set. A bundled owner the user has
    /// taken over is skipped wholesale: ownership is answered per owner, so a fork
    /// is never a half-merge nobody can reason about. docs/navigation.md
    /// </summary>
    private static void Ingest(NodeGraphFile data, bool bundled)
    {
        HashSet<int> added = [];
        HashSet<int> skippedShip = [];
        Dictionary<int, int>? renumbered = null;
        // ReadGraphFile and LoadBundled reject a file without Graphs.
        foreach (GraphFile? g in data.Graphs!)
        {
            if (g?.Entries == null) continue;

            string owner = OwnerNameOf(g);
            if (owner == ShipOwner)
            {
                if (!bundled) _needsLegacyShipBackup = true;
                foreach (NodeFile? nf in g.Entries)
                {
                    if (nf != null) skippedShip.Add(nf.Id);
                }
                continue;
            }
            if (bundled && ForkedOwners.Contains(owner)) continue;

            if (g.OwnerID != 0) OwnerIds[owner] = g.OwnerID;

            foreach (NodeFile? nf in g.Entries)
            {
                if (nf?.P is not { Length: >= 3 })
                {
                    continue;
                }

                int id = nf.Id;
                // A graph written before the bundle existed can reuse one of its ids.
                // Two nodes sharing an id makes every link between them ambiguous, so
                // the player's copy is moved into the range reserved for it.
                if (!bundled && UsedIds.Contains(id))
                {
                    if (_nextId < UserIdBase) _nextId = UserIdBase;

                    int fresh = _nextId++;
                    (renumbered ??= [])[id] = fresh;
                    id = fresh;
                }
                Nodes.Add(new Node
                {
                    Id = id,
                    Owner = owner,
                    LocalPos = new Vector3(nf.P[0], nf.P[1], nf.P[2]),
                    Type = (NodeType)nf.T,
                    Bundled = bundled
                });
                UsedIds.Add(id);
                added.Add(id);
                if (bundled) _hasBundledNodes = true;

                if (id >= _nextId) _nextId = id + 1;
            }
        }

        if (renumbered != null)
        {
            _dirty = true;
            NpcLog.Log.LogWarning(
                "[nav] " + renumbered.Count + " of your nodes had ids the bundled graph also uses; " +
                "they were renumbered and will be written back on the next save.");
        }

        if (data.Links == null) return;

        foreach (LinkFile? lf in data.Links)
        {
            if (lf == null) continue;
            // A Block or Priority link from a file written before the simplification: the
            // modes are gone, and letting it through would turn "no connection" into one.
            if (lf.M is > 0) continue;

            int a = lf.A;
            int b = lf.B;
            if (skippedShip.Contains(a) || skippedShip.Contains(b)) continue;

            if (renumbered != null)
            {
                if (renumbered.TryGetValue(a, out int movedA)) a = movedA;

                if (renumbered.TryGetValue(b, out int movedB)) b = movedB;
            }
            // A bundled link whose ends did not survive the owner filter is not a
            // relation anymore - the user owns that side of it now.
            if (bundled && (!added.Contains(a) || !added.Contains(b))) continue;

            ManualLinks.RemoveAll(l => SamePair(l, a, b));
            ManualLinks.Add(new ManualLink(a, b));
        }
    }

    /// <summary>
    /// Writes the graph shipped inside the DLL out to disk whenever the version on
    /// disk is not the one this build carries, then loads it. That file is a cache,
    /// so an update lands on its own without ever touching the user's own graph.
    /// </summary>
    private static NodeGraphFile? LoadBundled()
    {
        try
        {
            string? embedded = ReadEmbeddedBundle();
            if (embedded == null) return null;

            NodeGraphFile? shipped = JsonConvert.DeserializeObject<NodeGraphFile>(embedded);
            if (shipped?.Graphs == null) return null;

            if (NpcCorePlugin.UseBundledGraph) RefreshBundleCache(shipped.BundleVersion, embedded);
            return shipped;
        }
        catch (Exception ex)
        {
            NpcLog.Log.LogWarning("[nav] Bundled graph unavailable: " + ex.Message);
            return null;
        }
    }

    private static void RefreshBundleCache(int version, string embedded)
    {
        try
        {
            NodeGraphFile? onDisk = ReadGraphFile(BundledGraphPath, "nodegraph.bundled.json");
            if (onDisk?.BundleVersion == version) return;

            Directory.CreateDirectory(RoutesDir);
            File.WriteAllText(BundledGraphPath, embedded);
            NpcLog.Log.LogInfo($"[nav] Wrote the bundled node graph (version {version}) to {BundledGraphPath}");
        }
        catch (Exception ex)
        {
            NpcLog.Log.LogWarning($"[nav] Could not refresh the bundled graph cache; using the embedded graph: {ex.Message}");
        }
    }

    private static int PruneDanglingLinks(NodeGraphFile bundled)
    {
        HashSet<int> validIds = [.. UsedIds];
        // LoadBundled only returns a bundle with Graphs.
        foreach (GraphFile? graph in bundled.Graphs!)
        {
            if (graph?.Entries == null || OwnerNameOf(graph) == ShipOwner) continue;

            foreach (NodeFile? node in graph.Entries)
            {
                if (node?.P is { Length: >= 3 }) validIds.Add(node.Id);
            }
        }
        return ManualLinks.RemoveAll(l => !validIds.Contains(l.A) || !validIds.Contains(l.B));
    }

    private static string? ReadEmbeddedBundle()
    {
        using Stream? stream = typeof(NavGraph).Assembly
            .GetManifestResourceStream(BundledResourceName);
        if (stream == null)
        {
            NpcLog.Log.LogWarning(
                "[nav] This build carries no bundled node graph - only your own nodes are used.");
            return null;
        }
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    internal static void Save()
    {
        try
        {
            EnsureLoaded();
            string? dir = Path.GetDirectoryName(GraphPath);
            if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            NodeGraphFile data = new()
            {
                Version = 4,
                // The old loader must leave a corrected fork in the original coordinate frame.
                FuelStationAnchorUpdated = _fuelStationAnchorKnown,
                FuelStationGraphCorrected = _fuelStationAnchorKnown,
                Graphs = [],
                Links = []
            };
            // A new NodeGraphFile starts with empty lists.
            data.Forked!.AddRange(ForkedOwners);

            // Only the player's own nodes are written here; bundled ones live in the
            // DLL and are rewritten by updates. docs/navigation.md
            List<string> order = [];
            Dictionary<string, List<NodeFile?>> byOwner = [];
            HashSet<int> ownIds = [];
            foreach (Node n in Nodes)
            {
                if (n.Bundled) continue;

                ownIds.Add(n.Id);
                if (!byOwner.TryGetValue(n.Owner, out List<NodeFile?>? list))
                {
                    list = [];
                    byOwner[n.Owner] = list;
                    order.Add(n.Owner);
                }
                list.Add(new NodeFile
                {
                    Id = n.Id,
                    P = [n.LocalPos.x, n.LocalPos.y, n.LocalPos.z],
                    T = (int)n.Type
                });
            }
            foreach (string owner in order)
            {
                OwnerIds.TryGetValue(owner, out uint ownerId);
                data.Graphs.Add(new GraphFile { Owner = owner, OwnerID = ownerId, Entries = byOwner[owner] });
            }
            foreach (ManualLink l in ManualLinks)
            {
                // A link with one end on a forked owner is the player's to keep or
                // delete; one wholly inside the bundle is the bundle's.
                if (!ownIds.Contains(l.A) && !ownIds.Contains(l.B)) continue;

                data.Links.Add(new LinkFile { A = l.A, B = l.B });
            }

            if (_needsLegacyShipBackup)
            {
                BackupGraph("legacy-ship");
                _needsLegacyShipBackup = false;
            }
            if (_needsFuelStationBackup)
            {
                BackupGraph("legacy-fuelstation");
                _needsFuelStationBackup = false;
            }

            File.WriteAllText(GraphPath, JsonConvert.SerializeObject(data, Formatting.Indented));
            _dirty = false;
            _lastSaveAt = Time.time;
        }
        catch (Exception ex)
        {
            NpcLog.Log.LogError("[nav] Save failed: " + ex.Message);
        }
    }

    internal static void TickSave()
    {
        if (_dirty && Time.time - _lastSaveAt > 20f) Save();
    }

    // ----------------------------------------------------------------
    // Bundled graph ownership
    // ----------------------------------------------------------------

    /// <summary>
    /// Takes an owner over from the bundled graph. Editing one bundled node makes
    /// the whole owner the player's, because ownership is per owner - anything finer
    /// leaves a graph nobody can predict after an update. docs/navigation.md
    /// </summary>
    private static void ForkOwner(string owner)
    {
        if (string.IsNullOrEmpty(owner) || !ForkedOwners.Add(owner)) return;

        int taken = 0;
        foreach (Node n in Nodes)
        {
            if (n.Owner != owner || !n.Bundled) continue;

            n.Bundled = false;
            taken++;
        }
        // Anything the player places from here on goes in the player's file, so its
        // ids must be out of reach of a later bundle.
        if (_nextId < UserIdBase) _nextId = UserIdBase;

        _dirty = true;
        if (taken > 0)
        {
            NpcLog.Log.LogInfo(
                "[nav] '" + owner + "' is yours now (" + taken + " bundled nodes copied); " +
                "mod updates will no longer change it.");
        }
    }

    private static void ForkOwnerOf(int index)
    {
        if (ValidIndex(index) && Nodes[index].Bundled) ForkOwner(Nodes[index].Owner);
    }

    /// <summary>
    /// Gives an owner back to the bundled graph, discarding the player's version of
    /// it. Takes effect on the next load, like every other graph read.
    /// </summary>
    internal static bool UnforkOwner(string owner)
    {
        EnsureLoaded();
        if (string.IsNullOrEmpty(owner) || !ForkedOwners.Remove(owner)) return false;

        HashSet<int> removed = [];
        foreach (Node node in Nodes)
        {
            if (node.Owner == owner) removed.Add(node.Id);
        }
        int removedNodes = Nodes.RemoveAll(n => n.Owner == owner);
        UsedIds.ExceptWith(removed);
        ManualLinks.RemoveAll(l => removed.Contains(l.A) || removed.Contains(l.B));
        if (owner == FuelStationOwner) _fuelStationAnchorKnown = true;
        _dirty = true;
        _edgesDirty = true;
        Save();
        NpcLog.Log.LogInfo(
            "[nav] '" + owner + "' handed back to the bundled graph (" + removedNodes +
            " of your nodes dropped); restart to load it.");
        return true;
    }

    /// <summary>
    /// Which owners come from the mod and which the player has taken over.
    /// </summary>
    internal static string DescribeBundle()
    {
        EnsureLoaded();
        if (!_hasBundledNodes && ForkedOwners.Count == 0) return "no bundled graph in this build";

        Dictionary<string, int> bundled = [];
        Dictionary<string, int> own = [];
        foreach (Node n in Nodes)
        {
            Dictionary<string, int> target = n.Bundled ? bundled : own;
            target.TryGetValue(n.Owner, out int count);
            target[n.Owner] = count + 1;
        }
        List<string> parts = [];
        foreach (KeyValuePair<string, int> kv in bundled) parts.Add(kv.Key + " " + kv.Value + " (mod)");

        foreach (KeyValuePair<string, int> kv in own) parts.Add(kv.Key + " " + kv.Value + " (yours)");

        foreach (string owner in ForkedOwners)
        {
            if (!own.ContainsKey(owner)) parts.Add(owner + " 0 (yours, emptied)");
        }
        return string.Join(", ", parts);
    }

    // ----------------------------------------------------------------
    // Node management
    // ----------------------------------------------------------------

    internal static string AddNode(Vector3 worldPos)
    {
        EnsureLoaded();
        SpaceShip? playerShip = GameManager.Instance != null ? GameManager.Instance.PlayerShip : null;
        if (playerShip == null ||
            !NavProbe.TryFloorCollider(worldPos, out Collider? floor) ||
            !TryVesselOf(floor.transform, out SpaceShip? ship, out SpaceObject? spaceObject) ||
            ship != null || spaceObject is not SpaceStation station ||
            station.Docker == null || station.Docker.DockedShip != playerShip)
        {
            return "Stand on a docked station's floor to place a manual node.";
        }

        string owner = station.gameObject.name;
        Transform ownerT = station.transform;
        Vector3 anchor = FloorUnderHovered(worldPos, ownerT);
        Vector3 local = ownerT.InverseTransformPoint(anchor);

        OwnerSnapshot owners = new();
        foreach (Node n in Nodes)
        {
            if (n.Owner == owner && owners.IsLive(n) && (owners.WorldOf(n) - anchor).sqrMagnitude < 0.09f)
            {
                return "A station node is already at this position.";
            }
        }

        if (station.ID != 0) OwnerIds[owner] = station.ID;
        ForkOwner(owner);
        int id = _nextId++;
        UsedIds.Add(id);
        Node added = new() { Id = id, Owner = owner, LocalPos = local, Type = NodeType.Ground };

        Nodes.Add(added);
        _dirty = true;
        _edgesDirty = true;
        return $"Node added on {owner} (total {Nodes.Count}).";
    }

    /// <summary>
    /// Removes the node at the given index. Returns true if removed.
    /// </summary>
    internal static bool RemoveNode(int index)
    {
        EnsureLoaded();
        if (!ValidIndex(index) || Nodes[index].Owner == ShipOwner) return false;

        ForkOwnerOf(index);
        int removedId = Nodes[index].Id;
        Nodes.RemoveAt(index);
        UsedIds.Remove(removedId);
        // Manual links pointing at a deleted node would dangle forever.
        ManualLinks.RemoveAll(l => l.A == removedId || l.B == removedId);
        _dirty = true;
        _edgesDirty = true;
        return true;
    }

    internal static void Clear()
    {
        EnsureLoaded();
        // Emptying means "I want no nodes here", which only survives a restart if
        // every owner is marked as taken over first.
        foreach (Node n in Nodes)
        {
            if (n.Bundled) ForkedOwners.Add(n.Owner);
        }
        if (_nextId < UserIdBase) _nextId = UserIdBase;

        UsedIds.Clear();
        Nodes.Clear();
        ManualLinks.Clear();
        _fuelStationAnchorKnown = true;
        _dirty = true;
        _edgesDirty = true;
    }

    /// <summary>
    /// Returns a random node in world space, or Vector3.zero if no nodes exist.
    /// Only active nodes are considered, so the NPC never targets a station it
    /// is not docked to. `owner` narrows it to one ship or station; null means any.
    /// Only Outdoor nodes when `outdoors`, only the others when not: an NPC picks on its own
    /// side of the airlocks. docs/invariants.md#an-airlock-is-crossed-by-its-cycle
    /// </summary>
    public static Vector3 RandomNode(string? owner = null, bool outdoors = false) => RandomNodeCore(owner, outdoors);

    /// <summary>
    /// The 1.0.0 signature, kept so mods built against it still load: docs/api.md#9-changing-the-api
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Vector3 RandomNode(string? owner) => RandomNodeCore(owner, false);

    private static Vector3 RandomNodeCore(string? owner, bool outdoors)
    {
        EnsureEdgesFresh();
        OwnerSnapshot owners = new();
        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        if (genSnap != null && owner == genSnap.StationName)
        {
            List<int> pool = outdoors ? genSnap.OutdoorUsableNodeIndices : genSnap.UsableNodeIndices;
            if (pool.Count == 0) return Vector3.zero;
            int pick = pool[UnityEngine.Random.Range(0, pool.Count)];
            return owners.WorldOf(genSnap.Nodes[pick].GraphNode);
        }

        List<Node> active = [];
        foreach (Node node in RoutingNodes())
        {
            if (genSnap != null && node.Owner == genSnap.StationName) continue;
            if (owner != null && node.Owner != owner) continue;
            if ((node.Type == NodeType.Outdoor) != outdoors || !owners.IsLive(node)) continue;

            active.Add(node);
        }
        if (genSnap != null && owner == null)
        {
            List<int> pool = outdoors ? genSnap.OutdoorUsableNodeIndices : genSnap.UsableNodeIndices;
            for (int i = 0; i < pool.Count; i++)
            {
                Node gn = genSnap.Nodes[pool[i]].GraphNode;
                if (owners.IsLive(gn)) active.Add(gn);
            }
        }
        return active.Count == 0 ? Vector3.zero
            : owners.WorldOf(active[UnityEngine.Random.Range(0, active.Count)]);
    }

    /// <summary>
    /// The type of the node at a world position, or Ground when there is none.
    /// </summary>
    public static NodeType TypeAt(Vector3 worldPos)
    {
        EnsureLoaded();
        return NodeAt(worldPos)?.Type ?? NodeType.Ground;
    }

    /// <summary>
    /// The owner of the nearest active node within maxDist, or null. Node owners come from
    /// room lists, floor owners from collider ancestry, and the two can name one place
    /// differently, so a wander picks its owner here.
    /// </summary>
    public static string? NearestActiveNodeOwner(Vector3 worldPos, float maxDist)
    {
        EnsureEdgesFresh();
        OwnerSnapshot owners = new();
        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        string? best = null;
        float bestDistanceSquared = maxDist * maxDist;
        foreach (Node n in RoutingNodes())
        {
            if (genSnap != null && n.Owner == genSnap.StationName) continue;
            if (!owners.IsLive(n)) continue;

            float distanceSquared = (owners.WorldOf(n) - worldPos).sqrMagnitude;
            if (distanceSquared >= bestDistanceSquared) continue;

            bestDistanceSquared = distanceSquared;
            best = n.Owner;
        }
        if (genSnap != null)
        {
            for (int i = 0; i < genSnap.UsableNodeIndices.Count; i++)
            {
                Node gn = genSnap.Nodes[genSnap.UsableNodeIndices[i]].GraphNode;
                if (!owners.IsLive(gn)) continue;
                float distanceSquared = (owners.WorldOf(gn) - worldPos).sqrMagnitude;
                if (distanceSquared >= bestDistanceSquared) continue;
                bestDistanceSquared = distanceSquared;
                best = gn.Owner;
            }
        }
        return best;
    }

    /// <summary>
    /// Every active node in world space, into a list the caller owns and reuses.
    /// </summary>
    public static void CollectActiveNodes(List<Vector3> into)
    {
        EnsureEdgesFresh();
        into.Clear();
        OwnerSnapshot owners = new();
        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        foreach (Node n in RoutingNodes())
        {
            if (genSnap != null && n.Owner == genSnap.StationName) continue;
            if (owners.IsLive(n)) into.Add(owners.WorldOf(n));
        }
        if (genSnap != null)
        {
            for (int i = 0; i < genSnap.UsableNodeIndices.Count; i++)
            {
                Node gn = genSnap.Nodes[genSnap.UsableNodeIndices[i]].GraphNode;
                if (owners.IsLive(gn)) into.Add(owners.WorldOf(gn));
            }
        }
    }

    /// <summary>
    /// Every active node of the given type (and owner, when non-null) in world space, into a
    /// caller-owned list. Includes generated ship waypoints.
    /// </summary>
    public static void CollectActiveNodes(List<Vector3> into, string? owner, NodeType type)
    {
        EnsureEdgesFresh();
        into.Clear();
        OwnerSnapshot owners = new();
        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        foreach (Node n in RoutingNodes())
        {
            if (genSnap != null && n.Owner == genSnap.StationName) continue;
            if (n.Type != type) continue;
            if (owner != null && n.Owner != owner) continue;
            if (owners.IsLive(n)) into.Add(owners.WorldOf(n));
        }
        if (genSnap != null && (owner == null || owner == genSnap.StationName))
        {
            for (int i = 0; i < genSnap.UsableNodeIndices.Count; i++)
            {
                Node gn = genSnap.Nodes[genSnap.UsableNodeIndices[i]].GraphNode;
                if (gn.Type == type && owners.IsLive(gn)) into.Add(owners.WorldOf(gn));
            }
        }
    }

    /// <summary>
    /// Distinct owners with at least one live indoor routing node, into a caller-owned list.
    /// Includes the ship's generated waypoints.
    /// </summary>
    public static void CollectActiveIndoorOwners(List<string> into)
    {
        EnsureEdgesFresh();
        into.Clear();
        OwnerSnapshot owners = new();
        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        foreach (Node node in RoutingNodes())
        {
            if (genSnap != null && node.Owner == genSnap.StationName) continue;
            if (node.Type != NodeType.Outdoor && !into.Contains(node.Owner) && owners.IsLive(node))
                into.Add(node.Owner);
        }
        if (genSnap != null && genSnap.UsableNodeIndices.Count > 0 && !into.Contains(genSnap.StationName))
            into.Add(genSnap.StationName);
    }

    /// <summary>
    /// A live node as one query saw it: its position, its type, and its deck on demand,
    /// without a NodeAt scan per node.
    /// </summary>
    internal readonly struct ActiveNode(Node node, Vector3 world)
    {
        internal readonly Vector3 World = world;

        internal NodeType Type => node.Type;
        internal int Id => node.Id;

        /// <summary>
        /// The deck under it, as FloorAt(World) gives. docs/invariants.md#unprobeable-floors-keep-the-last-hover
        /// </summary>
        internal float FloorY => NodeFloorY(node, World);
    }

    /// <summary>
    /// Every active node with its type, into a list the caller owns and reuses.
    /// </summary>
    internal static void CollectActiveNodes(List<ActiveNode> into)
    {
        EnsureEdgesFresh();
        into.Clear();
        OwnerSnapshot owners = new();
        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        foreach (Node n in RoutingNodes())
        {
            if (genSnap != null && n.Owner == genSnap.StationName) continue;
            if (owners.IsLive(n)) into.Add(new ActiveNode(n, owners.WorldOf(n)));
        }
        if (genSnap != null)
        {
            for (int i = 0; i < genSnap.UsableNodeIndices.Count; i++)
            {
                Node gn = genSnap.Nodes[genSnap.UsableNodeIndices[i]].GraphNode;
                if (owners.IsLive(gn)) into.Add(new ActiveNode(gn, owners.WorldOf(gn)));
            }
        }
    }

    /// <summary>
    /// Returns all nodes in world space (every owner, active or not). The node
    /// editor distance-culls the markers it draws near the player, so large
    /// graphs do not paint cross-hairs across the whole sector.
    /// </summary>
    internal static List<Vector3> GetAllNodesWorld()
    {
        EnsureLoaded();
        OwnerSnapshot owners = new();
        List<Vector3> result = new(Nodes.Count);
        foreach (Node n in Nodes) result.Add(owners.WorldOf(n));
        return result;
    }

    /// <summary>
    /// Returns a single node in world space, or zero when the index is out of range.
    /// </summary>
    public static Vector3 GetNodeWorld(int index)
    {
        return ReadIndexedNode(index) is { } node ? new OwnerSnapshot().WorldOf(node) : Vector3.zero;
    }

    /// <summary>
    /// Every node the owner holds, index and world position, resolved through one snapshot.
    /// </summary>
    internal static List<(int Index, Vector3 World)> WorldNodesOf(string owner)
    {
        EnsureLoaded();
        OwnerSnapshot owners = new();
        List<(int, Vector3)> result = [];
        if (TryActiveGeneratedStation(out StationAutoNav.Snapshot? genSnap) && owner == genSnap.StationName)
        {
            EnsureEdgesFresh();
            int baseIndex = Nodes.Count + TemplateNodes.Count;
            for (int i = 0; i < genSnap.StructuralNodeIndices.Count; i++)
            {
                StationAutoNav.GeneratedNode gn = genSnap.Nodes[genSnap.StructuralNodeIndices[i]];
                result.Add((baseIndex + i, owners.WorldOf(gn.GraphNode)));
            }
            return result;
        }
        for (int i = 0; i < Nodes.Count; i++)
        {
            if (Nodes[i].Owner == owner) result.Add((i, owners.WorldOf(Nodes[i])));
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
    // Node metadata (type / owner) for editor and console
    // ----------------------------------------------------------------

    public static NodeType GetNodeType(int index)
    {
        return ReadIndexedNode(index)?.Type ?? NodeType.Ground;
    }

    internal static NodeType SetNodeType(int index, NodeType type)
    {
        EnsureLoaded();
        if (ValidIndex(index))
        {
            ForkOwnerOf(index);
            Nodes[index].Type = type;
            _dirty = true;
            _edgesDirty = true;
        }
        return type;
    }

    public static string? GetNodeOwner(int index)
    {
        return ReadIndexedNode(index)?.Owner;
    }

    /// <summary>
    /// True for a live ship waypoint, a world node, or a node at a docked station.
    /// </summary>
    public static bool IsNodeActive(int index)
    {
        return ReadIndexedNode(index) is { } node && new OwnerSnapshot().IsLive(node);
    }

    private const float NodeSummaryTtl = 0.25f;
    private static string? _nodeSummary;
    private static float _nodeSummaryAt;

    /// <summary>
    /// "12/42 active (ship 30, FuelStation 12)" style summary for HUD/console.
    /// </summary>
    internal static string DescribeNodes()
    {
        EnsureLoaded();
        // A readout, not a decision input, and stale by at most NodeSummaryTtl.
        // docs/invariants.md#read-only-panels-build-on-repaint
        if (_nodeSummary != null && Time.time < _nodeSummaryAt) return _nodeSummary;

        _nodeSummaryAt = Time.time + NodeSummaryTtl;
        Dictionary<string, int> byOwner = [];
        // One snapshot, not a lookup per node.
        OwnerSnapshot owners = new();
        int active = 0;
        foreach (Node n in Nodes)
        {
            byOwner.TryGetValue(n.Owner, out int count);
            byOwner[n.Owner] = count + 1;
            if (owners.IsLive(n)) active++;
        }
        List<string> parts = [];
        foreach (KeyValuePair<string, int> kv in byOwner) parts.Add(kv.Key + " " + kv.Value);

        _nodeSummary = active + "/" + Nodes.Count + " active (" + string.Join(", ", parts) + ")";
        return _nodeSummary;
    }

    // ----------------------------------------------------------------
    // Manual link control
    // ----------------------------------------------------------------

    /// <summary>
    /// Toggles a link between two nodes (by list index): creates one if none exists between
    /// them, removes it if one does. Returns whether a link exists afterwards. Callers must
    /// validate indices first.
    /// </summary>
    internal static bool ToggleLink(int indexA, int indexB)
    {
        EnsureLoaded();
        if (!ValidIndex(indexA) || !ValidIndex(indexB) || indexA == indexB ||
            Nodes[indexA].Owner == ShipOwner || Nodes[indexB].Owner == ShipOwner) return false;

        ForkOwnerOf(indexA);
        ForkOwnerOf(indexB);
        int idA = Nodes[indexA].Id;
        int idB = Nodes[indexB].Id;

        for (int i = 0; i < ManualLinks.Count; i++)
        {
            if (SamePair(ManualLinks[i], idA, idB))
            {
                ManualLinks.RemoveAt(i);
                _edgesDirty = true;
                _dirty = true;
                return false;
            }
        }

        ManualLinks.Add(new ManualLink(idA, idB));
        _edgesDirty = true;
        _dirty = true;
        return true;
    }

    /// <summary>
    /// Removes every manual link touching the node (by list index). Returns how many were
    /// removed.
    /// </summary>
    internal static int ClearLinks(int index)
    {
        EnsureLoaded();
        if (!ValidIndex(index) || Nodes[index].Owner == ShipOwner) return 0;

        int id = Nodes[index].Id;
        int removed = ManualLinks.RemoveAll(l => l.A == id || l.B == id);
        if (removed == 0) return 0;
        // This node's owner is enough: a bundled link loads only with both ends in the bundle.
        ForkOwnerOf(index);
        _edgesDirty = true;
        _dirty = true;
        return removed;
    }

    private static bool SamePair(ManualLink l, int idA, int idB) =>
        (l.A == idA && l.B == idB) || (l.A == idB && l.B == idA);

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

    private static Transform? OwnerTransform(string owner)
    {
        GameManager gm = GameManager.Instance;
        if (gm == null) return null;

        if (owner == ShipOwner) return gm.PlayerShip != null ? gm.PlayerShip.transform : null;

        if (owner == WorldOwner) return gm.WorldObjects;

        SpaceObject? so = FindOwnerObject(owner);
        return so != null ? so.transform : null;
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

    private static SpaceObject? FindOwnerObject(string owner)
    {
        RefreshSpaceObjects();
        OwnerIds.TryGetValue(owner, out uint wantId);
        SpaceObject? nameMatch = null;
        for (int i = 0; i < SpaceObjects.Count; i++)
        {
            SpaceObject so = SpaceObjects[i];
            if (so == null || SpaceObjectNames[i] != owner) continue;

            if (wantId != 0 && so.ID == wantId) return so;

            if (nameMatch == null) nameMatch = so;
        }
        return nameMatch;
    }

    private static bool OwnerIsActive(string owner)
    {
        if (owner == ShipOwner || owner == WorldOwner) return true;

        GameManager gm = GameManager.Instance;
        if (gm == null || gm.PlayerShip == null) return false;

        if (FindOwnerObject(owner) is SpaceStation station)
        {
            Docker docker = station.Docker;
            return docker != null && docker.DockedShip == gm.PlayerShip;
        }
        return false;
    }

    /// <summary>
    /// Each owner's transform and docked state, resolved once per graph query instead of once
    /// per node. Lives for one call only: flight moves owners and docking changes the active
    /// set. docs/invariants.md#never-cache-node-world-positions
    /// </summary>
    private sealed class OwnerSnapshot
    {
        private readonly Dictionary<string, Transform?> transforms = [];
        private readonly Dictionary<string, bool> active = [];

        /// <summary>
        /// Forgets everything, for a snapshot reused across calls.
        /// </summary>
        public void Clear()
        {
            transforms.Clear();
            active.Clear();
        }

        private Transform? TransformOf(string owner)
        {
            if (!transforms.TryGetValue(owner, out Transform? ownerT))
            {
                ownerT = OwnerTransform(owner);
                transforms[owner] = ownerT;
            }
            return ownerT;
        }

        private bool IsActive(string owner)
        {
            if (!this.active.TryGetValue(owner, out bool ownerIsActive))
            {
                ownerIsActive = OwnerIsActive(owner);
                this.active[owner] = ownerIsActive;
            }
            return ownerIsActive;
        }

        public bool TryGetActiveAuthoredTransform(string owner, out Transform? transform)
        {
            transform = null;
            if (owner == ShipOwner || !IsActive(owner)) return false;

            transform = TransformOf(owner);
            return true;
        }

        /// <summary>
        /// Walkable now: a live template floor or a live station/world owner.
        /// docs/invariants.md#a-ship-node-rides-its-room
        /// </summary>
        public bool IsLive(Node n) => n.TemplateTransform != null
            ? n.TemplateTransform.gameObject.activeInHierarchy
            : n.Owner != ShipOwner && IsActive(n.Owner);

        public Vector3 WorldOf(Node n) => n.TemplateTransform != null
            ? n.TemplateTransform.TransformPoint(n.LocalPos)
            : ToWorld(n.LocalPos, TransformOf(n.Owner));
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

    private static string DescribeDocks(SpaceShip? ship)
    {
        if (ship == null) return "nogame";

        StringBuilder names = new();
        foreach (SpaceObject so in SpaceObjects)
        {
            if (so is not SpaceStation station || station == null || station.Docker == null ||
                station.Docker.DockedShip != ship) continue;

            if (names.Length > 0) names.Append('|');
            names.Append(station.gameObject.name);
        }
        return names.Length == 0 ? "none" : names.ToString();
    }

    // ----------------------------------------------------------------
    // Helpers
    // ----------------------------------------------------------------

    /// <summary>
    /// Where a placed marker goes: body height over the floor, like the shipped graph's
    /// markers, however the player was standing when they placed it. A floor hit is raised;
    /// a miss keeps the given point, which is already where the player stands.
    /// docs/navigation.md#2-nodes-are-not-on-the-floor
    /// </summary>
    internal const float NodeHoverHeight = 1f;

    private static Vector3 FloorUnderHovered(Vector3 pos, Transform? owner)
    {
        Vector3 up = owner != null ? owner.up : Vector3.up;
        if (Physics.Raycast(pos + up * 0.5f, -up, out RaycastHit hit, 4f,
                NavProbe.ProbeLayers, QueryTriggerInteraction.Ignore)
            && hit.point.y <= pos.y + 0.5f)
        {
            return hit.point + up * NodeHoverHeight;
        }
        return pos;
    }

    private static Vector3 ToWorld(Vector3 local, Transform? ownerT)
    {
        return ownerT != null ? ownerT.TransformPoint(local) : local;
    }

    // ----------------------------------------------------------------
    // Node floor heights - which deck a node belongs to
    // ----------------------------------------------------------------

    /// <summary>
    /// The deck a node stands on, which is not its own Y.
    /// docs/invariants.md#floor-to-floor, docs/invariants.md#node-hover-not-height
    /// </summary>
    private static float NodeFloorY(Node? n, Vector3 worldPos, bool preview = false)
    {
        if (n == null) return NavProbe.FloorHeight(worldPos);

        if (preview)
        {
            if (NodeHover.TryGetValue(n.Id, out HoverSample sample) && Time.time - sample.At < NodeHoverTtl)
                return worldPos.y - sample.Hover;
            if (NavProbe.TryFloorHeight(worldPos, out float floor)) return floor;
            return worldPos.y - (LastKnownHover.TryGetValue(n.Id, out float last) ? last : TypicalHover(false));
        }

        // An aged hover is kept once this frame's re-probes are spent; a node never measured always probes.
        if (NodeHover.TryGetValue(n.Id, out HoverSample cached) &&
            (Time.time - cached.At < NodeHoverTtl || !MayReprobeHover()))
        {
            return worldPos.y - cached.Hover;
        }

        if (NavProbe.TryFloorHeight(worldPos, out float probed))
        {
            float measured = worldPos.y - probed;
            LastKnownHover[n.Id] = measured;
            NodeHover[n.Id] = new HoverSample(measured, Time.time);
            return worldPos.y - measured;
        }

        if (!LastKnownHover.TryGetValue(n.Id, out float hover)) hover = TypicalHover();

        NodeHover[n.Id] = new HoverSample(hover, Time.time);
        return worldPos.y - hover;
    }

    private static bool MayReprobeHover()
    {
        if (_reprobeFrame != Time.frameCount)
        {
            _reprobeFrame = Time.frameCount;
            _reprobes = 0;
        }
        if (_reprobes >= HoverReprobesPerFrame) return false;

        _reprobes++;
        return true;
    }

    /// <summary>
    /// How far the user's markers usually float above their deck, from the ones we
    /// have measured - the honest estimate when a probe finds no floor.
    /// docs/invariants.md#unprobeable-floors-keep-the-last-hover
    /// </summary>
    private static float TypicalHover(bool cache = true)
    {
        if (LastKnownHover.Count == 0) return 0f;

        if (_typicalHoverAt == LastKnownHover.Count) return _typicalHover;

        List<float> sorted = [.. LastKnownHover.Values];
        sorted.Sort();
        if (!cache) return sorted[sorted.Count / 2];
        _typicalHover = sorted[sorted.Count / 2];
        _typicalHoverAt = LastKnownHover.Count;
        return _typicalHover;
    }

    /// <summary>
    /// Floor under a route waypoint: the cached deck height when the waypoint is
    /// a graph node, a fresh probe when it is the start or the goal.
    /// </summary>
    private static float FloorYOf(Node? node, Vector3 worldPos)
    {
        return node != null ? NodeFloorY(node, worldPos) : NavProbe.FloorHeight(worldPos);
    }

    /// <summary>
    /// The deck under a node position, from its hover; a fresh probe for any other point.
    /// docs/invariants.md#unprobeable-floors-keep-the-last-hover
    /// </summary>
    internal static float FloorAt(Vector3 worldPos) => FloorYOf(NodeAt(worldPos), worldPos);

    // ----------------------------------------------------------------
    // Edge cache
    // ----------------------------------------------------------------

    private static void EnsureEdgesFresh()
    {
        EnsureLoaded();
        GameManager gm = GameManager.Instance;
        SpaceShip? ship = gm != null ? gm.PlayerShip : null;
        bool dockChanged = DockMembershipChanged(ship);
        int layoutSig = ShipLayoutSignature();
        if (_edgesDirty || dockChanged || layoutSig != _lastShipLayoutSig)
        {
            // The dock context or the ship's rooms changed, so the scene's gate set may
            // have too - CanReachEntry probes geometry against it right after this rebuild
            // and must not consult a stale list.
            NavProbe.InvalidateGates();
            bool edited = _edgesDirty;
            bool layoutChanged = layoutSig != _lastShipLayoutSig;
            RebuildEdges();
            EdgeDocks.Clear();
            EdgeDocks.AddRange(DockedStations);
            _edgesHadShip = ship != null;
            _lastShipLayoutSig = layoutSig;
            if (NpcLog.Level >= 1)
            {
                NpcLog.Core.LogInfo($"[nav] Ship graph rebuilt: {TemplateNodes.Count} waypoints, {_templateLinkCount} links, " +
                    $"{RejectedBorders.Count} blocked borders (layout changed={layoutChanged}, dock changed={dockChanged}, " +
                    $"graph dirty={edited}, dock={DescribeDocks(ship)})");
            }
        }
    }

    private static void RebuildEdges()
    {
        // The deck each node stands on may have changed (a station appearing, a ship
        // module unfolding).
        NodeHover.Clear();
        _edges = [];

        NodesById.Clear();
        AuthoredNodeRuns.Clear();
        int start = 0;
        while (start < Nodes.Count)
        {
            string owner = Nodes[start].Owner;
            int end = start;
            do
            {
                Node node = Nodes[end++];
                NodesById.TryAdd(node.Id, node);
            } while (end < Nodes.Count && Nodes[end].Owner == owner);
            AuthoredNodeRuns.Add((owner, start, end));
            start = end;
        }

        // Every live node gets an adjacency list, even an empty one: FindPath treats
        // _edges.Keys as the set of nodes it may seed from or route through.
        OwnerSnapshot owners = new();
        foreach (Node n in Nodes)
        {
            if (owners.IsLive(n)) _edges[n.Id] = [];
        }

        // Saved station/world links. Generated ship edges are added below.
        foreach (ManualLink l in ManualLinks)
        {
            Node? la = NodeById(l.A);
            Node? lb = NodeById(l.B);
            if (la == null || lb == null) continue;
            if (!_edges.TryGetValue(la.Id, out List<Edge> edgesA) || !_edges.TryGetValue(lb.Id, out List<Edge> edgesB)) continue;

            float dist = Vector3.Distance(owners.WorldOf(la), owners.WorldOf(lb));
            edgesA.Add(new Edge(lb.Id, dist));
            edgesB.Add(new Edge(la.Id, dist));
        }

        BuildShipTemplates(owners, _edges);
        _edgesDirty = false;
    }

    /// <summary>
    /// World-space lines for editor visualization: every live link.
    /// </summary>
    internal static void GetEdgeVisuals(List<(Vector3 a, Vector3 b)> lines)
    {
        EnsureLoaded();
        EnsureEdgesFresh();
        if (_edges == null) return;

        OwnerSnapshot owners = new();
        Dictionary<int, int> idToIndex = [];
        for (int i = 0; i < Nodes.Count; i++) idToIndex[Nodes[i].Id] = i;

        foreach (KeyValuePair<int, List<Edge>> kv in _edges)
        {
            if (!idToIndex.TryGetValue(kv.Key, out int ia)) continue;

            foreach (Edge e in kv.Value)
            {
                if (!idToIndex.TryGetValue(e.To, out int ib) || ib <= ia)
                {
                    continue; // each edge once
                }

                lines.Add((owners.WorldOf(Nodes[ia]), owners.WorldOf(Nodes[ib])));
            }
        }
    }

    // ----------------------------------------------------------------
    // A* Pathfinding over the cached edges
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

    // FindPathCore's working sets, cleared per call: a plan used to allocate ~50 KB in the frame it
    // was made. Main thread only, and FindPath never calls itself (_inFindPath).
    private static readonly Dictionary<int, (Vector3 Position, float FloorY)> PathNodes = [];
    private static readonly HashSet<int> PathExcluded = [];
    private static readonly List<SeedCandidate> PathCandidates = [];
    private static readonly List<int> PathOpen = [];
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
    private static readonly OwnerSnapshot NodeAtOwners = new();
    private static readonly OwnerSnapshot PathOwners = new();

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
        EnsureLoaded();
        EnsureEdgesFresh();
        Node? node = NodeAt(waypoint);
        // start is a floor point - re-probing it is how the caller's answer got
        // thrown away. docs/invariants.md#the-start-point-is-already-a-floor
        return CanReachEntry(start, start.y, waypoint, FloorYOf(node, waypoint), node);
    }

    private static bool CanReachEntry(Vector3 start, float startFloorY, Vector3 waypoint,
        float waypointFloorY, Node? node)
    {
        if (IsWithinArmsReach(start, startFloorY, waypoint, waypointFloorY))
        {
            if (node is not { Id: < 0 }) return true;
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
            if (node is not { Id: < 0 }) return true;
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
        EnsureLoaded();
        return Mathf.Abs(FloorYOf(NodeAt(waypoint), waypoint) - start.y) <= MaxStairDeltaY;
    }

    /// <summary>
    /// The active node standing at a world position (within half a metre), or null.
    /// Route waypoints are node positions, so this recovers a waypoint's node type.
    /// </summary>
    private static Node? NodeAt(Vector3 worldPos)
    {
        EnsureEdgesFresh();
        try
        {
            return NodeAt(worldPos, NodeAtOwners);
        }
        finally
        {
            NodeAtOwners.Clear();
        }
    }

    private static Node? NodeAt(Vector3 worldPos, OwnerSnapshot owners)
    {
        Node? best = null;
        float bestDistanceSquared = 0.25f;
        StationAutoNav.Snapshot? genSnap = TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;

        // Skip inactive owners as a group without changing the tie break in authored order.
        foreach ((string owner, int start, int end) in AuthoredNodeRuns)
        {
            if (genSnap != null && owner == genSnap.StationName) continue;
            if (!owners.TryGetActiveAuthoredTransform(owner, out Transform? ownerTransform)) continue;

            for (int i = start; i < end; i++)
            {
                Node node = Nodes[i];
                Consider(node, ToWorld(node.LocalPos, ownerTransform));
            }
        }

        foreach (Node node in TemplateNodes)
        {
            Transform? room = node.TemplateTransform;
            if (room != null && room.gameObject.activeInHierarchy)
            {
                Consider(node, room.TransformPoint(node.LocalPos));
            }
        }

        if (genSnap != null)
        {
            for (int i = 0; i < genSnap.StructuralNodeIndices.Count; i++)
            {
                Node node = genSnap.Nodes[genSnap.StructuralNodeIndices[i]].GraphNode;
                Transform? root = node.TemplateTransform;
                if (root != null && root.gameObject.activeInHierarchy)
                {
                    Consider(node, root.TransformPoint(node.LocalPos));
                }
            }
        }
        return best;

        void Consider(Node node, Vector3 position)
        {
            float distanceSquared = (position - worldPos).sqrMagnitude;
            if (distanceSquared < bestDistanceSquared)
            {
                bestDistanceSquared = distanceSquared;
                best = node;
            }
        }
    }

    /// <summary>
    /// True when a world position is one of the active graph's nodes, i.e. a route
    /// waypoint the NPC can meaningfully remember having left (as opposed to the
    /// plan's own inserted start point).
    /// </summary>
    internal static bool IsNodePosition(Vector3 worldPos)
    {
        EnsureLoaded();
        return NodeAt(worldPos) != null;
    }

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
            PathOwners.Clear();
            _inFindPath = false;
        }
    }

    private static NavPath? FindPathCore(Vector3 start, Vector3 end, Vector3? cameFromPos,
        Vector3? avoidEntry, bool mayGoOutside, bool preview = false)
    {
        if (!preview) EnsureLoaded();
        LastPathBlockedByDoor = false;
        if (!preview) EnsureEdgesFresh();
        if (_edges == null || _edges.Count == 0) return null;

        StationAutoNav.Snapshot? genSnap = !preview && TryActiveGeneratedStation(out StationAutoNav.Snapshot? activeGen)
            ? activeGen
            : null;
        StationAutoNav.Snapshot? shipSnap = !preview && TryActiveGeneratedShip(out StationAutoNav.Snapshot? activeShip)
            ? activeShip
            : null;
        if (genSnap != null || shipSnap != null) EnsureGeneratedEdges(genSnap, shipSnap);

        bool debug = NpcLog.Level >= 2;

        // Fresh world positions each call
        // (docs/invariants.md#never-cache-node-world-positions), plus the deck each
        // node stands on - every height test below is made between floors.
        OwnerSnapshot owners = PathOwners;
        owners.Clear();
        var pathNodes = PathNodes;
        pathNodes.Clear();
        foreach (int id in _edges.Keys)
        {
            Node? n = NodeById(id);
            if (n == null || !owners.IsLive(n)) continue;
            if (genSnap != null && n.Owner == genSnap.StationName && n.Id >= 0) continue;
            if (shipSnap != null && n.Owner == ShipOwner && n.Id >= 0) continue;

            Vector3 w = owners.WorldOf(n);
            pathNodes[id] = (w, NodeFloorY(n, w, preview));
        }
        if (genSnap != null)
        {
            for (int i = 0; i < genSnap.StructuralNodeIndices.Count; i++)
            {
                StationAutoNav.GeneratedNode gn = genSnap.Nodes[genSnap.StructuralNodeIndices[i]];
                Node n = gn.GraphNode;
                if (!owners.IsLive(n)) continue;
                Vector3 w = owners.WorldOf(n);
                pathNodes[n.Id] = (w, w.y - NodeHoverHeight);
            }
        }
        if (shipSnap != null)
        {
            for (int i = 0; i < shipSnap.StructuralNodeIndices.Count; i++)
            {
                StationAutoNav.GeneratedNode gn = shipSnap.Nodes[shipSnap.StructuralNodeIndices[i]];
                Node n = gn.GraphNode;
                if (!owners.IsLive(n)) continue;
                Vector3 w = owners.WorldOf(n);
                pathNodes[n.Id] = (w, w.y - NodeHoverHeight);
            }
        }

        // `start` is already a floor point; never re-probe it.
        // docs/invariants.md#the-start-point-is-already-a-floor
        float startFloorY = start.y;
        // `end` is a body point - the player, or a node, whose deck is its hover's, since a probe
        // under a marker can miss. docs/invariants.md#unprobeable-floors-keep-the-last-hover
        float endFloorY = NodeFloorY(NodeAt(end, owners), end, preview);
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
        candidates.Sort((x, y) => x.F.CompareTo(y.F));
        int nextCandidate = 0;
        int probed = 0;
        int seeds = 0;
        bool fellBack = false;
        StringBuilder seedTrace = SeedTrace.Clear();
        // Why candidates were turned down. Without it a seed list that
        // skips the node at the NPC's feet is undiagnosable.
        StringBuilder rejectTrace = RejectTrace.Clear();
        int rejectsShown = 0;

        // A* over the cached adjacency lists.
        List<int> openSet = PathOpen;
        HashSet<int> closedSet = PathClosed;
        Dictionary<int, int> cameFrom = PathCameFrom;
        Dictionary<int, float> gScore = PathG;
        Dictionary<int, float> fScore = PathF;
        openSet.Clear();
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
        // An approach node must get the NPC meaningfully nearer, or an NPC
        // closing the last metres on its own is planned back onto the node behind it.
        float startGoalCost = GoalCost(start, startFloorY, end, endFloorY) - ApproachMinGain;
        while (true)
        {
            int? current = null;
            float currentF = float.MaxValue;
            foreach (int id in openSet)
            {
                if (fScore[id] < currentF)
                {
                    currentF = fScore[id];
                    current = id;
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
                if (!openSet.Contains(c.Id)) openSet.Add(c.Id);
                continue;
            }

            if (current is not { } currentId)
            {
                if (seeds > 0 || fellBack) break;

                fellBack = true;
                if (debug) LogSeeds();
                if (!TryFallbackEntry(owners, start, startFloorY, cameFromPos, excluded, mayGoOutside, pathNodes, genSnap, shipSnap,
                        out int fallback, out float fallbackG))
                {
                    break;
                }

                if (debug)
                {
                    NpcLog.Log.LogInfo(
                        $"[nav] FindPath: no clear entry seed, falling back to nearest active node #{fallback}");
                }
                openSet.Add(fallback);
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
                // Cost first: the walkable-line probe is the expensive part, and only a better finish needs it.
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

            openSet.Remove(currentId);
            closedSet.Add(currentId);

            // Optimal stop: f is a lower bound for any route through an unexpanded
            // node or unprobed candidate, so once bestTotal is at or below every remaining f, nothing wins.
            if (bestTotal < float.MaxValue)
            {
                float minF = nextCandidate < candidates.Count ? candidates[nextCandidate].F : float.MaxValue;
                foreach (int t in openSet)
                {
                    if (fScore[t] < minF) minF = fScore[t];
                }
                if (minF >= bestTotal) break;
            }

            List<Edge>? baseEdges = null;
            List<Edge>? genEdges = null;
            if (currentId >= 0) _edges.TryGetValue(currentId, out baseEdges);
            if (genSnap != null || shipSnap != null) GeneratedEdges.TryGetValue(currentId, out genEdges);
            if (baseEdges == null && genEdges == null) continue;

            int baseCount = baseEdges?.Count ?? 0;
            int totalEdges = baseCount + (genEdges?.Count ?? 0);
            for (int ei = 0; ei < totalEdges; ei++)
            {
                Edge e;
                if (baseEdges != null && ei < baseCount) e = baseEdges[ei];
                else if (genEdges != null) e = genEdges[ei - baseCount];
                else break;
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
                if (!openSet.Contains(e.To)) openSet.Add(e.To);
            }
        }
        if (debug && !fellBack) LogSeeds();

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

            return null; // no path found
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
            // The whole chain, not just the destination: a one-hop chain means A*
            // never traversed an edge. docs/navigation.md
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

        // Insert the actual start if it is not at the first node.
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

        void LogSeeds()
        {
            NpcLog.Log.LogInfo(
            $"[nav] FindPath: {candidates.Count} candidates in range, {probed} probed, {seeds} visible entry seeds " +
            $"(start floor {startFloorY:0.00}):{seedTrace}" +
            (rejectTrace.Length > 0 ? $" | rejected:{rejectTrace}" : ""));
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
    /// No entry passed: the nearest active node so a goto and long-distance Follow still work.
    /// Ranked by GoalCost so the fallback cannot undo the level restriction seeding just applied.
    /// </summary>
    private static bool TryFallbackEntry(OwnerSnapshot owners, Vector3 start, float startFloorY, Vector3? cameFromPos,
        HashSet<int>? excluded, bool mayGoOutside, Dictionary<int, (Vector3 Position, float FloorY)> pathNodes,
        StationAutoNav.Snapshot? genSnap, StationAutoNav.Snapshot? shipSnap, out int nearest, out float cost)
    {
        bool found = false;
        nearest = 0;
        cost = float.MaxValue;
        foreach ((int id, (Vector3 position, float floorY)) in pathNodes)
        {
            Node? n = NodeById(id);
            if (n == null || !owners.IsLive(n)) continue;
            if (!mayGoOutside && n.Type == NodeType.Outdoor) continue;
            if (n.Id < 0)
            {
                // Generated station/ship fallback: same deck, short distance, currently usable only.
                bool usable = (genSnap != null && IsUsableGeneratedNode(genSnap, n.Id)) ||
                              (shipSnap != null && IsUsableGeneratedNode(shipSnap, n.Id));
                if (!usable) continue;
                if (Mathf.Abs(floorY - startFloorY) > SameLevelDeltaY) continue;
                if ((position - start).sqrMagnitude > 6f * 6f) continue;
            }
            else if (n.TemplateTransform != null)
            {
                continue;
            }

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
    /// Valid after EnsureEdgesFresh: the index is rebuilt with the edge cache, and every
    /// change to the node set marks that cache dirty.
    /// </summary>
    private static Node? NodeById(int id) =>
        id < 0 ? GeneratedNodesById.GetValueOrDefault(id) : NodesById.GetValueOrDefault(id);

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
