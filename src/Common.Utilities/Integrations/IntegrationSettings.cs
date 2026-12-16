// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;

/// <summary>Composes serializable registration settings without invoking providers or evaluating credential references.</summary>
/// <example><code>var result = IntegrationSettings.Resolve(defaults, configuration.GetSection("HttpClients:shipping"), overrides);</code></example>
public static class IntegrationSettings
{
    /// <summary>Snapshots configuration, then applies explicit module assignments including false, empty and null values.</summary>
    /// <remarks>Project the independent snapshot into the feature's immutable runtime description. Keep factories, keys and live values outside the patch.</remarks>
    /// <example><code>var result = IntegrationSettings.Resolve(defaults, section, firstModule, secondModule);</code></example>
    public static Result<T> Resolve<T>(T defaults, IConfiguration section = null, params OptionsPatch[] modules) where T : class
    {
        try
        {
            var assignments = new OptionsPatch();
            foreach (var module in modules)
            {
                if (module != null && !assignments.TryMerge(module))
                {
                    return Result<T>.Failure(new IntegrationError("ConfigurationConflict", "Module assignments disagree.", "Integrations", "Configure"));
                }
            }

            var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var snapshot = section == null
                ? OptionsPatch.Clone(defaults)
                : OptionsConfigurationOverlay.Apply(defaults, section, sources);
            return Result<T>.Success(assignments.Apply(snapshot, "Code", sources));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Result<T>.Failure(new IntegrationError("InvalidConfiguration", "Invalid integration settings.", "Integrations", "Configure"));
        }
    }
}
