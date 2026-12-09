using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The parking lot trial: once everything else is on the map, mapped lots are built by
    /// <see cref="ParkingLotWriter"/>, read back some frames later, and the camera is pointed at one.
    /// experiments.txt "parking=build" builds one lot and reports it in full; "parking=all" builds every
    /// lot that is laid out on a mapped aisle and reports the totals. What was made and what the game
    /// did with it go to the log and the report.
    /// </summary>
    public sealed partial class ImportSystem
    {
        /// <summary>Frames the game gets to make the stalls' lanes before the read-back.</summary>
        private const int ParkingSettleFrames = 120;

        /// <summary>The same when every lot is built.</summary>
        private const int ParkingSettleFramesAll = 400;

        /// <summary>Frames between the pavement's definition and the stalls.</summary>
        private const int ParkingAreaFrames = 10;

        private List<(ParkingArea Area, ParkingLotWriter Writer)>? _parkingLots;
        private readonly List<string> _parkingNotes = new List<string>();
        private string _parkingLeftOut = string.Empty;
        private bool _parkingAll;
        private int _parkingFrames;

        /// <summary>True once the trial is over (or was never asked for).</summary>
        private bool ParkingTrial()
        {
            ParkingAreas? areas = ParkingAreas.Latest;
            if ((!ParkingAreas.BuildOne && !ParkingAreas.BuildAll) || areas == null) return true;
            try
            {
                if (_parkingFrames == 0)
                {
                    _parkingAll = ParkingAreas.BuildAll;
                    ParkingArea? first = ParkingLotWriter.Choose(areas);
                    if (first == null) return ParkingOver("Parking lot trial: no lot was laid out, nothing to build");
                    if (_runner.Busy) return false;
                    _runner.ThrowIfFailed();
                    var chosen = new List<ParkingArea> { first };
                    if (_parkingAll)
                    {
                        // A stall only works beside a built road, so only lots with a mapped aisle are built; the rest are counted.
                        ParkingArea[] laid = areas.Areas.Where(a => a.Layout.Skipped.Length == 0).ToArray();
                        chosen.AddRange(laid.Where(a => a != first && a.Layout.Aisles.Any(x => x.Mapped)));
                        _parkingLeftOut = laid.Count(a => a != first && !a.Layout.Aisles.Any(x => x.Mapped)) + " laid-out lots without a mapped aisle left out, "
                            + (areas.Areas.Count - laid.Length) + " lots not laid out";
                    }
                    var lots = _parkingLots = chosen.Select(a => (a, new ParkingLotWriter(World))).ToList();
                    _parkingNotes.Clear();
                    _runner.Queue(() =>
                    {
                        var roads = ParkingLotWriter.Roads(World.EntityManager);
                        foreach ((ParkingArea Area, ParkingLotWriter Writer) lot in lots) _parkingNotes.Add(lot.Writer.Build(lot.Area, roads));
                    });
                    _parkingFrames = 1;
                    return false;
                }
                if (_runner.Busy) return false;
                _runner.ThrowIfFailed();
                List<(ParkingArea Area, ParkingLotWriter Writer)> built = _parkingLots!;
                if (++_parkingFrames == ParkingAreaFrames)
                {
                    // The game has made the pavements by now; the stalls need them as their owners.
                    if (!_parkingAll) Note(_parkingNotes[0]);
                    _parkingNotes.Clear();
                    _runner.Queue(() =>
                    {
                        foreach ((ParkingArea Area, ParkingLotWriter Writer) lot in built)
                            if (lot.Writer.Laid) _parkingNotes.Add(lot.Writer.PlaceStalls());
                    });
                    return false;
                }
                if (_parkingFrames < ParkingAreaFrames + (_parkingAll ? ParkingSettleFramesAll : ParkingSettleFrames)) return false;

                ParkingLotWriter one = built[0].Writer;
                try { CameraGoTo.LookAt(World, one.Centre.x, one.Centre.z); }
                catch (InvalidOperationException) { }
                string at = "; the lot is at x " + one.Centre.x.ToString("0", CultureInfo.InvariantCulture) + ", z " + one.Centre.z.ToString("0", CultureInfo.InvariantCulture);
                if (!_parkingAll)
                {
                    if (_parkingNotes.Count != 0) Note(_parkingNotes[0]);
                    return ParkingOver(one.Laid ? one.Check() + at : "Parking lot trial: the lot was not laid out");
                }

                int laidOut = 0, paved = 0, placed = 0, alive = 0, moved = 0, parking = 0, linked = 0, walking = 0, noLinks = 0, crossed = 0, crossedRoad = 0, loose = 0;
                var noWalk = new SortedDictionary<string, int>(StringComparer.Ordinal);
                foreach ((ParkingArea Area, ParkingLotWriter Writer) lot in built)
                {
                    if (!lot.Writer.Laid) continue;
                    laidOut++;
                    lot.Writer.Check();
                    if (lot.Writer.Paved) paved++;
                    placed += lot.Writer.Placed; alive += lot.Writer.Alive; moved += lot.Writer.Moved;
                    parking += lot.Writer.Parking; linked += lot.Writer.Linked; walking += lot.Writer.Walking;
                    if (lot.Writer.Placed != 0 && lot.Writer.Linked == 0) noLinks++;
                    crossed += lot.Writer.Crossed; crossedRoad += lot.Writer.CrossedRoad; loose += lot.Writer.Loose;
                    foreach (KeyValuePair<string, int> kind in lot.Writer.NoWalkBeside) noWalk[kind.Key] = (noWalk.TryGetValue(kind.Key, out int n) ? n : 0) + kind.Value;
                }
                return ParkingOver("Parking lot trial, all lots: " + built.Count + " lots with aisle roads (mapped, or drawn by the mod), " + laidOut + " laid out with the game's sizes, " + paved + " paved; "
                    + placed + " stall markings placed, " + alive + " exist, " + moved + " were moved by the game; " + parking + " parking lanes, " + linked + " linked to a driving lane, "
                    + walking + " to a walking lane" + (noWalk.Count == 0 ? string.Empty : " (without one, by the road beside: " + string.Join(", ", noWalk.Select(k => k.Value + " at '" + k.Key + "'")) + ")")
                    + "; " + crossed + " stalls left off because something runs through them (" + crossedRoad + " a road, " + (crossed - crossedRoad) + " a path or track); " + loose + " stalls with no built road within reach; " + noLinks + " lots where no stall is linked; " + _parkingLeftOut + "; the first lot (" + built[0].Area.SourceId + ")" + at.Substring(9));
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine parking lot trial failed: " + ex);
                return ParkingOver("Parking lot trial failed: " + ex.Message);
            }
        }

        private bool ParkingOver(string note)
        {
            Note(note);
            ParkingAreas.Latest = null;
            _parkingLots = null;
            _parkingNotes.Clear();
            _parkingFrames = 0;
            return true;
        }

        private void Note(string text)
        {
            if (text.Length == 0) return;
            ImportLog.Write(text);
            _report = _report!.WithNote(Layer.Roads, text);
        }
    }
}
