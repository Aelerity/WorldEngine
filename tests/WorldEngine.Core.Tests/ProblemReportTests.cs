using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Report a problem (ticket #87): what the zip holds, the Windows user name taken out of every
    /// path in it, and the pre-filled GitHub issue address. The user names here are made up.
    /// </summary>
    internal static class ProblemReportTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            TheEntries();
            NothingElseIsIncluded();
            TheLogKeepsTheLastImport();
            UserNameRemovedInEveryPathForm();
            UserNameRemovedFromEveryEntry();
            TheZip();
            TheIssueAddress();
            TheAddressStaysShort();
            Console.WriteLine("Problem report tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static ProblemReportInput Sample() => new ProblemReportInput
        {
            Settings = new PanelInput
            {
                Latitude = "38.5449", Longitude = "-121.7405", ScalePercent = 120, DetailLevel = DetailLevel.Streets,
                Layers = new[] { Layer.Terrain, Layer.Roads }, ForceInvalidShape = true, TreeDensity = TreeDensity.Medium,
                Smoothing = Smoothing.Light, ModVersion = "0.0.1+1a2b3c4d", End = ImportEnd.Finished,
                WantRoadBuilder = true, RoadBuilderPresent = true, RoadBuilderReason = string.Empty,
            },
            ReportText = "WorldEngine Import report\nRoads: 8 built, 1 forced\n",
            ReportJson = "{\"layers\":[]}",
            LogText = "2026-11-28 10:00:00.000 Import start: World Engine 0.0.1\n2026-11-28 10:05:00.000 Import end: Import finished\n",
            GameVersion = "1.6.0f1",
            EnabledMods = new[] { "RoadBuilder 0.8.1", "WorldEngine 0.0.1" },
            UserNames = new[] { "exampleuser" },
            Created = new DateTime(2026, 11, 28, 10, 15, 0),
        };

        private static void TheEntries()
        {
            ProblemReport report = ProblemReport.Create(Sample());
            Check(report.Entries.Select(e => e.Name).SequenceEqual(new[] { "import-report.txt", "import-report.json", "worldengine-log.txt", "settings-and-versions.txt" }),
                "entries: the report as text and JSON, the log and the settings: " + string.Join(", ", report.Entries.Select(e => e.Name)));
            Check(report.Entries[0].Content == "WorldEngine Import report\nRoads: 8 built, 1 forced\n", "entries: the Import report text as it is");
            Check(report.Entries[1].Content == "{\"layers\":[]}", "entries: the Import report JSON as it is");
            string settings = report.Entries[3].Content;
            foreach (string line in new[]
            {
                "Ended: Import finished", "Latitude: 38.5449", "Longitude: -121.7405", "Scale: 120%", "Detail level (Road Detail): Streets",
                "Layers: Terrain, Roads", "Force invalid shapes: on", "Road Builder roads wanted: yes", "Road Builder present: yes", "Road Builder roads used: yes",
                "Check the built roads: on", "Write the diagnostic tables: off", "Tree density: Medium", "Smoothing: Light",
                "World Engine version: 0.0.1+1a2b3c4d", "Game version: 1.6.0f1", "Enabled mods (2):", "  RoadBuilder 0.8.1", "  WorldEngine 0.0.1",
            })
                Check(settings.Split('\n').Contains(line), "settings: has the line \"" + line + "\"");
            Check(report.ZipName == "worldengine-problem-20261128-101500.zip", "the zip is named after the time it was made: " + report.ZipName);
            Check(report.Entries.All(e => e.Description.Length > 0 && e.Description.All(c => c < 128)), "every entry has an ASCII description for the panel");
        }

        private static void NothingElseIsIncluded()
        {
            ProblemReportInput input = Sample();
            input.ReportText = string.Empty;
            input.ReportJson = string.Empty;
            ProblemReport noReport = ProblemReport.Create(input);
            Check(noReport.Entries.Select(e => e.Name).SequenceEqual(new[] { "worldengine-log.txt", "settings-and-versions.txt" }),
                "an Import without a saved report: only the log and the settings");
            input = Sample();
            input.ReportJson = string.Empty;
            Check(ProblemReport.Create(input).Entries.Select(e => e.Name).SequenceEqual(new[] { "import-report.txt", "worldengine-log.txt", "settings-and-versions.txt" }),
                "the JSON report only when there is one");
            input = Sample();
            input.EnabledMods = null;
            string settings = ProblemReport.Create(input).Entries.Last().Content;
            Check(settings.Contains("Enabled mods: unknown") && !settings.Contains("Enabled mods ("), "enabled mods unknown when the game did not name them");
            input = Sample();
            input.Settings.RoadBuilderPresent = false;
            input.Settings.RoadBuilderReason = "Road Builder is not active.";
            string[] absent = ProblemReport.Create(input).Entries.Last().Content.Split('\n');
            Check(!absent.Any(l => l.Contains("Road Builder")), "settings: nothing about Road Builder when it is absent, even with a saved on (spec review, wrong 5)");
            input = Sample();
            input.Settings.RecheckBuiltRoads = false;
            input.Settings.DiagnosticTables = true;
            string[] developer = ProblemReport.Create(input).Entries.Last().Content.Split('\n');
            Check(developer.Contains("Check the built roads: off") && developer.Contains("Write the diagnostic tables: on"), "settings: the Developer switches as set (spec review, missing 4)");
            input = Sample();
            input.Settings.PlaceName = "Davis, Yolo County, California, United States";
            ProblemReport named = ProblemReport.Create(input);
            Check(named.Entries.Last().Content.Split('\n').Contains("Place: Davis, Yolo County, California, United States")
                && named.IssueAddress.Contains(Uri.EscapeDataString("Problem generating Davis, Yolo County, California, United States")),
                "the place picked in the panel names the settings and the issue title (spec review, missing 2)");
            input = Sample();
            input.Settings.End = ImportEnd.Cancelled;
            input.Settings.EndDetail = "Terrain, Roads (partly)";
            Check(ProblemReport.Create(input).Entries.Last().Content.Contains("Ended: Import cancelled. Already applied to the map: Terrain, Roads (partly)."),
                "settings: the ending in the report's own words");
            input = Sample();
            input.Settings.WantRoadBuilder = false;
            string[] notWanted = ProblemReport.Create(input).Entries.Last().Content.Split('\n');
            Check(notWanted.Contains("Road Builder roads wanted: no") && notWanted.Contains("Road Builder present: yes") && notWanted.Contains("Road Builder roads used: no")
                && !notWanted.Any(l => l.StartsWith("Road Builder note")), "settings: present but not wanted, so not used");
        }

        private static void TheLogKeepsTheLastImport()
        {
            var log = new StringBuilder();
            for (int i = 0; i < 5000; i++) log.Append("2026-11-27 09:00:00.000 an older line ").Append(i).Append('\n');
            log.Append("2026-11-28 09:00:00.000 Import start: World Engine 0.0.1; centre 1, 2\n");
            log.Append("2026-11-28 09:01:00.000 Import end: Import finished\n");
            log.Append("2026-11-28 10:00:00.000 Import start: World Engine 0.0.1; centre 3, 4\n");
            log.Append("2026-11-28 10:01:00.000 Roads: planned\n");
            string kept = ProblemReport.LastImport(log.ToString());
            Check(kept == "2026-11-28 10:00:00.000 Import start: World Engine 0.0.1; centre 3, 4\n2026-11-28 10:01:00.000 Roads: planned\n",
                "log: the lines from the last Import start on: " + kept);
            ProblemReportInput input = Sample();
            input.LogText = log.ToString();
            Check(ProblemReport.Create(input).Entries.Single(e => e.Name == "worldengine-log.txt").Content == kept, "log: the zip holds only the last Import");
            string noStart = string.Concat(Enumerable.Range(0, 5000).Select(i => "line " + i + "\n"));
            string tail = ProblemReport.LastImport(noStart);
            Check(tail.StartsWith("line 3000\n") && tail.EndsWith("line 4999\n"), "log: with no Import start, the last 2000 lines");
            Check(ProblemReport.LastImport(string.Empty) == string.Empty, "log: an empty log stays empty");
        }

        private static void UserNameRemovedInEveryPathForm()
        {
            string[] names = { "exampleuser" };
            (string Before, string After)[] cases =
            {
                (@"C:\Users\exampleuser\AppData\LocalLow\x.log", @"%USERPROFILE%\AppData\LocalLow\x.log"),
                (@"d:\users\ExampleUser\Documents", @"%USERPROFILE%\Documents"),
                ("C:/Users/exampleuser/AppData/LocalLow/Colossal Order", "%USERPROFILE%/AppData/LocalLow/Colossal Order"),
                ("file:///C:/Users/exampleuser/AppData/x", "file:///%USERPROFILE%/AppData/x"),
                (@"{""path"":""C:\\Users\\exampleuser\\AppData""}", @"{""path"":""%USERPROFILE%\\AppData""}"),
                ("C%3A%5CUsers%5Cexampleuser%5CAppData", "%USERPROFILE%%5CAppData"),
                ("file:///C%3A/Users/exampleuser/x", "file:///%USERPROFILE%/x"),
                ("%2FUsers%2Fexampleuser%2Fx", "%USERPROFILE%%2Fx"),
                (@"at \Users\exampleuser\x", @"at %USERPROFILE%\x"),
                (@"profile C:\Users\exampleuser", @"profile %USERPROFILE%"),
                (@"C:\Users\exampleuser2\x", @"C:\Users\exampleuser2\x"),
                (@"C:\Users\Public\x", @"C:\Users\Public\x"),
                ("exampleuser alone is not a path", "exampleuser alone is not a path"),
            };
            foreach ((string before, string after) in cases)
            {
                string got = ProblemReport.RemoveUserName(before, names);
                Check(got == after, "user name: \"" + before + "\" becomes \"" + after + "\", got \"" + got + "\"");
            }
            string spaced = ProblemReport.RemoveUserName(@"C:\Users\Example Person\x and C:%5CUsers%5CExample%20Person%5Cx", new[] { "Example Person" });
            Check(spaced == @"%USERPROFILE%\x and %USERPROFILE%%5Cx", "user name: a name with a space, plain and URL-encoded: " + spaced);
            string two = ProblemReport.RemoveUserName(@"C:\Users\exampleuser\a C:\Users\exampl~1\b", new[] { "exampleuser", "exampl~1", "" });
            Check(two == @"%USERPROFILE%\a %USERPROFILE%\b", "user name: every name given (the account and the profile folder): " + two);
            Check(ProblemReport.RemoveUserName(@"C:\Users\exampleuser\x", new string[0]) == @"C:\Users\exampleuser\x", "user name: no name, nothing changes");
        }

        private static void UserNameRemovedFromEveryEntry()
        {
            ProblemReportInput input = Sample();
            input.ReportText = @"saved to C:\Users\exampleuser\AppData\LocalLow\Colossal Order\Cities Skylines II\WorldEngine\reports";
            input.ReportJson = @"{""p"":""C:\\Users\\exampleuser\\x""}";
            input.LogText = "2026-11-28 10:00:00.000 Import start: cache C:/Users/exampleuser/AppData/LocalLow\n";
            input.Settings.EndDetail = @"could not read C:\Users\exampleuser\x";
            input.Settings.End = ImportEnd.PlanningFailed;
            input.EnabledMods = new[] { @"Odd C:\Users\exampleuser\mod" };
            ProblemReport report = ProblemReport.Create(input);
            Check(report.Entries.All(e => e.Content.IndexOf("exampleuser", StringComparison.OrdinalIgnoreCase) < 0),
                "user name: removed from every entry of the zip");
            Check(report.Entries.All(e => e.Content.Contains("%USERPROFILE%")), "user name: every entry keeps the rest of its paths");
            Check(report.IssueAddress.IndexOf("exampleuser", StringComparison.OrdinalIgnoreCase) < 0, "user name: not in the issue address");
        }

        private static void TheZip()
        {
            ProblemReport report = ProblemReport.Create(Sample());
            using var stream = new MemoryStream();
            report.WriteZip(stream);
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            Check(zip.Entries.Select(e => e.FullName).SequenceEqual(report.Entries.Select(e => e.Name)), "zip: one file per entry, nothing else");
            foreach (ProblemReportEntry entry in report.Entries)
            {
                using var reader = new StreamReader(zip.GetEntry(entry.Name)!.Open(), new UTF8Encoding(false));
                Check(reader.ReadToEnd() == entry.Content, "zip: " + entry.Name + " holds the entry's content");
            }
        }

        private static void TheIssueAddress()
        {
            ProblemReport report = ProblemReport.Create(Sample());
            string address = report.IssueAddress;
            Check(ProblemReport.Repository == "Aelerity/WorldEngine", "address: the repository is one constant");
            Check(address.StartsWith("https://github.com/Aelerity/WorldEngine/issues/new?title="), "address: a new issue in the repository: " + address);
            int body = address.IndexOf("&body=", StringComparison.Ordinal);
            string title = Uri.UnescapeDataString(address.Substring(address.IndexOf("title=", StringComparison.Ordinal) + 6, body - address.IndexOf("title=", StringComparison.Ordinal) - 6));
            Check(title == "Problem generating 38.5449, -121.7405", "address: the title names the place: " + title);
            string text = Uri.UnescapeDataString(address.Substring(body + 6));
            string expected = string.Join("\n", new[]
            {
                "### What I expected", "", "", "",
                "### What happened", "", "", "",
                "### Place and settings", "",
                "- Place: 38.5449, -121.7405",
                "- Scale: 120%",
                "- Road Detail: Streets", "",
                "### Versions", "",
                "- World Engine: 0.0.1+1a2b3c4d",
                "- Game: 1.6.0f1", "",
                "Attach the report zip from the folder that just opened.",
            });
            Check(text == expected, "address: the body follows the bug template: " + text);
            ProblemReportInput named = Sample();
            named.Place = "Davis, California";
            ProblemReport withName = ProblemReport.Create(named);
            Check(Uri.UnescapeDataString(withName.IssueAddress).Contains("title=Problem generating Davis, California&")
                && Uri.UnescapeDataString(withName.IssueAddress).Contains("- Place: Davis, California (38.5449, -121.7405)"), "address: a named place with its coordinates");
            Check(address.Length <= ProblemReport.MaxAddressLength, "address: short");
        }

        private static void TheAddressStaysShort()
        {
            ProblemReportInput input = Sample();
            input.Place = new string('\u00e9', 900);
            input.Settings.ModVersion = new string('v', 900);
            input.GameVersion = new string('\u4e2d', 900);
            input.Settings.Latitude = new string('9', 300);
            string address = ProblemReport.Create(input).IssueAddress;
            Check(address.Length <= 2000 && ProblemReport.MaxAddressLength == 2000, "address: under 2,000 characters even with very long values: " + address.Length);
            string text = Uri.UnescapeDataString(address);
            Check(text.Contains("Problem generating ") && text.Contains("Attach the report zip from the folder that just opened."), "address: shortened values keep the template");
        }

        private static void Check(bool ok, string name)
        {
            _checks++;
            if (!ok) throw new InvalidOperationException("FAIL  " + name);
            Console.WriteLine("PASS  " + name);
        }
    }
}
