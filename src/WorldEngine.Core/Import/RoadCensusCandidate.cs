using System.Collections.Generic;

namespace WorldEngine.Core.Import
{
    public readonly struct RoadCensusRequest
    {
        public RoadCensusRequest(RoadSubmission piece, bool clearance, RoadPoint? mark)
        {
            Piece = piece;
            Clearance = clearance;
            Mark = mark;
        }

        public RoadSubmission Piece { get; }
        public bool Clearance { get; }
        public RoadPoint? Mark { get; }
    }

    /// <summary>A preview of one road shape, including all its parts when it has an interior join.</summary>
    public sealed class RoadCensusCandidate
    {
        public const int Limit = 16;

        internal RoadCensusCandidate(RoadSubmission original, RoadSubmission[] parts, string kind, string change,
            double handleMoveMetres, double changeMetres, RoadSubmission? neighbourReplacement = null)
        {
            Original = original;
            Parts = parts;
            Kind = kind;
            Change = change;
            HandleMoveMetres = handleMoveMetres;
            ChangeMetres = changeMetres;
            NeighbourReplacement = neighbourReplacement;
        }

        public RoadSubmission Original { get; }
        public IReadOnlyList<RoadSubmission> Parts { get; }
        public string Kind { get; }
        public string Change { get; }
        public double HandleMoveMetres { get; }
        public double ChangeMetres { get; }
        public RoadSubmission? NeighbourReplacement { get; }

        public IEnumerable<RoadAlternative> AcceptedRecovery(RoadSubmission? neighbour)
        {
            if (Kind != "original")
                foreach (RoadSubmission part in Parts) yield return new RoadAlternative(Original, part, Change);
            if (neighbour != null && NeighbourReplacement != null)
                yield return new RoadAlternative(neighbour, NeighbourReplacement,
                    "eased its tangent at the shared junction with " + Original.SourceId);
        }
    }
}
