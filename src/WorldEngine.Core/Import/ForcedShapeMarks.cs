using System;
using System.Collections.Generic;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Where pieces forced so far with the game's invalid-shape check off left a fold (issue #78,
    /// advisor finding 2). A piece set aside in a first pass for an invalid shape is noted with that
    /// error's mark (Icon.m_Location); once one of its parts is built with the check off the fold is in
    /// the world, and its marks count from then on, for every later batch of the Import (bridges and
    /// tunnels after the ground, rail and paths after the roads). An invalid shape on an edge that is not
    /// a batch piece's own, within <see cref="RadiusMetres"/> of such a mark, is that old fold re-raised
    /// (<see cref="PreviewErrors.OnEdge"/>): in the Monaco and SF runs of 237c5985, 8-12% of the path
    /// set-asides for an invalid shape sat within 3 m of a forced road's mark, on split halves and changed
    /// copies the ticket #86 rule cannot excuse.
    /// </summary>
    public sealed class ForcedShapeMarks
    {
        /// <summary>How close to a forced piece's mark an invalid shape is taken to be the same fold.</summary>
        public const double RadiusMetres = 3.0;

        private const double Cell = 8.0;

        private readonly Dictionary<RoadSubmission, List<RoadPoint>> _noted = new Dictionary<RoadSubmission, List<RoadPoint>>();
        private readonly Dictionary<(long, long), List<RoadPoint>> _cells = new Dictionary<(long, long), List<RoadPoint>>();

        /// <summary>The marks of forced pieces remembered.</summary>
        public int Count { get; private set; }

        /// <summary>Discard marks from an earlier preview of this part.</summary>
        public void ClearNotes(RoadSubmission part) => _noted.Remove(part);

        /// <summary>An invalid-shape mark the game pinned on a piece (its planned piece) before it was forced.</summary>
        public void Note(RoadSubmission planned, RoadPoint mark)
        {
            if (planned == null) throw new ArgumentNullException(nameof(planned));
            if (!_noted.TryGetValue(planned, out List<RoadPoint>? list)) _noted.Add(planned, list = new List<RoadPoint>());
            list.Add(mark);
        }

        /// <summary>A part of the planned piece was built with the invalid-shape check off: its noted marks count from now on.</summary>
        public void Forced(RoadSubmission planned)
        {
            if (planned == null || !_noted.TryGetValue(planned, out List<RoadPoint>? list)) return;
            _noted.Remove(planned);
            foreach (RoadPoint m in list)
            {
                (long, long) key = Key(m);
                if (!_cells.TryGetValue(key, out List<RoadPoint>? here)) _cells.Add(key, here = new List<RoadPoint>());
                here.Add(m);
                Count++;
            }
        }

        /// <summary>A forced piece's mark lies within <see cref="RadiusMetres"/> of the point.</summary>
        public bool Near(RoadPoint mark)
        {
            (long cx, long cz) = Key(mark);
            for (long i = cx - 1; i <= cx + 1; i++)
                for (long j = cz - 1; j <= cz + 1; j++)
                    if (_cells.TryGetValue((i, j), out List<RoadPoint>? here))
                        foreach (RoadPoint m in here)
                        {
                            double dx = m.X - mark.X, dz = m.Z - mark.Z;
                            if (dx * dx + dz * dz <= RadiusMetres * RadiusMetres) return true;
                        }
            return false;
        }

        /// <summary>Everything, noted and forced: a new map.</summary>
        public void Forget()
        {
            _noted.Clear();
            _cells.Clear();
            Count = 0;
        }

        private static (long, long) Key(RoadPoint p) => ((long)Math.Floor(p.X / Cell), (long)Math.Floor(p.Z / Cell));
    }
}
