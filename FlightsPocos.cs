using System;
using System.Collections.Generic;

namespace flightsapi
{
    public class FlightPayload
    {
        public string ModeSCode { get; set; }
        public string Registration { get; set; }
        public string IcaoType { get; set; }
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

    public class DeviceLocation
    {
        public string LocationId { get; set; }
        public string IanaTimeZone { get; set; }
        public string WindowsTimeZone { get; set; }
        public string Owner { get; set; }
        public double Latitude { get; set; }
        public double Longitude{ get; set; }
    }

    public class AircraftInfo
    {
        public string ModeSCode { get; set; }
        public string Registration { get; set; }
        public string IcaoType { get; set; }
        public string Type { get; set; }
        public string Manufacturer { get; set; }
        public string RegisteredOwner { get; set; }
        public string RegisteredOwnerCountryIsoCode { get; set; }
        public bool Found { get; set; }
        public DateTimeOffset LastCheckedUtc { get; set; }
    }
}