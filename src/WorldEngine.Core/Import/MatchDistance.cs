using System;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// How far a point mapped on the road network (a traffic signal, a crossing, a turning circle, a
    /// mini-roundabout) may lie from the planned junction or road end it belongs to, at an Import
    /// scale. A distance tuned at 1:1 covers two things: the planner's own junction and road-end
    /// moves, which are CS2 metres whatever the scale (up to <see cref="StreetScores.MaximumEndMove"/>),
    /// and the rest, how far from the junction such points are mapped, which is real-world metres
    /// and so grows and shrinks with the map. The first part (the 1:1 distance up to 10 m) stays; the
    /// rest is times the scale. At 1:1 it is the distance as given; it never falls below what the
    /// junction moves need.
    /// </summary>
    internal static class MatchDistance
    {
        /// <param name="realMetres">The distance at 1:1.</param>
        /// <param name="scale">CS2 metres per real-world metre.</param>
        /// <returns>The distance in CS2 metres.</returns>
        public static double At(double realMetres, double scale)
        {
            if (!(scale > 0d)) throw new ArgumentOutOfRangeException(nameof(scale), "The scale must be positive.");
            double moves = Math.Min(realMetres, StreetScores.MaximumEndMove);
            return moves + (realMetres - moves) * scale;
        }
    }
}
