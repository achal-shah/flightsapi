using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace flightsapi
{
    public class Flights
    {
        private readonly ILogger<Flights> _logger;

        public Flights(ILogger<Flights> logger)
        {
            _logger = logger;
        }

        [Function("Flights")]
        public async Task<HttpResponseData> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post")] HttpRequestData req)
        {
            _logger.LogInformation("C# HTTP trigger function processed a request.");

            var userName = req.Headers.TryGetValues("X-MS-CLIENT-PRINCIPAL-NAME", out var values) 
                ? values.FirstOrDefault() 
                : null;


            // Query parameter
            string name = req.Query["name"];

            // Body
            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();
            if (!string.IsNullOrEmpty(requestBody))
            {
                using JsonDocument document = JsonDocument.Parse(requestBody);
                if (document.RootElement.TryGetProperty("name", out JsonElement nameElement))
                {
                    name ??= nameElement.GetString();
                }
            }

            string responseMessage = string.IsNullOrEmpty(name)
                ? "This HTTP triggered function executed successfully. Pass a name in the query string or in the request body for a personalized response."
                : $"Hello, {name} from {userName}. This HTTP triggered function executed successfully.";

            var response = req.CreateResponse();
            response.WriteString(responseMessage);

            return response;
        }
    }
}