namespace BridgingIT.DevKit.Presentation.UnitTests.Cli;

using System.Text.Json;
using BridgingIT.DevKit.Cli;

/// <summary>Checks discovery and offline guidance for communication between modules.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~McpModuleCommunicationGuidanceTests</code></example>
[UnitTest("Presentation")]
public sealed class McpModuleCommunicationGuidanceTests
{
    private const string Topic = "module_communication";
    private const string ModulesDoc = "docs/features-modules.md";

    /// <summary>Checks that clients can discover and request the same topic.</summary>
    /// <example>A client lists the topics before validating its request against the tool schema.</example>
    [Fact]
    public void List_ModuleCommunication_AdvertisesTopicInCatalogAndSchema()
    {
        var sut = new McpGuidanceTools();
        var tool = new McpToolCatalog().Tools.Single(tool => tool.Name == "bdk_guidance_get");

        var response = sut.List(JsonSerializer.SerializeToElement(new { }));

        var topics = JsonSerializer.SerializeToElement(response.Data, CliJson.Options).GetProperty("topics");
        var entry = topics.EnumerateArray().Single(item => item.GetProperty("topic").GetString() == Topic);
        entry.GetProperty("docs").GetString().ShouldBe(ModulesDoc);
        var schema = JsonSerializer.SerializeToElement(tool.InputSchema, CliJson.Options);
        schema.GetProperty("properties").GetProperty("topic").GetProperty("enum").EnumerateArray()
            .ShouldContain(value => value.GetString() == Topic);
    }

    /// <summary>Verifies that the examples and linked appendix are available without a host.</summary>
    /// <example>Orders looks up a customer and Customers publishes a change.</example>
    [Fact]
    public async Task Get_ModuleCommunication_ReturnsPullAndPushExamplesAndEmbeddedReference()
    {
        var sut = new McpGuidanceTools();
        using var docs = new EmbeddedMcpDocumentationSource(new EmbeddedMcpResources(typeof(McpGuidanceTools).Assembly));

        var response = sut.Get(JsonSerializer.SerializeToElement(new { topic = Topic }));

        response.Available.ShouldBeTrue();
        var data = JsonSerializer.SerializeToElement(response.Data, CliJson.Options);
        data.GetProperty("topic").GetString().ShouldBe(Topic);
        data.GetProperty("docs").GetString().ShouldBe(ModulesDoc);
        var examples = data.GetProperty("examples").EnumerateArray().Select(example => example.GetProperty("code").GetString()).ToArray();
        examples.ShouldContain(code => code.Contains("FindAsync(") && code.Contains(".Map("));
        examples.ShouldContain(code => code.Contains("PublishAsync(") && code.Contains("CustomerChangedNotification"));
        examples.ShouldContain(code => code.Contains("notification.Customer.PreferredLanguage"));

        var next = response.Next.Single(call => call.Tool == "bdk_docs_get");
        var source = JsonSerializer.SerializeToElement(next.Arguments, CliJson.Options).GetProperty("source").GetString();
        source.ShouldBe(ModulesDoc);
        var document = await docs.GetAsync(source, CancellationToken.None);
        document.ShouldNotBeNull();
        document.Content.ShouldContain("## Appendix B: Inter-module communication using contracts");
        document.Content.ShouldContain("ICustomerContract");
        document.Content.ShouldContain("CustomerChangedNotification");
    }

    /// <summary>Checks that specific questions preserve the general module guidance.</summary>
    /// <example>Several matching phrases in a question should identify each topic once.</example>
    [Theory]
    [InlineData("How should modules communicate?")]
    [InlineData("How do I share data between modules?")]
    [InlineData("How do I publish cross-module notifications?")]
    [InlineData("How do I implement inter-module communication?")]
    [InlineData("Use module contracts for inter-module communication")]
    public void Get_CommunicationQuery_IncludesBothTopicsOnce(string query)
    {
        var sut = new McpGuidanceTools();

        var response = sut.Get(JsonSerializer.SerializeToElement(new { query }));

        response.Available.ShouldBeTrue();
        var topics = JsonSerializer.SerializeToElement(response.Data, CliJson.Options).GetProperty("topics");
        topics.EnumerateArray().Select(topic => topic.GetProperty("topic").GetString())
            .ShouldBe(["modules", Topic], ignoreOrder: true);
    }

    /// <summary>Checks that broad terms keep their existing topic matches.</summary>
    /// <example>Registering a module only requires the modules topic.</example>
    [Theory]
    [InlineData("Register a module", "modules")]
    [InlineData("Configure a messaging contract", "messaging")]
    public void Get_UnrelatedQuery_ReturnsOnlyOriginalTopic(string query, string expectedTopic)
    {
        var sut = new McpGuidanceTools();

        var response = sut.Get(JsonSerializer.SerializeToElement(new { query }));

        response.Available.ShouldBeTrue();
        JsonSerializer.SerializeToElement(response.Data, CliJson.Options).GetProperty("topic").GetString().ShouldBe(expectedTopic);
    }
}
