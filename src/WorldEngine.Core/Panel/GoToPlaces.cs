using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Search;

namespace WorldEngine.Core.Panel
{
    /// <summary>What the Go to box resolved to.</summary>
    public enum GoToAnswerKind
    {
        /// <summary>Nothing to go to; the line says why. The camera does not move.</summary>
        None,
        /// <summary>No coordinates and no imported street: only the place search can answer.</summary>
        NeedsSearch,
        Coordinates,
        /// <summary>One of the Import's road names.</summary>
        Street,
        /// <summary>A place the place search found inside the generated area.</summary>
        Place,
    }

    /// <summary>Where the Go to box sends the camera, or why it does not.</summary>
    public sealed class GoToAnswer
    {
        internal GoToAnswer(GoToAnswerKind kind, string query, string name, double latitude, double longitude, string line)
        {
            Kind = kind; Query = query; Name = name; Latitude = latitude; Longitude = longitude; Line = line;
        }

        public GoToAnswerKind Kind { get; }

        /// <summary>What was typed, trimmed.</summary>
        public string Query { get; }

        /// <summary>The street or place chosen; empty for coordinates and when nothing was found.</summary>
        public string Name { get; }

        public double Latitude { get; }
        public double Longitude { get; }

        /// <summary>
        /// For the status line: what was chosen (put before the camera line, <see cref="PanelTexts.GoneTo"/>),
        /// or why the camera did not move. Empty for coordinates.
        /// </summary>
        public string Line { get; }

        /// <summary>The camera goes to <see cref="Latitude"/>, <see cref="Longitude"/>.</summary>
        public bool Found => Kind == GoToAnswerKind.Coordinates || Kind == GoToAnswerKind.Street || Kind == GoToAnswerKind.Place;

        public bool NeedsSearch => Kind == GoToAnswerKind.NeedsSearch;
    }

    /// <summary>
    /// The finished screen's Go to box (ticket #96). What is typed is tried, in order, as coordinates
    /// ("latitude, longitude"), as one of the Import's planned road names, and last as a place the
    /// place search finds inside the generated area. The first two answer at once with no download;
    /// only the search goes to the network (<see cref="SearchAsync"/>, to run off the main thread).
    /// Street names match ignoring case, spaces and punctuation; a whole name wins, else a prefix;
    /// of several matching streets the one nearest the map centre is chosen and the line says so.
    /// </summary>
    public sealed class GoToPlaces
    {
        private readonly MapCoordinateContext _context;
        private readonly double _half;
        private readonly IReadOnlyList<Street> _streets;

        /// <param name="request">The Import the map was generated from (its centre, Scale and map size).</param>
        /// <param name="roads">Its planned roads; null when none were planned.</param>
        public GoToPlaces(ImportRequest request, RoadsPlan? roads)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            _context = MapCoordinateContext.CreateSquare(request.Centre, request.RealWorldWidthMetres, 0d, request.Scale);
            _half = request.MapSizeMetres / 2d;
            _streets = Streets(roads);
            Area = Box(_context);
        }

        /// <summary>The generated area as a latitude and longitude box; null when it crosses the antimeridian.</summary>
        public PlaceSearchBox? Area { get; }

        /// <summary>Coordinates or an imported street, at once; otherwise <see cref="GoToAnswerKind.NeedsSearch"/> (or <see cref="GoToAnswerKind.None"/> for an empty box).</summary>
        public GoToAnswer Resolve(string typed)
        {
            string query = (typed ?? string.Empty).Trim();
            if (query.Length == 0) return new GoToAnswer(GoToAnswerKind.None, query, string.Empty, 0, 0, PanelTexts.GoToEmpty);
            if (PlaceSearch.TryCoordinates(query, out double latitude, out double longitude))
                return new GoToAnswer(GoToAnswerKind.Coordinates, query, string.Empty, latitude, longitude, string.Empty);
            string key = Key(query);
            if (key.Length > 0)
            {
                List<Street> matches = _streets.Where(s => s.Key == key).ToList();
                if (matches.Count == 0) matches = _streets.Where(s => s.Key.StartsWith(key, StringComparison.Ordinal)).ToList();
                if (matches.Count > 0)
                {
                    Street chosen = matches.OrderBy(s => s.DistanceSquared).ThenBy(s => s.Key, StringComparer.Ordinal).First();
                    Wgs84Coordinate at = _context.CS2ToReal(new Cs2HorizontalCoordinate(chosen.X, chosen.Z));
                    string line = matches.Count == 1 ? chosen.Name : PanelTexts.GoToStreetChosen(matches.Count, query, chosen.Name);
                    return new GoToAnswer(GoToAnswerKind.Street, query, chosen.Name, at.LatitudeDegrees, at.LongitudeDegrees, line);
                }
            }
            return new GoToAnswer(GoToAnswerKind.NeedsSearch, query, string.Empty, 0, 0, PanelTexts.GoToSearching(query));
        }

        /// <summary>The first place of a search outcome that lies inside the generated area, or why there is none.</summary>
        public GoToAnswer FromSearch(string typed, PlaceSearchOutcome outcome)
        {
            if (outcome == null) throw new ArgumentNullException(nameof(outcome));
            string query = (typed ?? string.Empty).Trim();
            PlaceSearchResult? inside = outcome.Results.FirstOrDefault(Inside);
            if (inside != null)
                return new GoToAnswer(GoToAnswerKind.Place, query, inside.DisplayName, inside.Latitude, inside.Longitude, inside.DisplayName);
            return new GoToAnswer(GoToAnswerKind.None, query, string.Empty, 0, 0,
                outcome.Unavailable && outcome.Results.Count == 0 ? PanelTexts.GoToSearchDown(query) : PanelTexts.GoToNotFound(query));
        }

        /// <summary><see cref="Resolve"/>, then for a name that is no street the place search limited to the generated area.</summary>
        public async Task<GoToAnswer> SearchAsync(string typed, ISourceData source, CancellationToken token)
        {
            GoToAnswer now = Resolve(typed);
            if (!now.NeedsSearch) return now;
            PlaceSearchOutcome outcome = await PlaceSearch.SearchAsync(now.Query, source, token, Area).ConfigureAwait(false);
            return FromSearch(now.Query, outcome);
        }

        private bool Inside(PlaceSearchResult place)
        {
            Cs2HorizontalCoordinate at = _context.RealToCS2(new Wgs84Coordinate(place.Latitude, place.Longitude));
            return Math.Abs(at.X) <= _half && Math.Abs(at.Z) <= _half;
        }

        /// <summary>A name for matching: its letters and digits only, in lower case.</summary>
        internal static string Key(string name)
        {
            var key = new StringBuilder(name.Length);
            foreach (char c in name)
                if (char.IsLetterOrDigit(c)) key.Append(char.ToLowerInvariant(c));
            return key.ToString();
        }

        /// <summary>One entry per street name, at the middle of its piece nearest the map centre.</summary>
        private static IReadOnlyList<Street> Streets(RoadsPlan? roads)
        {
            if (roads == null) return Array.Empty<Street>();
            var nearest = new Dictionary<string, Street>(StringComparer.Ordinal);
            foreach (RoadSubmission piece in roads.Submissions)
            {
                if (piece.Name.Length == 0) continue;
                string key = Key(piece.Name);
                if (key.Length == 0) continue;
                // The cubic's middle (t = 0.5).
                double x = (piece.Start.X + 3 * piece.Control1.X + 3 * piece.Control2.X + piece.End.X) / 8d;
                double z = (piece.Start.Z + 3 * piece.Control1.Z + 3 * piece.Control2.Z + piece.End.Z) / 8d;
                var street = new Street(key, piece.Name, x, z);
                if (!nearest.TryGetValue(key, out Street? best) || street.DistanceSquared < best.DistanceSquared) nearest[key] = street;
            }
            return nearest.Values.ToArray();
        }

        private static PlaceSearchBox? Box(MapCoordinateContext context)
        {
            IReadOnlyList<Wgs84Coordinate> corners = context.MapBoundaryWgs84;
            double west = corners.Min(c => c.LongitudeDegrees), east = corners.Max(c => c.LongitudeDegrees);
            if (east - west > 180d) return null;
            return new PlaceSearchBox(west, corners.Min(c => c.LatitudeDegrees), east, corners.Max(c => c.LatitudeDegrees));
        }

        private sealed class Street
        {
            public Street(string key, string name, double x, double z) { Key = key; Name = name; X = x; Z = z; }
            public string Key { get; }
            public string Name { get; }
            public double X { get; }
            public double Z { get; }
            public double DistanceSquared => X * X + Z * Z;
        }
    }
}
