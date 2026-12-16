namespace BridgingIT.DevKit.Common;

using System.Text.Json.Serialization;

/// <summary>The single wrapped key in a managed store. The revision changes on rewrap while the key ID stays fixed.</summary>
/// <example><code>var revision = envelope.Revision;</code></example>
public sealed record SecretKeyEnvelope(int Format, string KeyId, string Fingerprint, [property: JsonIgnore] byte[] WrappedKey, string Revision)
{
    internal const string Prefix = "cert-v1-";

    /// <summary>Keeps key details out of diagnostics.</summary>
    /// <example><code>var label = envelope.ToString();</code></example>
    public override string ToString() => "Wrapped Secrets key";
}
