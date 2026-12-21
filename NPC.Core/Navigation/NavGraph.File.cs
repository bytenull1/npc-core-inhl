using System.Collections.Generic;
using Newtonsoft.Json;

namespace NPC.Core.Navigation;

public static partial class NavGraph
{
    internal sealed class NodeFile
    {
        public int Id { get; set; }
        public float[]? P { get; set; }
        public int T { get; set; }
    }

    internal sealed class GraphFile
    {
        public string? Owner { get; set; }
        public uint OwnerID { get; set; }

        [JsonProperty("Nodes")]
        public List<NodeFile?>? Entries { get; set; }
    }

    internal sealed class LinkFile
    {
        public int A { get; set; }
        public int B { get; set; }
        /// <summary>
        /// Pre-simplification link mode (0 Force, 1 Block, 2 Priority); only Force survived.
        /// Absent on a file this build writes - kept so a Block/Priority link from an older
        /// file is dropped instead of silently becoming a live connection.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? M { get; set; }
    }

    internal sealed class NodeGraphFile
    {
        public int Version { get; set; }
        /// <summary>
        /// Bundled file only: bumped by hand when the shipped graph changes, which
        /// is what makes an update land without touching the user's own file.
        /// </summary>
        public int BundleVersion { get; set; }
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool FuelStationAnchorUpdated { get; set; }
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool FuelStationGraphCorrected { get; set; }
        /// <summary>
        /// User file only: owners the player has taken over. Kept explicitly so an
        /// owner can be forked and then emptied - "I want no nodes here" is not the
        /// same answer as "I never touched this".
        /// </summary>
        [JsonProperty("ForkedOwners")]
        public List<string>? Forked { get; set; } = [];
        public List<GraphFile?>? Graphs { get; set; }
        public List<LinkFile?>? Links { get; set; }
    }

    internal static NodeGraphFile? ParseGraphFile(string json)
    {
        var data = JsonConvert.DeserializeObject<NodeGraphFile>(json);
        return data == null || data.Version < 4 || data.Graphs == null ? null : data;
    }
}
