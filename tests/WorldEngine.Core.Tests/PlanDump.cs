using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Diagnostic: "plan-dump &lt;place&gt; &lt;folder&gt;" plans a recorded place's roads at Everything
    /// and writes every road piece (pieces.tsv) and every report entry (report.tsv) for offline study.
    /// </summary>
    internal static class PlanDump
    {
        public static async Task<int> Run(string name, string folder)
        {
            TestPlace place = new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb, TestPlaces.Yosemite, TestPlaces.Monaco }
                .Single(p => p.Name == name);
            ISourceData recorded = TestPlaces.OpenRecording(place) ?? throw new Exception("no recording of " + name);
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("roads not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Directory.CreateDirectory(folder);
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            var at = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions) foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint }) at[id] = at.TryGetValue(id, out int n) ? n + 1 : 1;
            string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
            var sb = new StringBuilder("piece\tfeature\tlevel\tprefab\twidth\tlength\tsx\tsz\tex\tez\tsid\teid\tsdeg\tedeg\tselev\teelev\tc1x\tc1z\tc2x\tc2z\tsh\teh\n");
            foreach (RoadSubmission s in plan.Submissions)
                sb.Append(string.Join("\t", s.PieceId, s.Feature.Replace('\t', ' '), s.Level.ToString(CultureInfo.InvariantCulture), s.PrefabId, F(width(s)), F(ShapeModel.LengthOf(s)),
                    F(s.Start.X), F(s.Start.Z), F(s.End.X), F(s.End.Z), s.StartEndpoint, s.EndEndpoint, at[s.StartEndpoint].ToString(CultureInfo.InvariantCulture), at[s.EndEndpoint].ToString(CultureInfo.InvariantCulture),
                    F(s.StartElevationMetres), F(s.EndElevationMetres), F(s.Control1.X), F(s.Control1.Z), F(s.Control2.X), F(s.Control2.Z), F(s.StartHeightMetres), F(s.EndHeightMetres))).Append('\n');
            File.WriteAllText(Path.Combine(folder, "pieces.tsv"), sb.ToString(), new UTF8Encoding(false));
            var rb = new StringBuilder();
            foreach (ReportEntry e in report.Entries)
                rb.Append(e.Outcome).Append('\t').Append(e.Feature.Replace('\t', ' ')).Append('\t').Append(e.Reason.Replace('\t', ' ').Replace('\n', ' ')).Append('\n');
            File.WriteAllText(Path.Combine(folder, "roads-report.txt"), rb.ToString(), new UTF8Encoding(false));
            var cb = new StringBuilder("upper\tlower\tx\tz\tgap\tneed\n");
            foreach (RoadClearanceConflict c in plan.ClearanceConflicts)
                cb.Append(string.Join("\t", c.Upper.Feature, c.Lower.Feature, F(c.At.X), F(c.At.Z), F(c.GapMetres), F(c.ClearanceMetres))).Append('\n');
            File.WriteAllText(Path.Combine(folder, "conflicts.tsv"), cb.ToString(), new UTF8Encoding(false));
            Console.WriteLine("dumped " + plan.Submissions.Count + " pieces, " + report.Entries.Count + " entries; bridges " + plan.BridgesPlanned + "/" + plan.BridgesSkipped
                + " tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped + "; clearance conflicts " + plan.ClearanceConflicts.Count);
            return 0;
        }
    }
}
