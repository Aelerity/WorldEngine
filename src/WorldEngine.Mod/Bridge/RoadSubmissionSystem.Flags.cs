using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// The per-piece record of what the game flagged (ticket #81): each piece set aside in a first
    /// pass and each part forced in a second, one tab-separated line in
    /// reports\placement-flags-&lt;timestamp&gt;.tsv, written once when the Layer finishes. Writing it
    /// never affects the Import.
    /// </summary>
    public sealed partial class RoadSubmissionSystem
    {
        private const string FlagsHeader = "source\tlayer\tpass\tprefab\tlevel\tlength_m\tstart_x\tstart_z\tend_x\tend_z\terrors\terror_x\terror_y\terror_z"
            + "\tstart_meeting\tstart_min_angle_deg\tend_meeting\tend_min_angle_deg"
            // Ticket #83: what the error sat on (edge, node, other), the distance from its mark to the piece's planned
            // curve, and how it was pinned (direct:own-edge, direct:junction, direct:disturbed-edge, fallback:position, unmapped).
            + "\terror_entity\tblame_distance_m\tblame";

        private readonly List<string> _flagRows = new List<string>();

        /// <summary>The built-roads and placement-flags tables are written for this Layer (Begin's diagnosticTables).</summary>
        private bool _diagnosticTables;
        // Each planned endpoint's arms (direction away from it), from the whole plan and the retry parts.
        private readonly Dictionary<string, List<float2>> _plannedArms = new Dictionary<string, List<float2>>(StringComparer.Ordinal);

        /// <summary>The first error the game put on (or next to) a piece in this Layer, and how it was pinned on it.</summary>
        private readonly struct Blame
        {
            public Blame(float3? at, string kind, BlameHow how, float? distance) { At = at; Kind = kind; How = how; Distance = distance; }
            public float3? At { get; }
            public string Kind { get; }
            public BlameHow How { get; }
            public float? Distance { get; }
        }

        private readonly Dictionary<RoadSubmission, Blame> _blameOf = new Dictionary<RoadSubmission, Blame>();

        // A piece the batch was split down to for an error that named no piece.
        private void BlameUnmapped(RoadSubmission s)
        {
            if (!_blameOf.ContainsKey(s)) _blameOf.Add(s, new Blame(null, _unmappedKind, BlameHow.Unmapped, null));
        }

        private void BeginFlags(IEnumerable<RoadSubmission> plan)
        {
            _flagRows.Clear();
            _plannedArms.Clear();
            _blameOf.Clear();
            AddArms(plan);
        }

        // Retry parts add arms only at their new split points, so the planned ends are not counted twice.
        private void AddRetryArms(IEnumerable<RoadSubmission> parts)
        {
            try { AddArms(parts.Where(p => !_plannedArms.ContainsKey(p.StartEndpoint) || !_plannedArms.ContainsKey(p.EndEndpoint)), onlyNew: true); }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not index the retry parts for the placement flags: " + ex.Message); }
        }

        private void AddArms(IEnumerable<RoadSubmission> pieces, bool onlyNew = false)
        {
            var known = onlyNew ? new HashSet<string>(_plannedArms.Keys, StringComparer.Ordinal) : null;
            foreach (RoadSubmission s in pieces)
            {
                if (s.StartEndpoint == s.EndEndpoint) continue;
                foreach (bool atStart in new[] { true, false })
                {
                    string id = atStart ? s.StartEndpoint : s.EndEndpoint;
                    if (known != null && known.Contains(id)) continue;
                    if (!_plannedArms.TryGetValue(id, out List<float2>? arms)) _plannedArms.Add(id, arms = new List<float2>());
                    arms.Add(Away(s, atStart));
                }
            }
        }

        private static float2 Away(RoadSubmission s, bool atStart)
        {
            float2 o = Xz(atStart ? s.Start : s.End);
            foreach (RoadPoint p in atStart ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
            {
                float2 d = Xz(p) - o;
                if (math.length(d) > 1e-3f) return math.normalize(d);
            }
            return new float2(1f, 0f);
        }

        // The number of planned pieces meeting at the end, and the smallest angle between this piece and another there.
        private (int Meeting, string Angle) AtEnd(RoadSubmission s, bool atStart, RoadSubmission? original)
        {
            string id = atStart ? s.StartEndpoint : s.EndEndpoint;
            if (!_plannedArms.TryGetValue(id, out List<float2>? arms)) return (0, string.Empty);
            float2 me = Away(s, atStart);
            float2 prior = original == null ? me : Away(original, atStart);
            float best = float.MaxValue;
            bool skipped = false;
            foreach (float2 a in arms)
            {
                // This piece's own arm (or its retry part's, which leaves the same way) once.
                if (!skipped && math.dot(a, prior) > 0.99999f) { skipped = true; continue; }
                best = math.min(best, math.degrees(math.acos(math.clamp(math.dot(a, me), -1f, 1f))));
            }
            return (arms.Count, best == float.MaxValue ? string.Empty : F(best));
        }

        private void FlagRow(RoadSubmission s, string pass, string errors, RoadSubmission? original = null)
        {
            try
            {
                if (!_diagnosticTables || _flagRows.Count >= MaxFlagRows) return;
                float length = 0f;
                float2 previous = Xz(s.Start);
                var curve = new Colossal.Mathematics.Bezier4x3(new float3(Xz(s.Start).x, 0, Xz(s.Start).y), new float3(Xz(s.Control1).x, 0, Xz(s.Control1).y),
                    new float3(Xz(s.Control2).x, 0, Xz(s.Control2).y), new float3(Xz(s.End).x, 0, Xz(s.End).y));
                for (int i = 1; i <= 16; i++) { float2 p = Colossal.Mathematics.MathUtils.Position(curve, i / 16f).xz; length += math.distance(previous, p); previous = p; }
                (int startMeeting, string startAngle) = AtEnd(s, true, original);
                (int endMeeting, string endAngle) = AtEnd(s, false, original);
                bool known = _blameOf.TryGetValue(s, out Blame blame) || (s.Planned != s && _blameOf.TryGetValue(s.Planned, out blame));
                bool at = known && blame.At.HasValue;
                float3 where = at ? blame.At!.Value : default;
                string layer = _what == "paths" ? "path" : _what == "rail" ? "rail" : "road";
                string level = s.Level > 0 ? "raised" : s.Level < 0 ? "lowered" : "ground";
                _flagRows.Add(string.Join("\t", new[]
                {
                    Clean(s.PieceId), layer, Clean(pass), Clean(s.PrefabId), level, F(length),
                    F((float)s.Start.X), F((float)s.Start.Z), F((float)s.End.X), F((float)s.End.Z), Clean(errors),
                    at ? F(where.x) : string.Empty, at ? F(where.y) : string.Empty, at ? F(where.z) : string.Empty,
                    startMeeting.ToString(CultureInfo.InvariantCulture), startAngle, endMeeting.ToString(CultureInfo.InvariantCulture), endAngle,
                    known ? blame.Kind : string.Empty,
                    known && blame.Distance.HasValue ? F(blame.Distance.Value) : string.Empty,
                    known ? BlameTally.Code(blame.How) : string.Empty
                }));
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not record a placement flag: " + ex.Message); }
        }

        // Once per Layer, at its end; best effort.
        private void WriteFlags()
        {
            // The rows are only for the table; without the diagnostic tables they are dropped.
            if (_flagRows.Count == 0 || !_diagnosticTables)
            {
                _flagRows.Clear();
                return;
            }
            try
            {
                string folder = Path.Combine(UnityEngine.Application.persistentDataPath, "WorldEngine", "reports");
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, "placement-flags-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + _what + ".tsv");
                var text = new StringBuilder(FlagsHeader.Length + _flagRows.Count * 160);
                text.Append(FlagsHeader).Append('\n');
                foreach (string row in _flagRows) text.Append(row).Append('\n');
                File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
                Import.ImportLog.Write(_what + ": " + _flagRows.Count + " placement flags written to " + Path.GetFileName(path));
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not write the placement flags: " + ex.Message); }
            finally { _flagRows.Clear(); }
        }

        private const int MaxFlagRows = 200000;

        private static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        private static string Clean(string? v) => (v ?? string.Empty).Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }
}
