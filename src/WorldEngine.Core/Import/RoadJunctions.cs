using System.Collections.Generic;

namespace WorldEngine.Core.Import
{
    /// <summary>Confirms that a live edge replaced both planned arms of a junction.</summary>
    public static class RoadJunctions
    {
        public static bool SpansEndpoint(float split, IEnumerable<float> armPositions)
        {
            bool before = false, after = false;
            foreach (float position in armPositions)
            {
                before |= position < split;
                after |= position > split;
                if (before && after) return true;
            }
            return false;
        }
    }
}
