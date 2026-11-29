using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Providers.Caching;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Finds a cached answer for the same area when the exact request is not in the cache. An
    /// OpenStreetMap request names its area by a bounding box written to full precision, so a centre
    /// a few centimetres off (a centre typed with six decimals instead of the seven a place search
    /// gave) is a different request. Boxes whose edges agree to within about a metre are the same area.
    /// </summary>
    internal static class SameAreaCache
    {
        private const string BoxPrefix = "overpass-bbox/";
        /// <summary>About 1.1 m of latitude; less in longitude.</summary>
        internal const double ToleranceDegrees = 1e-5;

        /// <summary>A cached request for the same area and the same query (only the box differs, within a metre); the newest first.</summary>
        public static IEnumerable<CachedRequest> SameQuery(IEnumerable<CachedRequest> cached, string canonical)
        {
            Parsed want = Parse(canonical);
            if (want.Box == null) return Enumerable.Empty<CachedRequest>();
            return cached.Where(c =>
                {
                    Parsed have = Parse(c.Canonical);
                    return SameSource(want, have) && have.DatasetVersion == want.DatasetVersion && SameArea(want.Box, have.Box)
                        && want.Options.Where(o => o.Key != "querySha256").OrderBy(o => o.Key, StringComparer.Ordinal)
                            .SequenceEqual(have.Options.Where(o => o.Key != "querySha256").OrderBy(o => o.Key, StringComparer.Ordinal));
                })
                .OrderByDescending(c => c.SavedUtc);
        }

        /// <summary>A cached request for the same area from the same source, whatever its query version; the newest first.</summary>
        public static IEnumerable<CachedRequest> AnyVersion(IEnumerable<CachedRequest> cached, string canonical)
        {
            Parsed want = Parse(canonical);
            if (want.Box == null) return Enumerable.Empty<CachedRequest>();
            return cached.Where(c => { Parsed have = Parse(c.Canonical); return SameSource(want, have) && SameArea(want.Box, have.Box); })
                .OrderByDescending(c => c.SavedUtc);
        }

        /// <summary>
        /// A cached OpenStreetMap road download (the same source, query version and options) whose area
        /// contains this request's: its answer holds every road of the smaller area, and the planner
        /// leaves out what lies outside the map. A suggested scale downloads the 1:1 area; an Import at a
        /// larger scale then asks for a smaller area inside it. The smallest such area first, then the newest.
        /// </summary>
        public static IEnumerable<CachedRequest> Containing(IEnumerable<CachedRequest> cached, string canonical)
        {
            Parsed want = Parse(canonical);
            if (want.Box == null || want.Provider != RoadProvider || want.Dataset != RoadDataset) return Enumerable.Empty<CachedRequest>();
            double[] inner = want.Box;
            return cached.Select(c => (Request: c, Have: Parse(c.Canonical)))
                .Where(x => SameSource(want, x.Have) && x.Have.DatasetVersion == want.DatasetVersion && x.Have.Box != null && Contains(x.Have.Box, inner)
                    && want.Options.Where(o => o.Key != "querySha256").OrderBy(o => o.Key, StringComparer.Ordinal)
                        .SequenceEqual(x.Have.Options.Where(o => o.Key != "querySha256").OrderBy(o => o.Key, StringComparer.Ordinal)))
                .OrderBy(x => (x.Have.Box![2] - x.Have.Box[0]) * (x.Have.Box[3] - x.Have.Box[1]))
                .ThenByDescending(x => x.Request.SavedUtc)
                .Select(x => x.Request);
        }

        // The road download (OpenStreetMapTransportProvider); the street-tree download is another dataset.
        private const string RoadProvider = "openstreetmap", RoadDataset = "osm-transport";

        // South, west, north, east: the outer box holds the inner one (to within about a metre).
        private static bool Contains(double[] outer, double[] inner) =>
            outer[0] <= inner[0] + ToleranceDegrees && outer[1] <= inner[1] + ToleranceDegrees
            && outer[2] >= inner[2] - ToleranceDegrees && outer[3] >= inner[3] - ToleranceDegrees;

        /// <summary>The query version a cached request was made with, for the report.</summary>
        public static string QueryVersion(string canonical)
        {
            Parsed p = Parse(canonical);
            return p.Options.TryGetValue("queryContract", out string? v) ? v : p.DatasetVersion;
        }

        private static bool SameSource(Parsed a, Parsed b) => a.Provider == b.Provider && a.Dataset == b.Dataset && a.Method == b.Method;

        private static bool SameArea(double[]? a, double[]? b) =>
            a != null && b != null && Enumerable.Range(0, 4).All(i => Math.Abs(a[i] - b[i]) <= ToleranceDegrees);

        private sealed class Parsed
        {
            public string Provider = string.Empty, Dataset = string.Empty, DatasetVersion = string.Empty, Method = string.Empty;
            public double[]? Box;
            public Dictionary<string, string> Options = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        private static Parsed Parse(string canonical)
        {
            var p = new Parsed();
            foreach (string raw in canonical.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq), value = line.Substring(eq + 1);
                switch (key)
                {
                    case "provider": p.Provider = value; break;
                    case "dataset": p.Dataset = value; break;
                    case "datasetVersion": p.DatasetVersion = value; break;
                    case "method": p.Method = value; break;
                    case "resource": p.Box = Box(value); break;
                    case "option":
                        int oeq = value.IndexOf('=');
                        if (oeq > 0) p.Options[value.Substring(0, oeq)] = value.Substring(oeq + 1);
                        break;
                }
            }
            return p;
        }

        private static double[]? Box(string resource)
        {
            if (!resource.StartsWith(BoxPrefix, StringComparison.Ordinal)) return null;
            string[] parts = resource.Substring(BoxPrefix.Length).Split(',');
            if (parts.Length != 4) return null;
            var box = new double[4];
            for (int i = 0; i < 4; i++)
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out box[i])) return null;
            return box;
        }
    }
}
