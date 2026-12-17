// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Presentation.Web.Server.Modules.Subscriptions;

using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Subscriptions.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions.Models;
using Mapster;

/// <summary>Maps subscription records to the existing public API response.</summary>
/// <example><code>services.AddMapping().WithMapster&lt;SubscriptionsMapperRegister&gt;();</code></example>
public sealed class SubscriptionsMapperRegister : IRegister
{
    /// <inheritdoc/>
    public void Register(TypeAdapterConfig config)
    {
        // UserSubscription → UserSubscriptionModel
        config.ForType<UserSubscription, UserSubscriptionModel>()
            .Map(dest => dest.Id, src => src.Id.Value.ToString())
            .Map(dest => dest.Plan, src => src.Plan.Value)
            .Map(dest => dest.PlanDescription, src => src.Plan.Description)
            .Map(dest => dest.MaxCities, src => src.Plan.Details.MaxCities)
            .Map(dest => dest.MaxForecastDays, src => src.Plan.Details.MaxForecastDays)
            .Map(dest => dest.AllowsComparison, src => src.Plan.Details.AllowsComparison)
            .Map(dest => dest.AllowsExport, src => src.Plan.Details.AllowsExport)
            .Map(dest => dest.Status, src => src.Status.Value)
            .Map(dest => dest.BillingCycle, src => src.BillingCycle.Value)
            .Map(dest => dest.ActivePeriod, src => src.ActivePeriod.ToIsoRangeString())
            .Map(dest => dest.IsActive, src => src.IsActive)
            .Map(dest => dest.ConcurrencyVersion, src => src.ConcurrencyVersion.ToString());
    }
}
