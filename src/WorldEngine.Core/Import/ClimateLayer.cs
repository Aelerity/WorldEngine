using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    public sealed class ClimateMonth
    {
        internal ClimateMonth(int month, double temperatureCelsius, double precipitationMillimetres)
        {
            Month = month;
            TemperatureCelsius = temperatureCelsius;
            PrecipitationMillimetres = precipitationMillimetres;
        }

        public int Month { get; }

        /// <summary>Target position for a monthly mean on the editor's equal-length, normalized calendar.</summary>
        public double YearMidpoint => (Month - 0.5d) / 12d;

        public double TemperatureCelsius { get; }
        public double PrecipitationMillimetres { get; }
    }

    public sealed class ClimatePlan
    {
        public const string ReportFeature = "Map climate";
        public const string ApproximationReason = "CS2_REPRESENTATION_APPROXIMATION";

        internal ClimatePlan(Wgs84Coordinate centre, string koppenClass, ClimateMonth[] months)
        {
            Centre = centre;
            KoppenClass = koppenClass;
            Months = Array.AsReadOnly(months);
        }

        public Wgs84Coordinate Centre { get; }
        public string KoppenClass { get; }
        public IReadOnlyList<ClimateMonth> Months { get; }

        public string Summary() => FormattableString.Invariant(
            $"Köppen {KoppenClass}, {ClimateLayer.NormalsSource}, monthly mean temperature {Months.Min(m => m.TemperatureCelsius):0.0} to {Months.Max(m => m.TemperatureCelsius):0.0} °C, annual precipitation {Months.Sum(m => m.PrecipitationMillimetres):0} mm");

        public IReadOnlyList<ClimateSeason> Seasons(ClimateWeather wet)
        {
            // shortcut: T2M is a mean. Replace these indicative daily ranges (°C) and quarter-range
            // deviations with measured diurnal ranges and variability when the source provides them.
            double range = KoppenClass switch
            {
                "Csa" or "Csb" or "Csc" => 12d,
                "Cfa" or "Cfb" or "Cfc" => 7d,
                _ when KoppenClass.StartsWith("A", StringComparison.Ordinal) => 6d,
                _ when KoppenClass.StartsWith("B", StringComparison.Ordinal) => 16d,
                _ when KoppenClass.StartsWith("C", StringComparison.Ordinal) || KoppenClass.StartsWith("D", StringComparison.Ordinal) => 10d,
                _ when KoppenClass.StartsWith("E", StringComparison.Ordinal) => 6d,
                _ => 8d
            };
            return Months.Select(month => new ClimateSeason(month, Centre.LatitudeDegrees < 0d, range, wet)).ToArray();
        }
    }

    internal static class ClimateLayer
    {
        internal const string ProviderName = "nasa-power";
        internal const string NormalsSource = "NASA POWER 1991–2020 (MERRA-2 regional grid)";
        private const int FirstYear = 1991;
        private const int LastYear = 2020;
        private const string Temperature = "T2M";
        private const string Precipitation = "PRECTOTCORR";
        private const string Endpoint = "https://power.larc.nasa.gov/api/temporal/monthly/point";
        private const string Query = "community=AG&parameters=" + Temperature + "," + Precipitation + "&start=1991&end=2020&format=JSON";

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId(ProviderName), new DatasetId("merra2-monthly"), "1991-2020",
            new[] { ProviderLayerKind.Climate }, ProviderCoverage.Global, null, ProviderAuthorityTier.GlobalReference, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 0, TimeSpan.FromSeconds(15), 256 * 1024L),
            new LicenseDescriptor("nasa-power-unrestricted", LicenseClass.Permissive, "https://registry.opendata.aws/nasa-power/",
                "NASA Langley Research Center Prediction Of Worldwide Energy Resources (POWER) project"));

        internal static async Task<ClimatePlan?> PlanAsync(Wgs84Coordinate centre, ISourceData source, List<ReportEntry> entries,
            List<string> notes, CancellationToken token)
        {
            string zone = KoppenGeiger.Symbol(KoppenGeiger.CodeAt(centre.LatitudeDegrees, centre.LongitudeDegrees));
            SourceResponse response = await source.FetchAsync(Request(centre), token).ConfigureAwait(false);
            if (!response.Succeeded)
            {
                entries.Add(new ReportEntry(Outcome.Skipped, ClimatePlan.ReportFeature, $"NASA POWER normals unavailable: {response.Failure} (Köppen {zone} at {centre})."));
                return null;
            }

            using Stream stream = response.OpenRead();
            ClimateMonth[] months = ReadNormals(stream);
            if (response.IsStandIn) notes.Add(response.Note);
            var plan = new ClimatePlan(centre, zone, months);
            entries.Add(new ReportEntry(Outcome.Approximated, ClimatePlan.ReportFeature,
                ClimatePlan.ApproximationReason + " · " + plan.Summary() + " · 12 calendar months with estimated day/night temperatures and weather controls."));
            return plan;
        }

        internal static DownloadRequestSpec Request(Wgs84Coordinate centre)
        {
            string uri = FormattableString.Invariant($"{Endpoint}?{Query}&latitude={centre.LatitudeDegrees:R}&longitude={centre.LongitudeDegrees:R}");
            var identity = new ProviderRequestIdentity(Descriptor, "GET", uri);
            return new DownloadRequestSpec(identity, _ =>
            {
                var message = new HttpRequestMessage(HttpMethod.Get, uri);
                message.Headers.TryAddWithoutValidation("User-Agent", ClientIdentity.UserAgent);
                message.Headers.Accept.ParseAdd("application/json");
                return message;
            });
        }

        private static ClimateMonth[] ReadNormals(Stream stream)
        {
            var serializer = new DataContractJsonSerializer(typeof(PowerPoint), new DataContractJsonSerializerSettings
            {
                UseSimpleDictionaryFormat = true
            });
            PowerPoint? point;
            try { point = serializer.ReadObject(stream) as PowerPoint; }
            catch (SerializationException ex) { throw new InvalidDataException("NASA POWER did not return valid monthly JSON.", ex); }
            if (point?.Properties?.Series == null || point.Units == null
                || !point.Properties.Series.TryGetValue(Temperature, out var temperatures) || temperatures == null
                || !point.Properties.Series.TryGetValue(Precipitation, out var precipitation) || precipitation == null
                || !point.Units.TryGetValue(Temperature, out var temperatureMetadata) || temperatureMetadata?.Units != "C"
                || !point.Units.TryGetValue(Precipitation, out var precipitationMetadata) || precipitationMetadata?.Units != "mm/day")
                throw new InvalidDataException("NASA POWER response is missing monthly temperature in C or precipitation in mm/day.");

            const int years = LastYear - FirstYear + 1;
            var months = new ClimateMonth[12];
            for (int month = 1; month <= months.Length; month++)
            {
                double temperatureSum = 0d, precipitationSum = 0d;
                for (int year = FirstYear; year <= LastYear; year++)
                {
                    string key = (year * 100 + month).ToString(CultureInfo.InvariantCulture);
                    if (!temperatures.TryGetValue(key, out double temperature) || !Wgs84Coordinate.IsFinite(temperature)
                        || temperature <= -273.15 || !precipitation.TryGetValue(key, out double rate)
                        || !Wgs84Coordinate.IsFinite(rate) || rate < 0d)
                        throw new InvalidDataException("NASA POWER has missing or invalid values for " + key + ".");
                    temperatureSum += temperature;
                    precipitationSum += rate * DateTime.DaysInMonth(year, month);
                }
                if (!Wgs84Coordinate.IsFinite(temperatureSum) || !Wgs84Coordinate.IsFinite(precipitationSum))
                    throw new InvalidDataException("NASA POWER monthly values are out of range.");
                months[month - 1] = new ClimateMonth(month, temperatureSum / years, precipitationSum / years);
            }
            return months;
        }

        [DataContract]
        private sealed class PowerPoint
        {
            [DataMember(Name = "properties")] public PointProperties? Properties { get; set; }
            [DataMember(Name = "parameters")] public Dictionary<string, ParameterMetadata>? Units { get; set; }
        }

        [DataContract]
        private sealed class PointProperties
        {
            [DataMember(Name = "parameter")] public Dictionary<string, Dictionary<string, double>>? Series { get; set; }
        }

        [DataContract]
        private sealed class ParameterMetadata
        {
            [DataMember(Name = "units")] public string? Units { get; set; }
        }
    }
}
