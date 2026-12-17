// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Domain.Repositories;

/// <summary>
/// Command to create a city and subscribe the current user to it.
/// Geocodes the city name via the geocoding client, deduplicates by ExternalId,
/// and creates or reactivates the user's subscription.
/// </summary>
/// <example><code>await requester.SendAsync(new CityCreateCommand { Model = new() { Name = "London", CountryCode = "GB" } });</code></example>
[Command]
[HandlerRetry(2, 300)]
[HandlerTimeout(10000)]
public partial class CityCreateCommand
{
    [ValidateNotNull]
    public CityCreateModel Model { get; set; }

    [Validate]
    private static void Validate(InlineValidator<CityCreateCommand> validator)
    {
        validator.RuleFor(c => c.Model.Name).NotNull().NotEmpty().MinimumLength(3).MaximumLength(200);
        validator.RuleFor(c => c.Model.CountryCode).NotEmpty();
    }

    [Handle]
    private async Task<Result<CityModel>> HandleAsync(
        IMapper mapper,
        IWeatherGeocodingClient geocodingClient,
        ICurrentUserAccessor currentUserAccessor,
        IAuditContext audit,
        WeatherAccessService access,
        IGenericRepository<UserCity> userCities,
        CancellationToken cancellationToken)
    {
        var countryCode = CountryCode.Create(this.Model.CountryCode);
        if (countryCode.IsFailure)
        {
            return Result<CityModel>.Failure(new ValidationError(countryCode.Messages.FirstOrDefault(), nameof(this.Model.CountryCode)));
        }

        var userId = currentUserAccessor.UserId;

        // Step 1: Geocode the city
        var geocodingResult = await geocodingClient.SearchCityAsync(
            this.Model.Name,
            countryCode.Value.Value,
            cancellationToken);

        if (geocodingResult is null)
        {
            return Result<CityModel>.Failure("No geocoding results found for the specified city name.");
        }

        // Step 2: Check if city already exists (dedup by ExternalId)
        var existingCitySpec = new CityByExternalIdSpecification(geocodingResult.ExternalId!.Value);
        var existingCitiesResult = await City.FindAllAsync(existingCitySpec, null, cancellationToken);
        if (existingCitiesResult.IsFailure)
        {
            return existingCitiesResult.Wrap<CityModel>();
        }

        var existingCities = existingCitiesResult.Value;
        City city;

        if (existingCities.Any())
        {
            city = existingCities.First();
        }
        else
        {
            // Step 3: Create and persist the city
            var geocodedCountryCode = CountryCode.Create(geocodingResult.CountryCode);
            if (geocodedCountryCode.IsFailure)
            {
                return Result<CityModel>.Failure("The geocoding service returned an invalid country code.");
            }

            var locationResult = GeoCoordinate.Create(geocodingResult.Latitude, geocodingResult.Longitude);
            if (locationResult.IsFailure)
            {
                return locationResult.Wrap<CityModel>();
            }

            city = City.Create(
                geocodingResult.Name,
                geocodedCountryCode.Value,
                geocodingResult.TimeZone,
                locationResult.Value,
                geocodingResult.ExternalId,
                geocodingResult.Elevation);

            city.RegisterDomainEvent(new CityCreatedDomainEvent(city));

            var cityResult = await city.InsertAsync(cancellationToken);
            if (cityResult.IsFailure)
            {
                return cityResult.Wrap<CityModel>();
            }

            city = cityResult.Value;
        }

        // Record the business decision; entity property changes come from ChangeHistory.
        audit.Current?.AddResource<City>(city.Id);
        audit.Current?.SetDetail("city.reused", AuditValue.From(existingCities.Any()));

        // The repository includes deleted rows so the existing city subscription can be reactivated.
        var userCitySpec = new UserCityByUserAndCityIncludingDeletedSpecification(userId, city.Id);
        var existingUserCity = await userCities.FindOneResultAsync(userCitySpec, cancellationToken: cancellationToken);
        if (existingUserCity.IsFailure && !existingUserCity.HasError<NotFoundError>())
        {
            return existingUserCity.Wrap<CityModel>();
        }

        var userCity = existingUserCity.Value;
        var reactivating = userCity?.Deleted is true;

        long existingActiveCount = 0;
        if (userCity is null || reactivating)
        {
            // Step 5: Enforce subscription plan city limit
            var subscriptionResult = await access.GetCurrentAsync(cancellationToken);
            if (subscriptionResult.IsFailure)
            {
                return subscriptionResult.Wrap<CityModel>();
            }

            var existingCountResult = await UserCity.CountAsync(
                new UserCitiesByUserSpecification(userId), null, cancellationToken);
            if (existingCountResult.IsFailure)
            {
                return existingCountResult.Wrap<CityModel>();
            }

            existingActiveCount = existingCountResult.Value;
            var cityLimitResult = Rule.Check(new SubscriptionCityLimitRule(subscriptionResult.Value, existingActiveCount));
            if (cityLimitResult.IsFailure)
            {
                return Result<CityModel>.Failure(cityLimitResult);
            }
        }

        Result<UserCity> userCityResult;
        if (userCity is null)
        {
            userCity = UserCity.Create(userId, city.Id, isPrimary: existingActiveCount == 0);
            userCityResult = await userCity.InsertAsync(cancellationToken);
        }
        else if (reactivating)
        {
            userCity.Reactivate();
            userCityResult = await userCities.UpdateResultAsync(userCity, cancellationToken);
        }
        else
        {
            userCityResult = await userCity.UpdateAsync(cancellationToken);
        }

        return userCityResult.Map(_ => mapper.Map<City, CityModel>(city));
    }
}

/// <summary>
/// Input model for creating a city subscription.
/// </summary>
public class CityCreateModel
{
    /// <summary>Gets or sets the city name to search for.</summary>
    public string Name { get; set; }

    /// <summary>Gets or sets the ISO country code to filter the search.</summary>
    public string CountryCode { get; set; }
}
