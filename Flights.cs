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
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly ILogger<Flights> _logger;

        private readonly FlightsTableService _flightsTableService;
        private readonly FlightIngestQueueService _flightIngestQueueService;
        private readonly AircraftLookupService _aircraftLookupService;

        public Flights(
            ILogger<Flights> logger,
            FlightsTableService tableService,
            FlightIngestQueueService queueService,
            AircraftLookupService aircraftLookupService)
        {
            _logger = logger;
            _flightsTableService = tableService;
            _flightIngestQueueService = queueService;
            _aircraftLookupService = aircraftLookupService;
        }

        [Function("Flights")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post")] HttpRequestData req)
        {
            _logger.LogInformation("C# HTTP trigger function processed a {Method} request.", req.Method);

            return await HandlePostAsync(req);
        }

        [Function("HttpFlightsTrigger")]
          public async Task<HttpResponseData> RunGetFlights(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "flights/{id}/{daysAgo?}/{hour?}")]
            HttpRequestData req, string id, int? daysAgo, int? hour)
        {
            _logger.LogInformation("C# HTTP trigger function processed a {Method} request.", req.Method);
            if (string.IsNullOrEmpty(id))
            {
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, "Location id not provided.");
            }

            if (daysAgo == null)
            {
                daysAgo = 0;
            }

            IList<FlightPayload> flights = await _flightsTableService.GetFlightsAsync(locationId: id, locationHour: hour, daysAgo: (int)daysAgo);

            var response = req.CreateResponse(HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json");
            response.WriteString(JsonSerializer.Serialize(flights));

            return response;
        }

        [Function("ProcessFlightIngest")]
        public async Task ProcessFlightIngestAsync(
            [QueueTrigger(FlightIngestQueueService.QueueName, Connection = "AzureWebJobsStorage")] string message,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                _logger.LogWarning("Received empty flight ingest queue message; skipping.");
                return;
            }

            FlightPayload flight;
            try
            {
                flight = JsonSerializer.Deserialize<FlightPayload>(message, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Failed to deserialize flight ingest queue message; skipping malformed payload.");
                return;
            }

            if (flight == null)
            {
                _logger.LogWarning("Deserialized null flight from ingest queue message; skipping.");
                return;
            }

            await _aircraftLookupService.EnrichFlightAsync(flight, cancellationToken);

            try
            {
                var (partitionKey, rowKey) = await _flightsTableService.UpsertFlightAsync(flight, cancellationToken);
                _logger.LogInformation(
                    "Saved enriched flight {PartitionKey}/{RowKey} (ModeS={ModeSCode}, IcaoType={IcaoType}, Registration={Registration}).",
                    partitionKey,
                    rowKey,
                    flight.ModeSCode,
                    flight.IcaoType,
                    flight.Registration);
            }
            catch (InvalidDataException ex)
            {
                _logger.LogError(
                    ex,
                    "Invalid flight payload in ingest queue (ModeS={ModeSCode}, FlightNumber={FlightNumber}); skipping.",
                    flight.ModeSCode,
                    flight.FlightNumber);
            }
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

            try
            {
                DateTimeOffset receivedUtc = DateTimeOffset.UtcNow;
                for (int i = 0; i < flights.Count; i++)
                {
                    FlightsTableService.ValidateFlight(flights[i], i);
                    if (flights[i].UploadedTime == default)
                    {
                        flights[i].UploadedTime = receivedUtc;
                    }
                }
            }
            catch (InvalidDataException ide)
            {
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, ide.Message);
            }

            await _flightIngestQueueService.EnqueueFlightsAsync(flights, req.FunctionContext.CancellationToken);

            return await CreateJsonResponseAsync(req, HttpStatusCode.Accepted, new { queued = flights.Count });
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
}