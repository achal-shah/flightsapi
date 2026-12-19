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

        services.AddSingleton(_ => new TableClient(storageConnectionString, "Flights"));
        services.AddSingleton(_ => new FlightsTableService(storageConnectionString));
    })
    .Build();

host.Run();