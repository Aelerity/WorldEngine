using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Public issue 12 (Osaka, 57 km): the game crashes when too many tracks are built in one frame. 19,573 pieces
    /// crashed it every time, with or without roads; the same pieces at 10,000 a frame did not (game 1.7.0f1,
    /// 2026-12-25). Roads have no such limit up to 103,328 pieces. So the tracks are spread over frames:
    /// whole networks only, because tracks built in different frames do not always join, and every network that
    /// touches a road or path in the first frame, with those (joined to them later, a track comes out at height 0
    /// and the game digs the ground away under it).
    /// </summary>
    public sealed class RailFrames
    {
        /// <summary>Tracks a frame, well under what was seen to work.</summary>
        public const int PerFrame = 6000;
        /// <summary>The most tracks seen to work in one frame.</summary>
        public const int Proven = 10000;

        /// <summary>The pieces of each frame. The first frame's are built with the roads and paths.</summary>
        public IReadOnlyList<IReadOnlyList<RoadSubmission>> Frames { get; private set; } = Array.Empty<IReadOnlyList<RoadSubmission>>();
        /// <summary>Networks too large for one frame, cut over several: a few of their tracks may not join.</summary>
        public int Divided { get; private set; }
        /// <summary>Pieces that touch a road or path and do not fit in its frame: left out instead of crashing the game.</summary>
        public IReadOnlyList<RoadSubmission> LeftOut { get; private set; } = Array.Empty<RoadSubmission>();

        /// <param name="beside">The roads and paths built in the first frame.</param>
        public static RailFrames Split(IReadOnlyList<RoadSubmission> tracks, IEnumerable<RoadSubmission> beside, int perFrame = PerFrame, int proven = Proven)
        {
            if (tracks.Count <= perFrame) return new RailFrames { Frames = new[] { tracks } };
            var at = new Dictionary<(long, long, long), List<int>>();
            for (int i = 0; i < tracks.Count; i++)
                foreach (var place in Places(tracks[i]))
                {
                    if (!at.TryGetValue(place, out var list)) at.Add(place, list = new List<int>());
                    list.Add(i);
                }
            var taken = new HashSet<(long, long, long)>(beside.SelectMany(Places).Where(at.ContainsKey));
            // Each network from one piece outwards, so that a cut through a large one crosses few tracks.
            var seen = new bool[tracks.Count];
            var networks = new List<(List<RoadSubmission> Pieces, bool Touches)>();
            for (int first = 0; first < tracks.Count; first++)
            {
                if (seen[first]) continue;
                seen[first] = true;
                var network = new List<int> { first };
                bool touches = false;
                for (int k = 0; k < network.Count; k++)
                    foreach (var place in Places(tracks[network[k]]))
                    {
                        touches |= taken.Contains(place);
                        foreach (int next in at[place])
                            if (!seen[next]) { seen[next] = true; network.Add(next); }
                    }
                networks.Add((network.Select(i => tracks[i]).ToList(), touches));
            }
            var result = new RailFrames();
            var together = new List<RoadSubmission>();
            var leftOut = new List<RoadSubmission>();
            foreach (var network in networks.Where(n => n.Touches).OrderByDescending(n => n.Pieces.Count))
                (together.Count + network.Pieces.Count <= proven ? together : leftOut).AddRange(network.Pieces);
            var frames = new List<List<RoadSubmission>> { together };
            foreach (var network in networks.Where(n => !n.Touches).OrderByDescending(n => n.Pieces.Count))
            {
                bool divide = network.Pieces.Count > proven;
                if (divide) result.Divided++;
                int size = divide ? perFrame : network.Pieces.Count;
                for (int k = 0; k < network.Pieces.Count; k += size)
                {
                    List<RoadSubmission> part = network.Pieces.GetRange(k, Math.Min(size, network.Pieces.Count - k));
                    List<RoadSubmission>? frame = divide ? null : frames.FirstOrDefault(f => f.Count + part.Count <= perFrame);
                    if (frame == null) frames.Add(part); else frame.AddRange(part);
                }
            }
            result.Frames = frames;
            result.LeftOut = leftOut;
            return result;
        }

        // Where the ends meet other pieces: to 1 cm, and apart when one passes over the other (PermanentRoadSystem gives such ends one position).
        private static IEnumerable<(long, long, long)> Places(RoadSubmission s)
        {
            yield return Place(s.Start, s.StartElevationMetres);
            yield return Place(s.End, s.EndElevationMetres);
        }

        public static (long, long, long) Place(RoadPoint p, double elevation) =>
            ((long)Math.Round(p.X * 100d), (long)Math.Round(p.Z * 100d), (long)Math.Round(elevation / 2d));
    }
}
