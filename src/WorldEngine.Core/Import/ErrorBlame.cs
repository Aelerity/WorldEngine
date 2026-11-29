using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The seed the Mod gives each piece of a preview, and the piece a game edge's seed belongs to
    /// (ticket #83). The game copies a definition's seed to the edge it generates (GenerateEdgesSystem:
    /// PseudoRandomSeed((ushort)m_RandomSeed)), but first splits a course where it crosses or meets
    /// other roads, bends back, or runs longer than an elevated span, and gives the k-th part the seed
    /// m_RandomSeed + k (CourseSplitSystem.AddCourse, Game.dll 1.6.4f1). With one seed after another,
    /// the second part of piece i carried piece i+1's seed, and the Mod set aside piece i+1 for piece
    /// i's error, preview after preview, while piece i stayed in the batch. Seeds are now
    /// <see cref="Stride"/> apart: every part of a piece decodes to that piece.
    /// </summary>
    public sealed class SubmissionSeeds
    {
        /// <summary>Seeds a piece owns: its course may be split into this many parts and still name it.</summary>
        public const int Stride = 128;

        /// <summary>The largest batch: its seeds and parts take a quarter of the 16 bits the game keeps.</summary>
        public const int MaxPieces = 128;

        private int _next;

        /// <summary>The first seed of the current preview.</summary>
        public int Base { get; private set; }

        /// <summary>Pieces in the current preview.</summary>
        public int Count { get; private set; }

        /// <summary>Starts a preview of <paramref name="count"/> pieces, on seeds no recent preview used.</summary>
        public void Begin(int count)
        {
            if (count < 0 || count > MaxPieces) throw new ArgumentOutOfRangeException(nameof(count));
            Base = _next;
            Count = count;
            _next = (_next + Math.Max(1, count) * Stride) & 0xFFFF;
        }

        /// <summary>Starts over at seed 0 (a new Layer).</summary>
        public void Reset() { _next = 0; Base = 0; Count = 0; }

        /// <summary>The definition seed of the preview's piece <paramref name="index"/>.</summary>
        public int SeedOf(int index) => (Base + index * Stride) & 0xFFFF;

        /// <summary>
        /// The preview's piece a game edge seed belongs to, and which part of its split course
        /// carries it; false when the seed is none of this preview's.
        /// </summary>
        public bool TryPiece(ushort seed, out int index, out int part)
        {
            int offset = (seed - Base) & 0xFFFF;
            index = offset / Stride;
            part = offset % Stride;
            if (index < Count) return true;
            index = -1; part = -1;
            return false;
        }
    }

    /// <summary>How an error was pinned on a piece of the batch.</summary>
    public enum BlameHow
    {
        /// <summary>On the piece's own temporary edge (its seed, checked against its planned curve).</summary>
        OwnEdge,
        /// <summary>On a temporary junction node: the batch pieces whose own edges end there.</summary>
        Junction,
        /// <summary>On a built road's temporary copy or split half: the batch pieces meeting its ends.</summary>
        DisturbedEdge,
        /// <summary>Further through the preview's temporary edges (ticket #84): the nearest pieces' own edges, up to PreviewErrors.WalkEdges away.</summary>
        Connected,
        /// <summary>No entity link: the piece by position (the edge's ends or middle, or the node's position).</summary>
        Position,
        /// <summary>No piece: the batch is split in halves (first pass) or down to the piece (second pass).</summary>
        Unmapped,
        /// <summary>Ticket #86: an invalid shape on a built road the preview copied unchanged; the road's own, so nobody's in the batch, and ignored.</summary>
        PreExisting,
    }

    /// <summary>Geometry checks for pinning an error on a piece (ticket #83).</summary>
    public static class ErrorBlame
    {
        /// <summary>A part of a piece's own course lies this close to the piece's planned curve (horizontal).</summary>
        public const double OnPieceMetres = 4.0;

        /// <summary>Horizontal distance from (x, z) to the piece's planned curve.</summary>
        public static double DistanceToPiece(RoadSubmission s, double x, double z)
        {
            const int steps = 32;
            double best = double.MaxValue;
            (double X, double Z) previous = (s.Start.X, s.Start.Z);
            for (int i = 1; i <= steps; i++)
            {
                (double X, double Z) p = At(s, i / (double)steps);
                best = Math.Min(best, SegmentDistance(x, z, previous, p));
                previous = p;
            }
            return best;
        }

        /// <summary>Whether a game edge with its middle at (x, z) can be part of the piece's own course.</summary>
        public static bool OnPiece(RoadSubmission s, double x, double z) => DistanceToPiece(s, x, z) <= OnPieceMetres;

        private static (double X, double Z) At(RoadSubmission s, double t)
        {
            double u = 1 - t;
            double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
            return (a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X,
                a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
        }

        private static double SegmentDistance(double x, double z, (double X, double Z) a, (double X, double Z) b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, length = dx * dx + dz * dz;
            double t = length <= 0 ? 0 : Math.Max(0, Math.Min(1, ((x - a.X) * dx + (z - a.Z) * dz) / length));
            double px = a.X + t * dx - x, pz = a.Z + t * dz - z;
            return Math.Sqrt(px * px + pz * pz);
        }
    }

    /// <summary>
    /// Per Layer: how the game's errors were pinned on pieces, for the summary line (ticket #83).
    /// Distances are from the error mark (Icon.m_Location) to the planned curve of the piece blamed.
    /// </summary>
    public sealed class BlameTally
    {
        private readonly int[] _counts = new int[Enum.GetValues(typeof(BlameHow)).Length];
        private readonly List<double> _distances = new List<double>();

        /// <summary>Counts one error (or one piece it was pinned on) and its blame distance when the mark is known.</summary>
        public void Add(BlameHow how, double? distance)
        {
            _counts[(int)how]++;
            if (distance.HasValue && how != BlameHow.Unmapped && how != BlameHow.PreExisting) _distances.Add(distance.Value);
        }

        public void Clear() { Array.Clear(_counts, 0, _counts.Length); _distances.Clear(); Splits = 0; }

        public int Count(BlameHow how) => _counts[(int)how];
        public int Direct => Count(BlameHow.OwnEdge) + Count(BlameHow.Junction) + Count(BlameHow.DisturbedEdge) + Count(BlameHow.Connected);

        /// <summary>Batches split in halves because an error named no piece (ticket #84: the last resort).</summary>
        public int Splits { get; private set; }

        /// <summary>Counts one split in halves for an error that named no piece.</summary>
        public void AddSplit() => Splits++;
        public int Fallback => Count(BlameHow.Position);
        public int Unmapped => Count(BlameHow.Unmapped);
        public int PreExisting => Count(BlameHow.PreExisting);

        public double? MedianDistance
        {
            get
            {
                if (_distances.Count == 0) return null;
                List<double> sorted = _distances.OrderBy(d => d).ToList();
                int n = sorted.Count;
                return n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
            }
        }

        /// <summary>The flags-file code of a blame: direct:own-edge, direct:junction, direct:disturbed-edge, fallback:position, unmapped.</summary>
        public static string Code(BlameHow how) => how switch
        {
            BlameHow.OwnEdge => "direct:own-edge",
            BlameHow.Junction => "direct:junction",
            BlameHow.DisturbedEdge => "direct:disturbed-edge",
            BlameHow.Connected => "direct:connected",
            BlameHow.Position => "fallback:position",
            BlameHow.PreExisting => "pre-existing",
            _ => "unmapped",
        };

        public string Summary(string layer)
        {
            double? median = MedianDistance;
            return layer + " error blame: " + Direct + " mapped directly (" + Count(BlameHow.OwnEdge) + " own edge, " + Count(BlameHow.Junction) + " junction, "
                + Count(BlameHow.DisturbedEdge) + " road it disturbed, " + Count(BlameHow.Connected) + " further along the roads it disturbed), " + Fallback + " by position, " + Unmapped + " unmapped, " + PreExisting + " ignored as a built road's own invalid shape; "
                + Splits + " batches split in halves for an unmapped error; median blame distance "
                + (median.HasValue ? median.Value.ToString("0.0", CultureInfo.InvariantCulture) + " m" : "n/a");
        }
    }
}
