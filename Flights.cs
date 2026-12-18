using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace flightsapi
{
    public class Flights
    {
        private const int MaxTableStringPropertyBytes = 64 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };
        private static readonly char[] InvalidTableKeyChars = ['/', '\\', '#', '?'];

        private readonly ILogger<Flights> _logger;
        private readonly TableClient _tableClient;
        private static readonly SemaphoreSlim TableInitLock = new(1, 1);
        private static bool _tableInitialized;

        public Flights(ILogger<Flights> logger, TableClient tableClient)
        {
            _logger = logger;
            _tableClient = tableClient;
        }

        [Function("Flights")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post")] HttpRequestData req)
        {
            _logger.LogInformation("C# HTTP trigger function processed a {Method} request.", req.Method);

            if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                return await HandlePostAsync(req);
            }

            return await HandleGetAsync(req);
        }

        private async Task<HttpResponseData> HandleGetAsync(HttpRequestData req)
        {
            var userName = req.Headers.TryGetValues("X-MS-CLIENT-PRINCIPAL-NAME", out var values)
                ? values.FirstOrDefault()
                : null;

            string name = req.Query["name"];

            string responseMessage = string.IsNullOrEmpty(name)
                ? "This HTTP triggered function executed successfully. Pass a name in the query string for a personalized response."
                : $"Hello, {name} from {userName}. This HTTP triggered function executed successfully.";

            var response = req.CreateResponse(HttpStatusCode.OK);
            await response.WriteStringAsync(responseMessage);

            return response;
        }

        private async Task<HttpResponseData> HandlePostAsync(HttpRequestData req)
        {
            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(requestBody))
            {
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, "Request body cannot be empty.");
            }

            List<FlightPayload> flights;
            try
            {
                flights = JsonSerializer.Deserialize<List<FlightPayload>>(requestBody, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Invalid JSON received in POST /api/Flights.");
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, $"Invalid JSON payload: {ex.Message}");
            }

            if (flights == null || flights.Count == 0)
            {
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, "Request body must be a non-empty JSON array of flights.");
            }

            var entities = new List<FlightEntity>(flights.Count);
            for (int i = 0; i < flights.Count; i++)
            {
                var flight = flights[i];
                if (flight == null)
                {
                    return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, $"Flight at index {i} is null.");
                }

                string location = flight.Location?.Trim();
                string flightNumber = flight.FlightNumber?.Trim();

                if (string.IsNullOrEmpty(location))
                {
                    return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, $"Flight at index {i} is missing Location.");
                }

                if (string.IsNullOrEmpty(flightNumber))
                {
                    return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, $"Flight at index {i} is missing FlightNumber.");
                }

                if (HasInvalidTableKeyChars(location) || HasInvalidTableKeyChars(flightNumber))
                {
                    return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, $"Flight at index {i} contains invalid Table Storage key characters in Location or FlightNumber.");
                }

                if (flight.FirstSeenTimestamp == default)
                {
                    return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, $"Flight at index {i} is missing FirstSeenTimestamp.");
                }

                string positionsJson = JsonSerializer.Serialize(flight.Positions ?? []);
                if (Encoding.Unicode.GetByteCount(positionsJson) > MaxTableStringPropertyBytes)
                {
                    return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, $"Flight '{flightNumber}' Positions JSON exceeds the 64 KB Azure Table Storage property limit.");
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

            try
            {
                await EnsureTableExistsAsync();

                var saved = new List<object>(entities.Count);
                foreach (var entity in entities)
                {
                    await _tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace);
                    saved.Add(new { partitionKey = entity.PartitionKey, rowKey = entity.RowKey });
                }

                _logger.LogInformation("Stored {Count} flight(s) in table '{TableName}'.", entities.Count, _tableClient.Name);

                return await CreateJsonResponseAsync(req, HttpStatusCode.Created, new { count = entities.Count, flights = saved });
            }
            catch (RequestFailedException ex)
            {
                _logger.LogError(ex, "Failed to write flight data to table '{TableName}'.", _tableClient.Name);
                return await CreateErrorResponseAsync(req, HttpStatusCode.InternalServerError, "Failed to store flight data.");
            }
        }

        private async Task EnsureTableExistsAsync()
        {
            if (_tableInitialized)
            {
                return;
            }

            await TableInitLock.WaitAsync();
            try
            {
                if (!_tableInitialized)
                {
                    await _tableClient.CreateIfNotExistsAsync();
                    _tableInitialized = true;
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

        private static Task<HttpResponseData> CreateErrorResponseAsync(HttpRequestData req, HttpStatusCode statusCode, string message)
        {
            return CreateJsonResponseAsync(req, statusCode, new { error = message });
        }

        private static async Task<HttpResponseData> CreateJsonResponseAsync<T>(HttpRequestData req, HttpStatusCode statusCode, T payload)
        {
            var response = req.CreateResponse(statusCode);
            response.Headers.Add("Content-Type", "application/json; charset=utf-8");
            await response.WriteStringAsync(JsonSerializer.Serialize(payload));
            return response;
        }
    }

    public class FlightPayload
    {
        public string ModeSCode { get; set; }
        public string Location { get; set; }
        public string FlightNumber { get; set; }
        public List<FlightPosition> Positions { get; set; }
        public DateTimeOffset FirstSeenTimestamp { get; set; }
        public DateTimeOffset UploadedTime { get; set; }
    }

    public class FlightPosition
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public double Heading { get; set; }
        public double Altitude { get; set; }
        public DateTimeOffset Timestamp { get; set; }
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