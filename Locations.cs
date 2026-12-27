using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace flightsapi
{
    public class Locations
    {
        private readonly ILogger<Locations> _logger;
        private readonly FlightsTableService _flightsTableService;

        public Locations(ILogger<Locations> logger, FlightsTableService flightsTableService)
        {
            _logger = logger;
            _flightsTableService = flightsTableService;
        }

        [Function("HttpLocationTrigger")]
          public async Task<HttpResponseData> RunGetLocation(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "locations/{id}")] 
            HttpRequestData req, string id)
        {
            _logger.LogInformation("C# HTTP trigger function processed a {Method} request.", req.Method);
            if (string.IsNullOrWhiteSpace(id))
            {
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, "Location id not provided.");
            }

            DeviceLocation location = await _flightsTableService.GetLocationAsync(id);

            var response = req.CreateResponse(HttpStatusCode.OK);
            response.Headers.Add("Content-Type", "application/json");
            response.WriteString(JsonSerializer.Serialize(location));

            return response;
        }

        [Function("Locations")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post")] HttpRequestData req)
        {
            _logger.LogInformation("C# HTTP trigger function processed a {Method} request.", req.Method);

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(requestBody))
            {
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, "Request body is empty.");
            }


            List<DeviceLocation> locations;
            try
            {
                locations = JsonSerializer.Deserialize<List<DeviceLocation>>(requestBody);
                if (locations == null || locations.Count == 0)
                {
                    return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, "Invalid location data.");
                }
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Failed to deserialize request body.");
                return await CreateErrorResponseAsync(req, HttpStatusCode.BadRequest, "Invalid JSON format.");
            }

            try
            {
                foreach (var location in locations)
                {
                    await _flightsTableService.InsertLocationAsync(location);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to insert location into table storage.");
                return await CreateErrorResponseAsync(req, HttpStatusCode.InternalServerError, "Failed to insert location into table storage.");
            }

            var response = req.CreateResponse(HttpStatusCode.Created);
            await response.WriteStringAsync("Locations inserted successfully.");
            return response;
        }

        private async Task<HttpResponseData> CreateErrorResponseAsync(HttpRequestData req, HttpStatusCode statusCode, string message)
        {
            var response = req.CreateResponse(statusCode);
            await response.WriteStringAsync(message);
            return response;
        }
    }
}