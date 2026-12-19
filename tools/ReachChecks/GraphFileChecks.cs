using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NPC.Core.Navigation;
using Xunit;

public sealed class GraphFileChecks
{
    [Theory]
    [InlineData("""{"Version":3,"Graphs":[]}""")]
    [InlineData("""{"Version":4,"Graphs":null}""")]
    [InlineData("""{"Version":4}""")]
    [InlineData("""{"Graphs":[]}""")]
    [InlineData("null")]
    public void RejectsLegacyOrIncompleteGraphs(string json)
    {
        Assert.Null(NavGraph.ParseGraphFile(json));
    }

    [Fact]
    public void PreservesGraphWireFormat()
    {
        const string json = """
            {
              "Version":4, "BundleVersion":0, "ForkedOwners":["world"],
              "Graphs":[{"Owner":"world","OwnerID":7,"Nodes":[{"Id":1,"P":[1.0,2.0,3.0],"T":0}]}],
              "Links":[{"A":1,"B":2}]
            }
            """;
        var graph = NavGraph.ParseGraphFile(json);
        Assert.NotNull(graph);
        Assert.True(JToken.DeepEquals(JObject.Parse(json), JObject.FromObject(graph)));
    }
}
