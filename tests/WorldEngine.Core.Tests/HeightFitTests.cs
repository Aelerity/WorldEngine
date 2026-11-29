using System;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Direct tests of the vertical fit, for relief no real 14 km test place has: heights are
    /// squashed proportionally when they exceed the game's largest height range, never clipped.
    /// </summary>
    internal static class HeightFitTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += ReliefTallerThanTheLargestRangeIsSquashedNotClipped();
            checks += ReliefTallerThanTheDefaultRangeRaisesTheRange();
            checks += CoastKeepsRealSeaLevelAtTheGameSeaLevel();
            checks += InlandLowestLandSitsAMarginAboveSeaLevel();
            checks += RawZeroIsGameHeightZeroSoTheGameOffsetStaysZero();
            Console.WriteLine("Height fit tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int ReliefTallerThanTheLargestRangeIsSquashedNotClipped()
        {
            // 500 m valley floor to a 12500 m summit: 12000 m of relief. The range starts at game
            // height 0, so 10000 m less the sea level and the inland margin are left for it.
            HeightFit fit = HeightFit.Choose(500d, 12500d, coastal: false);
            Check(fit.HeightScaleMetres == 10000d, "the range is raised to the game's maximum: " + fit.HeightScaleMetres);
            double room = 10000d - GameHeightRange.DefaultSeaLevelMetres - HeightFit.InlandMarginMetres;
            Check(Math.Abs(fit.Factor - room / 12000d) < 1e-9, "heights are squashed to the room above the inland margin: " + fit.Factor);
            Check(fit.IsSquashed, "the fit says it squashed");
            double top = fit.Fit(12500d), nearTop = fit.Fit(12000d), bottom = fit.Fit(500d);
            Check(top <= fit.HeightOffsetMetres + fit.HeightScaleMetres + 1e-6, "the summit is inside the range: " + top);
            Check(bottom >= fit.HeightOffsetMetres - 1e-6, "the valley floor is inside the range: " + bottom);
            Check(Math.Abs((top - nearTop) - 500d * fit.Factor) < 1e-6, "the top 500 m keep their shape, scaled by the factor: " + (top - nearTop));
            return 6;
        }

        private static int ReliefTallerThanTheDefaultRangeRaisesTheRange()
        {
            HeightFit small = HeightFit.Choose(0d, 300d, coastal: true);
            Check(small.HeightScaleMetres == 4096d && small.Factor == 1d && !small.IsSquashed, "small relief keeps the game's default 4096 m range unsquashed");
            HeightFit tall = HeightFit.Choose(200d, 6200d, coastal: false);
            Check(tall.HeightScaleMetres >= 6000d && tall.HeightScaleMetres <= 10000d && tall.Factor == 1d,
                "6000 m of relief raises the range without squashing: " + tall.HeightScaleMetres);
            Check(tall.Fit(6200d) <= tall.HeightOffsetMetres + tall.HeightScaleMetres, "the summit fits the raised range");
            return 3;
        }

        private static int CoastKeepsRealSeaLevelAtTheGameSeaLevel()
        {
            HeightFit fit = HeightFit.Choose(-30d, 15000d, coastal: true);
            Check(fit.Fit(0d) == 0d, "real 0 m stays at sea level even when squashed");
            Check(fit.Fit(-30d) >= fit.HeightOffsetMetres - 1e-6 && fit.Fit(15000d) <= fit.HeightOffsetMetres + fit.HeightScaleMetres + 1e-6,
                "the sea floor and the summit are inside the range");
            return 2;
        }

        private static int InlandLowestLandSitsAMarginAboveSeaLevel()
        {
            HeightFit fit = HeightFit.Choose(570d, 2600d, coastal: false);
            Check(Math.Abs(fit.Fit(570d) - HeightFit.InlandMarginMetres) < 1e-9, "the lowest land sits the inland margin above sea level: " + fit.Fit(570d));
            Check(HeightFit.InlandMarginMetres > 0d, "the inland margin is above sea level");
            Check(Math.Abs(fit.Fit(2600d) - fit.Fit(570d) - 2030d) < 1e-9, "relief is kept 1:1 when it fits");
            return 3;
        }

        /// <summary>
        /// The game's water only works with the terrain's height offset at 0, as on vanilla maps:
        /// in 1.6.4f1 with offset 531.7 m the lakes held no visible water while the water check read
        /// up to 476 m of depth. So raw sample 0 is game height 0: the plan's offset is minus the
        /// sea level, and the Mod adds the sea level back.
        /// </summary>
        private static int RawZeroIsGameHeightZeroSoTheGameOffsetStaysZero()
        {
            HeightFit inland = HeightFit.Choose(10d, 120d, coastal: false);
            Check(inland.HeightOffsetMetres == -GameHeightRange.DefaultSeaLevelMetres, "raw 0 lies the default sea level below sea level: " + inland.HeightOffsetMetres);
            Check(inland.HeightScaleMetres == GameHeightRange.DefaultScaleMetres, "a small place keeps the default 4096 m range");
            Check(inland.Fit(120d) <= inland.HeightOffsetMetres + inland.HeightScaleMetres, "the top fits");
            HeightFit coast = HeightFit.Choose(-30d, 300d, coastal: true, seaLevelMetres: 600d);
            Check(coast.HeightOffsetMetres == -600d && coast.Fit(0d) == 0d, "the map's own sea level is used: " + coast.HeightOffsetMetres);
            HeightFit tall = HeightFit.Choose(0d, 3800d, coastal: true);
            Check(tall.HeightScaleMetres >= GameHeightRange.DefaultSeaLevelMetres + 3800d && tall.Factor == 1d,
                "the range grows to hold the sea level plus the summit: " + tall.HeightScaleMetres);
            return 5;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
