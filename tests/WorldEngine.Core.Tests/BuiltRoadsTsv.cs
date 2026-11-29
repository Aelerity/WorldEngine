using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    internal static class BuiltRoadsTsv
    {
        internal readonly record struct Point(double X, double Y, double Z)
        {
            public RoadPoint Horizontal => new(X, Z);
        }

        internal readonly record struct Node(string Id, Point? Position, int? Degree);

        internal readonly record struct Segment(RoadCurveFit.Cubic Left, RoadCurveFit.Cubic Right, double LeftLength, double RightLength);

        internal sealed record Edge(string Id, string Prefab, string PrefabId, string PlannedPiece, Point A, Point B, Point C, Point D,
            double Length, Node Start, Node End, (double X, double Y)? Elevation, Segment? StartOutline, Segment? EndOutline)
        {
            public RoadCurveFit.Cubic Curve => new(A.Horizontal, B.Horizontal, C.Horizontal, D.Horizontal);
            public string Net => PrefabId.Length == 0 ? Prefab : PrefabId;
        }

        public static List<Edge> Read(TextReader reader)
        {
            string[] names = (reader.ReadLine() ?? throw new InvalidDataException("The built-roads TSV has no header.")).Split('\t');
            var columns = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++)
                if (!columns.TryAdd(names[i], i)) throw new InvalidDataException($"Duplicate built-roads column '{names[i]}'.");
            foreach (string name in new[] { "entity_index", "entity_version", "prefab", "prefab_id", "planned_piece", "curve_a", "curve_b", "curve_c", "curve_d",
                "length_m", "start_node", "start_position", "start_degree", "end_node", "end_position", "end_degree", "elevation",
                "edge_start_left", "edge_start_right", "edge_start_lengths", "edge_end_left", "edge_end_right", "edge_end_lengths" })
                if (!columns.ContainsKey(name)) throw new InvalidDataException($"Missing built-roads column '{name}'.");

            var edges = new List<Edge>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int line = 2; reader.ReadLine() is string text; line++)
            {
                if (text.Length == 0) continue;
                try
                {
                    string[] row = text.Split('\t');
                    if (row.Length != columns.Count) throw new FormatException("Unexpected column count.");
                    string Get(string name) => row[columns[name]];
                    string id = FormattableString.Invariant($"{Integer(Get("entity_index"))}:{Integer(Get("entity_version"))}");
                    if (!ids.Add(id)) throw new FormatException($"Duplicate entity {id}.");
                    Node ReadNode(string end) => new(Get(end + "_node"), Get(end + "_position") is { Length: > 0 } pos ? Position(pos) : null,
                        Get(end + "_degree") is { Length: > 0 } degree ? Integer(degree) : null);
                    Segment? Outline(string end)
                    {
                        string left = Get(end + "_left"), right = Get(end + "_right"), lengths = Get(end + "_lengths");
                        if (left.Length == 0 && right.Length == 0 && lengths.Length == 0) return null;
                        var sides = Pair(lengths);
                        return new Segment(OutlineCurve(left), OutlineCurve(right), sides.X, sides.Y);
                    }
                    edges.Add(new Edge(id, Get("prefab"), Get("prefab_id"), Get("planned_piece"), Position(Get("curve_a")),
                        Position(Get("curve_b")), Position(Get("curve_c")), Position(Get("curve_d")), Number(Get("length_m")), ReadNode("start"), ReadNode("end"),
                        Get("elevation") is { Length: > 0 } elevation ? Pair(elevation) : null, Outline("edge_start"), Outline("edge_end")));
                }
                catch (FormatException ex) { throw new InvalidDataException($"Built-roads line {line}. {ex.Message}", ex); }
            }
            return edges;
        }

        private static RoadCurveFit.Cubic OutlineCurve(string value)
        {
            string[] points = value.Split(';');
            if (points.Length != 4) throw new FormatException("An outline curve needs four points.");
            return new RoadCurveFit.Cubic(Position(points[0]).Horizontal, Position(points[1]).Horizontal, Position(points[2]).Horizontal, Position(points[3]).Horizontal);
        }

        private static Point Position(string value)
        {
            string[] xyz = value.Split(',');
            if (xyz.Length != 3) throw new FormatException("A point needs x, y and z.");
            return new Point(Number(xyz[0]), Number(xyz[1]), Number(xyz[2]));
        }

        private static (double X, double Y) Pair(string value)
        {
            string[] xy = value.Split(',');
            if (xy.Length != 2) throw new FormatException("A pair needs two numbers.");
            return (Number(xy[0]), Number(xy[1]));
        }

        private static double Number(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n)
            ? n : throw new FormatException($"Invalid number '{value}'.");

        private static int Integer(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0
            ? n : throw new FormatException($"Invalid integer '{value}'.");
    }
}
