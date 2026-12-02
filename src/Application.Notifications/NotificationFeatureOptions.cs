namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Indicates whether the host enables notification admission, delivery, and operator routes.</summary>
/// <example><code>var enabled = services.GetRequiredService&lt;NotificationFeatureOptions&gt;().Enabled;</code></example>
/// <param name="Enabled">Whether the host enables notifications.</param>
public sealed record NotificationFeatureOptions(bool Enabled);
