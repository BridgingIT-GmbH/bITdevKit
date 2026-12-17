// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Application;

using BridgingIT.DevKit.Examples.WeatherFiesta.Domain.Modules.Core.Model;
using Microsoft.Data.SqlClient;

/// <summary>
/// Direct command handler tests using IRequester.SendAsync with SQL Server EF Core.
/// Tests the full pipeline (validation, retry, timeout, transactions) without HTTP.
/// </summary>
/// <example><code>await tests.CityCreateCommand_WithDeletedSubscription_ReusesExistingRow();</code></example>
[Trait("Category", "Integration")]
[Collection(WeatherFiestaSqlServerCollection.Name)]
public class ApplicationCommandTests : IAsyncLifetime
{
    private readonly WeatherFiestaApplicationTestHost testHost;
    private IRequester requester;

    public ApplicationCommandTests(WeatherFiestaSqlServerFixture fixture, ITestOutputHelper output)
    {
        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"WeatherFiesta_{Guid.NewGuid():N}"
        }.ConnectionString;

        this.testHost = new WeatherFiestaApplicationTestHost(connectionString, output);
    }

    public async Task InitializeAsync()
    {
        this.testHost.Build();
        await this.testHost.ResetDatabaseAsync();
        this.requester = this.testHost.Requester;
    }

    public async Task DisposeAsync()
    {
        await this.testHost.DisposeAsync();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityCreateCommand
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Checks city creation with coordinates from the geocoder.</summary>
    /// <example><code>await tests.CityCreateCommand_WithValidData_ReturnsSuccess();</code></example>
    [Fact]
    public async Task CityCreateCommand_WithValidData_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        this.testHost.GeocodingClient
            .SearchCityAsync("Amsterdam", "NL", Arg.Any<CancellationToken>())
            .Returns(new GeocodingResultModel
            {
                Name = "Amsterdam",
                Country = "Netherlands",
                CountryCode = "NL",
                Latitude = 52.3676,
                Longitude = 4.9041,
                TimeZone = "Europe/Amsterdam",
                ExternalId = 2759794
            });

        var command = new CityCreateCommand
        {
            Model = new CityCreateModel { Name = "Amsterdam", CountryCode = "NL" }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldNotBeNull();
        result.Value.Name.ShouldBe("Amsterdam");
    }

    /// <summary>Verifies that adding a previously removed city restores the user's subscription and preserves its order.</summary>
    /// <example><code>await tests.CityCreateCommand_WithDeletedSubscription_ReusesExistingRow();</code></example>
    [Fact]
    public async Task CityCreateCommand_WithDeletedSubscription_ReusesExistingRow()
    {
        // Arrange
        var cityId = CityId.Create(TestData.LondonCityGuid);
        var subscriptionId = UserCityId.Create(TestData.LondonSubscriptionGuid);
        await using (var scope = this.testHost.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var subscription = await db.UserCities.SingleAsync(c => c.Id == subscriptionId);
            subscription.SetDisplayOrder(4);
            subscription.SoftDelete();
            await db.SaveChangesAsync();
        }

        this.testHost.GeocodingClient
            .SearchCityAsync("London", "GB", Arg.Any<CancellationToken>())
            .Returns(new GeocodingResultModel { ExternalId = 2643743 });
        var command = new CityCreateCommand { Model = new() { Name = "London", CountryCode = "GB" } };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        await using var verification = this.testHost.Services.CreateAsyncScope();
        var context = verification.ServiceProvider.GetRequiredService<CoreDbContext>();
        var restored = await context.UserCities.SingleAsync(c => c.UserId == TestData.TestUserId && c.CityId == cityId);
        restored.Id.ShouldBe(subscriptionId);
        restored.Deleted.ShouldBe((bool?)false);
        restored.DisplayOrder.ShouldBe(4);
    }

    /// <summary>Rejects an unassigned code from the geocoder before saving a new city.</summary>
    /// <example><code>await tests.CityCreateCommand_InvalidGeocodedCountryCode_DoesNotSaveCity();</code></example>
    [Fact]
    public async Task CityCreateCommand_InvalidGeocodedCountryCode_DoesNotSaveCity()
    {
        this.testHost.GeocodingClient
            .SearchCityAsync("Amsterdam", "NL", Arg.Any<CancellationToken>())
            .Returns(new GeocodingResultModel
            {
                Name = "Amsterdam", CountryCode = "XX", ExternalId = 2759794,
                Latitude = 52.3676, Longitude = 4.9041, TimeZone = "Europe/Amsterdam"
            });
        var command = new CityCreateCommand { Model = new() { Name = "Amsterdam", CountryCode = "NL" } };

        var result = await this.requester.SendAsync(command);

        result.IsFailure.ShouldBeTrue();
        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        (await dbContext.Cities.AnyAsync(city => city.ExternalId == 2759794)).ShouldBeFalse();
    }

    /// <summary>A valid country code can still yield no geocoding result.</summary>
    /// <example><code>await tests.CityCreateCommand_WhenGeocodingFails_ReturnsFailure();</code></example>
    [Fact]
    public async Task CityCreateCommand_WhenGeocodingFails_ReturnsFailure()
    {
        // Arrange
        this.testHost.GeocodingClient
            .SearchCityAsync("Unknown", "GB", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<GeocodingResultModel>(null));

        var command = new CityCreateCommand
        {
            Model = new CityCreateModel { Name = "Unknown", CountryCode = "GB" }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    /// <summary>Checks that a free account cannot exceed its city limit.</summary>
    /// <example><code>await tests.CityCreateCommand_WhenFreePlanCityLimitReached_ReturnsFailure();</code></example>
    [Fact]
    public async Task CityCreateCommand_WhenFreePlanCityLimitReached_ReturnsFailure()
    {
        // Arrange - Free plan allows max 3 cities (London seeded + Paris + Berlin = 3)
        await this.testHost.ResetDatabaseAsync();

        await this.AddUserCityAsync(CityId.Create(TestData.ParisCityGuid), Guid.NewGuid(), 1);
        await this.AddUserCityAsync(CityId.Create(TestData.BerlinCityGuid), Guid.NewGuid(), 2);

        this.testHost.GeocodingClient
            .SearchCityAsync("Amsterdam", "NL", Arg.Any<CancellationToken>())
            .Returns(new GeocodingResultModel
            {
                Name = "Amsterdam",
                Country = "Netherlands",
                CountryCode = "NL",
                Latitude = 52.3676,
                Longitude = 4.9041,
                TimeZone = "Europe/Amsterdam",
                ExternalId = 2759794
            });

        var command = new CityCreateCommand
        {
            Model = new CityCreateModel { Name = "Amsterdam", CountryCode = "NL" }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task CityCreateCommand_WhenInvalidData_ReturnsValidationFailure()
    {
        // Arrange — name too short, country code wrong length
        var command = new CityCreateCommand
        {
            Model = new CityCreateModel { Name = "AB", CountryCode = "X" }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // CityUnsubscribeCommand
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CityUnsubscribeCommand_WhenSubscribed_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        var command = new CityUnsubscribeCommand(TestData.LondonCityGuid.ToString());

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task CityUnsubscribeCommand_WhenNotSubscribed_ReturnsFailure()
    {
        // Arrange — Berlin is not subscribed
        var command = new CityUnsubscribeCommand(TestData.BerlinCityGuid.ToString());

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // SetPrimaryCityCommand
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Checks that a user can make a subscribed city the primary city.</summary>
    /// <example><code>await tests.SetPrimaryCityCommand_WhenSubscribed_ReturnsSuccess();</code></example>
    [Fact]
    public async Task SetPrimaryCityCommand_WhenSubscribed_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        // Add Paris as second city
        this.testHost.GeocodingClient
            .SearchCityAsync("Paris", "FR", Arg.Any<CancellationToken>())
            .Returns(new GeocodingResultModel
            {
                Name = "Paris",
                Country = "France",
                CountryCode = "FR",
                Latitude = 48.8566,
                Longitude = 2.3522,
                TimeZone = "Europe/Paris",
                ExternalId = 2988507
            });

        await this.requester.SendAsync(new CityCreateCommand
        {
            Model = new CityCreateModel { Name = "Paris", CountryCode = "FR" }
        });

        // Act — set Paris as primary
        var result = await this.requester.SendAsync(
            new SetPrimaryCityCommand(TestData.ParisCityGuid.ToString()));

        // Assert
        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task SetPrimaryCityCommand_WhenNotSubscribed_ReturnsFailure()
    {
        // Arrange
        var command = new SetPrimaryCityCommand(TestData.BerlinCityGuid.ToString());

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // ReorderCitiesCommand
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Checks that a user can reorder subscribed cities.</summary>
    /// <example><code>await tests.ReorderCitiesCommand_WithMultipleCities_ReturnsSuccess();</code></example>
    [Fact]
    public async Task ReorderCitiesCommand_WithMultipleCities_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        // Add Paris
        this.testHost.GeocodingClient
            .SearchCityAsync("Paris", "FR", Arg.Any<CancellationToken>())
            .Returns(new GeocodingResultModel
            {
                Name = "Paris",
                Country = "France",
                CountryCode = "FR",
                Latitude = 48.8566,
                Longitude = 2.3522,
                TimeZone = "Europe/Paris",
                ExternalId = 2988507
            });

        await this.requester.SendAsync(new CityCreateCommand
        {
            Model = new CityCreateModel { Name = "Paris", CountryCode = "FR" }
        });

        // Act — reorder: Paris first, London second
        var command = new ReorderCitiesCommand
        {
            CityIds =
            [
                TestData.ParisCityGuid.ToString(),
                TestData.LondonCityGuid.ToString()
            ]
        };
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // UserProfileUpdateCommand
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UserProfileUpdateCommand_WithValidData_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        var command = new UserProfileUpdateCommand
        {
            Model = new UserProfileUpdateModel
            {
                Name = "New Name",
                Email = "new@example.com"
            }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.Name.ShouldBe("New Name");
        result.Value.Email.ShouldBe("new@example.com");
    }

    [Fact]
    public async Task UserProfileUpdateCommand_WithInvalidEmail_ReturnsFailure()
    {
        // Arrange
        var command = new UserProfileUpdateCommand
        {
            Model = new UserProfileUpdateModel
            {
                Name = "Valid Name",
                Email = "not-an-email"
            }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // UserPreferencesUpdateCommand
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UserPreferencesUpdateCommand_WithValidData_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        var command = new UserPreferencesUpdateCommand
        {
            Model = new UserPreferencesUpdateModel
            {
                TemperatureUnit = "Fahrenheit",
                WindSpeedUnit = "Mph"
            }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.TemperatureUnit.ShouldBe("Fahrenheit");
        result.Value.WindSpeedUnit.ShouldBe("Mph");
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // AdminCityCreateCommand
    // ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Checks city creation with administrator-provided coordinates.</summary>
    /// <example><code>await tests.AdminCityCreateCommand_WithValidData_ReturnsSuccess();</code></example>
    [Fact]
    public async Task AdminCityCreateCommand_WithValidData_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        var command = new AdminCityCreateCommand
        {
            Model = new AdminCityCreateModel
            {
                Name = "Berlin",
                CountryCode = "DE",
                TimeZone = "Europe/Berlin",
                Latitude = 52.52,
                Longitude = 13.405
            }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.Name.ShouldBe("Berlin");
    }

    /// <summary>Checks that an empty city name fails even with a valid code.</summary>
    /// <example><code>await tests.AdminCityCreateCommand_WithInvalidData_ReturnsFailure();</code></example>
    [Fact]
    public async Task AdminCityCreateCommand_WithInvalidData_ReturnsFailure()
    {
        // Arrange
        var command = new AdminCityCreateCommand
        {
            Model = new AdminCityCreateModel
            {
                Name = "", // empty
                CountryCode = "DE",
                TimeZone = "Europe/Berlin"
            }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // AdminCityDeleteCommand
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AdminCityDeleteCommand_WhenCityExists_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        var command = new AdminCityDeleteCommand(TestData.LondonCityGuid.ToString());

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task AdminCityDeleteCommand_WhenCityNotFound_ReturnsFailure()
    {
        // Arrange
        var command = new AdminCityDeleteCommand(Guid.NewGuid().ToString());

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // AdminUserSubscriptionUpdateCommand
    // ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AdminSubscriptionUpdateCommand_WithValidData_ReturnsSuccess()
    {
        // Arrange
        await this.testHost.ResetDatabaseAsync();
        var command = new AdminUserSubscriptionUpdateCommand
        {
            UserId = TestData.TestUserId,
            Model = new AdminSubscriptionUpdateModel
            {
                Plan = "Pro",
                Status = "Active",
                BillingCycle = "Monthly"
            }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        result.Value.Plan.ShouldBe("Pro");
        result.Value.BillingCycle.ShouldBe("Monthly");
    }

    [Fact]
    public async Task AdminSubscriptionUpdateCommand_WithInvalidPlan_ReturnsFailure()
    {
        // Arrange
        var command = new AdminUserSubscriptionUpdateCommand
        {
            UserId = TestData.TestUserId,
            Model = new AdminSubscriptionUpdateModel
            {
                Plan = "NonExistent",
                Status = "Active",
                BillingCycle = "Monthly"
            }
        };

        // Act
        var result = await this.requester.SendAsync(command);

        // Assert
        result.IsFailure.ShouldBeTrue();
    }

    // ──────────────────────────────────────────────────────────────────────────────
    // Helpers
    // ──────────────────────────────────────────────────────────────────────────────

    private async Task AddUserCityAsync(CityId cityId, Guid userCityGuid, int displayOrder)
    {
        using var scope = this.testHost.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        if (!dbContext.Cities.Any(c => c.Id == cityId))
        {
            var city = cityId.Value == TestData.ParisCityGuid
                ? TestData.CreateParis()
                : TestData.CreateBerlin();
            city.Id = cityId;
            dbContext.Cities.Add(city);
            await dbContext.SaveChangesAsync();
        }

        var userCity = UserCity.Create(TestData.TestUserId, cityId, isPrimary: false, displayOrder: displayOrder);
        userCity.Id = UserCityId.Create(userCityGuid);
        dbContext.UserCities.Add(userCity);
        await dbContext.SaveChangesAsync();
    }
}
