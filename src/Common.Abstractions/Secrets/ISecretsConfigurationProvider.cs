namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;

/// <summary>Marks configuration imported from Secrets so a wrapping certificate can use independent bootstrap settings.</summary>
/// <example><code>var independent = root.Providers.Where(p => p is not ISecretsConfigurationProvider);</code></example>
public interface ISecretsConfigurationProvider : IConfigurationProvider;
