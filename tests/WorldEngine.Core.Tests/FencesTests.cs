using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    internal static class FencesTests
    {
        private const string Xml = @"<osm>
  <node id=""1"" lat=""-0.001"" lon=""-0.001""/><node id=""2"" lat=""-0.001"" lon=""0.001""/>
  <node id=""3"" lat=""0.001"" lon=""0.001""/><node id=""4"" lat=""0.001"" lon=""-0.001""/>
  <node id=""5"" lat=""0"" lon=""-0.002""/><node id=""6"" lat=""0"" lon=""0.002""/>
  <node id=""7"" lat=""0.002"" lon=""-0.002""/><node id=""8"" lat=""0.002"" lon=""0.002""/>
  <node id=""9"" lat=""0.003"" lon=""-0.002""/><node id=""10"" lat=""0.003"" lon=""0.002""/>
  <node id=""11"" lat=""0"" lon=""-0.0005""/><node id=""12"" lat=""0"" lon=""0.0005""/>
  <way id=""50""><nd ref=""1""/><nd ref=""2""/><nd ref=""3""/></way>
  <way id=""51""><nd ref=""1""/><nd ref=""4""/><nd ref=""3""/></way>
  <way id=""101""><nd ref=""5""/><nd ref=""6""/><tag k=""barrier"" v=""fence""/></way>
  <way id=""102""><nd ref=""7""/><nd ref=""8""/><tag k=""barrier"" v=""fence""/></way>
  <way id=""103""><nd ref=""9""/><nd ref=""10""/><tag k=""barrier"" v=""hedge""/></way>
  <way id=""104""><nd ref=""7""/><nd ref=""999""/><nd ref=""8""/><tag k=""barrier"" v=""fence""/></way>
  <way id=""105""><nd ref=""11""/><nd ref=""12""/><tag k=""barrier"" v=""hedge""/></way>
  <relation id=""60""><member type=""way"" ref=""50"" role=""outer""/><member type=""way"" ref=""51"" role=""outer""/>
    <tag k=""type"" v=""multipolygon""/><tag k=""landuse"" v=""residential""/>
  </relation>
</osm>";

        public static async Task<int> Run()
        {
            var source = new FenceSource();
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(0, 0, Array.Empty<Layer>(), 2000), source, null, CancellationToken.None);
            Check(source.Fetches == 0 && result.Report.Layers.Count == 0, "an unselected Layer sends no request");

            var settings = PanelSettings.Parse("layersOff=Trees");
            Check(settings.Layers.Contains(Layer.Fences) && !settings.Layers.Contains(Layer.Trees), "older settings without a fence preference use the new default");
            settings.Layers = settings.Layers.Where(layer => layer != Layer.Fences).ToArray();
            Check(!PanelSettings.Parse(settings.ToText()).Layers.Contains(Layer.Fences), "explicit fence opt-out survives save and reload");

            var request = new ImportRequest(0, 0, new[] { Layer.Fences }, 2000)
            {
                FencePrefab = new FencePrefabCapability("fence-prefab", 2, 1),
                HedgePrefab = new FencePrefabCapability("hedge-prefab", 2, 1),
            };
            result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            LayerReport report = result.Report.Layers.Single();
            Check(source.Fetches == 1 && result.Plan.Fences != null, "fences plan independently of all other Layers");
            Check(result.Plan.Fences!.Submissions.Select(s => s.PrefabId).SequenceEqual(new[] { "fence-prefab", "hedge-prefab" }), "mapped rural fence and hedge use their own drawable prefab");
            Check(report.Built == 2 && report.Skipped == 3, "one report entry per source way");
            Check(report.Entries.Count(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("built-up")) == 2, "a fence crossing the block and a hedge wholly inside it are left out");
            Check(report.Entries.Any(e => e.Feature.Contains("104") && e.Reason.Contains("missing")), "a missing middle node does not create an invented fence");
            RoadSubmission built = result.Plan.Fences.Submissions[0];
            report = result.Report.WithFenceReadback(result.Plan.Fences,
                new[] { (built.PrefabId, (System.Collections.Generic.IReadOnlyList<RoadPoint>)new[] { built.Start, built.End }) }).Layers.Single();
            Check(report.Built == 1 && report.Skipped == 4 && report.Entries.Any(e => e.Feature.Contains("103") && e.Reason.Contains("confirmed")),
                "readback only counts a fence whose geometry and prefab the game actually created");
            Check(report.Entries.Count(e => e.Reason.Contains("built-up")) == 2, "readback preserves original skip reasons");
            Console.WriteLine("Fences tests: PASS (10 checks)");
            return 10;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Fences: " + message);
        }

        private sealed class FenceSource : ISourceData
        {
            public int Fetches { get; private set; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                Check(request.Identity.Provider.DatasetId.Value == "osm-fences-and-blocks", "the Layer uses the fence and block source");
                Fetches++;
                return Task.FromResult(SourceResponse.Content(() => new MemoryStream(Encoding.UTF8.GetBytes(Xml))));
            }
        }
    }
}
