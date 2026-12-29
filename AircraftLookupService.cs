using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace flightsapi
{
    public class AircraftLookupService
    {
        private static readonly TimeSpan HitCacheTtl = TimeSpan.FromDays(60);
        private static readonly TimeSpan MissCacheTtl = TimeSpan.FromDays(7);
        private const int MaxConcurrentLookups = 6;

        private readonly HttpClient _httpClient;
        private readonly FlightsTableService _tableService;
        private readonly ILogger<AircraftLookupService> _logger;

        public AircraftLookupService(
            HttpClient httpClient,
            FlightsTableService tableService,
            ILogger<AircraftLookupService> logger)
        {
            _httpClient = httpClient;
            _tableService = tableService;
            _logger = logger;
        }

        public async Task EnrichFlightsAsync(IList<FlightPayload> flights, CancellationToken cancellationToken = default)
        {
            if (flights == null || flights.Count == 0)
            {
                return;
            }

            var distinctCodes = flights
                .Select(f => NormalizeCode(f?.ModeSCode))
                .Where(code => code != null)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (distinctCodes.Count == 0)
            {
                return;
            }

            var results = new ConcurrentDictionary<string, AircraftInfo>(StringComparer.Ordinal);
            using var semaphore = new SemaphoreSlim(MaxConcurrentLookups);

            var tasks = distinctCodes.Select(async code =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var aircraft = await GetAircraftAsync(code, cancellationToken);
                    if (aircraft != null)
                    {
                        results[code] = aircraft;
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);

            foreach (var flight in flights)
            {
                string code = NormalizeCode(flight?.ModeSCode);
                if (code != null && results.TryGetValue(code, out var aircraft) && aircraft.Found)
                {
                    flight.Registration = aircraft.Registration;
                    flight.IcaoType = aircraft.IcaoType;
                }
            }
        }

        private async Task<AircraftInfo> GetAircraftAsync(string normalizedModeSCode, CancellationToken cancellationToken)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AircraftInfo cached = null;

            try
            {
                cached = await _tableService.GetAircraftAsync(normalizedModeSCode, cancellationToken);
                if (IsCacheFresh(cached, now))
                {
                    return cached;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to read cached aircraft metadata for Mode S {ModeSCode}.", normalizedModeSCode);
            }

            AircraftInfo fetched = await FetchFromAdsbdbAsync(normalizedModeSCode, now, cancellationToken);
            if (fetched != null)
            {
                try
                {
                    await _tableService.UpsertAircraftAsync(fetched, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Failed to cache aircraft metadata for Mode S {ModeSCode}.", normalizedModeSCode);
                }

                return fetched;
            }

            // Transient upstream failure: fall back to stale cached data if available.
            return cached;
        }

        private async Task<AircraftInfo> FetchFromAdsbdbAsync(
            string normalizedModeSCode,
            DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            try
            {
                using var response = await _httpClient.GetAsync(
                    $"v0/aircraft/{Uri.EscapeDataString(normalizedModeSCode)}",
                    cancellationToken);

                if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.BadRequest)
                {
                    return CreateMissInfo(normalizedModeSCode, now);
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    _logger.LogWarning("ADSBDB rate limit (429) hit while looking up Mode S {ModeSCode}.", normalizedModeSCode);
                    return null;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "ADSBDB returned status {StatusCode} for Mode S {ModeSCode}.",
                        (int)response.StatusCode,
                        normalizedModeSCode);
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

                if (!document.RootElement.TryGetProperty("response", out var responseElement))
                {
                    _logger.LogWarning("ADSBDB response missing 'response' property for Mode S {ModeSCode}.", normalizedModeSCode);
                    return null;
                }

                if (responseElement.ValueKind == JsonValueKind.String)
                {
                    return CreateMissInfo(normalizedModeSCode, now);
                }

                if (responseElement.ValueKind != JsonValueKind.Object ||
                    !responseElement.TryGetProperty("aircraft", out var aircraftElement) ||
                    aircraftElement.ValueKind != JsonValueKind.Object)
                {
                    return CreateMissInfo(normalizedModeSCode, now);
                }

                return new AircraftInfo
                {
                    ModeSCode = normalizedModeSCode,
                    Registration = GetOptionalString(aircraftElement, "registration"),
                    IcaoType = GetOptionalString(aircraftElement, "icao_type"),
                    Type = GetOptionalString(aircraftElement, "type"),
                    Manufacturer = GetOptionalString(aircraftElement, "manufacturer"),
                    RegisteredOwner = GetOptionalString(aircraftElement, "registered_owner"),
                    RegisteredOwnerCountryIsoCode = GetOptionalString(aircraftElement, "registered_owner_country_iso_name"),
                    Found = true,
                    LastCheckedUtc = now
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                _logger.LogWarning(ex, "ADSBDB lookup timed out for Mode S {ModeSCode}.", normalizedModeSCode);
                return null;
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "ADSBDB HTTP request failed for Mode S {ModeSCode}.", normalizedModeSCode);
                return null;
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse ADSBDB JSON response for Mode S {ModeSCode}.", normalizedModeSCode);
                return null;
            }
        }

        private static string NormalizeCode(string modeSCode)
        {
            if (string.IsNullOrWhiteSpace(modeSCode))
            {
                return null;
            }

            return modeSCode.Trim().ToUpperInvariant();
        }

        private static bool IsCacheFresh(AircraftInfo aircraft, DateTimeOffset now)
        {
            if (aircraft == null || aircraft.LastCheckedUtc == default)
            {
                return false;
            }

            TimeSpan ttl = aircraft.Found ? HitCacheTtl : MissCacheTtl;
            return now - aircraft.LastCheckedUtc < ttl;
        }

        private static AircraftInfo CreateMissInfo(string normalizedModeSCode, DateTimeOffset now)
        {
            return new AircraftInfo
            {
                ModeSCode = normalizedModeSCode,
                Found = false,
                LastCheckedUtc = now
            };
        }

        private static string GetOptionalString(JsonElement element, string propertyName)
        {
            if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                string value = prop.GetString()?.Trim();
                return string.IsNullOrEmpty(value) ? null : value;
            }

            return null;
        }
    }
}
