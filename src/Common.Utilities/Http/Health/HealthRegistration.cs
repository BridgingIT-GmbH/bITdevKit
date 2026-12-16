// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection.Extensions;

public static partial class DevKitHttpClientBuilderExtensions
{
    static partial void RegisterChecks(IServiceCollection services)
    {
        services.TryAddSingleton<IExternalApiCheck, ExternalApiCheck>();
        services.AddHealthChecks().AddCheck<ExternalApiHealthCheck>("HttpClients", tags: ["ready", "httpclients"]);
        services.AddHostedService<ExternalApiCheckWorker>();
    }
}
