using System;
using System.Collections.Generic;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The paths' water, sea, shore and map-edge cuts, with path chains left without their
    /// continuation trimmed back to their last junction (RoadsFinish; the shore cut and the trim apply
    /// to path pieces only, ticket #84).
    /// </summary>
    public static class PathsFinish
    {
        /// <param name="path">The minimum and width of a path piece's type, or null for a road type.</param>
        public static RoadsPlan Run(RoadsPlan planned, RoadCatalogue catalogue, WaterPlan? water, List<ReportEntry> report, Func<double, double, double>? ground, double mapSizeMetres,
            Func<RoadSubmission, (double Minimum, double Width)?> path) =>
            RoadsFinish.Run(planned, catalogue, water, report, ground, mapSizeMetres, path);
    }
}
