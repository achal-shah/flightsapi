using System;
using Azure.Data.Tables;
using flightsapi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((context, services) =>
    {
        var storageConnectionString = context.Configuration["AzureWebJobsStorage"]
            ?? throw new InvalidOperationException("AzureWebJobsStorage configuration value is missing.");

        services.AddSingleton(_ => new FlightsTableService(storageConnectionString));
        services.AddSingleton(_ => new FlightIngestQueueService(storageConnectionString));
        services.AddHttpClient<AircraftLookupService>(client =>
        {
            client.BaseAddress = new Uri("https://api.adsbdb.com/");
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("flightsapi/1.0");
        });
    })
    .Build();

host.Run();