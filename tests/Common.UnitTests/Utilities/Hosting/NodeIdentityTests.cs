// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.Hosting;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks logical identity, shared process metadata, and independent feature registration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~NodeIdentityTests</code></example>
public sealed class NodeIdentityTests
{
    /// <summary>A public profiling key identifies the exact run and has one canonical lowercase representation.</summary>
    /// <example><code>tests.ProfilingRunKey_RequiresTheSameRunAndNormalizesCase();</code></example>
    [Fact]
    public void ProfilingRunKey_RequiresTheSameRunAndNormalizesCase()
    {
        var id = Guid.NewGuid();
        new ProfilingRunIdentity(id, id.ToString("N").ToUpperInvariant()).Key.ShouldBe(id.ToString("N"));
        Should.Throw<ArgumentException>(() => new ProfilingRunIdentity(id, Guid.NewGuid().ToString("N")));
    }

    /// <summary>Checks invariant normalization without instrument prefixes.</summary>
    /// <example><code>Normalize_UsesBoundedAsciiWords("BUILD-01.example", "build_01_example");</code></example>
    [Theory]
    [InlineData("BUILD-01.example", "build_01_example")]
    [InlineData("__ Worker / A __", "worker_a")]
    public void Normalize_UsesBoundedAsciiWords(string value, string expected) => NodeIdentityProvider.Normalize(value).ShouldBe(expected);

    /// <summary>Rejects empty or oversized normalized identities without truncation.</summary>
    /// <example><code>Normalize_InvalidIdentity_Throws();</code></example>
    [Fact]
    public void Normalize_InvalidIdentity_Throws()
    {
        Should.Throw<ArgumentException>(() => NodeIdentityProvider.Normalize("---"));
        Should.Throw<ArgumentException>(() => NodeIdentityProvider.Normalize(new string('a', 129)));
    }

    /// <summary>Checks every feature resolves the same descriptor regardless of registration order.</summary>
    /// <example><code>Registration_PreservesSharedIdentity(true, true, true);</code></example>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void Registration_PreservesSharedIdentity(bool metrics, bool profiling, bool profileFirst)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["NodeId"] = "from_config" }).Build();
        services.AddNodeIdentity(config, o => o.NodeId("Worker-A").ApplicationVersion("2.1"));
        if (profiling && profileFirst) services.AddProfiling();
        if (metrics) services.AddMetricsStorage();
        if (profiling && !profileFirst) services.AddProfiling();
        services.AddNodeIdentity();
        using var provider = services.BuildServiceProvider();
        var sut = provider.GetRequiredService<INodeIdentityProvider>();
        var run = sut.GetCurrent();
        run.ShouldBeSameAs(sut.GetCurrent());
        run.NodeId.ShouldBe("worker_a");
        run.ApplicationVersion.ShouldBe("2.1");
        run.RunId.ShouldBe(new NodeIdentityProvider().GetCurrent().RunId);
        run.ToProfilingNode().Identity.Id.ShouldBe(run.RunId);
        run.ToProfilingNode().NodeId.ShouldBe(run.NodeId);
        run.ProcessStartedUtc.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow);
        provider.GetServices<INodeIdentityProvider>().ShouldHaveSingleItem();
    }

    /// <summary>Checks independent processes with one logical node have independent runs.</summary>
    /// <example><code>SeparateRuns_KeepLogicalIdentityAndDistinctProcessIds();</code></example>
    [Fact]
    public void SeparateRuns_KeepLogicalIdentityAndDistinctProcessIds()
    {
        var first = new TestNodeIdentityProvider(nodeId: "worker_a").GetCurrent();
        var second = new TestNodeIdentityProvider(nodeId: "worker_a").GetCurrent();
        first.NodeId.ShouldBe(second.NodeId);
        first.RunId.ShouldNotBe(second.RunId);
    }
}
