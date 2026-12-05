using System;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The parking lot trial (experiments.txt "parking=build"): once everything else is on the map, one
    /// mapped lot is built by <see cref="ParkingLotWriter"/>, read back some frames later, and the camera
    /// is pointed at it. What was made and what the game did with it go to the log and the report.
    /// </summary>
    public sealed partial class ImportSystem
    {
        /// <summary>Frames the game gets to make the area and the stalls' lanes before the read-back.</summary>
        private const int ParkingSettleFrames = 120;

        /// <summary>Frames between the pavement's definition and the stalls.</summary>
        private const int ParkingAreaFrames = 10;

        private ParkingLotWriter? _parkingWriter;
        private string _parkingBuilt = string.Empty;
        private int _parkingFrames;

        /// <summary>True once the trial is over (or was never asked for).</summary>
        private bool ParkingTrial()
        {
            ParkingAreas? areas = ParkingAreas.Latest;
            if (!ParkingAreas.BuildOne || areas == null) return true;
            try
            {
                if (_parkingFrames == 0)
                {
                    ParkingArea? area = ParkingLotWriter.Choose(areas);
                    if (area == null) return ParkingOver("Parking lot trial: no lot was laid out, nothing to build");
                    if (_runner.Busy) return false;
                    _runner.ThrowIfFailed();
                    ParkingLotWriter writer = _parkingWriter = new ParkingLotWriter(World);
                    _parkingBuilt = string.Empty;
                    _runner.Queue(() => _parkingBuilt = writer.Build(area));
                    _parkingFrames = 1;
                    return false;
                }
                if (_runner.Busy) return false;
                _runner.ThrowIfFailed();
                ParkingLotWriter built = _parkingWriter!;
                if (++_parkingFrames == ParkingAreaFrames)
                {
                    // The game has made the pavement by now; the stalls need it as their owner.
                    Note(_parkingBuilt);
                    _parkingBuilt = string.Empty;
                    _runner.Queue(() => _parkingBuilt = built.PlaceStalls());
                    return false;
                }
                if (_parkingFrames < ParkingAreaFrames + ParkingSettleFrames) return false;
                Note(_parkingBuilt);
                string check = built.Check();
                try { CameraGoTo.LookAt(World, built.Centre.x, built.Centre.z); }
                catch (InvalidOperationException) { }
                return ParkingOver(check + "; the lot is at x " + built.Centre.x.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    + ", z " + built.Centre.z.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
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
            _parkingWriter = null;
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
