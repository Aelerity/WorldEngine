using System;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// <see cref="ParkingLots"/>: a mapped parking area of any shape is laid out as aisles with stalls on
    /// both sides, every stall inside the outline and clear of every aisle and every other stall.
    /// </summary>
    internal static class ParkingLotsTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            var spec = new ParkingSpec();

            // A 60 m by 34 m rectangle: two modules of 16 m, so two aisles and four rows of stalls.
            RoadPoint[] rectangle = { P(0, 0), P(60, 0), P(60, 34), P(0, 34), P(0, 0) };
            ParkingLotLayout lot = ParkingLots.Layout(rectangle);
            Check(lot.Skipped.Length == 0 && lot.Aisles.Count(a => Math.Abs(a.A.Z - a.B.Z) < 1e-6) == 2, "a rectangle two modules wide gets two aisles along its long side");
            Check(lot.Aisles.Count == 3, "the two aisles are joined at one end");
            Check(lot.Stalls.Count >= 70 && lot.Stalls.Count <= 4 * 24, "four rows of stalls fill it (" + lot.Stalls.Count + ")");
            Sound(lot, spec, "rectangle");

            // An L shape: stalls stay out of the missing corner.
            RoadPoint[] ell = { P(0, 0), P(70, 0), P(70, 20), P(30, 20), P(30, 52), P(0, 52) };
            ParkingLotLayout bent = ParkingLots.Layout(ell);
            Check(bent.Skipped.Length == 0 && bent.Stalls.Count > 30, "an L-shaped lot is filled (" + bent.Stalls.Count + " stalls)");
            Check(bent.Stalls.All(s => !(s.Centre.X > 30 && s.Centre.Z > 20)), "no stall lies in the corner the lot does not have");
            Sound(bent, spec, "L shape");

            // A lot turned 30 degrees is laid out along its own long side, with the same number of stalls.
            double c = Math.Cos(Math.PI / 6), s = Math.Sin(Math.PI / 6);
            RoadPoint[] turned = rectangle.Select(p => P(p.X * c - p.Z * s + 500, p.X * s + p.Z * c - 200)).ToArray();
            ParkingLotLayout rotated = ParkingLots.Layout(turned);
            Check(rotated.Stalls.Count == lot.Stalls.Count, "a turned lot holds as many stalls as the same lot unturned (" + rotated.Stalls.Count + ")");
            Sound(rotated, spec, "turned rectangle");

            // A strip too narrow for a full module but wide enough for an aisle and one row.
            ParkingLotLayout strip = ParkingLots.Layout(new[] { P(0, 0), P(40, 0), P(40, 12.5), P(0, 12.5) });
            Check(strip.Skipped.Length == 0 && strip.Aisles.Count == 1 && strip.Stalls.Count >= 10, "a narrow strip gets one aisle with one row of stalls (" + strip.Stalls.Count + ")");
            Sound(strip, spec, "strip");

            // Too small for anything: reported, not silently dropped.
            ParkingLotLayout tiny = ParkingLots.Layout(new[] { P(0, 0), P(6, 0), P(6, 5), P(0, 5) });
            Check(tiny.Skipped.Length > 0 && tiny.Stalls.Count == 0, "a lot too small for an aisle says why it was left out");
            Check(ParkingLots.Layout(new[] { P(0, 0), P(5, 0) }).Skipped.Length > 0, "an outline that is not a shape says so");

            // A mapped aisle is used as it is, at its own angle.
            ParkingLotLayout mapped = ParkingLots.Layout(rectangle, new[] { new[] { P(5, 5), P(55, 29) } });
            Check(mapped.Aisles.Count == 1 && mapped.Aisles[0].Mapped && mapped.Stalls.Count > 10, "a mapped aisle carries the stalls (" + mapped.Stalls.Count + ")");
            Sound(mapped, spec, "mapped aisle");
            Check(ParkingLots.Layout(rectangle, new[] { new[] { P(200, 200), P(260, 200) } }).Aisles.All(a => !a.Mapped), "an aisle outside the lot is not this lot's aisle");

            // The download's reader: a closed surface lot with its aisle is laid out; a parking building and an open way are counted apart.
            string xml = "<osm>"
                + "<node id='1' lat='0' lon='0'/><node id='2' lat='0' lon='60'/><node id='3' lat='34' lon='60'/><node id='4' lat='34' lon='0'/>"
                + "<node id='5' lat='8' lon='4'/><node id='6' lat='8' lon='56'/>"
                + "<way id='10'><nd ref='1'/><nd ref='2'/><nd ref='3'/><nd ref='4'/><nd ref='1'/><tag k='amenity' v='parking'/></way>"
                + "<way id='11'><nd ref='5'/><nd ref='6'/><tag k='highway' v='service'/><tag k='service' v='parking_aisle'/></way>"
                + "<way id='12'><nd ref='1'/><nd ref='2'/><nd ref='3'/><nd ref='1'/><tag k='amenity' v='parking'/><tag k='parking' v='multi-storey'/></way>"
                + "<way id='13'><nd ref='1'/><nd ref='2'/><nd ref='3'/><tag k='amenity' v='parking'/></way>"
                + "</osm>";
            var raw = new ParkingAreas.RawParking();
            using (var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml)))
                ParkingAreas.Read(stream, (lat, lon) => P(lon, lat), raw, System.Threading.CancellationToken.None);
            ParkingAreas areas = ParkingAreas.Build(raw, System.Threading.CancellationToken.None);
            Check(areas.Areas.Count == 1 && areas.Areas[0].SourceId == "osm:way:10" && areas.NotSurface == 1 && areas.NotClosed == 1, "the reader keeps the surface lot and counts the parking building and the open way");
            Check(areas.Areas[0].Layout.Aisles.Count == 1 && areas.Areas[0].Layout.Aisles[0].Mapped && areas.Areas[0].Layout.Stalls.Count > 20, "the lot is laid out on its mapped aisle");
            Check(areas.ReportLine().Contains("1 mapped surface lots") && areas.ReportLine().Contains("1 parking buildings"), "the report line counts them: " + areas.ReportLine());

            Console.WriteLine("Parking lots tests: PASS (" + _checks + " checks)");
            return _checks;
        }

        /// <summary>Every stall lies inside the outline, off every aisle's drive width, and on no other stall.</summary>
        private static void Sound(ParkingLotLayout lot, ParkingSpec spec, string name)
        {
            RoadPoint[] ring = lot.Outline.ToArray();
            Check(lot.Stalls.All(st => Corners(st, spec).All(p => ParkingLots.Inside(ring, p))), name + ": every stall lies inside the outline");
            Check(lot.Stalls.All(st => lot.Aisles.All(a => Corners(st, spec).All(p => ToSegment(p, a.A, a.B) >= spec.AisleWidth / 2d - 0.02d))), name + ": no stall reaches into an aisle");
            bool apart = true;
            for (int i = 0; i < lot.Stalls.Count; i++)
                for (int j = i + 1; j < lot.Stalls.Count; j++)
                {
                    double d = Math.Sqrt(Math.Pow(lot.Stalls[i].Centre.X - lot.Stalls[j].Centre.X, 2) + Math.Pow(lot.Stalls[i].Centre.Z - lot.Stalls[j].Centre.Z, 2));
                    if (d < spec.StallWidth - 0.02d) apart = false;
                }
            Check(apart, name + ": no two stalls share ground");
        }

        private static RoadPoint[] Corners(ParkingStall st, ParkingSpec spec)
        {
            double nx = st.HeadingX, nz = st.HeadingZ, ux = nz, uz = -nx, hw = spec.StallWidth / 2d - 0.01d, hd = spec.StallDepth / 2d - 0.01d;
            return new[]
            {
                P(st.Centre.X + ux * hw + nx * hd, st.Centre.Z + uz * hw + nz * hd), P(st.Centre.X - ux * hw + nx * hd, st.Centre.Z - uz * hw + nz * hd),
                P(st.Centre.X + ux * hw - nx * hd, st.Centre.Z + uz * hw - nz * hd), P(st.Centre.X - ux * hw - nx * hd, st.Centre.Z - uz * hw - nz * hd)
            };
        }

        private static double ToSegment(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double t = Math.Max(0d, Math.Min(1d, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
            return Math.Sqrt(Math.Pow(p.X - a.X - dx * t, 2) + Math.Pow(p.Z - a.Z - dz * t, 2));
        }

        private static RoadPoint P(double x, double z) => new RoadPoint(x, z);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("FAIL  " + what);
            _checks++;
        }
    }
}
