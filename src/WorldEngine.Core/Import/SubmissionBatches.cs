using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Groups planned pieces into the batches the Mod previews in the game, one batch per preview
    /// (ticket #82). No two pieces of a batch meet (share an endpoint, or another key such as the
    /// road a path joins between its ends), so a piece the game flags does not hide or cause a flag
    /// on another piece of the same preview: every flag of a batch shows in its first preview, and a
    /// batch costs one preview, or two when the game flags something.
    /// </summary>
    /// <remarks>
    /// The owner's San Francisco "Everything" run (2026-11-12) handed pieces over in plan order, where a
    /// way's pieces follow each other and meet: 2,768 of the 3,212 path previews the game discarded
    /// set aside exactly one piece, and the rest of the batch was previewed again, once per flag.
    /// Pieces that meet in different batches still join: the later batch finds the node the earlier
    /// one built (RoadSubmissionSystem), as pieces across batch boundaries always did.
    /// </remarks>
    public static class SubmissionBatches
    {
        /// <summary>Batches open at once while pieces are placed; a piece goes into the oldest open batch it fits.</summary>
        public const int OpenBatches = 8;

        /// <summary>
        /// Pieces a batch: 128 with the road-cull patch (the game's cull list then grows as needed),
        /// else 64, the size the cull-list guard was measured with (a road can add up to 30 sections,
        /// and the guard stops at 80% before each batch).
        /// </summary>
        public static int Size(bool cullPatchActive) => cullPatchActive ? 128 : 64;

        /// <summary>A piece's two endpoint identities, the default keys.</summary>
        public static IEnumerable<string> Endpoints(RoadSubmission s)
        {
            yield return s.StartEndpoint;
            if (s.EndEndpoint != s.StartEndpoint) yield return s.EndEndpoint;
        }

        /// <summary>Keep the order of a refused batch, isolating collisions while keeping independent bystanders together.</summary>
        /// <returns>An empty list when the pieces might interact and need ordinary bisection.</returns>
        public static IReadOnlyList<List<RoadSubmission>> IsolateCollisionRefusals(IReadOnlyList<RoadSubmission> pieces,
            ISet<RoadSubmission> collisions, Func<RoadSubmission, double> halfWidth, Func<RoadSubmission, IEnumerable<string>> keys)
        {
            const double clearance = 64d; // Extra space around the outline and its junctions.
            var occupied = new HashSet<string>(StringComparer.Ordinal);
            var grid = new RaisedShape.Grid();
            var boxes = new (double MinX, double MinZ, double MaxX, double MaxZ)[pieces.Count];
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission piece = pieces[i];
                if (keys(piece).Distinct(StringComparer.Ordinal).Any(key => !occupied.Add(key))) return Array.Empty<List<RoadSubmission>>();
                var box = RoadsFinish.Bounds(piece, halfWidth(piece) + clearance);
                if (grid.Nearby(box).Any(j => box.MinX <= boxes[j].MaxX && boxes[j].MinX <= box.MaxX
                    && box.MinZ <= boxes[j].MaxZ && boxes[j].MinZ <= box.MaxZ)) return Array.Empty<List<RoadSubmission>>();
                boxes[i] = box;
                grid.Add(i, box);
            }

            var batches = new List<List<RoadSubmission>>();
            List<RoadSubmission>? bystanders = null;
            foreach (RoadSubmission piece in pieces)
            {
                if (collisions.Contains(piece))
                {
                    batches.Add(new List<RoadSubmission> { piece });
                    bystanders = null;
                }
                else
                {
                    if (bystanders == null) batches.Add(bystanders = new List<RoadSubmission>());
                    bystanders.Add(piece);
                }
            }
            return batches.Count > 1 ? batches : Array.Empty<List<RoadSubmission>>();
        }

        // Raised (or lowered) submissions are grouped by connected component, in plan order.
        public static IReadOnlyList<List<RoadSubmission>> GradedGroups(IEnumerable<RoadSubmission> pieces)
        {
            var all = pieces.ToArray();
            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            string Root(string id)
            {
                if (!parent.ContainsKey(id)) parent.Add(id, id);
                while (parent[id] != id) { parent[id] = parent[parent[id]]; id = parent[id]; }
                return id;
            }
            foreach (RoadSubmission piece in all)
            {
                string a = Root(piece.StartEndpoint), b = Root(piece.EndEndpoint);
                if (a != b) parent[a] = b;
            }
            return all.GroupBy(s => Root(s.StartEndpoint), StringComparer.Ordinal).Select(g => g.ToList()).ToArray();
        }

        /// <summary>
        /// The batches, each at most <paramref name="size"/> pieces, no two sharing a key, in plan
        /// order as far as that allows: a piece goes into the oldest of <see cref="OpenBatches"/>
        /// open batches it fits, and the oldest is closed when more would be open. The pieces in
        /// <paramref name="last"/> follow all the others, in batches of their own.
        /// </summary>
        /// <param name="keys">What two pieces of a batch may not share; <see cref="Endpoints"/> when null.</param>
        public static IReadOnlyList<IReadOnlyList<RoadSubmission>> Plan(IEnumerable<RoadSubmission> pieces, int size,
            Func<RoadSubmission, IEnumerable<string>>? keys = null, ICollection<RoadSubmission>? last = null)
        {
            if (size < 1) throw new ArgumentOutOfRangeException(nameof(size));
            keys ??= Endpoints;
            List<RoadSubmission> all = pieces.ToList();
            var result = new List<IReadOnlyList<RoadSubmission>>();
            if (last == null || last.Count == 0) Place(all, size, keys, result);
            else
            {
                Place(all.Where(s => !last.Contains(s)), size, keys, result);
                Place(all.Where(last.Contains), size, keys, result);
            }
            return result;
        }

        private static void Place(IEnumerable<RoadSubmission> pieces, int size, Func<RoadSubmission, IEnumerable<string>> keys, List<IReadOnlyList<RoadSubmission>> result)
        {
            var open = new List<(List<RoadSubmission> Pieces, HashSet<string> Keys)>();
            foreach (RoadSubmission s in pieces)
            {
                string[] mine = keys(s).Distinct(StringComparer.Ordinal).ToArray();
                int at = open.FindIndex(b => b.Pieces.Count < size && !mine.Any(b.Keys.Contains));
                if (at < 0)
                {
                    if (open.Count == OpenBatches) { result.Add(open[0].Pieces); open.RemoveAt(0); }
                    open.Add((new List<RoadSubmission>(size), new HashSet<string>(StringComparer.Ordinal)));
                    at = open.Count - 1;
                }
                open[at].Pieces.Add(s);
                open[at].Keys.UnionWith(mine);
                // A full batch at the front goes out at once, so plan order is kept where nothing meets.
                while (open.Count > 0 && open[0].Pieces.Count == size) { result.Add(open[0].Pieces); open.RemoveAt(0); }
            }
            result.AddRange(open.Select(b => b.Pieces));
        }
    }
}
