using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace flightsapi
{
    /// <summary>
    /// This service handles interactions with Azure Table Storage for flight and location data.
    /// It is a singleton service that ensures the necessary tables are created and provides methods to insert location data.
    /// NOTE: the semaphore and initialized flag don't need to static because this service is registered as a singleton and will only be instantiated once
    /// but is kept as such in case we happen to use it elsewhere.
    /// </summary>
    public class FlightsTableService
    {
        private const int MaxTableStringPropertyBytes = 64 * 1024;

        private static readonly char[] InvalidTableKeyChars = ['/', '\\', '#', '?'];

        private readonly TableClient _locationsTableClient;
        private readonly TableClient _flightsTableClient;
        private readonly TableClient _aircraftTableClient;

        private static readonly SemaphoreSlim TableInitLock = new(1, 1);
        private static bool _tablesInitialized;

        public FlightsTableService(string connectionString)
        {
            _locationsTableClient = new TableClient(connectionString, "Locations");
            _flightsTableClient = new TableClient(connectionString, "Flights");
            _aircraftTableClient = new TableClient(connectionString, "Aircraft");
            EnsureTablesExistsAsync().GetAwaiter().GetResult();
        }

        public async Task InsertLocationAsync(DeviceLocation location)
        {
            var locationEntity = new LocationEntity
            {
                PartitionKey = "Location",
                RowKey = location.LocationId,
                IanaTimeZone = location.IanaTimeZone,
                WindowsTimeZone = location.WindowsTimeZone,
                Owner = location.Owner,
                Latitude = location.Latitude,
                Longitude = location.Longitude

            };
            await _locationsTableClient.UpsertEntityAsync(locationEntity, TableUpdateMode.Replace);
        }

        public async Task<DeviceLocation> GetLocationAsync(string locationId)
        {
            var location = await _locationsTableClient.GetEntityIfExistsAsync<LocationEntity>("Location", locationId);
            if (location.HasValue)
            {
                return new DeviceLocation
                { 
                    LocationId = location.Value.RowKey, 
                    IanaTimeZone = location.Value.IanaTimeZone, 
                    WindowsTimeZone = location.Value.WindowsTimeZone,
                    Owner = location.Value.Owner,
                    Latitude = location.Value.Latitude,
                    Longitude = location.Value.Longitude
                };
            }
            else return null;
        }

        public static void ValidateFlight(FlightPayload flight, int? index = null)
        {
            BuildFlightEntity(flight, index);
        }

        public async Task<(string partitionKey, string rowKey)> UpsertFlightAsync(
            FlightPayload flight,
            CancellationToken cancellationToken = default)
        {
            FlightEntity entity = BuildFlightEntity(flight);
            await _flightsTableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
            return (entity.PartitionKey, entity.RowKey);
        }

        private static FlightEntity BuildFlightEntity(FlightPayload flight, int? index = null)
        {
            string flightLabel = index.HasValue ? $"Flight at index {index.Value}" : "Flight";

            if (flight == null)
            {
                throw new InvalidDataException($"{flightLabel} is null.");
            }

            string location = flight.Location?.Trim();
            string flightNumber = flight.FlightNumber?.Trim();

            if (string.IsNullOrEmpty(location))
            {
                throw new InvalidDataException($"{flightLabel} is missing Location.");
            }

            if (string.IsNullOrEmpty(flightNumber))
            {
                throw new InvalidDataException($"{flightLabel} is missing FlightNumber.");
            }

            if (HasInvalidTableKeyChars(location) || HasInvalidTableKeyChars(flightNumber))
            {
                throw new InvalidDataException($"{flightLabel} contains invalid Table Storage key characters in Location or FlightNumber.");
            }

            if (flight.FirstSeenTimestamp == default)
            {
                throw new InvalidDataException($"{flightLabel} is missing FirstSeenTimestamp.");
            }

            string positionsJson = JsonSerializer.Serialize(flight.Positions ?? []);
            if (Encoding.Unicode.GetByteCount(positionsJson) > MaxTableStringPropertyBytes)
            {
                throw new InvalidDataException($"Flight '{flightNumber}' Positions JSON exceeds the 64 KB Azure Table Storage property limit.");
            }

            // Timestamps are Utc
            DateTimeOffset firstSeenUtc = flight.FirstSeenTimestamp.ToUniversalTime();
            string partitionKey = $"{location}-{firstSeenUtc:yyyy-MM-dd-HH}";
            string rowKey = flightNumber;
            DateTimeOffset uploadedTime = flight.UploadedTime == default ? DateTimeOffset.UtcNow : flight.UploadedTime;

            return new FlightEntity
            {
                PartitionKey = partitionKey,
                RowKey = rowKey,
                ModeSCode = flight.ModeSCode?.Trim() ?? string.Empty,
                Registration = string.IsNullOrWhiteSpace(flight.Registration) ? null : flight.Registration.Trim(),
                IcaoType = string.IsNullOrWhiteSpace(flight.IcaoType) ? null : flight.IcaoType.Trim(),
                Location = location,
                FlightNumber = flightNumber,
                Positions = positionsJson,
                FirstSeenTimestamp = firstSeenUtc,
                UploadedTime = uploadedTime.ToUniversalTime()
            };
        }

        public async Task<IList<FlightPayload>> GetFlightsAsync(string locationId, int? locationHour, int daysAgo = 0)
        {
            if (daysAgo < 0)
            {
                throw new InvalidDataException($"Invalid value for daysAgo: {daysAgo}");
            }

            if (locationHour != null && (locationHour > 23 || locationHour < 0))
            {
                throw new InvalidDataException($"Invalid value for location hour: {locationHour}");
            }
            
            DateTimeOffset utcNow = DateTimeOffset.UtcNow;
            DateTimeOffset locationTime = await ToLocationTime(locationId, DateTimeOffset.UtcNow);
            // Set the location hour for which to get the entities
            if (locationHour != null)
            {
                int hourOffset = (int)locationHour - locationTime.Hour;
                locationTime = locationTime.AddHours(hourOffset);
            }
            locationTime = locationTime.AddDays(-daysAgo);
            // Back to UTC
            DateTimeOffset locationTimeUtc = locationTime.ToUniversalTime();
            
            string partitionKey = $"{locationId}-{locationTimeUtc:yyyy-MM-dd-HH}";
            var pageable = _flightsTableClient.QueryAsync<FlightEntity>(filter: e => e.PartitionKey == partitionKey);

            List<FlightPayload> flights = new List<FlightPayload>();

            await foreach (var page in pageable.AsPages())
            {
                foreach(FlightEntity flight in page.Values)
                {
                    flights.Add(new FlightPayload
                    {
                        ModeSCode = flight.ModeSCode,
                        Registration = flight.Registration,
                        IcaoType = flight.IcaoType,
                        Location = flight.Location,
                        FlightNumber = flight.FlightNumber,
                        FirstSeenTimestamp = flight.FirstSeenTimestamp,
                        UploadedTime = flight.UploadedTime,
                        Positions = JsonSerializer.Deserialize<List<FlightPosition>>(flight.Positions)
                    });
                }
            }

            return flights;
        }

        public async Task<AircraftInfo> GetAircraftAsync(string modeSCode, CancellationToken cancellationToken = default)
        {
            string normalized = NormalizeModeSCode(modeSCode);
            if (normalized == null)
            {
                return null;
            }

            string partitionKey = GetAircraftPartitionKey(normalized);
            var result = await _aircraftTableClient.GetEntityIfExistsAsync<AircraftEntity>(
                partitionKey,
                normalized,
                cancellationToken: cancellationToken);

            if (!result.HasValue)
            {
                return null;
            }

            AircraftEntity entity = result.Value;
            return new AircraftInfo
            {
                ModeSCode = entity.RowKey,
                Registration = entity.Registration,
                IcaoType = entity.IcaoType,
                Type = entity.Type,
                Manufacturer = entity.Manufacturer,
                RegisteredOwner = entity.RegisteredOwner,
                RegisteredOwnerCountryIsoCode = entity.RegisteredOwnerCountryIsoCode,
                Found = entity.Found,
                LastCheckedUtc = entity.LastCheckedUtc
            };
        }

        public async Task UpsertAircraftAsync(AircraftInfo aircraft, CancellationToken cancellationToken = default)
        {
            if (aircraft == null)
            {
                throw new ArgumentNullException(nameof(aircraft));
            }

            string normalized = NormalizeModeSCode(aircraft.ModeSCode);
            if (normalized == null)
            {
                throw new InvalidDataException("Aircraft ModeSCode must be a valid Mode S code.");
            }

            var entity = new AircraftEntity
            {
                PartitionKey = GetAircraftPartitionKey(normalized),
                RowKey = normalized,
                Registration = aircraft.Registration,
                IcaoType = aircraft.IcaoType,
                Type = aircraft.Type,
                Manufacturer = aircraft.Manufacturer,
                RegisteredOwner = aircraft.RegisteredOwner,
                RegisteredOwnerCountryIsoCode = aircraft.RegisteredOwnerCountryIsoCode,
                Found = aircraft.Found,
                LastCheckedUtc = aircraft.LastCheckedUtc == default ? DateTimeOffset.UtcNow : aircraft.LastCheckedUtc
            };

            await _aircraftTableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, cancellationToken);
        }

        private static string NormalizeModeSCode(string modeSCode)
        {
            if (string.IsNullOrWhiteSpace(modeSCode))
            {
                return null;
            }

            string normalized = modeSCode.Trim().ToUpperInvariant();
            if (HasInvalidTableKeyChars(normalized))
            {
                return null;
            }

            return normalized;
        }

        private static string GetAircraftPartitionKey(string normalizedModeSCode)
        {
            return normalizedModeSCode.Length >= 2 ? normalizedModeSCode[..2] : normalizedModeSCode;
        }

        private async Task EnsureTablesExistsAsync()
        {
            if (_tablesInitialized)
            {
                return;
            }

            await TableInitLock.WaitAsync();
            try
            {
                if (!_tablesInitialized)
                {
                    await _locationsTableClient.CreateIfNotExistsAsync();
                    await _flightsTableClient.CreateIfNotExistsAsync();
                    await _aircraftTableClient.CreateIfNotExistsAsync();
                    _tablesInitialized = true;
                }
            }
            finally
            {
                TableInitLock.Release();
            }
        }

        private static bool HasInvalidTableKeyChars(string value)
        {
            foreach (char c in value)
            {
                if (char.IsControl(c) || Array.IndexOf(InvalidTableKeyChars, c) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private async Task<DateTimeOffset> ToLocationTime(string locationId, DateTimeOffset utcTime)
        {
            DeviceLocation location = await GetLocationAsync(locationId);
            TimeZoneInfo tz = TimeZoneInfo.FindSystemTimeZoneById(location.IanaTimeZone);
            return TimeZoneInfo.ConvertTime(utcTime, tz);
        }
    }


    public class LocationEntity : ITableEntity
    {
        public string PartitionKey { get; set; }
        public string RowKey { get; set; }
        public string IanaTimeZone { get; set; }
        public string WindowsTimeZone { get; set; }
        public string Owner { get; set; }
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public DateTimeOffset? Timestamp { get; set; }
        public ETag ETag { get; set; }
    }

    public class FlightEntity : ITableEntity
    {
        public string PartitionKey { get; set; }
        public string RowKey { get; set; }
        public DateTimeOffset? Timestamp { get; set; }
        public ETag ETag { get; set; }

        public string ModeSCode { get; set; }
        public string Registration { get; set; }
        public string IcaoType { get; set; }
        public string Location { get; set; }
        public string FlightNumber { get; set; }
        public string Positions { get; set; }
        public DateTimeOffset FirstSeenTimestamp { get; set; }
        public DateTimeOffset UploadedTime { get; set; }
    }

    public class AircraftEntity : ITableEntity
    {
        public string PartitionKey { get; set; }
        public string RowKey { get; set; }
        public DateTimeOffset? Timestamp { get; set; }
        public ETag ETag { get; set; }

        public string Registration { get; set; }
        public string IcaoType { get; set; }
        public string Type { get; set; }
        public string Manufacturer { get; set; }
        public string RegisteredOwner { get; set; }
        public string RegisteredOwnerCountryIsoCode { get; set; }
        public bool Found { get; set; }
        public DateTimeOffset LastCheckedUtc { get; set; }
    }
}