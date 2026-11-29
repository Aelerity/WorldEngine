namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Whether pedestrians may use a cycleway that has no foot tag, by country, from the
    /// OpenStreetMap wiki's access defaults (OSM tags for routing/Access restrictions, read
    /// 2026-11-12). The country is found from rough bounding boxes around the map centre; where boxes
    /// overlap a border, a country that allows walking wins, so a doubtful cycleway is shared.
    /// </summary>
    internal static class PathAccessDefaults
    {
        // (name, south, west, north, east, pedestrians allowed on an untagged cycleway)
        private static readonly (string Name, double S, double W, double N, double E, bool Foot)[] Allowed =
        {
            ("the Netherlands", 50.75, 3.3, 53.6, 7.25, true),
            ("Belgium", 49.5, 2.5, 51.5, 6.4, true),
            ("Denmark", 54.55, 8.0, 57.8, 15.2, true),
            ("the United Kingdom", 49.9, -8.7, 60.9, 1.8, true),
            ("Finland", 59.7, 20.5, 70.1, 31.6, true),
            ("Sweden", 55.3, 11.0, 69.1, 24.2, true),
            ("the United States", 24.4, -125.0, 49.4, -66.9, true),
            ("the United States (Alaska)", 51.0, -170.0, 71.5, -129.9, true),
            ("the United States (Hawaii)", 18.8, -160.3, 22.3, -154.7, true),
        };

        private static readonly (string Name, double S, double W, double N, double E, bool Foot)[] NotAllowed =
        {
            ("Austria", 46.37, 9.53, 49.02, 17.17, false),
            ("Switzerland", 45.8, 5.95, 47.81, 10.5, false),
            ("Germany", 47.27, 5.87, 55.06, 15.04, false),
            ("France", 41.3, -5.2, 51.1, 9.6, false),
            ("Spain", 36.0, -9.4, 43.8, 3.4, false),
            ("Italy", 36.6, 6.6, 47.1, 18.6, false),
        };

        /// <summary>True or false with the country's name, or null with an empty name when no default is known.</summary>
        public static (bool? Foot, string Region) At(double latitude, double longitude)
        {
            foreach (var c in Allowed) if (Inside(c, latitude, longitude)) return (c.Foot, c.Name);
            foreach (var c in NotAllowed) if (Inside(c, latitude, longitude)) return (c.Foot, c.Name);
            return (null, string.Empty);
        }

        private static bool Inside((string Name, double S, double W, double N, double E, bool Foot) c, double lat, double lon) =>
            lat >= c.S && lat <= c.N && lon >= c.W && lon <= c.E;
    }
}
