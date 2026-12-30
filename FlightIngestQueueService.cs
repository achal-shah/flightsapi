using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;

namespace flightsapi
{
    public class FlightIngestQueueService
    {
        public const string QueueName = "flight-ingest";
        private const int MaxConcurrentEnqueues = 8;

        private readonly QueueClient _queueClient;

        public FlightIngestQueueService(string connectionString)
        {
            var options = new QueueClientOptions
            {
                MessageEncoding = QueueMessageEncoding.Base64
            };
            _queueClient = new QueueClient(connectionString, QueueName, options);
            _queueClient.CreateIfNotExists();
        }

        public async Task EnqueueFlightsAsync(IList<FlightPayload> flights, CancellationToken cancellationToken = default)
        {
            if (flights == null || flights.Count == 0)
            {
                return;
            }

            if (flights.Count == 1)
            {
                string singleJson = JsonSerializer.Serialize(flights[0]);
                await _queueClient.SendMessageAsync(singleJson, cancellationToken);
                return;
            }

            using var semaphore = new SemaphoreSlim(MaxConcurrentEnqueues);
            var tasks = new Task[flights.Count];

            for (int i = 0; i < flights.Count; i++)
            {
                string messageJson = JsonSerializer.Serialize(flights[i]);
                tasks[i] = SendWithThrottleAsync(messageJson, semaphore, cancellationToken);
            }

            await Task.WhenAll(tasks);
        }

        private async Task SendWithThrottleAsync(string messageJson, SemaphoreSlim semaphore, CancellationToken cancellationToken)
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                await _queueClient.SendMessageAsync(messageJson, cancellationToken);
            }
            finally
            {
                semaphore.Release();
            }
        }
    }
}
