// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.OpenMeteo;

using System.Globalization;
using System.Text.Json;
using BridgingIT.DevKit.Common;

/// <summary>
/// Configuration options for the Open-Meteo API client.
/// </summary>
public class OpenMeteoClientOptions
{
    /// <summary>Gets or sets the base URL for the Open-Meteo Geocoding API.</summary>
    public string GeocodingBaseUrl { get; set; } = "https://geocoding-api.open-meteo.com/v1";

    /// <summary>Gets or sets the base URL for the Open-Meteo Forecast API.</summary>
    public string ForecastBaseUrl { get; set; } = "https://api.open-meteo.com/v1/forecast";

    /// <summary>Gets or sets the base URL for the Open-Meteo city lookup API.</summary>
    public string LookupBaseUrl { get; set; } = "https://geocoding-api.open-meteo.com/v1/get";

    /// <summary>Gets or sets the HTTP request timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Gets or sets the number of retry attempts for failed requests.</summary>
    public int RetryCount { get; set; } = 3;

    /// <summary>Gets or sets the delay between retries in milliseconds.</summary>
    public int RetryDelayMs { get; set; } = 1000;

    /// <summary>Gets or sets the delay between consecutive API calls in milliseconds.</summary>
    public int InterCallDelayMs { get; set; } = 100;
}

/// <summary>
/// HTTP client for the Open-Meteo weather and geocoding APIs.
/// </summary>
/// <example><code>var forecast = await client.GetWeatherAsync(52.52, 13.405, "Europe/Berlin", 3);</code></example>
public class OpenMeteoClient : IOpenMeteoClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient httpClient;
    private readonly OpenMeteoClientOptions options;
    private readonly ILogger<OpenMeteoClient> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenMeteoClient"/> class.
    /// </summary>
    /// <param name="httpClient">The HTTP client.</param>
    /// <param name="options">The client configuration options.</param>
    /// <param name="logger">The logger.</param>
    public OpenMeteoClient(
        HttpClient httpClient,
        IOptions<OpenMeteoClientOptions> options,
        ILogger<OpenMeteoClient> logger)
    {
        this.httpClient = httpClient;
        this.options = options.Value;
        this.logger = logger;
    }

    /// <inheritdoc />
    /// <example><code>var result = await client.CheckHealthAsync(cancellationToken);</code></example>
    public async Task<Result> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var geocoding = await this.SearchCitiesAsync("Berlin", "DE", cancellationToken);
            if (geocoding is null)
            {
                return Result.Failure().WithError("Open-Meteo geocoding did not return the health check city.");
            }

            var weather = await this.GetWeatherAsync(52.52, 13.405, "auto", 1, cancellationToken);
            if (weather?.Current is null)
            {
                return Result.Failure().WithError("Open-Meteo forecast did not return current weather.");
            }

            return Result.Success("Open-Meteo geocoding and forecast APIs are reachable.");
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "[OpenMeteoClient] Health check failed: {ErrorMessage}", ex.Message);

            return Result.Failure().WithError($"Open-Meteo client health check failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<GeocodingResult> SearchCitiesAsync(
        string name,
        string countryCode = null,
        CancellationToken cancellationToken = default)
    {
        var response = await this.SearchCitiesAllAsync(name, countryCode, cancellationToken);
        return response?.Results?.FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<GeocodingResponse> SearchCitiesAllAsync(
        string name,
        string countryCode = null,
        CancellationToken cancellationToken = default)
    {
        var url = $"{this.options.GeocodingBaseUrl}/search?name={Uri.EscapeDataString(name)}&count=10&language=en&format=json";

        if (!string.IsNullOrEmpty(countryCode))
        {
            url += $"&country_code={Uri.EscapeDataString(countryCode)}";
        }

        var response = await this.httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<GeocodingResponse>(json, JsonOptions);
    }

    /// <inheritdoc />
    public async Task<GeocodingResult> LookupCityAsync(
        long externalId,
        CancellationToken cancellationToken = default)
    {
        var url = $"{this.options.LookupBaseUrl}?id={externalId}&format=json";

        var response = await this.httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);

        // The /v1/get endpoint returns the city object directly (not wrapped in results[])
        var result = JsonSerializer.Deserialize<GeocodingResult>(json, JsonOptions);

        // Fallback: if the response contains a results array, use the first entry
        if (result?.Name is null)
        {
            var geocodingResponse = JsonSerializer.Deserialize<GeocodingResponse>(json, JsonOptions);
            return geocodingResponse?.Results?.FirstOrDefault();
        }

        return result;
    }

    /// <inheritdoc />
    /// <example><code>var forecast = await client.GetWeatherAsync(52.52, 13.405, "Europe/Berlin", 3);</code></example>
    public async Task<WeatherData> GetWeatherAsync(
        double latitude,
        double longitude,
        string timeZone,
        int forecastDays,
        CancellationToken cancellationToken = default)
    {
        var latStr = latitude.ToString("R", CultureInfo.InvariantCulture);
        var lonStr = longitude.ToString("R", CultureInfo.InvariantCulture);

        var url = $"{this.options.ForecastBaseUrl}?" +
            $"latitude={latStr}&longitude={lonStr}" +
            $"&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m,wind_direction_10m,wind_gusts_10m,relative_humidity_2m,precipitation,cloud_cover,pressure_msl" +
            $"&daily=weather_code,temperature_2m_max,temperature_2m_min,apparent_temperature_max,apparent_temperature_min,precipitation_sum,precipitation_probability_max,wind_speed_10m_max,wind_gusts_10m_max,wind_direction_10m_dominant,uv_index_max,sunshine_duration,daylight_duration,sunrise,sunset" +
            $"&hourly=temperature_2m,relative_humidity_2m,apparent_temperature,precipitation_probability,precipitation,weather_code,wind_speed_10m,wind_direction_10m,wind_gusts_10m,cloud_cover,visibility,is_day" +
            $"&timezone={Uri.EscapeDataString(timeZone)}" +
            $"&forecast_days={forecastDays}";

        this.logger.LogInformation("Fetching weather data for lat={Latitude}, lon={Longitude}, timezone={TimeZone}", latitude, longitude, timeZone);

        var response = await this.httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return this.ParseWeatherResponse(json);
    }

    private WeatherData ParseWeatherResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var result = new WeatherData();

        if (root.TryGetProperty("current", out var current))
        {
            result.Current = new CurrentWeatherData
            {
                Temperature = GetDoubleSafe(current, "temperature_2m"),
                ApparentTemperature = GetDoubleSafe(current, "apparent_temperature"),
                WeatherCode = GetInt32Safe(current, "weather_code"),
                WindSpeed = GetDecimalSafe(current, "wind_speed_10m"),
                WindDirection = GetInt32Safe(current, "wind_direction_10m"),
                WindGusts = GetDecimalSafe(current, "wind_gusts_10m"),
                Humidity = GetDoubleSafe(current, "relative_humidity_2m"),
                Precipitation = GetDecimalSafe(current, "precipitation"),
                CloudCover = GetDoubleSafe(current, "cloud_cover"),
                Pressure = GetDecimalSafe(current, "pressure_msl")
            };
        }

        if (root.TryGetProperty("daily", out var daily))
        {
            var timeArray = daily.GetProperty("time");
            var weatherCodeArray = daily.GetProperty("weather_code");
            var tempMaxArray = daily.GetProperty("temperature_2m_max");
            var tempMinArray = daily.GetProperty("temperature_2m_min");
            var appTempMaxArray = daily.GetProperty("apparent_temperature_max");
            var appTempMinArray = daily.GetProperty("apparent_temperature_min");
            var precipSumArray = daily.GetProperty("precipitation_sum");
            var precipProbArray = daily.GetProperty("precipitation_probability_max");
            var windSpeedMaxArray = daily.GetProperty("wind_speed_10m_max");
            var windGustsMaxArray = daily.GetProperty("wind_gusts_10m_max");
            var windDirArray = daily.GetProperty("wind_direction_10m_dominant");
            var uvIndexArray = daily.GetProperty("uv_index_max");
            var sunshineArray = daily.GetProperty("sunshine_duration");
            var daylightArray = daily.GetProperty("daylight_duration");
            var sunriseArray = daily.GetProperty("sunrise");
            var sunsetArray = daily.GetProperty("sunset");

            for (var i = 0; i < timeArray.GetArrayLength(); i++)
            {
                result.Daily.Add(new DailyForecastData
                {
                    Date = DateOnly.Parse(timeArray[i].GetString()!),
                    WeatherCode = GetInt32Safe(weatherCodeArray[i]),
                    TemperatureMax = GetDoubleSafe(tempMaxArray[i]),
                    TemperatureMin = GetDoubleSafe(tempMinArray[i]),
                    ApparentTemperatureMax = GetDoubleSafe(appTempMaxArray[i]),
                    ApparentTemperatureMin = GetDoubleSafe(appTempMinArray[i]),
                    PrecipitationSum = GetDecimalSafe(precipSumArray[i]),
                    PrecipitationProbabilityMax = GetInt32Safe(precipProbArray[i]),
                    WindSpeedMax = GetDecimalSafe(windSpeedMaxArray[i]),
                    WindGustsMax = GetDecimalSafe(windGustsMaxArray[i]),
                    DominantWindDirection = GetInt32Safe(windDirArray[i]),
                    UvIndexMax = GetDecimalSafe(uvIndexArray[i]),
                    SunshineDurationSeconds = GetInt32Safe(sunshineArray[i]),
                    DaylightDurationSeconds = GetInt32Safe(daylightArray[i]),
                    Sunrise = GetDateTimeSafe(sunriseArray[i]),
                    Sunset = GetDateTimeSafe(sunsetArray[i])
                });
            }
        }

        if (root.TryGetProperty("hourly", out var hourly))
        {
            var timeArray = hourly.GetProperty("time");
            var tempArray = hourly.GetProperty("temperature_2m");
            var humidityArray = hourly.GetProperty("relative_humidity_2m");
            var appTempArray = hourly.GetProperty("apparent_temperature");
            var precipProbArray = hourly.GetProperty("precipitation_probability");
            var precipArray = hourly.GetProperty("precipitation");
            var weatherCodeArray = hourly.GetProperty("weather_code");
            var windSpeedArray = hourly.GetProperty("wind_speed_10m");
            var windDirArray = hourly.GetProperty("wind_direction_10m");
            var windGustsArray = hourly.GetProperty("wind_gusts_10m");
            var cloudCoverArray = hourly.GetProperty("cloud_cover");
            var visibilityArray = hourly.GetProperty("visibility");
            var isDayArray = hourly.GetProperty("is_day");

            for (var i = 0; i < timeArray.GetArrayLength(); i++)
            {
                result.Hourly.Add(new HourlyForecastData
                {
                    Time = timeArray[i].GetDateTime(),
                    Temperature = GetDoubleSafe(tempArray[i]),
                    RelativeHumidity = GetDoubleSafe(humidityArray[i]),
                    ApparentTemperature = GetDoubleSafe(appTempArray[i]),
                    PrecipitationProbability = GetInt32Safe(precipProbArray[i]),
                    Precipitation = GetDecimalSafe(precipArray[i]),
                    WeatherCode = GetInt32Safe(weatherCodeArray[i]),
                    WindSpeed = GetDecimalSafe(windSpeedArray[i]),
                    WindDirection = GetInt32Safe(windDirArray[i]),
                    WindGusts = GetDecimalSafe(windGustsArray[i]),
                    CloudCover = GetDoubleSafe(cloudCoverArray[i]),
                    Visibility = GetDecimalSafe(visibilityArray[i], 10000m),
                    IsDay = GetInt32Safe(isDayArray[i]) == 1
                });
            }
        }

        return result;
    }

    private static int GetInt32Safe(JsonElement element, int defaultValue = 0)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return defaultValue;
        }

        return element.TryGetInt32(out var value) ? value : (int)element.GetDouble();
    }

    private static int GetInt32Safe(JsonElement parent, string propertyName, int defaultValue = 0)
    {
        if (!parent.TryGetProperty(propertyName, out var element)) return defaultValue;
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return defaultValue;
        return element.TryGetInt32(out var value) ? value : (int)element.GetDouble();
    }

    private static double GetDoubleSafe(JsonElement element) =>
        element.ValueKind == JsonValueKind.Null ? 0 : element.GetDouble();

    private static double GetDoubleSafe(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out var element) ? GetDoubleSafe(element) : 0;

    private static decimal GetDecimalSafe(JsonElement element, decimal defaultValue = 0m)
    {
        return element.ValueKind == JsonValueKind.Null ? defaultValue : element.GetDecimal();
    }

    private static decimal GetDecimalSafe(JsonElement parent, string propertyName, decimal defaultValue = 0m)
    {
        if (!parent.TryGetProperty(propertyName, out var element)) return defaultValue;
        return element.ValueKind == JsonValueKind.Null ? defaultValue : element.GetDecimal();
    }

    private static DateTime GetDateTimeSafe(JsonElement element, DateTime defaultValue = default)
    {
        return element.ValueKind == JsonValueKind.Null ? defaultValue : element.GetDateTime();
    }
}
