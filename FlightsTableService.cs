using System;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;

namespace flightsapi
{
    public class FlightsTableService
    {
        private readonly TableClient _locationsTableClient;

        public FlightsTableService(string connectionString)
        {
            _locationsTableClient = new TableClient(connectionString, "Locations");
        }

        public async Task InsertLocationAsync(DeviceLocation location)
        {
            var locationEntity = new LocationEntity(location.LocationId, location.IanaTimeZone, location.WindowsTimeZone);
            await _locationsTableClient.UpsertEntityAsync(locationEntity, TableUpdateMode.Replace);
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
}