namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// The numbers of the check of built roads, the last step of an Import that built roads (ticket
    /// #94): every built road piece previewed unchanged under the rules of a city. The panel input
    /// holds none when the check did not run.
    /// </summary>
    public sealed class RoadCheckResult
    {
        public RoadCheckResult(int checkedPieces, int totalPieces, int refusedRoads)
        {
            Checked = checkedPieces; Total = totalPieces; RefusedRoads = refusedRoads;
        }

        /// <summary>Road pieces previewed.</summary>
        public int Checked { get; }

        /// <summary>Road pieces built when the check started.</summary>
        public int Total { get; }

        /// <summary>Road pieces the game would refuse now; the paths and tracks meeting them and the junctions are not counted.</summary>
        public int RefusedRoads { get; }

        /// <summary>The check ended before every road piece was previewed.</summary>
        public bool StoppedEarly => Checked < Total;
    }
}
