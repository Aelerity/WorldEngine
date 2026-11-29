using Game.Prefabs;
using WorldEngine.Core.Roads;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Core's road upgrades as the game's composition flags (CompositionFlags, 1.6.4f1), as the
    /// vanilla upgrade assets set them through NetCompositionHelpers.GetRequirementFlags:
    /// BicycleLane -> Side.SecondaryLane, WideSidewalk -> Side.WideSidewalk, SideGrass ->
    /// Side.PrimaryBeautification, SideTrees -> Side.SecondaryBeautification, MiddleGrass ->
    /// General.PrimaryMiddleBeautification, MiddleTrees -> General.SecondaryMiddleBeautification,
    /// Lighting -> General.Lighting.
    /// </summary>
    public static class RoadUpgradeFlags
    {
        public static CompositionFlags.Side Side(RoadUpgrades upgrades) =>
            ((upgrades & RoadUpgrades.BikeLane) != 0 ? CompositionFlags.Side.SecondaryLane : 0)
            | ((upgrades & RoadUpgrades.WideSidewalk) != 0 ? CompositionFlags.Side.WideSidewalk : 0)
            | ((upgrades & RoadUpgrades.GrassStrip) != 0 ? CompositionFlags.Side.PrimaryBeautification : 0)
            | ((upgrades & RoadUpgrades.Trees) != 0 ? CompositionFlags.Side.SecondaryBeautification : 0);

        public static CompositionFlags.General General(RoadUpgrades upgrades) =>
            ((upgrades & RoadUpgrades.GrassMedian) != 0 ? CompositionFlags.General.PrimaryMiddleBeautification : 0)
            | ((upgrades & RoadUpgrades.TreeMedian) != 0 ? CompositionFlags.General.SecondaryMiddleBeautification : 0)
            | ((upgrades & RoadUpgrades.Lighting) != 0 ? CompositionFlags.General.Lighting : 0);

        public static RoadUpgrades FromSide(CompositionFlags.Side side) =>
            ((side & CompositionFlags.Side.SecondaryLane) != 0 ? RoadUpgrades.BikeLane : 0)
            | ((side & CompositionFlags.Side.WideSidewalk) != 0 ? RoadUpgrades.WideSidewalk : 0)
            | ((side & CompositionFlags.Side.PrimaryBeautification) != 0 ? RoadUpgrades.GrassStrip : 0)
            | ((side & CompositionFlags.Side.SecondaryBeautification) != 0 ? RoadUpgrades.Trees : 0);

        public static RoadUpgrades FromGeneral(CompositionFlags.General general) =>
            ((general & CompositionFlags.General.PrimaryMiddleBeautification) != 0 ? RoadUpgrades.GrassMedian : 0)
            | ((general & CompositionFlags.General.SecondaryMiddleBeautification) != 0 ? RoadUpgrades.TreeMedian : 0)
            | ((general & CompositionFlags.General.Lighting) != 0 ? RoadUpgrades.Lighting : 0);

        /// <summary>
        /// The upgrades a road prefab takes: those whose flags its sections mention (NetData's flag
        /// masks, gathered by NetInitializeSystem.UpdateFlagMasks), the test the vanilla upgrade tool
        /// makes before it offers an upgrade on a road (NetToolSystem.CreatePath / AddControlPoints).
        /// </summary>
        public static RoadUpgrades Accepted(NetData net) => FromSide(net.m_SideFlagMask) | FromGeneral(net.m_GeneralFlagMask);
    }
}
