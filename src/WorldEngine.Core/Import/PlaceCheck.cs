using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// What the automatic check of a chosen place (ticket #92) found before an Import: today the
    /// recommended Scale from its roads. Each fact is null when it is unknown, so later facts (a time
    /// estimate, #93) are added here as further properties. The length of its roads feeds the time
    /// estimate before an Import (ticket #93).
    /// </summary>
    public sealed class PlaceCheck
    {
        public PlaceCheck(string place, ScaleAdvice? scale, string failure, double? roadMetres = null)
        {
            Place = place ?? throw new ArgumentNullException(nameof(place));
            Scale = scale;
            Failure = failure ?? string.Empty;
            RoadMetres = roadMetres ?? scale?.RoadMetres ?? 0d;
        }

        /// <summary>The real-world length of the roads measured in the 1:1 area (<see cref="ScaleAdvice.RoadMetres"/>); 0 when unknown. The time estimate (#93) works from it.</summary>
        public double RoadMetres { get; }

        /// <summary>The <see cref="Key"/> of the place the check was made for.</summary>
        public string Place { get; }

        /// <summary>The recommended Scale; null when none could be made.</summary>
        public ScaleAdvice? Scale { get; }

        /// <summary>Why the check found nothing, in words; empty when it worked or was not possible (no map, coordinates still being typed).</summary>
        public string Failure { get; }

        /// <summary>What a check is for: the place, the Detail level and the map size. A check of another key is out of date.</summary>
        public static string Key(string latitude, string longitude, DetailLevel detailLevel, double mapSizeMetres) =>
            (latitude ?? string.Empty).Trim() + "|" + (longitude ?? string.Empty).Trim() + "|" + detailLevel + "|"
            + mapSizeMetres.ToString("0", CultureInfo.InvariantCulture);

        /// <summary>
        /// Checks the place of <paramref name="request"/> (its 1:1 area, whatever its scale): downloads
        /// its roads and recommends a Scale (<see cref="ScaleAdvice.SuggestAsync"/>). Only a cancel throws.
        /// </summary>
        public static async Task<PlaceCheck> RunAsync(string place, ImportRequest request, ISourceData source, CancellationToken token)
        {
            (ScaleAdvice? advice, string failure) = await ScaleAdvice.SuggestAsync(request, source, null, token).ConfigureAwait(false);
            return new PlaceCheck(place, advice, advice == null ? failure : string.Empty);
        }
    }
}
