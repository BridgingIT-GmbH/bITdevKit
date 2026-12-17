// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Application.Modules.Core;

/// <summary>
/// Admin command to update city details.
/// </summary>
/// <example><code>await requester.SendAsync(new AdminCityUpdateCommand(cityId, model));</code></example>
[Command]
[HandlerTimeout(10000)]
public partial class AdminCityUpdateCommand
{
    public AdminCityUpdateCommand()
    {
    }

    public AdminCityUpdateCommand(string cityId, AdminCityUpdateModel model)
    {
        this.CityId = cityId;
        this.Model = model;
    }

    /// <summary>Gets the city identifier to update.</summary>
    [ValidateNotEmpty("City ID is required.")]
    [ValidateValidGuid("Invalid city ID format.")]
    public string CityId { get; private set; }

    [ValidateNotNull]
    public AdminCityUpdateModel Model { get; set; }

    [Validate]
    private static void Validate(InlineValidator<AdminCityUpdateCommand> validator)
    {
        validator.RuleFor(c => c.Model.Name).NotNull().NotEmpty().MinimumLength(2).MaximumLength(200);
        validator.RuleFor(c => c.Model.CountryCode).NotEmpty();
        validator.RuleFor(c => c.Model.TimeZone).NotNull().NotEmpty().MaximumLength(100);
    }

    [Handle]
    private async Task<Result<CityModel>> HandleAsync(
        IMapper mapper,
        CancellationToken cancellationToken)
    {
        var countryCode = CountryCode.Create(this.Model.CountryCode);
        if (countryCode.IsFailure)
        {
            return Result<CityModel>.Failure(new ValidationError(countryCode.Messages.FirstOrDefault(), nameof(this.Model.CountryCode)));
        }

        var cityId = Domain.Modules.Core.Model.CityId.Create(this.CityId);

        var spec = new Specification<City>(c => c.Id == cityId);
        var cityResult = await City.FindAllAsync(spec, null, cancellationToken);
        if (cityResult.IsFailure)
        {
            return cityResult.Wrap<CityModel>();
        }

        var city = cityResult.Value.FirstOrDefault();
        if (city is null)
        {
            return Result<CityModel>.Failure("City not found.");
        }

        var locationResult = GeoCoordinate.Create(this.Model.Latitude, this.Model.Longitude);
        if (locationResult.IsFailure)
        {
            return Result<CityModel>.Failure(new ValidationError(locationResult.Messages.FirstOrDefault()));
        }

        var changeResult = city.ChangeDetails(
            this.Model.Name,
            countryCode.Value,
            this.Model.TimeZone,
            locationResult.Value,
            this.Model.Elevation);
        if (changeResult.IsFailure)
        {
            return changeResult.Wrap<CityModel>();
        }

        var result = await city.UpdateAsync(cancellationToken);
        if (result.IsFailure)
        {
            return result.Wrap<CityModel>();
        }

        return result.Wrap(mapper.Map<City, CityModel>(result.Value));
    }
}
