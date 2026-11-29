using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Diagnostic (issue #78): replays a run's placement-flags files (roads, rail, paths, in the order the
    /// Layers wrote them) through <see cref="ForcedShapeMarks"/> as the Mod feeds it: a first-pass
    /// invalid-shape mark is noted on its piece, and counts once a part of that piece is forced for its
    /// shape. Prints, per Layer and phase, the first-pass invalid-shape set-asides whose error sat on an edge
    /// that was not the piece's own within 3 m of such a mark: those the Mod now ignores as pre-existing.
    /// </summary>
    internal static class ForcedShapeReplay
    {
        public static int Run(IEnumerable<string> folders)
        {
            foreach (string folder in folders)
            {
                var marks = new ForcedShapeMarks();
                var pieces = new Dictionary<string, RoadSubmission>(StringComparer.Ordinal);
                RoadSubmission Piece(string source)
                {
                    if (!pieces.TryGetValue(source, out RoadSubmission? s))
                        pieces.Add(source, s = new RoadSubmission("f", source, source, "p", "a", "b", new RoadPoint(0, 0), new RoadPoint(0, 0), new RoadPoint(1, 0), new RoadPoint(1, 0)));
                    return s;
                }
                Console.WriteLine(Path.GetFileName(folder.TrimEnd('\\', '/')));
                int setAsideAll = 0, inheritedAll = 0, soleAll = 0;
                foreach (string file in Directory.GetFiles(folder, "placement-flags-*.tsv").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
                {
                    string[] lines = File.ReadAllLines(file);
                    string[] head = lines[0].TrimStart('﻿').Split('\t');
                    int Col(string name) => Array.IndexOf(head, name);
                    int source = Col("source"), pass = Col("pass"), errors = Col("errors"), ex = Col("error_x"), ez = Col("error_z"), entity = Col("error_entity"), blame = Col("blame");
                    var rows = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
                    foreach (string line in lines.Skip(1))
                    {
                        string[] c = line.Split('\t');
                        if (c.Length < head.Length) continue;
                        bool shape = c[errors].Contains("invalid shape");
                        if (!shape) continue;
                        string phase = c[pass].Split(' ')[0];
                        if (c[pass].Contains("forced")) { marks.Forced(Piece(c[source])); continue; }
                        if (!c[pass].Contains("first pass set aside")) continue;
                        if (!rows.TryGetValue(phase, out int[]? n)) rows.Add(phase, n = new int[4]);
                        n[0]++;
                        bool located = double.TryParse(c[ex], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) & double.TryParse(c[ez], NumberStyles.Float, CultureInfo.InvariantCulture, out double z);
                        if (!located) continue;
                        var mark = new RoadPoint(x, z);
                        bool notOwn = c[entity] == "edge" && c[blame] != "direct:own-edge";
                        if (notOwn) n[1]++;
                        if (notOwn && marks.Near(mark))
                        {
                            n[2]++;
                            if (c[errors] == "the game refused it: invalid shape") n[3]++;
                            continue;
                        }
                        marks.Note(Piece(c[source]), mark);
                    }
                    string layer = Path.GetFileNameWithoutExtension(file).Split('-').Last();
                    foreach (KeyValuePair<string, int[]> r in rows)
                    {
                        Console.WriteLine("  " + layer + " " + r.Key + ": first-pass invalid-shape set-asides " + r.Value[0] + ", not on the own edge " + r.Value[1]
                            + ", within 3 m of a forced mark (now pre-existing) " + r.Value[2] + ", of which invalid shape was the only reason " + r.Value[3]
                            + "; forced marks remembered so far " + marks.Count);
                        setAsideAll += r.Value[0]; inheritedAll += r.Value[2]; soleAll += r.Value[3];
                    }
                }
                Console.WriteLine("  all: " + setAsideAll + " first-pass invalid-shape set-asides, " + inheritedAll + " now pre-existing (" + soleAll + " with no other reason)");
            }
            return 0;
        }
    }
}
