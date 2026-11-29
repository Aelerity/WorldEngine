using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Roads
{
    /// <summary>One walking or cycling path type that ships with the game (a PathwayPrefab).</summary>
    public sealed class PathType
    {
        public PathType(string prefabId, double widthMeters, int? pedestrianLanes, int? bikeForwardLanes, int? bikeBackwardLanes, bool buildsOnGround, double? minimumEdgeLengthMeters, double? maxSlope = null)
        {
            if (string.IsNullOrWhiteSpace(prefabId) || prefabId.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0) throw new ArgumentException("A one-line prefab identity is required.", nameof(prefabId));
            if (!(widthMeters > 0) || double.IsInfinity(widthMeters)) throw new ArgumentOutOfRangeException(nameof(widthMeters));
            foreach (int? n in new[] { pedestrianLanes, bikeForwardLanes, bikeBackwardLanes })
                if (n < 0) throw new ArgumentOutOfRangeException(nameof(pedestrianLanes));
            PrefabId = prefabId.Trim(); WidthMeters = widthMeters; PedestrianLanes = pedestrianLanes;
            BikeForwardLanes = bikeForwardLanes; BikeBackwardLanes = bikeBackwardLanes; BuildsOnGround = buildsOnGround;
            MinimumEdgeLengthMeters = minimumEdgeLengthMeters;
            if (maxSlope < 0 || maxSlope.HasValue && (double.IsNaN(maxSlope.Value) || double.IsInfinity(maxSlope.Value))) throw new ArgumentOutOfRangeException(nameof(maxSlope));
            MaxSlope = maxSlope;
        }

        /// <summary>The game's stable prefab identity (type and name), not a display name.</summary>
        public string PrefabId { get; }
        public double WidthMeters { get; }
        /// <summary>Pedestrian lanes on the path, null when unknown.</summary>
        public int? PedestrianLanes { get; }
        /// <summary>Bicycle-only lanes in the edge's start-to-end direction, null when unknown.</summary>
        public int? BikeForwardLanes { get; }
        /// <summary>Bicycle-only lanes against the edge's direction, null when unknown.</summary>
        public int? BikeBackwardLanes { get; }
        /// <summary>False for paths that must be elevated (pedestrian and bike bridges).</summary>
        public bool BuildsOnGround { get; }
        public double? MinimumEdgeLengthMeters { get; }

        /// <summary>
        /// The prefab's NetGeometryData.m_MaxSlopeSteepness (rise per metre; 0: no limit), null when
        /// the catalogue does not list it (exports before ticket #95). The game keeps a ground path no
        /// steeper than this along its course, standing it over steeper ground (PathTerrain).
        /// </summary>
        public double? MaxSlope { get; }

        internal bool Walkable => (PedestrianLanes ?? 0) > 0;
        internal bool BikeOneWay => ((BikeForwardLanes ?? 0) > 0) != ((BikeBackwardLanes ?? 0) > 0);
        internal bool BikeTwoWay => (BikeForwardLanes ?? 0) > 0 && (BikeBackwardLanes ?? 0) > 0;
        internal bool Cyclable => BikeOneWay || BikeTwoWay;

        public override string ToString() => PrefabId;
    }

    /// <summary>What a mapped path is for, as far as the game's path types are concerned.</summary>
    public enum PathKind
    {
        /// <summary>A footway, footpath or trail: walking only.</summary>
        Foot,
        /// <summary>A cycleway: cycling only.</summary>
        Cycle,
        /// <summary>A path for walking and cycling (cycleway with foot=designated, path with bicycle=designated).</summary>
        Shared,
        /// <summary>Steps: walking only; the game has no steps.</summary>
        Steps
    }

    /// <summary>The path type chosen for a mapped path and, when it differs from the real path, how.</summary>
    public sealed class PathTypeChoice
    {
        public PathTypeChoice(PathType type, string approximation)
        {
            Type = type ?? throw new ArgumentNullException(nameof(type));
            Approximation = approximation ?? string.Empty;
        }

        public PathType Type { get; }

        /// <summary>Empty when the type serves the path as mapped; otherwise the report's reason.</summary>
        public string Approximation { get; }
    }

    /// <summary>Choosing a game path type by what its lanes carry (capability), never by its name.</summary>
    public static class PathTypes
    {
        /// <summary>Usual width of a mapped path without a width tag, in metres.</summary>
        public static double DefaultWidthMetres(PathKind kind, bool oneWay) =>
            kind == PathKind.Steps ? 2d : kind == PathKind.Shared ? 3.5d : kind == PathKind.Cycle ? (oneWay ? 2.5d : 3d) : 2.5d;

        /// <summary>
        /// The ground-level path type that best serves a path: one carrying every mode the path
        /// carries (walking, cycling in each direction it allows) and no other, closest in width;
        /// otherwise the nearest substitute with the report's reason. Null when the game lists none.
        /// </summary>
        public static PathTypeChoice? Choose(IReadOnlyList<PathType> types, PathKind kind, bool oneWay, double? widthMetres = null)
        {
            if (types == null) throw new ArgumentNullException(nameof(types));
            PathType[] ground = types.Where(t => t.BuildsOnGround && (t.Walkable || t.Cyclable)).ToArray();
            if (ground.Length == 0) return null;
            double target = widthMetres.HasValue && widthMetres.Value > 0 ? widthMetres.Value : DefaultWidthMetres(kind, oneWay);
            bool foot = kind != PathKind.Cycle, bike = kind == PathKind.Cycle || kind == PathKind.Shared;

            bool Serves(PathType t) => (!foot || t.Walkable) && (!bike || (oneWay ? t.Cyclable : t.BikeTwoWay));
            // Extra modes and an extra direction are allowed but not preferred.
            int Extra(PathType t) => (!foot && t.Walkable ? 1 : 0) + (!bike && t.Cyclable ? 1 : 0) + (bike && oneWay && t.BikeTwoWay ? 1 : 0);
            PathType? Best(IEnumerable<PathType> candidates) => candidates
                .OrderBy(Extra).ThenBy(t => Math.Abs(t.WidthMeters - target)).ThenBy(t => t.PrefabId, StringComparer.Ordinal).FirstOrDefault();

            PathType? exact = Best(ground.Where(Serves));
            string note = kind == PathKind.Steps ? "steps built as a footpath (the game has no steps)" : string.Empty;
            if (exact != null) return new PathTypeChoice(exact, note);

            // Substitutes: a shared path loses one mode, a two-way cycle path its second direction.
            if (kind == PathKind.Shared)
            {
                PathType? cycle = Best(ground.Where(t => t.BikeTwoWay));
                if (cycle != null) return new PathTypeChoice(cycle, "the game has no path for walking and cycling: built as a cycle path");
                PathType? walk = Best(ground.Where(t => t.Walkable));
                if (walk != null) return new PathTypeChoice(walk, "the game has no path for walking and cycling: built as a footpath");
            }
            if (kind == PathKind.Cycle && !oneWay)
            {
                PathType? one = Best(ground.Where(t => t.BikeOneWay));
                if (one != null) return new PathTypeChoice(one, "the game has no two-way cycle path: built one-way in its drawn direction");
            }
            if (foot)
            {
                PathType? any = Best(ground.Where(t => t.Walkable));
                if (any != null) return new PathTypeChoice(any, note);
            }
            PathType? fallback = Best(ground);
            return fallback == null ? null : new PathTypeChoice(fallback, (kind == PathKind.Cycle ? "the game has no cycle path" : "the game has no footpath") + ": built as " + fallback.PrefabId);
        }
    }
}
