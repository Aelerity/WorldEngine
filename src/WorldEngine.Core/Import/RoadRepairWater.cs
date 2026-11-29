using System;
using System.Collections.Generic;

namespace WorldEngine.Core.Import
{
    /// <summary>Checks the water forecast before a road repair changes the course or its grade.</summary>
    internal sealed class RoadRepairWater
    {
        private readonly WaterPlan _water;
        private readonly Func<double, double, double> _ground;
        private readonly Func<RoadSubmission, double> _width;
        private readonly Lazy<WaterSpreadResult> _forecast;

        internal RoadRepairWater(WaterPlan water, Func<double, double, double> ground, IReadOnlyList<RoadSubmission> roads,
            Func<RoadSubmission, double> width, bool recordFlowOrder = false)
        {
            _water = water;
            _ground = ground;
            _width = width;
            _forecast = new Lazy<WaterSpreadResult>(() => WaterSpread.Forecast(water, ground, roads, width, recordFlowOrder));
        }

        internal bool KeepsFreeboard(RoadSubmission? before, RoadSubmission after) => Fits(after, after.StartHeightMetres, after.EndHeightMetres, before);

        internal bool KeepsFreeboard(RoadSubmission road, double start, double end) => Fits(road, start, end, road);

        internal WaterSpreadResult? CachedForecast => _forecast.IsValueCreated ? _forecast.Value : null;

        internal void KeepFlowOrder() => _water.RoadRepairFlowOrder ??= _forecast.Value.FlowOrder;

        private bool Fits(RoadSubmission road, double start, double end, RoadSubmission? before)
        {
            if (road.Level < 0) return true;
            double half = _width(road) / 2;
            bool sameWidthOrNarrower = before != null && half <= _width(before) / 2;
            int steps = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(road) / 2));
            for (int i = 0; i <= steps; i++)
            {
                double t = i / (double)steps;
                RoadPoint at = RoadsFinish.PointAt(road, t);
                double height = road.Level == 0 ? GroundHeight(road, at, t) : start + (end - start) * t;
                if (before != null && sameWidthOrNarrower && (ReferenceEquals(road, before) || at.Equals(RoadsFinish.PointAt(before, t)))
                    && height >= (before.Level == 0 ? GroundHeight(before, at, t) : before.HeightAt(t)) - 1e-6) continue;
                double surface = _forecast.Value.SurfaceUnder(at, half);
                if (height < surface + ChannelGiveWay.FreeboardMetres
                    || height < WaterSpread.SeaSurfaceMetres && _water.HasSea
                    && _water.DistanceToSea(at.X, at.Z, half + WaterSpread.SeaReachMetres) <= half + WaterSpread.SeaReachMetres) return false;
            }
            return true;
        }

        private double GroundHeight(RoadSubmission s, RoadPoint at, double t) => _ground(at.X, at.Z)
            + s.StartElevationMetres + (s.EndElevationMetres - s.StartElevationMetres) * t;
    }
}
