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

        private static readonly SemaphoreSlim TableInitLock = new(1, 1);
        private static bool _tablesInitialized;

        public FlightsTableService(string connectionString)
        {
            _locationsTableClient = new TableClient(connectionString, "Locations");
            _flightsTableClient = new TableClient(connectionString, "Flights");
            EnsureTablesExistsAsync().GetAwaiter().GetResult();
        }

        public async Task InsertLocationAsync(DeviceLocation location)
        {
            var locationEntity = new LocationEntity(location.LocationId, location.IanaTimeZone, location.WindowsTimeZone);
            await _locationsTableClient.UpsertEntityAsync(locationEntity, TableUpdateMode.Replace);
        }

        public async Task<(int count, List<object> flights)> InsertFlightsAsync(IList<FlightPayload> flights)
        {
            var entities = new List<FlightEntity>(flights.Count);
            for (int i = 0; i < flights.Count; i++)
            {
                var flight = flights[i];
                if (flight == null)
                {
                    throw new InvalidDataException($"Flight at index {i} is null.");
                }

                string location = flight.Location?.Trim();
                string flightNumber = flight.FlightNumber?.Trim();

                if (string.IsNullOrEmpty(location))
                {
                    throw new InvalidDataException($"Flight at index {i} is missing Location.");
                }

                if (string.IsNullOrEmpty(flightNumber))
                {
                    throw new InvalidDataException($"Flight at index {i} is missing FlightNumber.");
                }

                if (HasInvalidTableKeyChars(location) || HasInvalidTableKeyChars(flightNumber))
                {
                    throw new InvalidDataException($"Flight at index {i} contains invalid Table Storage key characters in Location or FlightNumber.");
                }

                if (flight.FirstSeenTimestamp == default)
                {
                    throw new InvalidDataException($"Flight at index {i} is missing FirstSeenTimestamp.");
                }

                string positionsJson = JsonSerializer.Serialize(flight.Positions ?? []);
                if (Encoding.Unicode.GetByteCount(positionsJson) > MaxTableStringPropertyBytes)
                {
                    throw new InvalidDataException($"Flight '{flightNumber}' Positions JSON exceeds the 64 KB Azure Table Storage property limit.");
                }

                string partitionKey = $"{location}-{flight.FirstSeenTimestamp.UtcDateTime:yyyy-MM-dd}";
                string rowKey = flightNumber;
                var uploadedTime = flight.UploadedTime == default ? DateTimeOffset.UtcNow : flight.UploadedTime;

                entities.Add(new FlightEntity
                {
                    PartitionKey = partitionKey,
                    RowKey = rowKey,
                    ModeSCode = flight.ModeSCode?.Trim() ?? string.Empty,
                    Location = location,
                    FlightNumber = flightNumber,
                    Positions = positionsJson,
                    FirstSeenTimestamp = flight.FirstSeenTimestamp.ToUniversalTime(),
                    UploadedTime = uploadedTime.ToUniversalTime()
                });
            }

            var saved = new List<object>(entities.Count);
            foreach (var entity in entities)
            {
                await _flightsTableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
                saved.Add(new { partitionKey = entity.PartitionKey, rowKey = entity.RowKey });
            }

            return (entities.Count, saved);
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
    }

    public class LocationEntity : ITableEntity
    {
        public string PartitionKey { get; set; }
        public string RowKey { get; set; }
        public string IanaTimeZone { get; set; }
        public string WindowsTimeZone { get; set; }
        public DateTimeOffset? Timestamp { get; set; }
        public ETag ETag { get; set; }

        public LocationEntity(string locationId, string ianaTimeZone, string windowsTimeZone)
        {
            PartitionKey = "Location";
            RowKey = locationId;
            IanaTimeZone = ianaTimeZone;
            WindowsTimeZone = windowsTimeZone;
        }
    }

    public class FlightEntity : ITableEntity
    {
        public string PartitionKey { get; set; }
        public string RowKey { get; set; }
        public DateTimeOffset? Timestamp { get; set; }
        public ETag ETag { get; set; }

        public string ModeSCode { get; set; }
        public string Location { get; set; }
        public string FlightNumber { get; set; }
        public string Positions { get; set; }
        public DateTimeOffset FirstSeenTimestamp { get; set; }
        public DateTimeOffset UploadedTime { get; set; }
    }
}