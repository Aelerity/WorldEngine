using System;
using System.IO;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Road catalogue: the game's road types as data Core plans with. Uses the captured
    /// catalogue in Fixtures/road-catalogue.txt.
    /// </summary>
    internal static class RoadCatalogueTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            LoadsTheCapturedCatalogue();
            UnreadableFilesGiveAClearError();
            ExportedTextReadsBackUnchanged();
            FindsATypeForEachCommonRoadClass();
            NarrowerAlternativesAreOrderedByWidth();
            OnlyOrdinaryStreetTypesAreChosen();
            LaneDefaultsPerClassAreOneTable();
            LaneTagsOverrideTheDefaults();
            Console.WriteLine("Road catalogue tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static RoadCatalogue Captured() =>
            RoadCatalogue.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "road-catalogue.txt"));

        private static void LoadsTheCapturedCatalogue()
        {
            RoadCatalogue catalogue = Captured();
            Check(catalogue.GameVersion.StartsWith("1.6.4f1", StringComparison.Ordinal), "captured catalogue records the game version");
            Check(!catalogue.IsProvisional, "the fixture is a real export from the game");
            Check(catalogue.Types.Count == 64, "every captured road type is loaded");
            RoadType small = catalogue.Types.Single(x => x.PrefabId == "RoadPrefab:Small Road");
            Check(small.WidthMeters == 16 && small.ForwardLanes == 1 && small.BackwardLanes == 1 && !small.OneWay && !small.Highway, "Small Road has its width, lanes and direction");
            Check(small.MinimumEdgeLengthMeters == 0 && small.BusLanes == 0, "Small Road's minimum edge length and bus lanes are read");
            RoadType bridge = catalogue.Types.Single(x => x.PrefabId == "RoadPrefab:Cable-stayed Bridge - XL Road Divided - 8 Lanes");
            Check(!bridge.BuildsOnGround && Math.Abs(bridge.MinimumEdgeLengthMeters!.Value - 76.8) < 1e-4, "a fixed-segment bridge has its minimum edge length");
            RoadType asymmetric = catalogue.Types.Single(x => x.PrefabId == "RoadPrefab:Highway Twoway Asymmetric - 1+3 lanes");
            Check(asymmetric.ForwardLanes == 3 && asymmetric.BackwardLanes == 1, "an asymmetric road has its lanes per direction");
        }

        private static void UnreadableFilesGiveAClearError()
        {
            const string Header = "format\tworldengine-road-catalogue/1\ngame\t1.6.4f1\n";
            const string Road = "road\tprefab=RoadPrefab:Small Road\twidth=16\tforward=1\tbackward=1\toneway=0\thighway=0\tground=1\tupgrade=0\tbus=?\ttram=?\tbike=?\tparking=?\tminEdge=0\n";
            Check(RoadCatalogue.Parse(Header + Road).Types.Single().PrefabId == "RoadPrefab:Small Road", "a minimal real export parses");
            Check(!RoadCatalogue.Parse(Header + Road).IsProvisional, "a real export is not provisional");
            Check(RoadCatalogue.Parse(Header + Road).Types.Single().ParkingLanes == null, "an unknown lane count stays unknown");
            Check(RoadCatalogue.Parse(Header + "provisional\tconverted by hand\n" + Road).IsProvisional, "a file with a provisional note is marked provisional");
            Fails(() => RoadCatalogue.Parse("{\"roads\":[]}"), "does not look like a road catalogue", "a file of another kind");
            Fails(() => RoadCatalogue.Parse("format\tworldengine-road-catalogue/2\n" + Road), "unsupported road catalogue format", "a newer format version");
            Fails(() => RoadCatalogue.Parse("format\tworldengine-road-catalogue/1\n" + Road), "game version", "a catalogue without the game version");
            Fails(() => RoadCatalogue.Parse(Header), "no road types", "a catalogue without road types");
            Fails(() => RoadCatalogue.Parse(""), "empty", "an empty file");
            Fails(() => RoadCatalogue.Parse(Header + Road.Replace("width=16", "width=wide")), "line 3: road width 'wide'", "a malformed width, with its line number");
            Fails(() => RoadCatalogue.Parse(Header + Road.Replace("\tminEdge=0", "")), "missing 'minEdge'", "a missing field");
            Fails(() => RoadCatalogue.Parse(Header + Road + Road), "listed twice", "a road type listed twice");
            Fails(() => RoadCatalogue.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "missing.txt")), "Cannot read the road catalogue", "a missing file");
        }

        private static void ExportedTextReadsBackUnchanged()
        {
            RoadCatalogue catalogue = Captured();
            string text = catalogue.ToText();
            RoadCatalogue again = RoadCatalogue.Parse(text);
            Check(again.ToText() == text && again.GameVersion == catalogue.GameVersion && again.ProvisionalNote == catalogue.ProvisionalNote, "the exporter's text reads back unchanged");
        }

        private static void FindsATypeForEachCommonRoadClass()
        {
            RoadCatalogue catalogue = Captured();
            Expect(catalogue, RoadClass.Motorway, RoadDirection.OneWay, null, "RoadPrefab:Highway Oneway - 2 lanes");
            Expect(catalogue, RoadClass.Motorway, RoadDirection.OneWay, 4, "RoadPrefab:Highway Oneway - 4 lanes");
            Expect(catalogue, RoadClass.Motorway, RoadDirection.TwoWay, null, "RoadPrefab:Highway Twoway - 4 lanes");
            Expect(catalogue, RoadClass.MotorwayLink, RoadDirection.OneWay, null, "RoadPrefab:Highway Oneway - 1 lane");
            Expect(catalogue, RoadClass.Trunk, RoadDirection.TwoWay, null, "RoadPrefab:Medium Road");
            Expect(catalogue, RoadClass.Primary, RoadDirection.TwoWay, null, "RoadPrefab:Medium Road");
            Expect(catalogue, RoadClass.Primary, RoadDirection.OneWay, 3, "RoadPrefab:Small Road Oneway - 3 lanes");
            Expect(catalogue, RoadClass.Secondary, RoadDirection.TwoWay, null, "RoadPrefab:Small Road");
            Expect(catalogue, RoadClass.Tertiary, RoadDirection.TwoWay, null, "RoadPrefab:Small Road");
            Expect(catalogue, RoadClass.Residential, RoadDirection.TwoWay, null, "RoadPrefab:Small Road");
            Expect(catalogue, RoadClass.Residential, RoadDirection.OneWay, null, "RoadPrefab:Small Road Oneway - 1 lane");
            Expect(catalogue, RoadClass.Residential, RoadDirection.OneWay, 2, "RoadPrefab:Small Road Oneway");
            Expect(catalogue, RoadClass.Service, RoadDirection.TwoWay, null, "RoadPrefab:Alley");
            Expect(catalogue, RoadClass.Service, RoadDirection.OneWay, null, "RoadPrefab:Alley Oneway");
            Expect(catalogue, RoadClass.Track, RoadDirection.TwoWay, null, "RoadPrefab:Gravel Road");
            Expect(catalogue, RoadClass.Primary, RoadDirection.TwoWay, 3, "RoadPrefab:Large Road");
            Expect(catalogue, RoadClass.Primary, RoadDirection.TwoWay, 9, "RoadPrefab:XL Road Divided");
            Check(catalogue.Find(RoadClass.Residential, RoadDirection.TwoWay, 0) == null, "a request for no lanes finds nothing");
        }

        private static void NarrowerAlternativesAreOrderedByWidth()
        {
            RoadCatalogue catalogue = Captured();
            RoadTypeChoice primary = catalogue.Find(RoadClass.Primary, RoadDirection.TwoWay)!;
            Check(primary.NarrowerAlternatives.Select(x => x.PrefabId).SequenceEqual(new[] { "RoadPrefab:Small Road", "RoadPrefab:Alley" }), "a primary road falls back to Small Road, then Alley");
            RoadTypeChoice motorway = catalogue.Find(RoadClass.Motorway, RoadDirection.OneWay, 5)!;
            Check(motorway.NarrowerAlternatives.Select(x => x.WidthMeters).SequenceEqual(new[] { 20d, 16d, 12d, 8d }), "a five-lane motorway falls back through every narrower one-way highway");
            Check(catalogue.Find(RoadClass.Service, RoadDirection.TwoWay)!.NarrowerAlternatives.Count == 0, "the narrowest type has no narrower alternative");
            foreach (RoadClass c in Enum.GetValues(typeof(RoadClass)).Cast<RoadClass>())
                foreach (RoadDirection d in new[] { RoadDirection.OneWay, RoadDirection.TwoWay })
                {
                    RoadTypeChoice? choice = catalogue.Find(c, d);
                    if (choice == null) continue;
                    double[] widths = choice.NarrowerAlternatives.Select(x => x.WidthMeters).ToArray();
                    Check(widths.All(w => w < choice.Best.WidthMeters) && widths.Zip(widths.Skip(1), (a, b) => a >= b).All(x => x), c + " " + d + " alternatives are narrower and widest first");
                    Check(choice.NarrowerAlternatives.All(x => x.OneWay == (d == RoadDirection.OneWay)), c + " " + d + " alternatives keep the direction");
                }
        }

        private static void OnlyOrdinaryStreetTypesAreChosen()
        {
            RoadCatalogue catalogue = Captured();
            string[] never = { "Bridge", "Quay", "Pedestrian", "Public Transport", "Dam" };
            foreach (RoadClass c in Enum.GetValues(typeof(RoadClass)).Cast<RoadClass>())
                foreach (RoadDirection d in new[] { RoadDirection.OneWay, RoadDirection.TwoWay })
                    for (int lanes = 1; lanes <= 8; lanes++)
                    {
                        RoadTypeChoice? choice = catalogue.Find(c, d, lanes);
                        if (choice == null) continue;
                        foreach (RoadType t in new[] { choice.Best }.Concat(choice.NarrowerAlternatives))
                            if (never.Any(x => t.PrefabId.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0))
                                Check(false, c + " " + d + " " + lanes + " lanes offered " + t.PrefabId);
                    }
            Check(true, "bridges, quays, pedestrian streets, upgrades and dams are never offered for a street");
            Check(catalogue.Find(RoadClass.Residential, RoadDirection.TwoWay)!.NarrowerAlternatives.All(x => x.PrefabId.IndexOf("Gravel", StringComparison.Ordinal) < 0), "a paved street does not fall back to gravel");
        }

        // The road type an untagged road of each class gets: ordinary streets are the game's small
        // two-lane road (service roads an alley), tertiary two lanes, secondary two (four only by
        // tag), primary and trunk four, motorways and their ramps highway types.
        private static void LaneDefaultsPerClassAreOneTable()
        {
            RoadCatalogue catalogue = Captured();
            var none = new System.Collections.Generic.Dictionary<string, string>();
            (RoadClass Class, bool Link, RoadDirection Direction, string Type)[] table =
            {
                (RoadClass.Residential, false, RoadDirection.TwoWay, "RoadPrefab:Small Road"),
                (RoadClass.LivingStreet, false, RoadDirection.TwoWay, "RoadPrefab:Small Road"),
                (RoadClass.Unclassified, false, RoadDirection.TwoWay, "RoadPrefab:Small Road"),
                (RoadClass.Service, false, RoadDirection.TwoWay, "RoadPrefab:Alley"),
                (RoadClass.Tertiary, false, RoadDirection.TwoWay, "RoadPrefab:Small Road"),
                (RoadClass.Secondary, false, RoadDirection.TwoWay, "RoadPrefab:Small Road"),
                (RoadClass.Primary, false, RoadDirection.TwoWay, "RoadPrefab:Medium Road"),
                (RoadClass.Trunk, false, RoadDirection.TwoWay, "RoadPrefab:Medium Road"),
                (RoadClass.Residential, false, RoadDirection.OneWay, "RoadPrefab:Small Road Oneway - 1 lane"),
                (RoadClass.Tertiary, false, RoadDirection.OneWay, "RoadPrefab:Small Road Oneway - 1 lane"),
                (RoadClass.Secondary, false, RoadDirection.OneWay, "RoadPrefab:Small Road Oneway"),
                (RoadClass.Primary, false, RoadDirection.OneWay, "RoadPrefab:Small Road Oneway"),
                (RoadClass.Secondary, true, RoadDirection.OneWay, "RoadPrefab:Small Road Oneway - 1 lane"),
                (RoadClass.Motorway, false, RoadDirection.OneWay, "RoadPrefab:Highway Oneway - 2 lanes"),
                (RoadClass.MotorwayLink, true, RoadDirection.OneWay, "RoadPrefab:Highway Oneway - 1 lane"),
            };
            foreach (var row in table)
            {
                int lanes = RoadLanes.PerDirection(row.Class, row.Link, row.Direction == RoadDirection.OneWay, none);
                Expect(catalogue, row.Class, row.Direction, lanes, row.Type);
                Check(lanes == RoadLanes.Default(row.Class, row.Link, row.Direction == RoadDirection.OneWay), row.Class + " untagged uses the table's default");
            }
        }

        // lanes, lanes:forward/backward, lanes:both_ways and turn lanes as OpenStreetMap tags them.
        private static void LaneTagsOverrideTheDefaults()
        {
            int Lanes(RoadClass c, bool oneWay, params string[] tags) =>
                RoadLanes.PerDirection(c, false, oneWay, tags.Select(t => t.Split('=')).ToDictionary(t => t[0], t => t[1]));
            Check(Lanes(RoadClass.Residential, false, "lanes=4") == 2, "a residential street tagged with four lanes gets two each way");
            Check(Lanes(RoadClass.Secondary, false, "lanes=2") == 1, "two lanes in total are one each way");
            Check(Lanes(RoadClass.Secondary, false, "lanes=3") == 1, "a third lane on a two-way road is a centre turn lane, not a travel lane");
            Check(Lanes(RoadClass.Primary, false, "lanes=5") == 2, "five lanes are two each way and a centre turn lane");
            Check(Lanes(RoadClass.Tertiary, false, "lanes=3", "lanes:both_ways=0") == 1, "three lanes without a shared lane still round down");
            Check(Lanes(RoadClass.Primary, false, "lanes=1") == 1, "a one-lane two-way road keeps one lane each way");
            Check(Lanes(RoadClass.Secondary, false, "lanes:forward=2", "lanes:backward=1", "lanes=3") == 2, "lanes per direction take the larger direction");
            Check(Lanes(RoadClass.Primary, true, "lanes=3", "turn:lanes=left||") == 2, "a dedicated turn lane before a junction is not a travel lane");
            Check(Lanes(RoadClass.Primary, true, "lanes=3", "turn:lanes=left;through||") == 3, "a lane that also goes straight on is a travel lane");
            Check(Lanes(RoadClass.Secondary, true, "lanes=2", "turn:lanes=|merge_to_left") == 1, "a lane that ends is not a travel lane");
            Check(Lanes(RoadClass.Secondary, true, "lanes=2", "turn:lanes=left|right") == 2, "a road of turn lanes only keeps its lanes");
            Check(Lanes(RoadClass.Secondary, true, "lanes=3", "turn:lanes=left|") == 3, "turn lanes that do not match the lane count are ignored");
            Check(Lanes(RoadClass.Primary, false, "lanes=4", "turn:lanes:forward=left|", "turn:lanes:backward=|") == 2, "turn lanes count per direction on a two-way road");
            Check(Lanes(RoadClass.Primary, false, "lanes:forward=3", "lanes:backward=2", "turn:lanes:forward=left||") == 2, "a turn lane on the wider side leaves its travel lanes");
        }

        private static void Expect(RoadCatalogue catalogue, RoadClass roadClass, RoadDirection direction, int? lanes, string expected)
        {
            RoadTypeChoice? choice = catalogue.Find(roadClass, direction, lanes);
            Check(choice != null && choice.Best.PrefabId == expected,
                roadClass + " " + direction + " " + (lanes?.ToString() ?? "default") + " lanes -> " + expected + (choice == null ? " (found nothing)" : " (found " + choice.Best.PrefabId + ")"));
        }

        private static void Fails(Action action, string expected, string name)
        {
            _checks++;
            try { action(); }
            catch (RoadCatalogueFormatException ex)
            {
                if (ex.Message.IndexOf(expected, StringComparison.Ordinal) < 0) throw new InvalidOperationException("FAIL  " + name + ": message was '" + ex.Message + "'");
                Console.WriteLine("PASS  " + name + " gives a clear error");
                return;
            }
            throw new InvalidOperationException("FAIL  " + name + " was accepted");
        }

        private static void Check(bool ok, string name)
        {
            _checks++;
            if (!ok) throw new InvalidOperationException("FAIL  " + name);
            Console.WriteLine("PASS  " + name);
        }
    }
}
