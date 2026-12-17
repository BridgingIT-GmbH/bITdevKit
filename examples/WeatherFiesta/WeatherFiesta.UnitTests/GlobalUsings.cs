// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

global using BridgingIT.DevKit.Common;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core.Models;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure;
global using BridgingIT.DevKit.Infrastructure.EntityFramework;
global using Microsoft.EntityFrameworkCore;
global using Microsoft.Extensions.DependencyInjection;
global using Microsoft.Extensions.Options;
global using NSubstitute;
global using Shouldly;
global using Xunit;

global using BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Subscriptions.Models;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Subscriptions.Model;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.Modules.Subscriptions;
global using BridgingIT.DevKit.Examples.WeatherFiesta.Presentation.Web.Server.Modules.Subscriptions;
