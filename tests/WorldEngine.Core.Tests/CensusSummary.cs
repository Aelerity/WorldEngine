using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace WorldEngine.Core.Tests
{
    internal static class CensusSummary
    {
        public static int Run(string path)
        {
            try
            {
                using var input = File.OpenText(path);
                Write(input, Console.Out);
                return 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException)
            {
                Console.Error.WriteLine("census-summary: " + ex.Message);
                return 1;
            }
        }

        private sealed record Row(string Piece, string Source, string Phase, string Kind, string Cause, string OsmClass,
            string Change, double Metres, int Parts, bool Accepted);

        internal static void Write(TextReader input, TextWriter output)
        {
            string[] columns = input.ReadLine()?.Split('\t') ?? Array.Empty<string>();
            string[] names = { "piece_id", "source_way", "phase", "candidate_kind", "first_pass_cause", "osm_class",
                "change", "change_m", "part_count", "verdict" };
            var index = names.ToDictionary(h => h, h => Array.IndexOf(columns, h), StringComparer.Ordinal);
            if (index.Values.Any(i => i < 0))
                throw new FormatException("expected a census verdict TSV with columns " + string.Join(", ", names));
            var rows = new System.Collections.Generic.List<Row>();
            string? line;
            int lineNumber = 1;
            while ((line = input.ReadLine()) != null)
            {
                lineNumber++;
                if (line.Length == 0) continue;
                string[] cells = line.Split('\t');
                if (cells.Length != columns.Length
                    || !double.TryParse(Cell("change_m"), NumberStyles.Float, CultureInfo.InvariantCulture, out double metres)
                    || !double.IsFinite(metres) || metres < 0
                    || !int.TryParse(Cell("part_count"), NumberStyles.None, CultureInfo.InvariantCulture, out int parts) || parts < 1
                    || Cell("piece_id").Length == 0 || Cell("candidate_kind").Length == 0 || Cell("verdict").Length == 0)
                    throw new FormatException("invalid census verdict on line " + lineNumber.ToString(CultureInfo.InvariantCulture));
                rows.Add(new Row(Cell("piece_id"), Cell("source_way"), Cell("phase"), Cell("candidate_kind"),
                    Cell("first_pass_cause"), Cell("osm_class"), Cell("change"), metres, parts, Cell("verdict") == "accepted"));

                string Cell(string name) => cells[index[name]];
            }

            Rates("candidate kind", row => new[] { row.Kind });
            Rates("first-pass cause", row => row.Cause.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries).DefaultIfEmpty("(unknown)"));
            Rates("OSM class", row => new[] { row.OsmClass });
            output.WriteLine("Smallest accepted change per piece");
            int none = 0;
            int total = 0;
            foreach (var piece in rows.GroupBy(r => (r.Phase, r.Source, r.Piece)).OrderBy(g => g.Key.Phase, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Source, StringComparer.Ordinal).ThenBy(g => g.Key.Piece, StringComparer.Ordinal))
            {
                total++;
                Row? best = piece.Where(r => r.Accepted).OrderBy(r => r.Metres).ThenBy(r => r.Parts).ThenBy(r => r.Kind, StringComparer.Ordinal)
                    .ThenBy(r => r.Change, StringComparer.Ordinal).FirstOrDefault();
                if (best == null) none++;
                string change = best == null ? "none" : FormattableString.Invariant($"{best.Kind}\t{best.Metres:0.###} m\t{best.Change}");
                output.WriteLine($"{piece.Key.Phase}\t{piece.Key.Source}\t{piece.Key.Piece}\t{change}");
            }
            output.WriteLine(FormattableString.Invariant($"Pieces accepting nothing: {none}/{total}"));

            void Rates(string label, Func<Row, System.Collections.Generic.IEnumerable<string>> keys)
            {
                output.WriteLine("Acceptance by " + label);
                foreach (var group in rows.SelectMany(r => keys(r).Distinct().Select(k => (Key: k.Length == 0 ? "(unknown)" : k, r.Accepted)))
                    .GroupBy(r => r.Key).OrderBy(g => g.Key, StringComparer.Ordinal))
                    output.WriteLine(FormattableString.Invariant($"{group.Key}\t{group.Count(r => r.Accepted)}/{group.Count()}\t{group.Average(r => r.Accepted ? 100d : 0d):0.0}%"));
            }
        }
    }
}
