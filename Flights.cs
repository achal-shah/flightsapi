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
        private readonly AircraftLookupService _aircraftLookupService;

        public Flights(ILogger<Flights> logger, FlightsTableService tableService, AircraftLookupService aircraftLookupService)
        {
            _logger = logger;
            _flightsTableService = tableService;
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
            await _aircraftLookupService.EnrichFlightsAsync(flights, req.FunctionContext.CancellationToken);

            var response = req.CreateResponse(HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json");
            response.WriteString(JsonSerializer.Serialize(flights));

            return response;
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
                var (count, saved) = await _flightsTableService.InsertFlightsAsync(flights);

                return await CreateJsonResponseAsync(req, HttpStatusCode.Created, new { count, saved });
            }
            catch (InvalidDataException ide)
            {
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, ide.Message);
            }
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