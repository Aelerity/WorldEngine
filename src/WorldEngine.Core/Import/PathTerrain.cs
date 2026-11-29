using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Keeps ground-level path pieces on the terrain as the game builds them (ticket #95, Monaco's Rock).
    /// </summary>
    /// <remarks>
    /// <para>What the game does with a ground-level course (Game.dll 1.6.4f1, Game.Tools.CourseSplitSystem,
    /// read with ilspycmd): a creation definition without an owner samples the terrain along the course
    /// every 4 m or less (CourseHeightData, sampleTerrain), lifts each sample to no lower than its
    /// neighbours less the prefab's NetGeometryData.m_MaxSlopeSteepness per metre, forwards and backwards,
    /// and sets the curve's two middle control points from those heights (SampleCourseHeight); the end
    /// nodes stay where they were handed over (the Mod puts them on the terrain). CalculateElevation then
    /// measures the curve against the terrain at both edges at its start, middle and end; an edge 2 m
    /// (the pathway's m_ElevationLimit, NetInitializeSystem) or more over or under the terrain gets that
    /// elevation, and the edge is built Raised or Lowered on that side (NetCompositionHelpers.GetElevationFlags):
    /// with retaining walls. So a ground path steeper than its slope stands over the hillside in a walled
    /// ramp, and one across a cliff is cut into it.</para>
    /// <para>Here each ground piece is checked with that model over the plan's terrain. A piece the game
    /// would stand off the ground is cut into the fewest equal parts that each rise within what the game
    /// follows (or, failing that, stand least off it); no part shorter than <see cref="ShortestPartMetres"/>. The new joints are ordinary
    /// path nodes, on the terrain, each bent by <see cref="JointBendDegrees"/> so the game does not join the parts back into
    /// one edge (ticket #96). A part steeper than <see cref="MaxGrade"/> that still stands off the slope is left out. What
    /// still stands off the ground is counted for the report.</para>
    /// </remarks>
    public static class PathTerrain
    {
        /// <summary>The pathway's elevation limit (NetInitializeSystem: 2 m for every pathway): from it on, an edge side is Raised or Lowered.</summary>
        public const double ElevationLimitMetres = 2d;

        /// <summary>Parts are cut until their middle stands within this of the terrain: the limit less a margin for the game's own terrain sampling.</summary>
        public const double TargetMetres = 1.5d;

        /// <summary>NetGeometryPrefab.m_MaxSlopeSteepness's default (Game.dll 1.6.4f1), for catalogues that do not list a path's slope.</summary>
        public const double DefaultSlope = 0.2d;

        /// <summary>
        /// Two edges of one prefab whose directions at a node lie within this cosine (1.8 degrees) are joined
        /// into one by the game when the node was built by an earlier batch (Game.Tools.NodeReductionSystem,
        /// 1.6.4f1: CanMove compares the edges' end and start tangents, TryReduceOrMove joins their curves).
        /// </summary>
        public const double MergeCosine = 0.9995d;

        /// <summary>
        /// How much each joint between cut parts bends (ticket #96), so the game does not join the parts back
        /// (<see cref="MergeCosine"/>): Monaco 1bf83bc0 built 3,052 more path pieces than b3844c12 with 165
        /// fewer edges; with the bend (cbabc26a) the paths phase added 14,038 edges for 13,695 pieces built
        /// against 11,573 for 13,698. It did not change the refusals of the short parts (<see cref="ShortestPartMetres"/>).
        /// </summary>
        public const double JointBendDegrees = 3d;

        /// <summary>
        /// The steepest grade a part is laid on the ground at: the game clamps a net's slope at its ends to
        /// 45 degrees (GeometrySystem: tangent y within -1..1) and keeps a path within its slope (20%) between
        /// terrain samples, so a steeper part that still stands off the slope is a wall or a fold.
        /// </summary>
        public const double MaxGrade = 1d;

        /// <summary>
        /// The shortest part a piece is cut into (ticket #96): Monaco cbabc26a refused 9 in 10 of its cut parts
        /// under 7 m between near-straight joints as invalid shapes (folds marked in the middle of the part or its
        /// short neighbour), against 1 in 25 of those from 7 to 8 m and 1 in 10 of all other path pieces; the
        /// bend at the joints did not change it. Pathways have no minimum edge length in the game
        /// (NetGeometryData.m_EdgeLengthRange.min 0, m_MinNodeOffset 0), so this is the observed limit plus a margin.
        /// </summary>
        public const double ShortestPartMetres = 8d;

        /// <summary>The most parts a piece is cut into.</summary>
        private const int MaxParts = 64;

        private const int ArcSamples = 128;

        /// <summary>
        /// The lowest and highest of the curve's two edges against the terrain at its middle, as the game
        /// plans a ground course of this piece (see the remarks): negative under the terrain.
        /// </summary>
        public static (double Low, double High) Middle(RoadSubmission s, double halfWidth, double slope, Func<double, double, double> ground)
        {
            double length = RoadsFinish.LengthOf(s);
            int n = 1 + (int)Math.Ceiling(length / 4d);
            var h = new double[n];
            var d = new double[n];
            RoadPoint previous = s.Start;
            for (int i = 0; i < n; i++)
            {
                RoadPoint q = i == 0 ? s.Start : i == n - 1 ? s.End : RoadsFinish.PointAt(s, i / (double)(n - 1));
                h[i] = ground(q.X, q.Z);
                d[i] = Distance(previous, q);
                previous = q;
            }
            if (slope > 0)
            {
                double run = double.NegativeInfinity;
                for (int i = 0; i < n; i++) { run -= d[i] * slope; h[i] = Math.Max(h[i], run); run = h[i]; }
                run = double.NegativeInfinity;
                for (int i = n - 1; i >= 0; i--) { h[i] = Math.Max(h[i], run); run = h[i] - d[i] * slope; }
            }
            double At(double t)
            {
                double f = t * (n - 1);
                int k = Math.Min((int)f, n - 1);
                return h[k] + (h[Math.Min(k + 1, n - 1)] - h[k]) * Math.Max(0d, Math.Min(1d, f - k));
            }
            double y = (ground(s.Start.X, s.Start.Z) + 3d * At(1d / 3d) + 3d * At(2d / 3d) + ground(s.End.X, s.End.Z)) / 8d;
            RoadPoint m = RoadsFinish.PointAt(s, 0.5), a = RoadsFinish.PointAt(s, 0.49), b = RoadsFinish.PointAt(s, 0.51);
            double tx = b.X - a.X, tz = b.Z - a.Z, tl = Math.Sqrt(tx * tx + tz * tz);
            if (tl <= 0) return (0d, 0d);
            double rx = tz / tl * halfWidth, rz = -tx / tl * halfWidth;
            double left = y - ground(m.X - rx, m.Z - rz), right = y - ground(m.X + rx, m.Z + rz);
            return (Math.Min(left, right), Math.Max(left, right));
        }

        /// <summary>What happened to one ground piece.</summary>
        public sealed class Outcome
        {
            /// <summary>The parts it is built in (the piece itself when it was not cut).</summary>
            public List<RoadSubmission> Parts { get; } = new List<RoadSubmission>();
            /// <summary>The highest any part stands over the terrain at an edge, and the lowest under it, as the game would build it.</summary>
            public double High { get; set; }
            public double Low { get; set; }
            /// <summary>The piece's own figures before it was cut.</summary>
            public double HighBefore { get; set; }
            public double LowBefore { get; set; }
            /// <summary>Parts steeper than <see cref="MaxGrade"/> that would still stand 2 m or more off the slope: left out.</summary>
            public List<RoadSubmission> LeftOut { get; } = new List<RoadSubmission>();
            /// <summary>The steepest grade among <see cref="LeftOut"/>, and how far the farthest of them would stand off the slope.</summary>
            public double SteepestLeftOut { get; set; }
            public double LeftOutOff { get; set; }
            public bool Cut => Parts.Count + LeftOut.Count > 1;
        }

        /// <summary>
        /// Cuts a ground piece the game would stand off the terrain into parts that follow it.
        /// </summary>
        /// <param name="minimum">The shortest part the game builds (the piece's type's minimum); never under <see cref="ShortestPartMetres"/>.</param>
        public static Outcome Follow(RoadSubmission s, double halfWidth, double slope, double minimum, Func<double, double, double> ground)
        {
            var outcome = new Outcome();
            minimum = Math.Max(minimum, ShortestPartMetres);
            (double low, double high) = Middle(s, halfWidth, slope, ground);
            outcome.LowBefore = low; outcome.HighBefore = high;
            var parts = new List<(double T0, double T1, double Low, double High)> { (0d, 1d, low, high) };
            if (Off(low, high) >= TargetMetres)
            {
                double length = RoadsFinish.LengthOf(s);
                var arc = new double[ArcSamples + 1];
                RoadPoint previous = s.Start;
                for (int i = 1; i <= ArcSamples; i++) { RoadPoint q = RoadsFinish.PointAt(s, i / (double)ArcSamples); arc[i] = arc[i - 1] + Distance(previous, q); previous = q; }
                double TAt(double metres)
                {
                    int k = 1;
                    while (k < ArcSamples && arc[k] < metres) k++;
                    double span = arc[k] - arc[k - 1];
                    return Math.Max(0d, Math.Min(1d, (k - 1 + (span > 0 ? (metres - arc[k - 1]) / span : 0d)) / ArcSamples));
                }
                double MetresAt(double t)
                {
                    double f = t * ArcSamples;
                    int k = Math.Min((int)f, ArcSamples - 1);
                    return arc[k] + (arc[k + 1] - arc[k]) * (f - k);
                }
                parts = Refine((0d, 1d, low, high), MaxParts);

                // Equal lengths, the fewest parts that stay within the target, else the count that stands
                // least off the ground; then each part still off it is cut again on its own. Halving is not
                // enough: on a slope that steepens, the steep half of a piece stands higher than the whole
                // (Half Dome's cables: 17.9 m whole, 24.4 m halved).
                List<(double T0, double T1, double Low, double High)> Refine((double T0, double T1, double Low, double High) span, int budget)
                {
                    var best = new List<(double T0, double T1, double Low, double High)> { span };
                    double worst = Off(span.Low, span.High);
                    double m0 = MetresAt(span.T0), m1 = span.T1 >= 1d ? arc[ArcSamples] : MetresAt(span.T1);
                    int most = Math.Min(budget, (int)Math.Floor((m1 - m0) / minimum));
                    for (int count = 2; count <= most && worst >= TargetMetres; count++)
                    {
                        var trial = new List<(double T0, double T1, double Low, double High)>(count);
                        double trialWorst = 0d;
                        for (int i = 0; i < count; i++)
                        {
                            double t0 = i == 0 ? span.T0 : TAt(m0 + (m1 - m0) * i / count), t1 = i == count - 1 ? span.T1 : TAt(m0 + (m1 - m0) * (i + 1) / count);
                            RoadSubmission part = RoadsFinish.Segment(s, t0, t1, "a", "b");
                            if (RoadsFinish.LengthOf(part) < minimum) { trialWorst = double.PositiveInfinity; break; }
                            var m = Middle(part, halfWidth, slope, ground);
                            trial.Add((t0, t1, m.Low, m.High));
                            trialWorst = Math.Max(trialWorst, Off(m.Low, m.High));
                        }
                        // Only where it helps: a piece across a cliff is cut into it wherever its middle is.
                        if (trialWorst < worst - 0.25) { worst = trialWorst; best = trial; }
                    }
                    if (best.Count == 1 || worst < TargetMetres) return best;
                    var refined = new List<(double T0, double T1, double Low, double High)>();
                    int left = Math.Max(1, budget / best.Count);
                    foreach (var p in best)
                        refined.AddRange(Off(p.Low, p.High) >= TargetMetres && left > 1 ? Refine(p, left) : new List<(double T0, double T1, double Low, double High)> { p });
                    return refined;
                }
            }
            var made = new List<RoadSubmission>(parts.Count);
            if (parts.Count == 1) made.Add(s);
            else
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    string from = i == 0 ? s.StartEndpoint : s.PieceId + ":" + s.StartEndpoint + ":terrain:" + parts[i].T0.ToString("0.#####", CultureInfo.InvariantCulture);
                    string to = i == parts.Count - 1 ? s.EndEndpoint : s.PieceId + ":" + s.StartEndpoint + ":terrain:" + parts[i].T1.ToString("0.#####", CultureInfo.InvariantCulture);
                    made.Add(RoadsFinish.Segment(s, parts[i].T0, parts[i].T1, from, to));
                }
                BendJoints(made);
            }

            // A part steeper than the game lays a path on that still stands off the slope is left out
            // (Yosemite's cliffs at 300-485% stood up to 30 m over the slope, or folded when cut short).
            for (int i = 0; i < made.Count; i++)
            {
                double off = Off(parts[i].Low, parts[i].High), length = RoadsFinish.LengthOf(made[i]);
                double grade = length > 0 ? Math.Abs(ground(made[i].End.X, made[i].End.Z) - ground(made[i].Start.X, made[i].Start.Z)) / length : 0d;
                if (off >= ElevationLimitMetres && grade > MaxGrade)
                {
                    outcome.LeftOut.Add(made[i]);
                    outcome.SteepestLeftOut = Math.Max(outcome.SteepestLeftOut, grade);
                    outcome.LeftOutOff = Math.Max(outcome.LeftOutOff, off);
                    continue;
                }
                outcome.Parts.Add(made[i]);
                outcome.High = Math.Max(outcome.High, parts[i].High);
                outcome.Low = Math.Min(outcome.Low, parts[i].Low);
            }
            return outcome;
        }

        /// <summary>
        /// Bends each joint between consecutive parts by <see cref="JointBendDegrees"/> (the control points
        /// next to it turned half each way, alternately left and right along the piece), so the game keeps
        /// the joint instead of joining the parts into one edge (<see cref="MergeCosine"/>). The joints stay
        /// where they are; a part moves off the mapped course by under 1% of its length.
        /// </summary>
        private static void BendJoints(List<RoadSubmission> parts)
        {
            double half = JointBendDegrees / 2d * Math.PI / 180d;
            for (int k = 1; k < parts.Count; k++)
            {
                double angle = (k % 2 == 1 ? 1d : -1d) * half;
                RoadSubmission a = parts[k - 1], b = parts[k];
                // The direction into the joint turns by +angle, the direction out of it by -angle.
                RoadPoint inward = Rotate(new RoadPoint(a.End.X - a.Control2.X, a.End.Z - a.Control2.Z), angle);
                RoadPoint outward = Rotate(new RoadPoint(b.Control1.X - b.Start.X, b.Control1.Z - b.Start.Z), -angle);
                parts[k - 1] = With(a, a.Control1, new RoadPoint(a.End.X - inward.X, a.End.Z - inward.Z));
                parts[k] = With(b, new RoadPoint(b.Start.X + outward.X, b.Start.Z + outward.Z), b.Control2);
            }
        }

        private static RoadPoint Rotate(RoadPoint v, double angle) =>
            new RoadPoint(v.X * Math.Cos(angle) - v.Z * Math.Sin(angle), v.X * Math.Sin(angle) + v.Z * Math.Cos(angle));

        private static RoadSubmission With(RoadSubmission s, RoadPoint control1, RoadPoint control2) =>
            new RoadSubmission(s.Feature, s.SourceId, s.PieceId, s.PrefabId, s.StartEndpoint, s.EndEndpoint, s.Start, control1, control2, s.End, s.Name, s.PredictedRefusal);

        // How far the farther edge stands off the terrain, over or under it.
        private static double Off(double low, double high) => Math.Max(Math.Max(high, -low), 0d);

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
