// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

/// <summary>Protects the fixed recording slots and multi-part access token instrument family.</summary>
/// <example><code>dotnet test --filter IntegrationPhase=01</code></example>
[Trait("IntegrationPhase", "01")]
public sealed class IntegrationMetricsTests
{
    /// <summary>Recognizes only complete instrument prefixes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~IntegrationMetricsTests</code></example>
    [Theory]
    [InlineData("bdk_secrets_reads", "secrets")]
    [InlineData("bdk_certificates_leases_current", "certificates")]
    [InlineData("bdk_access_tokens_requests", "access_tokens")]
    [InlineData("bdk_httpclients_attempts", "httpclients")]
    [InlineData("bdk_access_token_count", null)]
    [InlineData("bdk_access_other", null)]
    [InlineData("bdk_access_tokens", null)]
    [InlineData("bdk_http_requests", null)]
    public void Resolve_Family_PreservesExistingRecordingSlots(string name, string expected)
    {
        var sut = MetricsFeatureNames.Resolve(name);
        sut.ShouldBe(expected);
        MetricsFeatureNames.RecordingFeatures.ShouldContain("http");
        MetricsFeatureNames.RecordingFeatures.ShouldContain("custom");
        if (expected != null)
        {
            MetricsFeatureNames.RecordingFeatures.Count(feature => feature == expected).ShouldBe(1);
        }
    }
}
