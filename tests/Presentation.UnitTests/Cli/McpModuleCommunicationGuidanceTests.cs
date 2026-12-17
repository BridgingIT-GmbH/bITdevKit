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
        examples.ShouldContain(code => code.Contains("AddModuleContracts<ICustomerContract, CustomerContract>(this)"));
        examples.ShouldContain(code => code.Contains("AddModuleContracts([typeof(ICustomerContract), typeof(CustomerContract)])"));
        examples.ShouldContain(code => code.Contains("PublishAfterCommitAsync("));
        examples.ShouldContain(code => code.Contains("PublishAsync(") && code.Contains("CustomerChangedNotification"));
        examples.ShouldContain(code => code.Contains("notification.Customer.PreferredLanguage"));
        examples.ShouldContain(code => code.Contains("CustomerChangedMessage(CustomerInfo customer) : MessageBase"));
        examples.ShouldContain(code => code.Contains("AddMessaging(") &&
            code.Contains("WithSubscription<CustomerChangedMessage, OrderPreviewMessageHandler>") &&
            code.Contains("WithSubscription<CustomerChangedMessage, InvoicePreviewMessageHandler>"));
        examples.ShouldContain(code => code.Contains("broker.Publish(new CustomerChangedMessage(snapshot)"));
        examples.ShouldContain(code => code.Contains("IMessageHandler<CustomerChangedMessage>"));
        examples.ShouldContain(code => code.Contains("CustomerLanguageChangedQueueMessage") && code.Contains("QueueMessageBase"));
        examples.ShouldContain(code => code.Contains("AddQueueing(") &&
            code.Contains("WithSubscription<CustomerLanguageChangedQueueMessage, InvoicePreviewQueueHandler>"));
        examples.ShouldContain(code => code.Contains("queueBroker.Enqueue(") && code.Contains("snapshot.PreferredLanguage"));
        examples.ShouldContain(code => code.Contains("IQueueMessageHandler<CustomerLanguageChangedQueueMessage>"));

        var next = response.Next.Single(call => call.Tool == "bdk_docs_get");
        var source = JsonSerializer.SerializeToElement(next.Arguments, CliJson.Options).GetProperty("source").GetString();
        source.ShouldBe(ModulesDoc);
        var document = await docs.GetAsync(source, CancellationToken.None);
        document.ShouldNotBeNull();
        document.Content.ShouldContain("## Appendix B: Inter-module communication using contracts");
        document.Content.ShouldContain("ICustomerContract");
        document.Content.ShouldContain("CustomerChangedNotification");
        document.Content.ShouldContain("### Scenario 3 - Change messages (Push)");
        document.Content.ShouldContain("IMessageBroker");
        document.Content.ShouldContain("### Scenario 4 - Queued work (Push)");
        document.Content.ShouldContain("IQueueBroker");
        document.Content.ShouldContain("IModuleRegistry.Contracts");
        document.Content.ShouldContain("PublishAfterCommitAsync");
        document.Content.ShouldContain("AddModuleContracts<ICustomerContract, CustomerContract>");
        document.Content.ShouldContain("AddModuleContracts([typeof(ICustomerContract), typeof(CustomerContract)])");
        var dashboard = await docs.GetAsync("docs/features-presentation-dashboard.md", CancellationToken.None);
        dashboard.Content.ShouldContain("modules/contracts");
        var requester = await docs.GetAsync("docs/features-requester-notifier.md", CancellationToken.None);
        requester.Content.ShouldContain("PublishAfterCommitAsync");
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

    /// <summary>Routes questions about inter-module messages to both contracts and broker setup.</summary>
    /// <example>Ask how to send messages between modules.</example>
    [Fact]
    public void Get_MessagesBetweenModules_IncludesBrokerAndContractGuidance()
    {
        var sut = new McpGuidanceTools();

        var response = sut.Get(JsonSerializer.SerializeToElement(new { query = "How do I send messages between modules?" }));

        var topics = JsonSerializer.SerializeToElement(response.Data, CliJson.Options).GetProperty("topics");
        topics.EnumerateArray().Select(topic => topic.GetProperty("topic").GetString())
            .ShouldBe(["messaging", "modules", Topic], ignoreOrder: true);
    }

    /// <summary>Directs questions about one queued reaction to the shared broker and contract examples.</summary>
    /// <example>Ask how to queue work between modules.</example>
    [Fact]
    public void Get_QueuedWorkBetweenModules_IncludesQueueingAndContractGuidance()
    {
        var sut = new McpGuidanceTools();

        var response = sut.Get(JsonSerializer.SerializeToElement(new { query = "How do I queue work between modules?" }));

        var topics = JsonSerializer.SerializeToElement(response.Data, CliJson.Options).GetProperty("topics");
        topics.EnumerateArray().Select(topic => topic.GetProperty("topic").GetString())
            .ShouldBe(["queueing", "modules", Topic], ignoreOrder: true);
    }

    /// <summary>Checks that broad terms keep their existing topic matches.</summary>
    /// <example>Registering a module only requires the modules topic.</example>
    [Theory]
    [InlineData("Register a module", "modules")]
    [InlineData("How do I use AddModuleContracts?", Topic)]
    [InlineData("Configure reciprocal reads", Topic)]
    [InlineData("Show contract consumers", Topic)]
    [InlineData("How do I publish after commit?", "requester_notifier")]
    [InlineData("PublishAfterCommitAsync", "requester_notifier")]
    [InlineData("Configure a messaging contract", "messaging")]
    [InlineData("Use IQueueBroker", "queueing")]
    public void Get_UnrelatedQuery_ReturnsOnlyOriginalTopic(string query, string expectedTopic)
    {
        var sut = new McpGuidanceTools();

        var response = sut.Get(JsonSerializer.SerializeToElement(new { query }));

        response.Available.ShouldBeTrue();
        JsonSerializer.SerializeToElement(response.Data, CliJson.Options).GetProperty("topic").GetString().ShouldBe(expectedTopic);
    }

    /// <summary>Checks that module inspection leads to the existing built-in dashboard page.</summary>
    /// <example>Find consumers on the Modules page.</example>
    [Fact]
    public void Get_ModulesPage_IncludesDashboardAndCommunication()
    {
        var sut = new McpGuidanceTools();
        var response = sut.Get(JsonSerializer.SerializeToElement(new { query = "Show the Modules page" }));
        var topics = JsonSerializer.SerializeToElement(response.Data, CliJson.Options).GetProperty("topics");
        topics.EnumerateArray().Select(topic => topic.GetProperty("topic").GetString())
            .ShouldBe(["modules", Topic, "dashboard"], ignoreOrder: true);
    }
}
