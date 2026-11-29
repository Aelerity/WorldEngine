using System;
using System.Collections.Generic;
using System.Globalization;

namespace WorldEngine.Core.Ground
{
    /// <summary>
    /// Compares the splatmap the plan asked for with the one read back from the game, texel by
    /// texel and slot by slot, both in the game's packed layout (two bytes per texel, R = slot 1 |
    /// slot 2 &lt;&lt; 4, G = slot 3 | slot 4 &lt;&lt; 4, same row order).
    /// </summary>
    public static class GroundPaintCheck
    {
        /// <summary>What the game holds of one slot.</summary>
        public sealed class SlotResult
        {
            public int Slot { get; internal set; }

            /// <summary>Texels the plan paints with this slot.</summary>
            public long Planned { get; internal set; }

            /// <summary>Planned texels holding any of this slot.</summary>
            public long Held { get; internal set; }

            /// <summary>Texels (planned or not) whose weight is exactly the planned one, painted or not, among the planned ones.</summary>
            public long Exact { get; internal set; }

            /// <summary>Planned texels holding none of this slot.</summary>
            public long Missing { get; internal set; }

            /// <summary>Texels holding this slot where the plan has none.</summary>
            public long Unplanned { get; internal set; }

            public override string ToString() =>
                "slot " + Slot + ": planned " + Planned + ", held " + Held + ", exact " + Exact + ", missing " + Missing + ", unplanned " + Unplanned;
        }

        /// <summary>Per slot (1 to 4, in that order) what the read-back holds against the plan.</summary>
        public static IReadOnlyList<SlotResult> Compare(byte[] planned, byte[] readBack, int texels)
        {
            if (planned == null) throw new ArgumentNullException(nameof(planned));
            if (readBack == null) throw new ArgumentNullException(nameof(readBack));
            long count = (long)texels * texels;
            if (planned.Length < count * 2 || readBack.Length < count * 2) throw new ArgumentException("Two bytes per texel in both.");
            var results = new SlotResult[4];
            for (int s = 0; s < 4; s++) results[s] = new SlotResult { Slot = s + 1 };
            for (long t = 0; t < count; t++)
            {
                long i = t * 2;
                int pr = planned[i], pg = planned[i + 1], rr = readBack[i], rg = readBack[i + 1];
                if ((pr | pg | rr | rg) == 0) continue;
                for (int s = 0; s < 4; s++)
                {
                    int want = Nibble(pr, pg, s), have = Nibble(rr, rg, s);
                    SlotResult r = results[s];
                    if (want > 0)
                    {
                        r.Planned++;
                        if (have > 0) r.Held++; else r.Missing++;
                        if (have == want) r.Exact++;
                    }
                    else if (have > 0) r.Unplanned++;
                }
            }
            return results;
        }

        /// <summary>True when paint the plan did not ask for is negligible: at most 0.1% of the slot's planned texels (and 16 texels).</summary>
        public static bool NearZero(SlotResult result) => result.Unplanned <= Math.Max(16, result.Planned / 1000);

        /// <summary>One report line per slot that was planned or holds paint.</summary>
        public static List<string> Lines(IReadOnlyList<SlotResult> results, double texelKm2, Func<int, string> look)
        {
            var lines = new List<string>();
            foreach (SlotResult r in results)
            {
                if (r.Planned == 0 && r.Unplanned == 0) continue;
                lines.Add("Read-back slot " + r.Slot + " (" + look(r.Slot) + ", " + GroundPaintTable.DefaultLook(r.Slot) + " on the default map): planned "
                    + Km2(r.Planned * texelKm2) + " (" + r.Planned.ToString("N0", CultureInfo.InvariantCulture) + " texels); the game holds it on "
                    + Percent(r.Held, r.Planned) + " of them, exactly as planned on " + Percent(r.Exact, r.Planned) + "; unplanned paint on "
                    + r.Unplanned.ToString("N0", CultureInfo.InvariantCulture) + " texels"
                    + (NearZero(r) ? " (near zero)" : " (NOT near zero)")
                    + (r.Planned > 0 && r.Held >= r.Planned * 99 / 100 && NearZero(r) ? ": written as planned" : ": NOT as planned"));
            }
            if (lines.Count == 0) lines.Add("Read-back: nothing planned and nothing found in the splatmap");
            return lines;
        }

        private static int Nibble(int red, int green, int slot) =>
            slot == 0 ? red & 15 : slot == 1 ? red >> 4 : slot == 2 ? green & 15 : green >> 4;

        private static string Km2(double km2) => km2.ToString("0.00", CultureInfo.InvariantCulture) + " km²";

        private static string Percent(long part, long whole) =>
            whole == 0 ? "-" : (part * 100d / whole).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }
}
