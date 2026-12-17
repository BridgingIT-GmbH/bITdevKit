// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Presentation.Web.Server.Modules.Subscriptions;

using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;
using BridgingIT.DevKit.Examples.WeatherFiesta.Contracts.Modules.Subscriptions;
using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Subscriptions.Model;
using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.Modules.Subscriptions;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web.Entities.Dashboard;

/// <summary>Composes subscription administration, storage and public plan information.</summary>
/// <example><code>modules.WithModule&lt;SubscriptionsModule&gt;();</code></example>
public sealed class SubscriptionsModule : WebModuleBase
{
    /// <summary>Configures plan editing for the host's existing Entities dashboard.</summary>
    /// <example><code>SubscriptionsModule.ConfigureEntities(options);</code></example>
    public static void ConfigureEntities(EntitiesDashboardOptions options)
        => options.Entity<UserSubscription>(e => e.AllowNonPublicSetters());

    /// <inheritdoc/>
    public override IServiceCollection Register(IServiceCollection services, IConfiguration configuration = null, IWebHostEnvironment environment = null)
    {
        services.AddModuleContracts([typeof(ISubscriptionContract), typeof(SubscriptionContract)]);

        services.AddSqlServerDbContext<SubscriptionsDbContext>(o => o
            .UseConnectionString(configuration["Modules:Core:ConnectionStrings:Default"])
            .UseLogger());

        services.AddEntityFrameworkRepository<UserSubscription, SubscriptionsDbContext>().WithAuditing();
        services.AddScoped<ActiveEntityContext<UserSubscription, UserSubscriptionId>>();
        services.AddActiveEntity(c =>
        {
            c.For<UserSubscription, UserSubscriptionId>().WithAuditing().AddProfilingBehavior().AddMetricsBehavior()
                .AddDomainEventPublishingBehavior(new ActiveEntityDomainEventPublishingBehaviorOptions { PublishBefore = false });
            c.UseEntityFrameworkProvider<SubscriptionsDbContext>();
            c.AddLoggingBehavior();
            c.AddAuditStateBehavior(o => o.EnableSoftDelete());
        });
        services.AddScoped<UserSubscriptionService>();
        services.AddStartupTasks(o => o.Enabled().HaltOnFailure())
            .WithTask<SubscriptionsSeederTask>(o => o.HaltOnFailure());
        services.AddEndpoints<SubscriptionEndpoints>();
        return services;
    }

    /// <inheritdoc/>
    public override IApplicationBuilder Use(IApplicationBuilder app, IConfiguration configuration = null, IWebHostEnvironment environment = null) => app;

    /// <inheritdoc/>
    public override IEndpointRouteBuilder Map(IEndpointRouteBuilder app, IConfiguration configuration = null, IWebHostEnvironment environment = null) => app;
}
