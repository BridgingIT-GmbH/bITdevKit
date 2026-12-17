// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Modules;

using BridgingIT.DevKit.Presentation.UnitTests.ModulesFixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

/// <summary>Supplies the unique implementation in the application marker assembly.</summary>
/// <example><code>ILookup lookup = new LookupService();</code></example>
public sealed class LookupService : ILookup, IDetails;

/// <summary>Exercises optional constructor injection of a public contract.</summary>
/// <example><code>var consumer = new DirectConsumer(new LookupService());</code></example>
public sealed class DirectConsumer(ILookup lookup = null)
{
    /// <summary>Gets the optional contract, if available.</summary>
    /// <example><code>var lookup = consumer.Lookup;</code></example>
    public ILookup Lookup { get; } = lookup;
}

/// <summary>Depends only on another consumer and should be absent from the graph.</summary>
/// <example><code>var service = new IndirectConsumer(new DirectConsumer());</code></example>
public sealed class IndirectConsumer(DirectConsumer consumer)
{
    /// <summary>Gets the only dependency, itself a consumer.</summary>
    /// <example><code>var direct = indirect.Consumer;</code></example>
    public DirectConsumer Consumer { get; } = consumer;
}

/// <summary>Counts calls to a discoverable subscriber.</summary>
/// <example><code>services.AddNotifier().AddHandler&lt;Changed, ChangeHandler&gt;();</code></example>
public sealed class ChangeHandler : NotificationHandlerBase<Changed>
{
    /// <summary>Gets the number of deliveries.</summary>
    /// <example><code>handler.Calls.ShouldBe(1);</code></example>
    public int Calls { get; private set; }

    protected override Task<Result> HandleAsync(Changed notification, PublishOptions options, CancellationToken cancellationToken)
    {
        this.Calls++;
        return Task.FromResult(Result.Success());
    }
}

/// <summary>Gives each test module a distinct runtime type and configurable registration.</summary>
/// <example><code>modules.WithModule(new FixtureModule&lt;int&gt;("Orders"));</code></example>
public sealed class FixtureModule<T>(string name, Action<IServiceCollection, IModule> register = null) : ModuleBase(name)
{
    /// <inheritdoc/>
    public override IServiceCollection Register(IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment)
    {
        register?.Invoke(services, this);
        return services;
    }

    /// <inheritdoc/>
    public override IApplicationBuilder Use(IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) => app;
}
