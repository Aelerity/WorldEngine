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
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Search
{
    /// <summary>One place that matched a search.</summary>
    public sealed class PlaceSearchResult
    {
        public PlaceSearchResult(string displayName, string type, double latitude, double longitude)
        {
            DisplayName = displayName; Type = type; Latitude = latitude; Longitude = longitude;
        }

        /// <summary>The full name, for example "Springfield, Sangamon County, Illinois, United States".</summary>
        public string DisplayName { get; }
        /// <summary>The OpenStreetMap type, for example "administrative" or "city".</summary>
        public string Type { get; }
        public double Latitude { get; }
        public double Longitude { get; }
    }

    /// <summary>The places found, or none with a short message for the player.</summary>
    public sealed class PlaceSearchOutcome
    {
        public PlaceSearchOutcome(IReadOnlyList<PlaceSearchResult> results, string message, bool unavailable = false)
        {
            Results = results; Message = message; Unavailable = unavailable;
        }

        public IReadOnlyList<PlaceSearchResult> Results { get; }
        /// <summary>Empty when there are results; otherwise says why there are none.</summary>
        public string Message { get; }

        /// <summary>The search server could not be asked or its answer not read, as opposed to finding nothing.</summary>
        public bool Unavailable { get; }
    }

    /// <summary>A latitude and longitude box a search is limited to (ticket #96: the generated area).</summary>
    public sealed class PlaceSearchBox
    {
        public PlaceSearchBox(double west, double south, double east, double north)
        {
            West = west; South = south; East = east; North = north;
        }

        public double West { get; }
        public double South { get; }
        public double East { get; }
        public double North { get; }
    }

    /// <summary>
    /// Place-name search on OpenStreetMap's Nominatim service. Each call sends at most one request,
    /// identifies the mod generically and never retries, as Nominatim's usage policy asks; it is
    /// meant for an explicit search action, never for search-as-you-type. Never throws for a
    /// failed or empty search: the outcome carries a short message instead.
    /// </summary>
    public static class PlaceSearch
    {
        public const int MaximumResults = 5;

        /// <summary>Generic identification of the mod; carries no personal information.</summary>
        public const string UserAgent = Providers.Networking.ClientIdentity.UserAgent;

        private const string Endpoint = "https://nominatim.openstreetmap.org/search?format=jsonv2&limit=";

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("nominatim"),
            new DatasetId("osm-place-search"),
            "1",
            new[] { ProviderLayerKind.Poi },
            ProviderCoverage.Global,
            null,
            ProviderAuthorityTier.Community,
            0,
            CredentialRequirement.None,
            // One request at a time, at most one per second, no retries.
            new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 0, TimeSpan.FromSeconds(20), 1024L * 1024L),
            new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors"));

        /// <param name="within">When given, only places inside this box are asked for (Nominatim's bounded viewbox).</param>
        public static async Task<PlaceSearchOutcome> SearchAsync(string query, ISourceData source, CancellationToken token, PlaceSearchBox? within = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            query = (query ?? string.Empty).Trim();
            if (query.Length == 0) return None(PanelTexts.SearchEmpty);
            // Coordinates need no search, so they work when the search server is unavailable.
            if (TryCoordinates(query, out double typedLatitude, out double typedLongitude))
                return new PlaceSearchOutcome(new[] { new PlaceSearchResult(TypedCoordinates, "decimal degrees", typedLatitude, typedLongitude) }, string.Empty);

            SourceResponse response;
            try
            {
                response = await source.FetchAsync(Request(query, within), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                response = SourceResponse.Failed(null, "request failed");
            }
            if (!response.Succeeded) return None(PanelTexts.SearchUnavailable, unavailable: true);

            List<PlaceSearchResult> results;
            try
            {
                using (Stream stream = response.OpenRead())
                    results = Parse(stream);
            }
            catch (Exception)
            {
                return None(PanelTexts.SearchUnreadable, unavailable: true);
            }
            return results.Count == 0
                ? None(PanelTexts.SearchNothingFound(query))
                : new PlaceSearchOutcome(results, string.Empty);
        }

        /// <summary>The result's name when the query was coordinates.</summary>
        public const string TypedCoordinates = PanelTexts.TypedCoordinates;

        /// <summary>
        /// A query of two decimal numbers, separated by a comma and/or spaces, that are a latitude
        /// (-90 to 90) and a longitude (-180 to 180) in that order.
        /// </summary>
        public static bool TryCoordinates(string query, out double latitude, out double longitude)
        {
            latitude = longitude = 0;
            string[] parts = (query ?? string.Empty).Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 2
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out latitude)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out longitude)
                && latitude >= -90 && latitude <= 90 && longitude >= -180 && longitude <= 180;
        }

        private static DownloadRequestSpec Request(string query, PlaceSearchBox? within)
        {
            string limit = MaximumResults.ToString(CultureInfo.InvariantCulture);
            var options = new Dictionary<string, string> { { "q", query }, { "format", "jsonv2" }, { "limit", limit } };
            string uri = Endpoint + limit + "&q=" + Uri.EscapeDataString(query);
            if (within != null)
            {
                // Nominatim's viewbox is two corners as longitude,latitude; bounded=1 keeps only places inside it.
                string box = string.Join(",", new[] { within.West, within.North, within.East, within.South }
                    .Select(v => v.ToString("0.######", CultureInfo.InvariantCulture)));
                options.Add("viewbox", box);
                options.Add("bounded", "1");
                uri += "&viewbox=" + Uri.EscapeDataString(box) + "&bounded=1";
            }
            var identity = new ProviderRequestIdentity(Descriptor, "GET", "nominatim-search", options);
            return new DownloadRequestSpec(identity, (_, attempt) =>
            {
                var message = new HttpRequestMessage(HttpMethod.Get, uri);
                message.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                message.Headers.TryAddWithoutValidation("Accept", "application/json");
                return message;
            });
        }

        private static List<PlaceSearchResult> Parse(Stream stream)
        {
            var serializer = new DataContractJsonSerializer(typeof(NominatimPlace[]));
            var places = serializer.ReadObject(stream) as NominatimPlace[] ?? throw new InvalidDataException("empty response");
            var results = new List<PlaceSearchResult>(places.Length);
            foreach (NominatimPlace place in places)
            {
                if (place == null
                    || !double.TryParse(place.Lat, NumberStyles.Float, CultureInfo.InvariantCulture, out double latitude)
                    || !double.TryParse(place.Lon, NumberStyles.Float, CultureInfo.InvariantCulture, out double longitude)
                    || latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
                    continue;
                string name = string.IsNullOrWhiteSpace(place.DisplayName) ? place.Name ?? string.Empty : place.DisplayName!;
                results.Add(new PlaceSearchResult(name, place.Type ?? string.Empty, latitude, longitude));
                if (results.Count == MaximumResults) break;
            }
            return results;
        }

        private static PlaceSearchOutcome None(string message, bool unavailable = false) =>
            new PlaceSearchOutcome(Array.Empty<PlaceSearchResult>(), message, unavailable);

        [DataContract]
        private sealed class NominatimPlace
        {
            [DataMember(Name = "display_name")] public string? DisplayName { get; set; }
            [DataMember(Name = "name")] public string? Name { get; set; }
            [DataMember(Name = "type")] public string? Type { get; set; }
            [DataMember(Name = "lat")] public string? Lat { get; set; }
            [DataMember(Name = "lon")] public string? Lon { get; set; }
        }
    }
}
