using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Marks the creation definitions this system emitted, so it destroys only its own.</summary>
    public struct WorldEngineRoadDefinition : IComponentData
    {
    }

    /// <summary>
    /// Hands the planned roads to the game in batches across frames. Each road
    /// is a creation definition with a course (the shape the vanilla net tool emits); the game's
    /// tool pipeline previews it, validates it and, when this tool applies, builds it. A road the
    /// game marks with an error is left out of its batch. Roads get up to four unchanged retries,
    /// then alternative courses, then shorter retry parts. Roads that meet share an exact position within a
    /// batch (the game joins them in one node) and the node entity across batches.
    /// </summary>
    /// <remarks>
    /// <para>Which road an error belongs to. Each definition in a batch carries its own range of
    /// seeds (Core SubmissionSeeds, ticket #83), and the game gives every temporary edge it generates
    /// from a definition that seed (GenerateEdgesSystem: PseudoRandomSeed((ushort)m_RandomSeed) where
    /// the edge has no original), after splitting the course into parts seeded m_RandomSeed + k
    /// (CourseSplitSystem.AddCourse; both verified in 1.6.4f1). An error on such an edge names its
    /// road directly when the edge lies on the road's planned curve. An error
    /// on a temporary node, or on an existing edge the preview duplicated (it keeps that edge's
    /// seed), belongs to this batch's edges meeting it at a temporary node; one further away (a built
    /// road beyond the road a path split, a side net, a node pulled in within local-connect reach)
    /// to the batch's roads nearest it through the preview's edges, else by position (Core
    /// PreviewErrors, ticket #84). Only one that still cannot be placed makes the batch split.</para>
    /// <para>Once per road: a batch is applied only when its preview has no error; a road in error
    /// is removed and the rest previewed again; a batch with an unexplained error is split in half
    /// and each half previewed on its own. A road may therefore be previewed several times, but it
    /// is built at most once.</para>
    /// <para>Once the first pass is done and the water has settled, try set-aside pieces unchanged
    /// with every placement check restored. Try the remaining pieces with Core's alternatives,
    /// then their planned retry parts (<see cref="RoadSubmission.RetryParts"/>), or whole when
    /// there are no parts. Errors with ambiguous blame split a batch down to the piece refused.</para>
    /// <para>Force only after a strict preview of the actual retry part. If its refusals can be relaxed,
    /// preview the same part again and report the errors that had to be switched off if applied
    /// (<see cref="Forced"/>). Core holds back parts shorter than the game can build. When
    /// <see cref="RoadsPlan.ForceInWater"/> is enabled, otherwise forceable parts in water wait
    /// for their own pass and get a fresh strict preview first.</para>
    /// <para>Bridges after the ground. The plan's raised pieces (<see cref="RoadSubmission.Level"/>
    /// above 0: bridges and their ramps) are handed over in a phase of their own once every
    /// ground-level road has been built or refused (both passes), so their shared ground nodes
    /// can be named explicitly. A batch never mixes the two phases. A raised piece's course carries the
    /// planned elevations: its end heights are the terrain plus the elevation above it, its curve
    /// rises in a straight grade, and CoursePos/NetCourse.m_Elevation hold the elevations, as the
    /// vanilla net tool sets them (NetToolSystem.GetCoursePos, verified in 1.6.4f1).</para>
    /// <para>Tunnels after the bridges (ticket #56). The plan's lowered pieces (Level below 0:
    /// tunnels and their portal ramps, negative elevations) are a third phase of their own, after
    /// every bridge piece has been built or refused, one tunnel per batch, with the same two passes.
    /// Their courses carry the negative elevations the same way: the end heights are the terrain
    /// minus the depth, and the game builds an edge 12 m or more under the terrain as a tunnel
    /// (NetCompositionHelpers.GetElevationFlags; see Core's Tunnels).</para>
    /// </remarks>
    /// <remarks>
    /// <para>Speed (ticket #82). Ground pieces and second-pass parts go in batches whose pieces never
    /// meet (Core SubmissionBatches; 128 a batch with the road-cull patch, else 64), so every flag of
    /// a preview shows at once. A clean preview is applied the frame after its emit. The next batch
    /// goes out once the apply or clear has settled. The Layer ends with a summary line: batches, previews, re-submissions,
    /// frames, seconds and pieces per second.</para>
    /// The definition shape follows CS2-NetworkTools' NetCourseEmitter (MIT, see THIRD_PARTY_NOTICES.md).
    /// </remarks>
    public sealed partial class RoadSubmissionSystem : ToolBaseSystem
    {
        // Pieces a batch (Core SubmissionBatches.Size): 128 with the road-cull patch, else 64.
        private int _batchSize = 64;
        private const int PreviewTimeoutFrames = 120;
        // Frames after the emit before the preview's errors are read, beyond the one the game needs (see WaitPreview).
        private const int ExtraPreviewFrames = 0;
        // Frames an apply or clear may leave live temporary edges before the roads go on anyway.
        private const int OutputTimeoutFrames = 300;
        private const float NodeMatchMetres = 0.05f;
        private const float EdgeMatchMetres = 0.5f;
        // The game may move a raised node's height a little (CourseSplitSystem's height limits); a road beneath is metres lower.
        private const float RaisedNodeMatchMetres = 3f;

        /// <summary>
        /// Without the road-cull patch, roads stop once the game's lane-section cull list is this
        /// full: the game sizes it for 6 sections per road, a road can add up to 30, and past its
        /// capacity the game writes over memory (docs/adr/0002-road-cull-patch.md).
        /// </summary>
        public const double CullListGuardShare = 0.8;

        /// <summary>
        /// The second pass waits this long after the roads began: the water Layer runs the water
        /// fast for 12 s (WaterSourceWriter), and roads refused "in water" meanwhile are tried again
        /// after it.
        /// </summary>
        public const float RetryDelaySeconds = 15f;

        // Applies and clears wait in _guard (Core ToolOutputGuard), whatever the stage.
        private enum Stage { Idle, Emit, WaitPreview }

        private ToolOutputBarrier _barrier = null!;
        private EntityQuery _definitions;
        private EntityQuery _tempEdges;
        private EntityQuery _tempNodes;
        private EntityQuery _tempErrors;
        private EntityQuery _icons;
        private EntityQuery _nodes;
        private EntityQuery _edges;
        private bool _cullPatchActive;
        private int _batchNumber;
        private ToolBaseSystem? _previousTool;
        private PlacementErrorSwitch _errors = null!;
        // InvalidShape, off in the second passes only, when the plan forces invalid shapes.
        private PlacementErrorSwitch _shapeErrors = null!;
        private bool _forceShape;
        private PlacementErrorSwitch _clearanceErrors = null!;
        private bool _forceClearance;
        // InWater, off in the water pass only (ticket #98): parts a second pass refused for water alone, handed over once more.
        private PlacementErrorSwitch _waterErrors = null!;
        private bool _forceWater;
        private bool _waterPass;
        private readonly List<RoadSubmission> _wet = new List<RoadSubmission>();
        // First-pass reasons for the census and diagnostics.
        private readonly Dictionary<RoadSubmission, string> _setAsideReasons = new Dictionary<RoadSubmission, string>();
        private readonly HashSet<RoadSubmission> _neighbourRefusals = new();
        private readonly HashSet<string> _sharedRoadEnds = new(StringComparer.Ordinal);
        private HashSet<RoadSubmission>? _directedContinuations;
        private IReadOnlyDictionary<string, string>? _sourceHighways;
        private readonly List<RoadForcing> _forced = new List<RoadForcing>();
        private RoadsPlan? _roadPlan;
        private UnchangedRoadRetries? _unchanged;
        private bool _unchangedDone;
        private float _unchangedPhaseBegan;
        private float _unchangedBegan;
        // Refusals from the strict preview of the exact batch now being previewed with selected checks off.
        private readonly Dictionary<RoadSubmission, string> _forcePreview = new Dictionary<RoadSubmission, string>();
        private bool _retrySharesError;
        private readonly HashSet<RoadSubmission> _ownErrors = new HashSet<RoadSubmission>();
        private bool _independentBatches;
        private RoadAlternativeRounds? _alternatives;
        private readonly List<RoadAlternative> _acceptedAlternatives = new List<RoadAlternative>();
        private readonly List<string> _alternativeRoundNotes = new List<string>();
        private float _alternativeBegan;
        // The pass being handed over, for the log: its name, where its refusals start, and its counts.
        private string? _passName;
        private int _passFirstFrame, _passFirstPreview;
        private float _passBegan;
        // Time inside this system's own update, to tell the mod's code from the game's frames in the log.
        private readonly System.Diagnostics.Stopwatch _own = new System.Diagnostics.Stopwatch();
        private double _passOwnFrom;
        private int _passRefusalsFrom, _passBuilt, _passForced;
        // Reasons of errors no road of the batch explained, from the last ErrorsInBatch.
        private readonly SortedSet<string> _unexplainedReasons = new SortedSet<string>(StringComparer.Ordinal);

        private Stage _stage = Stage.Idle;
        private IReadOnlyList<RoadSubmission> _plan = Array.Empty<RoadSubmission>();
        // What is being handed over: the plan, then (second pass) the retry parts of the roads set aside.
        private IReadOnlyList<RoadSubmission> _queue = Array.Empty<RoadSubmission>();
        private int _cursor;
        private bool _retrying;
        // The phases still to come after the one being handed over: the bridge pieces, then the
        // tunnel pieces, each handed over once the phase before it is done.
        private readonly List<(string Name, IReadOnlyList<RoadSubmission> Pieces)> _phases = new List<(string, IReadOnlyList<RoadSubmission>)>();
        // The phase being handed over: null for the ground roads, else "bridges" or "tunnels".
        private string? _phase;
        private bool _raisedPhase => _phase != null;
        // Each raised or lowered piece's bridge or tunnel: such pieces joined end to end (retry parts
        // included). One batch holds one bridge or tunnel only, so one's refusal cannot set aside or refuse another's pieces.
        private readonly Dictionary<RoadSubmission, int> _bridgeOf = new Dictionary<RoadSubmission, int>();
        // Planned height of each raised or lowered endpoint, so a node found by position is the one at that height.
        private readonly Dictionary<string, float> _endpointHeights = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> _previewEndpointHeights = new(StringComparer.Ordinal);
        private float _beganAt;
        // Planned roads set aside in the first pass, for the second.
        private readonly List<RoadSubmission> _setAside = new List<RoadSubmission>();
        private readonly HashSet<RoadSubmission> _setAsideSet = new HashSet<RoadSubmission>();
        private int _frames;
        // One apply or clear at a time; nothing emitted or destroyed until it has settled (ticket #83).
        private readonly ToolOutputGuard _guard = new ToolOutputGuard();
        // Where the queue's batches begin (Core SubmissionBatches: pieces of a batch never meet); empty in the bridge and tunnel phases.
        private readonly HashSet<int> _breaks = new HashSet<int>();
        // Seeds handed to the definitions (Core SubmissionSeeds, ticket #83): each piece owns SubmissionSeeds.Stride
        // seeds, as the game's course split gives a piece's k-th part its seed + k; not reused for several previews.
        private readonly SubmissionSeeds _seeds = new SubmissionSeeds();
        // Paths whose road join must wait for the next batch (SplitRoads); they lead the next batch, which is filled up from the queue.
        private readonly List<RoadSubmission> _deferred = new List<RoadSubmission>();
        // Paths: endpoints (not joins on a road) looked up by position and not found; nothing but a path batch builds them later, and that batch records them.
        private readonly HashSet<string> _notFound = new HashSet<string>(StringComparer.Ordinal);
        // For the summary line at the end of the Layer.
        private readonly HashSet<RoadSubmission> _previewed = new HashSet<RoadSubmission>();
        private int _previews, _resubmissions, _piecesPreviewed, _layerFrames;
        private float _layerBegan;
        private int _plannedPieces;
        private readonly List<RoadSubmission> _batch = new List<RoadSubmission>();
        // Halves of batches split for an error that could not be placed, previewed first, front first.
        private readonly List<List<RoadSubmission>> _halves = new List<List<RoadSubmission>>();
        // The previewed batch in emit order: piece i carries _seeds.SeedOf(i).
        private readonly List<RoadSubmission> _seeded = new List<RoadSubmission>();
        // How the Layer's errors were pinned on pieces, for the summary line (ticket #83).
        private readonly BlameTally _tally = new BlameTally();
        // Issue #78: where parts forced with the shape check off left a fold, across every Layer of the Import
        // (kept from one Begin to the next; forgotten when a map loads or a Layer begins on a map without roads).
        private readonly ForcedShapeMarks _forcedShapes = new ForcedShapeMarks();
        private readonly Dictionary<string, Entity> _prefabs = new Dictionary<string, Entity>(StringComparer.Ordinal);
        private readonly Dictionary<string, Entity> _endpointNodes = new Dictionary<string, Entity>(StringComparer.Ordinal);
        private readonly HashSet<Entity> _claimedRoadNodes = new HashSet<Entity>();
        private readonly List<RoadRefusal> _refusals = new List<RoadRefusal>();
        private int _handed;
        private bool _stopRequested;
        // The Paths Layer (ticket #54): path ends on a road piece between its ends, by endpoint id
        // (null for roads), and what the batches did with them, for the log.
        private Dictionary<string, PathAttachment>? _attachments;
        private int _joinsSplit, _joinsDeferred, _joinsWithoutRoad;
        private EntityQuery _roadEdges;

        public override string toolID => "WorldEngine.RoadSubmission";

        public bool IsBusy => _stage != Stage.Idle;

        // For the time left (Core SubmissionShare): the phases handed over in full, the pieces the
        // current phase's first pass left over (-1 during it), and the highest share reported.
        private readonly List<SubmissionShare.Phase> _sharePhases = new List<SubmissionShare.Phase>();
        private int _shareLeftovers = -1;
        private double _shareHigh;

        /// <summary>The share of this Layer's work done, 0 to 1, never falling (Core SubmissionShare).</summary>
        public double Share
        {
            get
            {
                if (!IsBusy) return _shareHigh;
                SubmissionShare.Phase current;
                if (_shareLeftovers < 0) current = SubmissionShare.Phase.InFirstPass(_plan.Count, Math.Min(_cursor, _plan.Count), _setAside.Count);
                else
                {
                    double within = _unchanged != null ? (_shareLeftovers > 0 ? Math.Min(1d, (double)_unchanged.Tried / _shareLeftovers) : 1d)
                        : _retrying && _queue.Count > 0 ? (double)_cursor / _queue.Count : 0.5;
                    current = SubmissionShare.Phase.AfterFirstPass(_plan.Count, _shareLeftovers, _passName ?? string.Empty, within);
                }
                var begun = _sharePhases.Concat(new[] { current }).ToList();
                double leftover = SubmissionShare.LeftoverShare(begun);
                double share = SubmissionShare.Of(begun.Concat(_phases.Select(p => SubmissionShare.Phase.Waiting(p.Pieces.Count, leftover))),
                    SubmissionShare.LeftoverCost(_what));
                return _shareHigh = Math.Max(_shareHigh, share);
            }
        }

        /// <summary>The roads the game refused so far, with its reasons.</summary>
        public IReadOnlyList<RoadRefusal> Refusals => _refusals;

        /// <summary>The parts built after the game refused the same placement with the checks on.</summary>
        public IReadOnlyList<RoadForcing> Forced => _forced;

        public IReadOnlyList<RoadAlternative> AcceptedAlternatives => _acceptedAlternatives;
        public IReadOnlyList<string> AlternativeRoundNotes => _alternativeRoundNotes;

        private string Title => _what == "paths" ? "Paths" : _what == "rail" ? "Tracks" : "Roads";

        public string Progress => (_phase == "bridges" ? "Bridges: " : _phase == "tunnels" ? "Tunnels: " : string.Empty) + (_alternatives != null
            ? Title + ": alternatives round " + _alternatives.Number + ", " + _cursor + " of " + _queue.Count + " handed to the game"
            : CensusPreview ? Title + (GroundRecoveryActive ? ": checking ground junctions, " : ": census, ") + _cursor + " of " + _queue.Count + " courses previewed"
            : _retrying
            ? Title + ": trying " + _setAside.Count + " refused roads again in shorter parts, " + _cursor + " of " + _queue.Count + " handed to the game"
              + (_forced.Count > 0 ? ", " + _forced.Count + " forced" : string.Empty) + (_refusals.Count > 0 ? ", " + _refusals.Count + " refused" : string.Empty)
            : Title + ": " + _cursor + " of " + _plan.Count + " handed to the game" + (_setAside.Count > 0 ? ", " + _setAside.Count + " refused for now (tried again at the end)" : string.Empty)
              + (_refusals.Count > 0 ? ", " + _refusals.Count + " refused" : string.Empty))
            + string.Concat(_phases.Select(p => "; " + p.Pieces.Count + " " + (p.Name == "bridges" ? "bridge" : "tunnel") + " pieces follow"));

        protected override void OnCreate()
        {
            base.OnCreate();
            _barrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();
            _definitions = GetEntityQuery(ComponentType.ReadOnly<WorldEngineRoadDefinition>());
            _tempEdges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            _tempNodes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            // A preview cleared in the frame the next one is emitted leaves Deleted entities until the frame ends; their errors are not this batch's.
            _tempErrors = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Error>(), ComponentType.ReadOnly<Temp>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            _icons = GetEntityQuery(ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>());
            _nodes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Node>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            _edges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            _roadEdges = GetEntityQuery(new EntityQueryDesc
            {
                // Roads and ground tracks: a path meeting either at grade joins it (Game.Net components, verified in 1.6.4f1).
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>() },
                Any = new[] { ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<TrainTrack>(), ComponentType.ReadOnly<TramTrack>(), ComponentType.ReadOnly<SubwayTrack>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            EntityQuery errorPrefabs = GetEntityQuery(PlacementErrorSwitch.Query);
            _errors = new PlacementErrorSwitch(EntityManager, errorPrefabs, PlacementErrorSwitch.RoadErrors);
            _shapeErrors = new PlacementErrorSwitch(EntityManager, errorPrefabs, PlacementErrorSwitch.ShapeErrors);
            _clearanceErrors = new PlacementErrorSwitch(EntityManager, errorPrefabs, PlacementErrorSwitch.ClearanceErrors);
            _waterErrors = new PlacementErrorSwitch(EntityManager, errorPrefabs, PlacementErrorSwitch.WaterErrors);
        }

        /// <summary>A crash or unload in the middle of the roads never leaves the placement errors off or this tool active.</summary>
        protected override void OnDestroy()
        {
            try { Abandon("the game shut World Engine down"); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not restore the placement errors and the active tool: " + ex); }
            base.OnDestroy();
        }

        /// <summary>
        /// A map is about to load (GameSystemBase.OnGamePreload, verified in 1.6.4f1): roads still
        /// being handed over belong to the map being left, so stop at once and put everything back.
        /// </summary>
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Abandon("the map was unloaded");
            _forcedShapes.Forget();
        }

        /// <summary>
        /// Stops at once, whatever the stage: this system's creation definitions are destroyed,
        /// every road not yet built is refused with <paramref name="reason"/>, and the placement
        /// errors and the previously active tool are restored. Does nothing when idle.
        /// </summary>
        public void Abandon(string reason)
        {
            if (_stage == Stage.Idle) { _waterErrors?.Restore(); _clearanceErrors?.Restore(); _shapeErrors?.Restore(); _errors?.Restore(); return; }
            try { DestroyDefinitions(); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not remove its road definitions: " + ex); }
            RefuseRest("the road was not built: " + reason);
            Finish();
        }

        /// <summary>
        /// Puts the placement errors switched off for the roads back as they were. The roads do this
        /// themselves when they finish, are cancelled, fail or are abandoned; the Import's Roads
        /// Layer calls it on its way out as well. Does nothing while roads are still being handed over.
        /// </summary>
        public void RestorePlacementErrors()
        {
            if (_stage != Stage.Idle) return;
            _waterErrors.Restore();
            _clearanceErrors.Restore();
            _shapeErrors.Restore();
            _errors.Restore();
        }

        /// <summary>
        /// Starts handing the plan's roads to the game. Must be called on the main thread.
        /// <paramref name="cullPatchActive"/>: the game's road-cull list is sized by
        /// <see cref="RoadCullPatch"/>; when false, roads stop once the list is
        /// <see cref="CullListGuardShare"/> full and the rest are refused with the reason.
        /// </summary>
        /// <param name="what">"roads", "rail" or "paths", for the log and the progress line.</param>
        /// <param name="attachments">For the Paths Layer: path ends that join a built road or track between its
        /// ends; the edge is split there (CoursePos.m_Entity = the edge, m_SplitPosition = the
        /// curve parameter, as NetToolSystem.GetCoursePos sets it; verified in 1.6.4f1). With it every
        /// endpoint not yet known is looked up by position before its batch, so paths join the roads' and tracks' nodes.</param>
        /// <param name="diagnosticTables">Write the built-roads and placement-flags tables (the Developer switch, off by default).
        /// Only the files depend on it: what the Import report and the road-warnings read-back use is collected either way.</param>
        public void Begin(RoadsPlan plan, bool cullPatchActive, string what = "roads", IReadOnlyList<PathAttachment>? attachments = null, bool census = false,
            bool diagnosticTables = false)
        {
            _what = string.IsNullOrWhiteSpace(what) ? "roads" : what;
            _diagnosticTables = diagnosticTables;
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (_stage != Stage.Idle) throw new InvalidOperationException("Roads are already being handed to the game.");
            _attachments = attachments?.GroupBy(a => a.Endpoint, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            _joinsSplit = 0; _joinsDeferred = 0; _joinsWithoutRoad = 0;
            // Ground-level roads first, then the raised pieces, then the lowered ones (the plan lists them so).
            List<RoadSubmission> ground = plan.Submissions.Where(s => s.Level == 0).ToList();
            _bridgeOf.Clear();
            _phases.Clear();
            List<RoadSubmission> raised = ByBridge(plan.Submissions.Where(s => s.Level > 0).ToList());
            List<RoadSubmission> lowered = ByBridge(plan.Submissions.Where(s => s.Level < 0).ToList());
            if (raised.Count > 0) _phases.Add(("bridges", raised));
            if (lowered.Count > 0) _phases.Add(("tunnels", lowered));
            _phase = null;
            _cullPatchActive = cullPatchActive;
            _batchSize = SubmissionBatches.Size(cullPatchActive);
            // A size tried on this machine (Import.ImportExperiments); the road-cull guard below still applies.
            if (Import.ImportExperiments.BatchSize > 0) _batchSize = Import.ImportExperiments.BatchSize;
            _plan = ground;
            _queue = Batched(ground);
            if (ground.Count == 0 && _phases.Count > 0) { _phase = _phases[0].Name; _plan = _phases[0].Pieces; _queue = _plan; _phases.RemoveAt(0); }
            _retrying = false;
            _endpointHeights.Clear();
            _appliedArms.Clear();
            _appliedPasses.Clear();
            UnjoinedRoadEnds = null;
            _claimedRoadNodes.Clear();
            _beganAt = UnityEngine.Time.realtimeSinceStartup;
            _layerBegan = _beganAt;
            _batchNumber = 0;
            _cursor = 0; _handed = 0; _frames = 0; _stopRequested = false;
            _seeds.Reset(); _tally.Clear(); _unmappedLogged = 0; _preExistingLogged = 0; _guard.Clear(); _previews = 0; _resubmissions = 0; _piecesPreviewed = 0; _layerFrames = 0; _plannedPieces = plan.Submissions.Count;
            _previewed.Clear(); _deferred.Clear(); _notFound.Clear();
            _batch.Clear(); _halves.Clear(); _seeded.Clear(); _prefabs.Clear(); _endpointNodes.Clear(); _refusals.Clear();
            _setAside.Clear(); _setAsideSet.Clear();
            _setAsideReasons.Clear(); _forced.Clear(); _passName = null;
            _roadPlan = PreserveRoadTopology ? plan : null;
            _neighbourRefusals.Clear();
            _sharedRoadEnds.Clear();
            if (_roadPlan != null || _what == "rail") _sharedRoadEnds.UnionWith(RoadsRetry.SharedEndpoints(plan.Submissions));
            _directedContinuations = _roadPlan != null ? RoadsRetry.DirectedContinuations(plan) : null;
            _sourceHighways = _roadPlan?.SourceHighways();
            _overlapGuard = _roadPlan != null ? new RoadOverlapGuard(_roadPlan, _sourceHighways!, HalfWidth) : null;
            _forcedNeighbours.Clear();
            _retryErrorsBySite.Clear();
            _unchanged = null;
            _unchangedDone = false;
            _sharePhases.Clear(); _shareLeftovers = -1; _shareHigh = 0d;
            _recoveryCandidates = null;
            _forcePreview.Clear();
            _independentBatches = ground.Count > 0;
            _census = PreserveRoadTopology ? new Census(plan, census) : null;
            _groundRecovery = null;
            ResetShapeRepair();
            _alternatives = null;
            _acceptedAlternatives.Clear();
            _alternativeRoundNotes.Clear();
            _wet.Clear(); _waterPass = false;
            _forceShape = plan.ForceInvalidShape;
            _forceClearance = plan.ForceNotEnoughClearance;
            _forceWater = plan.ForceInWater;
            // An Import starts on a map without nets: nothing forced on it yet (issue #78).
            if (_edges.CalculateEntityCount() == 0) _forcedShapes.Forget();
            BeginFlags(plan.Submissions);
            if (_plan.Count == 0) return;
            RememberBuiltEdges(plan.Submissions);
            // Roads the game would refuse as overlapping, too steep or too tightly curved are forced
            // in as a last resort. Core reports a road forced only where its pre-check predicted
            // such a refusal (none today: it checks lengths, and leaves too-short roads out).
            // InvalidShape stays on here. Fallback previews relax it only when needed.
            _errors.SwitchOff();
            BeginPass((_phase ?? "ground") + " first pass");
            _previousTool = m_ToolSystem.activeTool;
            m_ToolSystem.activeTool = this;
            applyMode = ApplyMode.None;
            _stage = Stage.Emit;
        }

        /// <summary>
        /// Stops at the next point between batches: the batch in the game finishes, the roads not yet
        /// handed over are refused as cancelled, and <see cref="IsBusy"/> turns false.
        /// </summary>
        public void RequestStop() => _stopRequested = true;

        // What import-progress.log calls the pieces being handed over: roads, or tracks for the Rail Layer.
        private string _what = "roads";
        private bool PreserveRoadTopology => _what == "roads";

        public override PrefabBase GetPrefab() => null!;

        public override bool TrySetPrefab(PrefabBase prefab) => false;

        /// <summary>
        /// Makes this the game's active tool again while it has work. The game runs OnUpdate only for the
        /// active tool, so once Photo Mode or another editor tool takes over, the line in OnUpdate that
        /// takes it back never runs and the Import stalls for good; the Import calls this every frame.
        /// </summary>
        public void KeepActiveTool()
        {
            if (_stage != Stage.Idle && m_ToolSystem != null && m_ToolSystem.activeTool != this) m_ToolSystem.activeTool = this;
        }

        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            if (_stage == Stage.Idle) return inputDeps;
            if (m_ToolSystem.activeTool != this) m_ToolSystem.activeTool = this;
            _layerFrames++;
            _own.Start();
            try
            {
                // The frame protocol (ticket #83, Core ToolOutputGuard; Game.dll 1.6.4f1): this OnUpdate runs in
                // ToolUpdate as the tool ToolSystem updates (ToolSystem.applyMode is that tool's). After it,
                // in the same frame, ToolOutputSystem runs the ApplyTool phase (ApplyNetSystem, ApplyObjectsSystem)
                // or the ClearTool phase (ToolClearSystem) as applyMode says, and ToolOutputBarrier completes their
                // jobs and plays back their command buffers and ours (SafeCommandBufferSystem refuses new ones
                // until the next frame's AllowBarrier). So an apply or clear is over when its frame ends; nothing
                // is emitted or destroyed before the second frame after it, and never while temporary edges live.
                if (_guard.Pending)
                {
                    applyMode = ApplyMode.None;
                    if (!_guard.Settled(_tempEdges.CalculateEntityCount() > 0, OutputTimeoutFrames)) return inputDeps;
                    if (_guard.LastWaitLong)
                        Import.ImportLog.Write(_what + " guard: waited " + _guard.LastWait + " frames for the game's " + (_guard.Kind == ToolOutputGuard.Output.Apply ? "apply" : "clear")
                            + " to finish (" + ToolOutputGuard.SettleFrames + " needed" + (_guard.LastTimedOut ? "; timed out with temporary edges left" : string.Empty) + ")");
                    if ((_alternatives != null || CensusPreview || _unchanged != null || _retrying)
                        && _guard.Kind == ToolOutputGuard.Output.Clear && _guard.LastTimedOut)
                    {
                        RefuseRest("the game's road preview did not settle");
                        Finish();
                        return inputDeps;
                    }
                    if ((_shapeCandidate != null || _forcePreview.Count > 0) && _guard.Kind == ToolOutputGuard.Output.Apply && _guard.LastTimedOut)
                    {
                        ReportForcedNeighbourChanges();
                        RefuseRest("the game's apply did not settle after the fallback preview");
                        Finish();
                        return inputDeps;
                    }
                    if (_guard.Kind == ToolOutputGuard.Output.Apply) Applied();
                }
                switch (_stage)
                {
                    case Stage.Emit: Emit(); break;
                    case Stage.WaitPreview: WaitPreview(); break;
                }
            }
            catch (Exception ex)
            {
                if (CensusPreview && StopCensus(ex)) return inputDeps;
                // Never stop the Import: everything not yet built is refused with the error. The
                // failed batch's preview is cleared first (Discard asks the game's ClearTool phase,
                // ToolClearSystem deletes the Temp entities); once that has settled the next Emit
                // finds nothing left and finishes. An output already pending is waited for instead.
                Mod.Log.Error("WorldEngine road submission failed: " + ex);
                RefuseRest("the road could not be handed to the game: " + ex.Message);
                try
                {
                    if (_guard.Pending) _stage = Stage.Emit;
                    else Discard();
                }
                catch (Exception clear)
                {
                    Mod.Log.Error("WorldEngine could not clear the failed roads' preview: " + clear);
                    Finish();
                }
            }
            finally { _own.Stop(); }
            return inputDeps;
        }

        /// <summary>
        /// Destroys this system's definitions and asks the game's tool output for an apply or a clear
        /// in this frame (see OnUpdate); the guard then holds everything until it has settled.
        /// </summary>
        private void Ask(ToolOutputGuard.Output output)
        {
            DestroyDefinitions();
            applyMode = output == ToolOutputGuard.Output.Apply ? ApplyMode.Apply : ApplyMode.Clear;
            // ToolOutputSystem reads ToolSystem.applyMode, the applyMode of the tool updated this frame.
            if (m_ToolSystem.applyMode != applyMode)
                throw new InvalidOperationException("the game's tool output does not read the road tool this frame");
            _guard.Requested(output);
        }

        private void Emit()
        {
            applyMode = ApplyMode.None;
            bool skippedPreview = false;
            // Finish and settle the in-flight preview before dropping the queued work.
            if (_unchanged?.BudgetExpired(UnchangedElapsed) == true)
            {
                _batch.Clear();
                _halves.Clear();
                _deferred.Clear();
                _cursor = _queue.Count;
            }
            if (_batch.Count == 0 && _stopRequested)
            {
                RefuseRest("the Import was cancelled before this road was handed to the game");
                Finish(exportBuiltEdges: true);
                return;
            }
            if (_recoveryCandidates != null)
            {
                if (!_recoveryCandidates.IsCompleted) return;
                if (!StartGroundRecovery()) StartRetry();
            }
            if (GroundRecoveryActive && RecoveryExpired) StopGroundRecoveryForBudget();
            if (_batch.Count == 0 && _shapeOriginals.Count > 0) NextShapePreview();
            if (_batch.Count == 0)
            {
                if (_halves.Count > 0) { _batch.AddRange(_halves[0]); _halves.RemoveAt(0); }
                else
                {
                    // Paths whose join waited lead the batch; the pass goes on after them.
                    _batch.AddRange(_deferred);
                    _deferred.Clear();
                    if (_batch.Count == 0)
                    {
                        if (_cursor >= _queue.Count && GroundRecoveryActive)
                        {
                            EndGroundRecovery();
                            if (_setAside.Count > 0) StartRetry();
                        }
                        else if (_cursor >= _queue.Count && !_retrying && _setAside.Count > 0)
                        {
                            // Alternatives and the second pass start once the water has settled.
                            if (UnityEngine.Time.realtimeSinceStartup - _beganAt < RetryDelaySeconds) return;
                            if (!AdvanceCensus() && !AdvanceUnchanged() && _setAside.Count > 0
                                && !AdvanceAlternatives() && _setAside.Count > 0 && !StartGroundRecovery()) StartRetry();
                            if (_recoveryCandidates != null) return;
                        }
                        // Ticket #98: the parts the second pass refused for water alone, once more with InWater off.
                        if (_cursor >= _queue.Count && _retrying && !_waterPass && _wet.Count > 0) StartWaterPass();
                        if (_cursor >= _queue.Count && (_retrying || _setAside.Count == 0) && _wet.Count == 0 && _phases.Count > 0) StartPhase();
                    }
                    int took = 0;
                    while (_batch.Count < _batchSize && _cursor < _queue.Count && !(took > 0 && _breaks.Contains(_cursor))
                        && (!_raisedPhase || _independentBatches || _batch.Count == 0 || SameBridge(_batch[0], _queue[_cursor])))
                    {
                        RoadSubmission piece = _queue[_cursor++];
                        if (_unchanged?.PreviewAlone == true && !_unchanged.NeedsSoloPreview(piece)
                            || GroundRecoveryActive && SkipGroundRecovery(piece))
                        {
                            skippedPreview = true;
                            continue;
                        }
                        _batch.Add(piece);
                        took++;
                    }
                }
            }
            if (_batch.Count == 0)
            {
                if (!skippedPreview) Finish(exportBuiltEdges: true);
                return;
            }
            // No batch is larger than its seeds allow (SubmissionSeeds.MaxPieces); a tail leads the next batch.
            if (_batch.Count > SubmissionSeeds.MaxPieces)
            {
                _deferred.InsertRange(0, _batch.Skip(SubmissionSeeds.MaxPieces));
                _batch.RemoveRange(SubmissionSeeds.MaxPieces, _batch.Count - SubmissionSeeds.MaxPieces);
            }
            if (!CullListHasRoom()) return;

            if (GroundRecoveryActive)
            {
                if (SkipGroundRecovery(_batch[0])) { _batch.Clear(); return; }
                RoadSubmission original = _census!.ByPart[_batch[0]].Original;
                if (!_recoveryPieceBegan.ContainsKey(original)) _recoveryPieceBegan.Add(original, RecoveryNow);
            }
            CensusMissingPrefabs();
            // Roads whose type is not in this game are refused before they reach it.
            for (int i = _batch.Count - 1; i >= 0; i--)
                if (Prefab(_batch[i].PrefabId) == Entity.Null)
                {
                    Refuse(_batch[i], "the road type " + _batch[i].PrefabId + " is not in the game");
                    _batch.RemoveAt(i);
                }
            if (_batch.Count == 0)
            {
                if (_forcePreview.Count > 0) RestoreRetryChecks();
                return;
            }

            if (_forcePreview.Count != 0)
            {
                if (_forcePreview.Count == _batch.Count && _batch.All(_forcePreview.ContainsKey)) RelaxRetryChecks();
                else RestoreRetryChecks();
            }

            var batchEnds = _batch.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Distinct(StringComparer.Ordinal).ToArray();
            var lost = new List<string>();
            foreach (string id in batchEnds)
            {
                if (IsStale(id))
                {
                    _claimedRoadNodes.Remove(_endpointNodes[id]);
                    _endpointNodes.Remove(id);
                    lost.Add(id);
                }
                else if (PreserveRoadTopology && KnownNode(id) == Entity.Null && _appliedArms.ContainsKey(id))
                    lost.Add(id);
            }
            ResolveNodes(lost, _batch);
            // Paths: the nodes the roads (and earlier path batches) built, by position; a join on a road piece splits the road.
            var splits = new Dictionary<string, (Entity Edge, float T)>(StringComparer.Ordinal);
            if (_attachments != null)
            {
                List<string> unknown = _batch.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Distinct(StringComparer.Ordinal)
                    .Where(id => !_endpointNodes.ContainsKey(id) && (_attachments.ContainsKey(id) || !_notFound.Contains(id))).ToList();
                ResolveNodes(unknown, _batch);
                // A path end that is no road's node now never becomes one later: only a path batch builds it, and that batch records its node.
                foreach (string id in unknown) if (!_endpointNodes.ContainsKey(id) && !_attachments.ContainsKey(id)) _notFound.Add(id);
                splits = SplitRoads();
                if (_batch.Count == 0) return;
            }

            TerrainHeightData heights = World.GetOrCreateSystemManaged<TerrainSystem>().GetHeightData(true);
            if (!heights.isCreated) throw new InvalidOperationException("the terrain heights are not available");
            _roadSplitPositions.Clear();
            if (PreserveRoadTopology) splits = RoadJunctionSplits(ref heights);
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            // Seeds of their own for each road of the batch (the game keeps 16 bits): SubmissionSeeds.Stride
            // apart, as the game's course split gives a road's k-th part its seed + k (ticket #83).
            SubmissionSeeds seeds = CurrentSeeds;
            if (_forcePreview.Count == 0) seeds.Begin(_batch.Count);
            _seeded.Clear();
            _seeded.AddRange(_batch);
            _previews++;
            _piecesPreviewed += _batch.Count;
            bool again = false;
            foreach (RoadSubmission s in _batch) again |= !_previewed.Add(s);
            if (again) _resubmissions++;
            _previewEndpointHeights.Clear();
            _shapeCourses.Clear();
            if (_shapeCandidate != null)
            {
                _shapePreviewBegan = UnityEngine.Time.realtimeSinceStartup;
                _shapeAttempts[_shapeJob!.Original]++;
            }
            var heightsToRemember = PreserveRoadTopology ? _previewEndpointHeights : _endpointHeights;
            for (int i = 0; i < _batch.Count; i++)
            {
                RoadSubmission s = _batch[i];
                Bezier4x3 curve = new Bezier4x3(
                    Ground(ref heights, s.Start), Ground(ref heights, s.Control1), Ground(ref heights, s.Control2), Ground(ref heights, s.End));
                var elevation = float2.zero;
                if (s.Level != 0)
                {
                    // The planned elevations over (under, for a tunnel) the game's terrain at the ends, in a straight grade between.
                    elevation = new float2((float)s.StartElevationMetres, (float)s.EndElevationMetres);
                    curve.a.y += elevation.x;
                    curve.d.y += elevation.y;
                }
                Entity start = KnownNode(s.StartEndpoint), end = KnownNode(s.EndEndpoint);
                if (PreserveRoadTopology)
                {
                    PinEnd(s.StartEndpoint, start, ref curve.a, ref curve.b, ref elevation.x);
                    PinEnd(s.EndEndpoint, end, ref curve.d, ref curve.c, ref elevation.y);
                }
                if (PreserveRoadTopology || elevation.x != 0f) heightsToRemember[s.StartEndpoint] = curve.a.y;
                if (PreserveRoadTopology || elevation.y != 0f) heightsToRemember[s.EndEndpoint] = curve.d.y;
                int seed = seeds.SeedOf(i);
                _alternatives?.MarkTried(s);
                _unchanged?.MarkTried(s);
                float startSplit = 0f, endSplit = 0f;
                if (start == Entity.Null && splits.TryGetValue(s.StartEndpoint, out var a)) { start = a.Edge; startSplit = a.T; }
                if (end == Entity.Null && splits.TryGetValue(s.EndEndpoint, out var b)) { end = b.Edge; endSplit = b.T; }
                if (PreserveRoadTopology && (startSplit != 0f || endSplit != 0f))
                {
                    if (startSplit != 0f) SnapSplit(start, startSplit, s.StartEndpoint, ref curve.a, ref curve.b, ref elevation.x);
                    if (endSplit != 0f) SnapSplit(end, endSplit, s.EndEndpoint, ref curve.d, ref curve.c, ref elevation.y);
                }
                if (s.Level != 0)
                {
                    curve.b.y = math.lerp(curve.a.y, curve.d.y, 1f / 3f);
                    curve.c.y = math.lerp(curve.a.y, curve.d.y, 2f / 3f);
                }
                if (CollectShapeEdges)
                    _shapeCourses.Add((curve, start, end, startSplit != 0f, endSplit != 0f));
                Emit(buffer, Prefab(s.PrefabId), curve, elevation, start, end, seed, s.TramTracks, startSplit, endSplit);
            }
            EmitCensusNeighbour(buffer);
            _stage = Stage.WaitPreview;
            _frames = 0;

            void SnapSplit(Entity edge, float t, string endpoint, ref float3 end, ref float3 control, ref float rise)
            {
                // NetToolSystem.GetCoursePos sends the hit edge and its curve parameter with the hit position.
                float3 at = MathUtils.Position(EntityManager.GetComponentData<Curve>(edge).m_Bezier, t);
                control += at - end;
                end = at;
                rise = at.y - TerrainUtils.SampleHeight(ref heights, at);
                heightsToRemember[endpoint] = at.y;
                _roadSplitPositions[endpoint] = at.xz;
            }

            void PinEnd(string endpoint, Entity node, ref float3 position, ref float3 control, ref float rise)
            {
                float3 at = position;
                if (node != Entity.Null) at = EntityManager.GetComponentData<Node>(node).m_Position;
                else if (heightsToRemember.TryGetValue(endpoint, out float shared)) at.y = shared;
                else return;
                control += at - position;
                position = at;
                rise = at.y - TerrainUtils.SampleHeight(ref heights, at);
            }
        }

        private void WaitPreview()
        {
            _frames++;
            int temp = _tempEdges.CalculateEntityCount();
            if (_shapeCandidate != null && (ShapePreviewExpired || (temp == 0 && _frames >= ShapePreviewFrames)))
            {
                RejectShapePreview(_stopRequested ? "the Import was cancelled" : "the shape preview reached its time limit");
                return;
            }
            if (temp == 0)
            {
                if (_frames < PreviewTimeoutFrames && (!GroundRecoveryActive || !RecoveryExpired
                    && !RecoveryPieceExpired(_census!.ByPart[_batch[0]].Original))) return;
                if (CensusPreview)
                {
                    var empty = new HashSet<int>();
                    ErrorsInBatch(out bool unmapped, empty);
                    ReadCensusPreview(unmapped, empty);
                    return;
                }
                if (_unchanged != null) { DiscardUnchanged(); return; }
                // The game produced nothing from this batch.
                Discard();
                if (_forcePreview.Count > 0) RestoreRetryChecks();
                if (_alternatives == null && _batch.Count > 1) { Bisect(); return; }
                foreach (RoadSubmission piece in _batch)
                    if (_retrying) RefuseRetry(piece, "the game produced no road from it");
                    else Refuse(piece, "the game produced no road from it");
                _batch.Clear();
                return;
            }
            // The preview is complete now. In the frame the batch was emitted the game created its
            // definitions (ToolOutputBarrier, ToolUpdate phase), then ModificationSystem generated the
            // temporary nodes and edges (Modification1-2), their geometry (Modification4) and validated
            // them (ValidationSystem, ModificationEnd); the Error components and the error icons land
            // through ModificationEndBarrier, after ValidationSystem.Components and IconCommandSystem
            // (Game.Common.SystemOrder, Game.Tools.ToolSystem.OnUpdate, Game.Common.ModificationSystem,
            // verified in 1.6.4f1). So the frame after the emit sees every error; the earlier extra
            // frame of waiting is gone (ExtraPreviewFrames = 1 restores it).
            if (_frames <= ExtraPreviewFrames) return;
            var generated = _alternatives != null || CensusPreview || _unchanged != null || _retrying ? new HashSet<int>() : null;
            List<RoadRefusal> errors = ErrorsInBatch(out bool unexplained, generated);
            if (CensusPreview)
            {
                ReadCensusPreview(unexplained, generated!);
                return;
            }
            if (generated != null)
                for (int i = 0; i < _seeded.Count; i++)
                    if (!generated.Contains(i) && !errors.Any(e => e.Submission == _seeded[i]))
                        errors.Add(new RoadRefusal(_seeded[i], _alternatives != null
                            ? "the game produced no road from this alternative" : "the game produced no road from it"));
            if (errors.Count == 0 && !unexplained) CheckRoadOverlaps(errors);
            if (_shapeCandidate != null && (errors.Count != 0 || unexplained || !CoursePreviewIntact()))
            {
                RejectShapePreview(unexplained ? UnexplainedReason() : errors.Count > 0
                    ? string.Join("; ", errors.Select(e => e.Reason).Distinct())
                    : "the preview did not preserve the full course and its endpoints, or its corners did not fit");
                return;
            }
            if (_shapeCandidate?.Kind == ShapeRepairKind.WiderTurn && !TurnKeepsNeighbours())
            {
                RejectShapePreview("the wider turn would change an existing road's course or connections");
                return;
            }
            if (errors.Count == 0 && !unexplained)
            {
                if (CheckForcedCourse && !Enumerable.Range(0, _batch.Count).All(i => CoursePreviewIntact(i)))
                {
                    if (_batch.Count == 1)
                        RejectForcedPreview("after relaxing the checks the game did not keep the full course and its endpoints");
                    else
                    {
                        RestoreRetryChecks();
                        _tally.AddSplit();
                        Bisect();
                        Discard();
                    }
                    return;
                }
                if (CheckForcedCourse)
                {
                    RememberForcedNeighbours();
                    if (!ForcedNeighboursIntact())
                    {
                        RejectForcedPreview("forcing would remove or combine an existing road without preserving its connections");
                        return;
                    }
                }
                // Applied in this frame; Applied() follows once the guard has settled.
                Ask(ToolOutputGuard.Output.Apply);
                _stage = Stage.Emit;
                return;
            }

            if (_unchanged != null)
            {
                _neighbourRefusals.UnionWith(errors.Where(r => !_ownErrors.Contains(r.Submission)).Select(r => r.Submission));
                if (_batch.Count == 1 && unexplained)
                    _neighbourRefusals.Add(_batch[0]);
                // With no apply since this concrete solo shape refusal, another identical
                // preview sees the same roads. Water, empty and ambiguous previews can settle later.
                DiscardUnchanged(rememberSoloRefusal: !unexplained && errors.Count == 1
                    && _ownErrors.Contains(errors[0].Submission) && errors[0].Reason == "the game refused it: invalid shape");
                return;
            }

            if (_retrying)
            {
                ReadRetryPreview(errors, unexplained);
                return;
            }

            if (_alternatives != null)
            {
                if (unexplained)
                {
                    foreach (RoadSubmission piece in _batch)
                    {
                        BlameUnmapped(piece);
                        Refuse(piece, UnexplainedReason());
                    }
                    _batch.Clear();
                }
                else
                    foreach (RoadRefusal error in errors)
                    {
                        Refuse(error.Submission, error.Reason);
                        _batch.Remove(error.Submission);
                    }
                Discard();
                return;
            }

            if (errors.Count == 0)
            {
                if (_batch.Count > 1)
                {
                    CaptureFirstPass(errors);
                    _tally.AddSplit(); Bisect(); Resubmit(); return;
                }
                errors.Add(new RoadRefusal(_batch[0], UnexplainedReason()));
                BlameUnmapped(_batch[0]);
            }
            // When a shared error also caught bystanders, see what remains after removing the
            // pieces with their own errors before setting the bystanders aside.
            if (_retrySharesError && errors.Any(e => _ownErrors.Contains(e.Submission)))
                errors.RemoveAll(e => !_ownErrors.Contains(e.Submission));
            CaptureFirstPass(errors);
            foreach (RoadRefusal r in errors)
            {
                FlagRow(r.Submission, (_phase ?? "ground") + " first pass set aside", r.Reason);
                if (PreserveRoadTopology && !_ownErrors.Contains(r.Submission)) _neighbourRefusals.Add(r.Submission);
                SetAside(r.Submission, r.Reason);
                _batch.Remove(r.Submission);
            }
            Resubmit();
        }

        /// <summary>
        /// Clears the discarded preview; the next batch (the rest of this one, a half, or the next)
        /// goes out once the clear has settled (ticket #83: no longer in the clearing frame).
        /// </summary>
        private void Resubmit() => Discard();

        private void SetAside(RoadSubmission planned, string reason)
        {
            if (_setAsideSet.Add(planned)) _setAside.Add(planned);
            _setAsideReasons[planned] = _setAsideReasons.TryGetValue(planned, out string? earlier) && earlier != reason ? earlier + "; " + reason : reason;
        }

        // A refusal whose error the game put on no road of the batch (an existing edge or node it
        // changes, an entity without a type): the game's error types, said to be next to the road.
        private string UnexplainedReason() => _unexplainedReasons.Count > 0
            ? "the game refused it: " + string.Join(", ", _unexplainedReasons) + RoadsRetry.NeighbourSuffix
            : "the game refused it: an error without a type" + RoadsRetry.NeighbourSuffix;

        // Whether the game flagged the planned piece as an invalid shape in the first pass (on it, or on a junction it meets).
        private bool FlaggedShape(RoadSubmission planned) =>
            _setAsideReasons.TryGetValue(planned, out string? reason) && InvalidShape(reason);

        // Whether the game flagged the planned piece as not enough clearance in the first pass.
        private bool FlaggedClearance(RoadSubmission planned) =>
            _setAsideReasons.TryGetValue(planned, out string? reason) && reason.Contains(Words(nameof(ErrorType.NotEnoughClearance)));

        private string AlternativePassName => (_phase ?? "ground") + " alternatives " + _alternatives!.Number;

        private bool AdvanceAlternatives()
        {
            if (_roadPlan == null) return false;
            EndPass();
            _alternatives ??= _roadPlan.AlternativesFor(OrderedSetAside().Where(TriesAlternatives));
            IReadOnlyList<RoadAlternative> round = _alternatives.Next();
            if (round.Count == 0)
            {
                var remaining = new HashSet<RoadSubmission>(_alternatives.StillRefused);
                var pending = OrderedSetAside().Where(s => !TriesAlternatives(s) || remaining.Contains(s)).ToArray();
                _setAside.Clear();
                _setAside.AddRange(pending);
                _setAsideSet.IntersectWith(_setAside);
                _alternatives = null;
                return false;
            }

            _alternativeBegan = UnityEngine.Time.realtimeSinceStartup;
            RestoreRetryChecks();
            List<RoadSubmission> queue = round.Select(a => a.Course).ToList();
            if (_raisedPhase)
            {
                foreach (RoadAlternative choice in round) _bridgeOf[choice.Course] = _bridgeOf[choice.Original];
                _breaks.Clear();
                _independentBatches = false;
                _queue = queue;
            }
            else _queue = Batched(queue);
            _cursor = 0;
            BeginPass(AlternativePassName);
            return true;
        }

        private IEnumerable<RoadSubmission> OrderedSetAside() => _plan.Where(_setAsideSet.Contains);

        private bool TriesAlternatives(RoadSubmission piece) =>
            !FlaggedShape(piece) || _neighbourRefusals.Contains(piece) && RoadsRetry.ContinuesRoad(piece, _sharedRoadEnds);

        private int RepairPriority(RoadSubmission piece) =>
            _sourceHighways != null && _sourceHighways.TryGetValue(piece.SourceId, out string highway)
                ? RoadsRetry.RepairPriority(highway) : int.MaxValue;

        // The second pass: the roads still set aside, in plan order (most important first), each as its retry
        // parts, none shorter than the game can build (Core RoadsRetry), starting with all checks on.
        private void StartRetry()
        {
            EndPass();
            _wholeRetryParts.Clear();
            _shapeWholeBeforeSplit.Clear();
            var queue = new List<RoadSubmission>();
            int heldBack = 0;
            foreach (RoadSubmission piece in _roadPlan == null ? OrderedSetAside() : _setAside)
            {
                RetryPlan retry = RoadsRetry.SecondPass(new[] { piece });
                bool wholeHighway = _sourceHighways != null && _sourceHighways.TryGetValue(piece.SourceId, out string highway)
                    && RoadsRetry.TryWholeFirst(piece, highway);
                bool wholeContinuation = retry.Parts.Count > 1 && _neighbourRefusals.Contains(piece) && RoadsRetry.ContinuesRoad(piece, _sharedRoadEnds);
                if (wholeHighway || wholeContinuation || retry.Parts.Count > 1 && _directedContinuations?.Contains(piece) == true
                    || _what == "rail" && RoadsRetry.TryWholeTrackFirst(piece, _sharedRoadEnds))
                {
                    _wholeRetryParts.Add(piece, retry);
                    queue.Add(piece);
                    continue;
                }
                if (ShapeBudgetAvailable && FlaggedShape(piece) && retry.Parts.Count > 1)
                {
                    _wholeRetryParts.Add(piece, retry);
                    _shapeWholeBeforeSplit.Add(piece);
                    queue.Add(piece);
                    continue;
                }
                _refusals.AddRange(retry.NotHandedOver);
                heldBack += retry.NotHandedOver.Count;
                queue.AddRange(retry.Parts);
            }
            AddRetryArms(queue.Concat(_wholeRetryParts.Values.SelectMany(r => r.Parts)).ToArray());
            Import.ImportLog.Write(_what + " retry: " + _setAside.Count + " roads refused in the first pass handed over again as " + queue.Count + " part(s)"
                + (heldBack > 0 ? "; " + heldBack + " part(s) shorter than the game can build held back" : string.Empty)
                + (_wholeRetryParts.Count > 0 ? "; " + _wholeRetryParts.Count + " pieces tried whole before splitting" : string.Empty)
                + "; " + _setAside.Count(FlaggedShape) + " of the roads were flagged as an invalid shape, " + _setAside.Count(FlaggedClearance) + " as not enough clearance");
            RestoreRetryChecks();
            _queue = Batched(queue, retryKeys: true, repairOrder: PreserveRoadTopology);
            _cursor = 0;
            _retrying = true;
            _waterPass = false;
            BeginPass((_phase ?? "ground") + " second pass");
        }

        // Ticket #98: after the second pass, check the water refusals again before relaxing InWater.
        private void StartWaterPass()
        {
            EndPass();
            List<RoadSubmission> wet = _wet.ToList();
            _wet.Clear();
            Import.ImportLog.Write(_what + " water pass: rechecking " + wet.Count + " part(s) the game refused for water");
            _queue = Batched(wet, retryKeys: true, repairOrder: PreserveRoadTopology);
            _cursor = 0;
            _waterPass = true;
            BeginPass((_phase ?? "ground") + " water pass");
        }

        private void BeginPass(string name)
        {
            // The first pass over: what it set aside is the phase's left over work, for the time left.
            if (!name.EndsWith("first pass", StringComparison.Ordinal) && _shareLeftovers < 0) _shareLeftovers = _setAside.Count;
            _passName = name;
            _passFirstFrame = _layerFrames;
            _passFirstPreview = _previews;
            _passBegan = UnityEngine.Time.realtimeSinceStartup;
            _passOwnFrom = _own.Elapsed.TotalSeconds;
            _passRefusalsFrom = _refusals.Count;
            _passBuilt = 0; _passForced = 0;
            Import.ImportLog.Write(_what + " " + name + ": placement errors off: " + (_errors.IsOff ? _errors.Names : "none")
                + (_retrying && !_forceShape ? " (forcing invalid shapes is turned off for this Import)" : string.Empty)
                + (_retrying && !_forceClearance ? " (forcing too little clearance is turned off for this Import)" : string.Empty));
        }

        // Logs the pass just ended: what was built clean, forced, set aside and refused (by reason),
        // and after a pass with InvalidShape off the game's road edges and its road-cull list.
        private void EndPass()
        {
            if (_passName == null) return;
            string name = _passName;
            _passName = null;
            Import.ImportLog.Write(FormattableString.Invariant($"{_what} {name} timing: {_layerFrames - _passFirstFrame} frames, {_previews - _passFirstPreview} previews, {UnityEngine.Time.realtimeSinceStartup - _passBegan:0.00} s, of them {_own.Elapsed.TotalSeconds - _passOwnFrom:0.00} s in this system's own code"));
            if (_unchanged != null)
            {
                string budget = _unchanged.BudgetExpired(UnchangedElapsed) ? "; phase budget reached" : string.Empty;
                Import.ImportLog.Write(FormattableString.Invariant($"{_what} {name}: {_unchanged.Tried} tried, {_unchanged.Accepted} accepted in {UnityEngine.Time.realtimeSinceStartup - _unchangedBegan:0.00} s; {_unchanged.Splits} splits{budget}"));
                return;
            }
            if (_alternatives != null)
            {
                string note = FormattableString.Invariant($"{name}: {_alternatives.Tried} tried, {_alternatives.Accepted} accepted, {_alternatives.StillRefusedCount} still refused in {UnityEngine.Time.realtimeSinceStartup - _alternativeBegan:0.00} s");
                _alternativeRoundNotes.Add(note);
                Import.ImportLog.Write(_what + " " + note);
                return;
            }
            try
            {
                string refused = string.Join("; ", _refusals.Skip(_passRefusalsFrom).GroupBy(r => r.Reason, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count()).Select(g => g.Count() + " " + g.Key));
                string line = _what + " " + name + " done: " + _passBuilt + " built clean, " + _passForced + " forced"
                    + (_retrying ? string.Empty : ", " + _setAside.Count + " set aside for the second pass")
                    + ", " + (_refusals.Count - _passRefusalsFrom) + " refused" + (refused.Length > 0 ? " (" + refused + ")" : string.Empty);
                if (_retrying && _forceWater && !_waterPass && _wet.Count > 0) line += "; " + _wet.Count + " water refusals wait for the water pass";
                if (_passForced > 0)
                {
                    Import.ImportLog.TryReadCullList(World, out int length, out int capacity, out string _);
                    line += "; after the forced pass: road edges " + _edges.CalculateEntityCount() + ", cull list " + length + "/" + capacity;
                }
                Import.ImportLog.Write(line);
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not log the end of the " + name + ": " + ex.Message); }
        }

        // The raised (or lowered) pieces with each bridge's (tunnel's) pieces together, in the order
        // their first piece is planned, each piece's bridge noted in _bridgeOf after those noted before.
        private List<RoadSubmission> ByBridge(List<RoadSubmission> raised)
        {
            int bridge = _bridgeOf.Count == 0 ? 0 : _bridgeOf.Values.Max() + 1;
            var queue = new List<RoadSubmission>(raised.Count);
            foreach (var group in SubmissionBatches.GradedGroups(raised))
            {
                foreach (RoadSubmission s in group) _bridgeOf[s] = bridge;
                queue.AddRange(group);
                bridge++;
            }
            return queue;
        }

        // Ground pieces (or second-pass parts) in batches whose pieces never meet (Core SubmissionBatches), as one
        // queue with the index where each batch begins in _breaks. Paths joining the same road between its ends are
        // kept apart too: a road edge is split once per batch (SplitRoads).
        private IReadOnlyList<RoadSubmission> Batched(IEnumerable<RoadSubmission> pieces, bool retryKeys = false, int? size = null, bool repairOrder = false)
        {
            _independentBatches = true;
            _breaks.Clear();
            var queue = new List<RoadSubmission>();
            IReadOnlyList<IReadOnlyList<RoadSubmission>> Plan(IEnumerable<RoadSubmission> group) =>
                SubmissionBatches.Plan(group, size ?? _batchSize, retryKeys ? RetryBatchKeys : BatchKeys);
            var batches = repairOrder ? pieces.GroupBy(RepairPriority).OrderBy(g => g.Key).SelectMany(Plan) : Plan(pieces);
            foreach (IReadOnlyList<RoadSubmission> batch in batches)
            {
                _breaks.Add(queue.Count);
                queue.AddRange(batch);
            }
            return queue;
        }

        private IEnumerable<string> BatchKeys(RoadSubmission s)
        {
            foreach (string end in SubmissionBatches.Endpoints(s))
            {
                yield return end;
                if (_attachments != null && _attachments.TryGetValue(end, out PathAttachment? join)) yield return "road:" + join.Road.PieceId;
            }
        }

        private bool SameBridge(RoadSubmission a, RoadSubmission b) =>
            _bridgeOf.TryGetValue(a, out int x) && _bridgeOf.TryGetValue(b, out int y) && x == y;

        // The next phase: the bridge pieces once every ground-level road is built or refused, the
        // tunnel pieces once every bridge piece is.
        private void StartPhase()
        {
            EndPass();
            SaveCensusPhase(CensusPhase);
            // Each phase's first pass builds clean pieces only, as the ground's did.
            _waterErrors.Restore();
            _shapeErrors.Restore();
            _clearanceErrors.Restore();
            _errors.SwitchOff();
            _waterPass = false;
            _sharePhases.Add(SubmissionShare.Phase.Done(_plan.Count, Math.Max(_shareLeftovers, 0)));
            _shareLeftovers = -1;
            (string name, IReadOnlyList<RoadSubmission> pieces) = _phases[0];
            _phases.RemoveAt(0);
            Import.ImportLog.Write(_what + ": " + (_phase ?? "ground roads") + " done (" + Progress + "); handing over " + pieces.Count + " " + (name == "bridges" ? "bridge" : "tunnel") + " piece(s)");
            _phase = name;
            _plan = pieces;
            // One bridge or tunnel a batch, as planned (ByBridge); no batch breaks of the ground's.
            _breaks.Clear();
            _independentBatches = false;
            _queue = _plan;
            _cursor = 0;
            _retrying = false;
            _unchangedDone = false;
            _setAside.Clear(); _setAsideSet.Clear();
            _beganAt = UnityEngine.Time.realtimeSinceStartup - RetryDelaySeconds;
            BeginPass(name + " first pass");
        }

        // The batch's apply has settled (OnUpdate): ApplyNetSystem applied the preview in the frame it was
        // asked and ModificationSystem updated the built nodes and edges in that frame, so they are found by position now.
        private void Applied()
        {
            ReportForcedNeighbourChanges();
            _handed += _batch.Count;
            if (PreserveRoadTopology)
                foreach (var endpoint in _previewEndpointHeights)
                    _endpointHeights[endpoint.Key] = endpoint.Value;
            if (GroundRecoveryActive) AppliedGroundRecovery();
            if (_shapeCandidate != null) AppliedShapeRepair();
            foreach (RoadSubmission s in _batch)
            {
                _wholeRetryParts.Remove(s);
                _shapeWholeBeforeSplit.Remove(s);
                if (PreserveRoadTopology) RememberRoadPass(s);
                if (_alternatives != null)
                {
                    RoadAlternative accepted = _alternatives.Accept(s);
                    _acceptedAlternatives.Add(accepted);
                    FlagRow(s, AlternativePassName + " accepted", accepted.Change, accepted.Original);
                    continue;
                }
                if (_unchanged != null)
                {
                    _unchanged.MarkBuilt(s);
                    FlagRow(s, (_phase ?? "ground") + " unchanged retry " + _unchanged.Pass + " accepted", string.Empty);
                }
                if (_forcePreview.TryGetValue(s, out string? refusal)) RecordForcing(s, refusal);
                else _passBuilt++;
            }
            if (_forcePreview.Count > 0) RestoreRetryChecks();
            ResolveNodes(_batch.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Where(id => !_endpointNodes.ContainsKey(id)).Distinct().ToList(), _batch, _roadSplitPositions);
            IndexCensusBuilt();
            _batch.Clear();
        }

        private void Finish(bool exportBuiltEdges = false)
        {
            applyMode = ApplyMode.None;
            _stage = Stage.Idle;
            EndPass();
            _waterErrors.Restore();
            _clearanceErrors.Restore();
            _shapeErrors.Restore();
            _errors.Restore();
            if (m_ToolSystem != null && m_ToolSystem.activeTool == this)
                m_ToolSystem.activeTool = _previousTool == null || _previousTool == this ? m_DefaultToolSystem : _previousTool;
            _previousTool = null;
            // Also runs while the game shuts the mod down: the counts are best effort.
            string counts;
            try { counts = "; road edges " + _edges.CalculateEntityCount() + ", cull list " + Import.ImportLog.CullList(World); }
            catch (Exception ex) { counts = "; counts unavailable: " + ex.Message; }
            Import.ImportLog.Write(_what + ": " + Progress + counts);
            Import.ImportLog.Write(Summary());
            Import.ImportLog.Write(_tally.Summary(_what) + " (" + _forcedShapes.Count + " invalid-shape marks of forced parts remembered so far)");
            Import.ImportLog.Write(_guard.Summary(_what));
            if (PreserveRoadTopology) _alternativeRoundNotes.Add(ShapeRepairSummary);
            if (PreserveRoadTopology) AddRetryErrorNotes();
            WriteFlags();
            if (exportBuiltEdges && !_guard.Pending && !_guard.LastTimedOut) ExportBuiltEdges();
            SaveCensusPhase(CensusPhase);
            SaveCensusPhase("ground");
            SaveCensusPhase("bridges");
            SaveCensusPhase("tunnels");
            _census = null;
            _groundRecovery = null;
            _recoveryCandidates = null;
            _recoveryPieceBegan.Clear();
            _edgesBeforeLayer = null;
            _builtEdgePlan = null;
            _appliedArms.Clear();
            _appliedPasses.Clear();
            _roadPlan = null;
            _sourceHighways = null;
            _overlapGuard = null;
            _sharedRoadEnds.Clear();
            _directedContinuations = null;
            _neighbourRefusals.Clear();
            _retryErrorsBySite.Clear();
            _forcedNeighbours.Clear();
            _alternatives = null;
        }

        /// <summary>
        /// The Layer's cost in one line (ticket #82): batches (first previews), re-submissions (previews
        /// of pieces previewed before: after a set-aside, a refusal or a split), pieces previewed, frames,
        /// seconds and planned pieces per second.
        /// </summary>
        private string Summary()
        {
            float seconds = Math.Max(0.001f, UnityEngine.Time.realtimeSinceStartup - _layerBegan);
            var c = System.Globalization.CultureInfo.InvariantCulture;
            return _what + " summary: " + (_previews - _resubmissions) + " batches, " + _previews + " previews (" + _resubmissions + " re-submissions), "
                + _piecesPreviewed + " submissions, " + _plannedPieces + " planned pieces, " + _layerFrames + " frames ("
                + (_layerFrames / (double)Math.Max(1, _previews)).ToString("0.0", c) + " a preview), " + seconds.ToString("0.0", c) + " s, "
                + (_plannedPieces / seconds).ToString("0.0", c) + " pieces/s; batch size " + _batchSize;
        }

        /// <summary>
        /// Logs the batch about to be handed over with the game's cull list, and, without the
        /// road-cull patch, stops the roads once the list is nearly full: every road not yet built
        /// is refused with the reason and the Import goes on with the next Layer.
        /// </summary>
        private bool CullListHasRoom()
        {
            _batchNumber++;
            // Reading the list completes the game's cull job (TerrainSystem.GetRoads). The guard needs it before
            // every batch without the patch; with the patch the list grows as needed, and the log reads it every 16th batch.
            int length = 0, capacity = 0;
            bool read = !_cullPatchActive || _batchNumber % 16 == 1;
            if (read && !Import.ImportLog.TryReadCullList(World, out length, out capacity, out string error))
                Mod.Log.Warn("WorldEngine could not read the game's road-cull list: " + error);
            Import.ImportLog.Write(_what + " batch " + _batchNumber + (_retrying ? " (second pass)" : string.Empty) + ": " + _batch.Count + " submission(s), next " + _cursor + " of " + _queue.Count
                + ", " + _halves.Count + " split part(s) waiting; built " + _handed + ", set aside " + _setAside.Count + ", refused " + _refusals.Count
                + "; road edges " + _edges.CalculateEntityCount() + "; cull list " + (read ? length + "/" + capacity : "read every 16th batch")
                + (_cullPatchActive ? string.Empty : " (road-cull patch not active)")
                + (_attachments != null ? "; joins on roads so far: " + _joinsSplit + " split a road, " + _joinsDeferred + " waited for the next batch, " + _joinsWithoutRoad + " found no road" : string.Empty)
                + (_raisedPhase ? "; " + GradedBatch() : string.Empty));
            if (capacity > 0 && length > capacity)
                Mod.Log.Warn("WorldEngine: the game's road-cull list overran (" + length + " sections in room for " + capacity + ")");
            if (_cullPatchActive) return true;
            if (capacity >= 0 && length <= CullListGuardShare * capacity) return true;
            string why = capacity < 0
                ? "the game's road-cull list could not be read"
                : "the game's road-cull list is " + (100L * length / Math.Max(1, capacity)) + "% full (" + length + " of " + capacity + ")";
            Mod.Log.Error("WorldEngine roads stopped: " + why + " and the road-cull patch is not active (" + RoadCullPatch.Status + ")");
            RefuseRest("the road was not built: " + why + " and WorldEngine's patch that enlarges it is not active; more roads could crash the game");
            Finish();
            return false;
        }

        // A bridge or tunnel batch, for the log: which one, its source ways, its elevations and prefabs.
        private string GradedBatch()
        {
            if (_batch.Count == 0) return string.Empty;
            int bridge = _bridgeOf.TryGetValue(_batch[0], out int b) ? b : -1;
            double low = _batch.Min(s => Math.Min(s.StartElevationMetres, s.EndElevationMetres)), high = _batch.Max(s => Math.Max(s.StartElevationMetres, s.EndElevationMetres));
            return (_phase == "tunnels" ? "tunnel " : "bridge ") + bridge + ": " + _batch.Select(s => s.SourceId).Distinct().Count() + " source way(s) ("
                + string.Join(", ", _batch.Select(s => s.SourceId).Distinct().Take(3)) + "), elevation " + low.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                + " to " + high.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m, " + _batch.Count(s => s.Crossings.Count > 0) + " piece(s) over or under something; "
                + string.Join(", ", _batch.GroupBy(s => s.PrefabId).Select(g => g.Count() + " " + g.Key));
        }

        private void Discard()
        {
            Ask(ToolOutputGuard.Output.Clear);
            _stage = Stage.Emit;
        }

        // Previews each half of the batch on its own, the first half first.
        private void Bisect()
        {
            UnchangedRoadRetries.Bisect(_batch, _halves);
            _batch.Clear();
        }

        private void Refuse(RoadSubmission submission, string reason)
        {
            if (_unchanged != null) return;
            if (_alternatives == null) _refusals.Add(new RoadRefusal(submission, reason));
            else
            {
                RoadAlternative alternative = _alternatives[submission];
                FlagRow(submission, AlternativePassName + " refused", reason + "; " + alternative.Change, alternative.Original);
            }
        }

        // Refuses every road of the plan not yet built and leaves nothing to hand over.
        private void RefuseRest(string reason)
        {
            IEnumerable<RoadSubmission> rest = CensusPreview ? _setAside : _unchanged != null ? _unchanged.Remaining
                : _alternatives != null ? _alternatives.StillRefused.Concat(_setAside.Where(s => !TriesAlternatives(s)))
                : (_shapeOriginals.Count > 0 ? _shapeOriginals : _batch).Concat(_halves.SelectMany(h => h)).Concat(_deferred).Concat(_queue.Skip(_cursor))
                    .Concat(_retrying ? Enumerable.Empty<RoadSubmission>() : _setAside);
            // And parts waiting for a water pass that has not begun (ticket #98).
            rest = rest.Concat(_wet);
            // So are the bridge and tunnel pieces waiting for the phases before them.
            rest = rest.Concat(_phases.SelectMany(p => p.Pieces));
            foreach (RoadSubmission s in rest.Distinct().ToList())
                _refusals.Add(new RoadRefusal(s, reason));
            ClearShapeRound();
            _batch.Clear(); _halves.Clear(); _deferred.Clear(); _cursor = _queue.Count;
            _setAside.Clear(); _setAsideSet.Clear(); _wet.Clear();
            _phases.Clear();
        }

        /// <summary>The Upgraded flags of a road piece with tram tracks: the left side's primary track carries the backward direction, the right side's the forward.</summary>
        internal static CompositionFlags TramUpgradeFlags(RoadTramTracks tram) => new CompositionFlags(default(CompositionFlags.General),
            (tram & RoadTramTracks.Backward) != 0 ? CompositionFlags.Side.PrimaryTrack : default(CompositionFlags.Side),
            (tram & RoadTramTracks.Forward) != 0 ? CompositionFlags.Side.PrimaryTrack : default(CompositionFlags.Side));

        // CreationDefinition + Updated + NetCourse, as CS2-NetworkTools' NetCourseEmitter (MIT).
        // Positions are set from the curve's own end points so that roads meeting at a new node
        // carry bit-identical positions: the game's node generation joins equal positions.
        // A raised piece's elevations go on its course and both ends, as the vanilla net tool sets them.
        private void Emit(EntityCommandBuffer buffer, Entity prefab, Bezier4x3 curve, float2 elevation, Entity start, Entity end, int seed, RoadTramTracks tram = RoadTramTracks.None, float startSplit = 0f, float endSplit = 0f, Entity original = default)
        {
            // FindOverlapsJob in CourseSplitSystem skips overlap discovery only when both ends carry this flag.
            // GenerateNodesSystem still takes explicit node references and coalesces identical new positions.
            CoursePosFlags topologyFlags = PreserveRoadTopology ? CoursePosFlags.DisableMerge : 0;
            Entity definition = buffer.CreateEntity();
            buffer.AddComponent(definition, new CreationDefinition
            {
                m_Prefab = prefab,
                m_Original = original,
                m_Flags = original == Entity.Null ? CreationFlags.SubElevation
                    : CreationFlags.Align | CreationFlags.SubElevation | CreationFlags.Upgrade | CreationFlags.Parent,
                m_RandomSeed = seed
            });
            buffer.AddComponent(definition, default(Updated));
            buffer.AddComponent(definition, default(WorldEngineRoadDefinition));
            // Tram tracks on the road: the upgrade flags the vanilla tool sets (NetPieceRequirements.TramTrack
            // is the right side's primary track, OppositeTramTrack the left's). GenerateEdgesSystem copies a
            // definition's Upgraded to the new edge and gives an edge with a primary track a TramTrack.
            if (original != Entity.Null)
            {
                buffer.AddComponent(definition, EntityManager.HasComponent<Upgraded>(original) ? EntityManager.GetComponentData<Upgraded>(original) : default);
                DynamicBuffer<SubReplacement> replacements = buffer.AddBuffer<SubReplacement>(definition);
                if (EntityManager.HasBuffer<SubReplacement>(original))
                {
                    DynamicBuffer<SubReplacement> existing = EntityManager.GetBuffer<SubReplacement>(original, true);
                    for (int i = 0; i < existing.Length; i++) replacements.Add(existing[i]);
                }
            }
            else if (tram != RoadTramTracks.None)
                buffer.AddComponent(definition, new Upgraded { m_Flags = TramUpgradeFlags(tram) });
            buffer.AddComponent(definition, new NetCourse
            {
                m_Curve = curve,
                m_Length = MathUtils.Length(curve),
                m_FixedIndex = -1,
                m_Elevation = (elevation.x + elevation.y) / 2f,
                m_StartPosition = new CoursePos
                {
                    m_Entity = start,
                    m_SplitPosition = startSplit,
                    m_Position = curve.a,
                    m_Rotation = NetUtils.GetNodeRotation(MathUtils.Tangent(curve, 0f)),
                    m_CourseDelta = 0f,
                    m_Elevation = elevation.x,
                    m_Flags = CoursePosFlags.IsFirst | topologyFlags,
                    m_ParentMesh = -1
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = end,
                    m_SplitPosition = endSplit,
                    m_Position = curve.d,
                    m_Rotation = NetUtils.GetNodeRotation(MathUtils.Tangent(curve, 1f)),
                    m_CourseDelta = 1f,
                    m_Elevation = elevation.y,
                    m_Flags = CoursePosFlags.IsLast | topologyFlags,
                    m_ParentMesh = -1
                }
            });
        }

        private void DestroyDefinitions()
        {
            if (_definitions.IsEmptyIgnoreFilter) return;
            EntityCommandBuffer buffer = _barrier.CreateCommandBuffer();
            using (NativeArray<Entity> entities = _definitions.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++) buffer.DestroyEntity(entities[i]);
        }

        private Entity Prefab(string prefabId)
        {
            if (_prefabs.TryGetValue(prefabId, out Entity entity)) return entity;
            var inspector = new RoadPrefabCapabilityInspector(World);
            // A road type, else a track type (the Rail Layer hands its tracks over the same way),
            // else a walking or cycling path (the Paths Layer: a pathway prefab).
            if (inspector.TryResolveStablePrefab(prefabId, out RoadPrefabSelection selection)) entity = selection.Entity;
            else if (!inspector.TryResolveTrackPrefab(prefabId, out entity)
                && !new PathPrefabCapabilityInspector(World).TryResolveStablePrefab(prefabId, out entity)) entity = Entity.Null;
            _prefabs[prefabId] = entity;
            return entity;
        }

        private static float3 Ground(ref TerrainHeightData heights, RoadPoint p)
        {
            var position = new float3((float)p.X, 0f, (float)p.Z);
            position.y = TerrainUtils.SampleHeight(ref heights, position);
            return position;
        }

        private Entity KnownNode(string endpoint) => _endpointNodes.TryGetValue(endpoint, out Entity node) ? node : Entity.Null;

        private bool IsStale(string endpoint) =>
            _endpointNodes.TryGetValue(endpoint, out Entity node)
            && !(EntityManager.Exists(node) && EntityManager.HasComponent<Node>(node) && !EntityManager.HasComponent<Deleted>(node)
                && (!PreserveRoadTopology || IsLiveRoadNode(node)));

        // Finds the built node at each endpoint's planned position.
        private void ResolveNodes(IReadOnlyCollection<string> endpoints, IEnumerable<RoadSubmission> where,
            IReadOnlyDictionary<string, float2>? splitPositions = null)
        {
            if (endpoints.Count == 0) return;
            var wanted = new HashSet<string>(endpoints, StringComparer.Ordinal);
            var byCell = new Dictionary<long, List<KeyValuePair<string, float2>>>();
            bool strict = PreserveRoadTopology;
            foreach (RoadSubmission s in where)
            {
                Want(s.StartEndpoint, s.Start);
                Want(s.EndEndpoint, s.End);
            }
            if (byCell.Count == 0) return;
            var nearest = new Dictionary<string, (Entity Node, float Distance)>(StringComparer.Ordinal);
            var byArm = new Dictionary<string, (Entity Node, float Distance)>(StringComparer.Ordinal);
            using (NativeArray<Entity> entities = _nodes.ToEntityArray(Allocator.Temp))
            using (NativeArray<Node> nodes = _nodes.ToComponentDataArray<Node>(Allocator.Temp))
            {
                for (int i = 0; i < nodes.Length; i++)
                {
                    if (strict && _claimedRoadNodes.Contains(entities[i])) continue;
                    float2 p = nodes[i].m_Position.xz;
                    if (!byCell.TryGetValue(Cell(p), out List<KeyValuePair<string, float2>>? candidates)) continue;
                    foreach (KeyValuePair<string, float2> c in candidates)
                    {
                        float horizontal = math.distance(c.Value, p);
                        float vertical = _endpointHeights.TryGetValue(c.Key, out float y) ? math.abs(nodes[i].m_Position.y - y) : 0f;
                        if (!strict)
                        {
                            if (horizontal <= (_attachments != null && _attachments.ContainsKey(c.Key) ? EdgeMatchMetres : NodeMatchMetres)
                                && vertical <= RaisedNodeMatchMetres) _endpointNodes[c.Key] = entities[i];
                            continue;
                        }
                        float distance = horizontal * horizontal + vertical * vertical;
                        if (horizontal <= NodeMatchMetres && vertical <= NodeMatchMetres && IsLiveRoadNode(entities[i]))
                            KeepClosest(nearest, c.Key, entities[i], distance);
                        else if (horizontal <= EdgeSearchMetres && vertical <= RaisedNodeMatchMetres
                            && HasPlacedArm(c.Key, entities[i], p))
                            KeepClosest(byArm, c.Key, entities[i], distance);
                    }
                }
            }
            Claim(nearest);
            Claim(byArm);

            void Claim(Dictionary<string, (Entity Node, float Distance)> matches)
            {
                foreach (var match in matches.OrderBy(pair => pair.Value.Distance))
                    if (!_endpointNodes.ContainsKey(match.Key) && _claimedRoadNodes.Add(match.Value.Node))
                        _endpointNodes[match.Key] = match.Value.Node;
            }

            static void KeepClosest(Dictionary<string, (Entity Node, float Distance)> matches, string id, Entity node, float distance)
            {
                if (!matches.TryGetValue(id, out var best) || distance < best.Distance)
                    matches[id] = (node, distance);
            }

            void Want(string id, RoadPoint point)
            {
                if (!wanted.Remove(id)) return;
                float2 p = splitPositions != null && splitPositions.TryGetValue(id, out float2 split) ? split : Xz(point);
                // A node within the match distance can sit across a cell border: list the
                // endpoint in each neighbouring cell.
                int cells = strict && _appliedArms.ContainsKey(id) ? (int)math.ceil(EdgeSearchMetres) : 1;
                for (int dx = -cells; dx <= cells; dx++)
                    for (int dz = -cells; dz <= cells; dz++)
                    {
                        long key = Cell(p + new float2(dx, dz));
                        if (!byCell.TryGetValue(key, out List<KeyValuePair<string, float2>>? list)) byCell.Add(key, list = new List<KeyValuePair<string, float2>>());
                        list.Add(new KeyValuePair<string, float2>(id, p));
                    }
            }
        }

        // Paths: each join of the batch on a road piece, on the built road edge passing through its
        // position, split there. An edge is split once per batch and a join used by one piece per
        // batch; a piece that would split again waits for the next batch, which finds the new node.
        private Dictionary<string, (Entity Edge, float T)> SplitRoads()
        {
            var result = new Dictionary<string, (Entity Edge, float T)>(StringComparer.Ordinal);
            List<string> wanted = _batch.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Distinct(StringComparer.Ordinal)
                .Where(id => !_endpointNodes.ContainsKey(id) && _attachments!.ContainsKey(id)).ToList();
            if (wanted.Count == 0) return result;
            var found = new Dictionary<string, (Entity Edge, float T, float Distance)>(StringComparer.Ordinal);
            using (NativeArray<Entity> edges = _roadEdges.ToEntityArray(Allocator.Temp))
            using (NativeArray<Curve> curves = _roadEdges.ToComponentDataArray<Curve>(Allocator.Temp))
            {
                Dictionary<long, List<int>> cells = EdgeCells(curves, EdgeSearchMetres);
                foreach (string id in wanted)
                {
                    float2 p = Xz(_attachments![id].Position);
                    if (!cells.TryGetValue(EdgeCell(p), out List<int>? near)) { _joinsWithoutRoad++; continue; }
                    foreach (int i in near)
                    {
                        Bezier4x2 xz = curves[i].m_Bezier.xz;
                        // The curve lies inside its control points' box.
                        float2 min = math.min(math.min(xz.a, xz.b), math.min(xz.c, xz.d)) - EdgeSearchMetres, max = math.max(math.max(xz.a, xz.b), math.max(xz.c, xz.d)) + EdgeSearchMetres;
                        if (math.any(p < min) || math.any(p > max)) continue;
                        float distance = MathUtils.Distance(xz, p, out float t);
                        if (distance <= EdgeSearchMetres && (!found.TryGetValue(id, out var best) || distance < best.Distance)) found[id] = (edges[i], t, distance);
                    }
                    if (!found.ContainsKey(id)) _joinsWithoutRoad++;
                }
            }
            var usedEdges = new HashSet<Entity>();
            var claimed = new HashSet<string>(StringComparer.Ordinal);
            var deferred = new List<RoadSubmission>();
            foreach (RoadSubmission s in _batch.ToList())
            {
                string[] ids = new[] { s.StartEndpoint, s.EndEndpoint }.Where(found.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
                if (ids.Any(id => claimed.Contains(id) || usedEdges.Contains(found[id].Edge)))
                {
                    deferred.Add(s);
                    _batch.Remove(s);
                    continue;
                }
                foreach (string id in ids)
                {
                    // Both ends on one edge: only the first splits it now.
                    if (usedEdges.Contains(found[id].Edge)) continue;
                    result[id] = (found[id].Edge, found[id].T);
                    usedEdges.Add(found[id].Edge);
                    claimed.Add(id);
                    _joinsSplit++;
                }
            }
            // They lead the next batch, which is filled up from the queue (not a batch of their own).
            if (deferred.Count > 0) { _joinsDeferred += deferred.Count; _deferred.AddRange(deferred); }
            return result;
        }

        /// <summary>A join on a road piece looks for the built road edge this close to its position.</summary>
        private const float EdgeSearchMetres = 1.5f;

        private static long Cell(float2 p) => ((long)math.floor(p.x) << 32) ^ (uint)(int)math.floor(p.y);

        // The batch's roads that the game marked with an error, with the game's reasons. Sets
        // unexplained when an error could not be matched to any road of the batch.
        private List<RoadRefusal> ErrorsInBatch(out bool unexplained, HashSet<int>? generated)
        {
            unexplained = false;
            _retrySharesError = false;
            _ownErrors.Clear();
            if (_retrying && _forcePreview.Count == 0)
                foreach (RoadSubmission piece in _seeded)
                {
                    _forcedShapes.ClearNotes(piece);
                    _blameOf.Remove(piece);
                }
            _unexplainedReasons.Clear();
            _unmappedKind = "other";
            _shapeMarks.Clear();
            _ownShapeErrors.Clear();
            Census? census = CensusCollecting ? _census : null;
            census?.Errors.Clear();
            census?.Icons.Clear();
            census?.PartEdges.Clear();
            var result = new List<RoadRefusal>();
            if (_tempErrors.IsEmptyIgnoreFilter)
            {
                if (generated != null) Snapshot(generated);
                return result;
            }
            Dictionary<Entity, string> reasons = ErrorReasons(out Dictionary<Entity, float3> locations, census);
            var refused = new Dictionary<RoadSubmission, HashSet<string>>();
            PreviewErrors preview = Snapshot(generated);
            using (NativeArray<Entity> errors = _tempErrors.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < errors.Length; i++)
                {
                    Entity e = errors[i];
                    // An Error with no error icon: its type cannot be read (Error carries none).
                    string reason = reasons.TryGetValue(e, out string? r) ? r : "an error without a type";
                    bool located = locations.TryGetValue(e, out float3 location);
                    // Errors on lanes and sub-objects belong to the road or node that owns them.
                    for (int hop = 0; hop < 4 && !EntityManager.HasComponent<Edge>(e) && !EntityManager.HasComponent<Node>(e) && EntityManager.HasComponent<Owner>(e); hop++)
                        e = EntityManager.GetComponentData<Owner>(e).m_Owner;
                    string kind = EntityManager.HasComponent<Edge>(e) ? "edge" : EntityManager.HasComponent<Node>(e) ? "node" : "other";
                    RoadPoint? mark = located ? new RoadPoint(location.x, location.z) : (RoadPoint?)null;
                    BlameResult blame = kind == "edge" ? preview.OnEdge(Key(e), mark, reason == Words(nameof(ErrorType.InvalidShape))) : kind == "node" ? preview.OnNode(Key(e), mark) : preview.AtMark(mark);
                    List<RoadSubmission> matched = blame.Pieces.Where(p => p >= 0 && p < _seeded.Count).Select(p => _seeded[p]).Distinct().ToList();
                    census?.Errors.Add(new CensusError { Entity = errors[i], Root = e, Reason = reason,
                        How = matched.Count == 0 && blame.How != BlameHow.PreExisting ? BlameHow.Unmapped : blame.How, Pieces = matched });
                    // Ticket #86: a built road's own invalid shape, copied unchanged into the preview: nobody's in the batch.
                    if (blame.How == BlameHow.PreExisting)
                    {
                        if (CensusPreview) continue;
                        _tally.Add(BlameHow.PreExisting, null);
                        if (_preExistingLogged < MaxUnmappedLogged) { _preExistingLogged++; LogUnmapped(e, kind, reason, mark, "ignored error " + _preExistingLogged + " (a built road's own shape)"); }
                        continue;
                    }
                    if (matched.Count == 0)
                    {
                        unexplained = true;
                        _unexplainedReasons.UnionWith(reason.Split(new[] { ", " }, StringSplitOptions.None));
                        _unmappedKind = kind;
                        if (_seeded.Count == 1)
                        {
                            CountRetryErrors(_seeded, reason, kind == "edge" ? "neighbour edge" : kind);
                            if (_retrying && _forcePreview.Count == 0 && located && InvalidShape("the game refused it: " + reason))
                                _forcedShapes.Note(_seeded[0], mark.GetValueOrDefault());
                        }
                        if (CensusPreview) continue;
                        _tally.Add(BlameHow.Unmapped, null);
                        LogUnmapped(e, kind, reason, mark);
                        continue;
                    }
                    if (matched.Count > 1) _retrySharesError = true;
                    if (blame.Own) _ownErrors.UnionWith(matched);
                    CountRetryErrors(matched, reason, kind == "edge" ? blame.Own ? "own edge" : "neighbour edge" : kind);
                    // Issue #78: the fold stays in the world if the piece is later forced (Applied).
                    if (_retrying && _forcePreview.Count == 0 && located
                        && reason.Split(new[] { ", " }, StringSplitOptions.None).Contains(Words(nameof(ErrorType.InvalidShape))))
                        foreach (RoadSubmission s in matched)
                        {
                            _forcedShapes.Note(s, mark.GetValueOrDefault());
                            if (CollectShapeEdges && !_shapeMarks.ContainsKey(s)) _shapeMarks.Add(s, mark.GetValueOrDefault());
                            if (kind == "edge" && blame.Own) _ownShapeErrors.Add(s);
                        }
                    float? nearest = null;
                    foreach (RoadSubmission s in matched)
                    {
                        if (!refused.TryGetValue(s, out HashSet<string>? set)) refused.Add(s, set = new HashSet<string>(StringComparer.Ordinal));
                        set.UnionWith(reason.Split(new[] { ", " }, StringSplitOptions.None));
                        if (CensusPreview) continue;
                        float? distance = located ? (float)ErrorBlame.DistanceToPiece(s, location.x, location.z) : (float?)null;
                        if (distance.HasValue) nearest = nearest.HasValue ? math.min(nearest.Value, distance.Value) : distance;
                        if (!_blameOf.ContainsKey(s)) _blameOf.Add(s, new Blame(located ? location : (float3?)null, kind, blame.How, distance));
                    }
                    if (!CensusPreview) _tally.Add(blame.How, nearest);
                }
            }
            foreach (KeyValuePair<RoadSubmission, HashSet<string>> pair in refused)
                result.Add(new RoadRefusal(pair.Key, "the game refused it: " + string.Join(", ", pair.Value.OrderBy(x => x, StringComparer.Ordinal))));
            return result;
        }

        // The kind of entity (edge, node, other) of the last error that named no road, for the flags file.
        private string _unmappedKind = "other";

        private static long Key(Entity e) => ((long)e.Version << 32) | (uint)e.Index;

        /// <summary>
        /// The preview as Core PreviewErrors needs it (ticket #84): every live temporary edge with its
        /// temporary nodes, whether it copies a built edge (Temp.m_Original), the batch road its seed
        /// names (Core SubmissionSeeds: the game's course split gives a road's k-th part its seed + k),
        /// its owner edge or owner definition (a course's side nets, CourseSplitSystem.AddCourse with
        /// AuxiliaryNet: Owner, OwnerDefinition with the main course's ends in m_Position and
        /// m_Rotation.xyz), and its ends and middle. A node that is not temporary links nothing.
        /// Components verified in Game.dll 1.6.4f1.
        /// </summary>
        private PreviewErrors Snapshot(HashSet<int>? generated)
        {
            var preview = new PreviewErrors(_seeded, HalfWidth, _forcedShapes);
            Census? census = CensusCollecting ? _census : null;
            SubmissionSeeds seeds = CurrentSeeds;
            _shapePreviewEdges.Clear();
            bool collectShape = CheckForcedCourse || CollectShapeEdges && (_shapeCandidate != null || !_tempErrors.IsEmptyIgnoreFilter);
            long builtNode = long.MinValue;
            using (NativeArray<Entity> edges = _tempEdges.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < edges.Length; i++)
                {
                    Entity e = edges[i];
                    Edge edge = EntityManager.GetComponentData<Edge>(e);
                    long start = NodeKey(edge.m_Start, preview, ref builtNode), end = NodeKey(edge.m_End, preview, ref builtNode);
                    float3 a = default, middle = default, d = default;
                    if (EntityManager.HasComponent<Curve>(e))
                    {
                        Bezier4x3 curve = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                        a = curve.a; middle = MathUtils.Position(curve, 0.5f); d = curve.d;
                    }
                    else
                    {
                        if (EntityManager.HasComponent<Node>(edge.m_Start)) a = EntityManager.GetComponentData<Node>(edge.m_Start).m_Position;
                        if (EntityManager.HasComponent<Node>(edge.m_End)) d = EntityManager.GetComponentData<Node>(edge.m_End).m_Position;
                        middle = (a + d) * 0.5f;
                    }
                    Temp temp = EntityManager.GetComponentData<Temp>(e);
                    var pe = new PreviewEdge(Key(e), start, end, Point(a), Point(middle), Point(d))
                    {
                        Copy = temp.m_Original != Entity.Null,
                        // Ticket #86: a copy with any Temp flag (Combine, Modify, Replace, ...) was changed by the game.
                        Changed = temp.m_Flags != 0,
                    };
                    if (EntityManager.HasComponent<PseudoRandomSeed>(e) && seeds.TryPiece(EntityManager.GetComponentData<PseudoRandomSeed>(e).m_Seed, out int index, out _) && index < _seeded.Count)
                        pe.SeedPiece = index;
                    if (EntityManager.HasComponent<Owner>(e))
                    {
                        Entity owner = EntityManager.GetComponentData<Owner>(e).m_Owner;
                        if (owner != Entity.Null && EntityManager.HasComponent<Edge>(owner)) pe.OwnerEdge = Key(owner);
                    }
                    if (EntityManager.HasComponent<OwnerDefinition>(e))
                    {
                        OwnerDefinition od = EntityManager.GetComponentData<OwnerDefinition>(e);
                        pe.OwnerStart = Point(od.m_Position);
                        pe.OwnerEnd = Point(od.m_Rotation.value.xyz);
                    }
                    if ((generated != null || census != null) && !pe.Copy && (temp.m_Flags & TempFlags.Delete) == 0
                        && pe.OwnerEdge < 0 && !pe.OwnerStart.HasValue && pe.SeedPiece >= 0)
                    {
                        if (collectShape && EntityManager.HasComponent<Curve>(e))
                        {
                            if (!_shapePreviewEdges.TryGetValue(pe.SeedPiece, out var entities))
                                _shapePreviewEdges.Add(pe.SeedPiece, entities = new List<Entity>());
                            entities.Add(e);
                        }
                        if (ErrorBlame.OnPiece(_seeded[pe.SeedPiece], pe.Middle.X, pe.Middle.Z))
                        {
                            generated?.Add(pe.SeedPiece);
                            if (census != null)
                            {
                                var piece = _seeded[pe.SeedPiece];
                                if (!census.PartEdges.TryGetValue(piece, out var entities))
                                    census.PartEdges.Add(piece, entities = new List<Entity>());
                                entities.Add(e);
                            }
                        }
                    }
                    preview.AddEdge(pe);
                }
            return preview;
        }

        private long NodeKey(Entity node, PreviewErrors preview, ref long builtNode)
        {
            if (node == Entity.Null || !EntityManager.HasComponent<Temp>(node) || !EntityManager.HasComponent<Node>(node)) return builtNode++;
            float3 p = EntityManager.GetComponentData<Node>(node).m_Position;
            long key = Key(node);
            preview.AddNode(key, p.x, p.z);
            return key;
        }

        private static RoadPoint Point(float3 p) => new RoadPoint(p.x, p.z);

        // Half the road's width, from its prefab (NetGeometryData.m_DefaultWidth); 4 m when unknown.
        private double HalfWidth(RoadSubmission s)
        {
            if (_halfWidths.TryGetValue(s.PrefabId, out double half)) return half;
            Entity prefab = Prefab(s.PrefabId);
            half = prefab != Entity.Null && EntityManager.HasComponent<NetGeometryData>(prefab) ? EntityManager.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth * 0.5 : 4.0;
            _halfWidths[s.PrefabId] = half;
            return half;
        }

        private readonly Dictionary<string, double> _halfWidths = new Dictionary<string, double>(StringComparer.Ordinal);

        // The first errors per Layer that named no road, described for the next investigation (ticket #84).
        private void LogUnmapped(Entity e, string kind, string reason, RoadPoint? mark, string? label = null)
        {
            if (label == null)
            {
                if (_unmappedLogged >= MaxUnmappedLogged) return;
                _unmappedLogged++;
            }
            try
            {
                var what = new StringBuilder(_what + " " + (label ?? "unmapped error " + _unmappedLogged) + ": " + reason + " on " + kind);
                if (EntityManager.HasComponent<Temp>(e))
                {
                    Temp t = EntityManager.GetComponentData<Temp>(e);
                    what.Append(t.m_Original != Entity.Null ? ", copy of a built " + (EntityManager.HasComponent<Edge>(t.m_Original) ? "edge" : EntityManager.HasComponent<Node>(t.m_Original) ? "node" : "entity") : ", new").Append(", temp flags ").Append(t.m_Flags);
                }
                if (EntityManager.HasComponent<PseudoRandomSeed>(e))
                {
                    ushort seed = EntityManager.GetComponentData<PseudoRandomSeed>(e).m_Seed;
                    what.Append(_seeds.TryPiece(seed, out int index, out int part) ? ", seed names piece " + index + " part " + part : ", seed outside the batch");
                }
                if (EntityManager.HasComponent<PrefabRef>(e)) what.Append(", prefab ").Append(EntityManager.GetComponentData<PrefabRef>(e).m_Prefab);
                what.Append(EntityManager.HasComponent<Owner>(e) ? ", has owner" : string.Empty).Append(EntityManager.HasComponent<OwnerDefinition>(e) ? ", has owner definition" : string.Empty);
                if (mark.HasValue)
                {
                    double best = _seeded.Count == 0 ? double.NaN : _seeded.Min(s => ErrorBlame.DistanceToPiece(s, mark.Value.X, mark.Value.Z));
                    what.Append(", mark ").Append(mark.Value.X.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)).Append(' ').Append(mark.Value.Z.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))
                        .Append(", nearest batch road ").Append(best.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)).Append(" m");
                }
                what.Append("; batch of ").Append(_seeded.Count);
                Import.ImportLog.Write(what.ToString());
            }
            catch (Exception ex) { Mod.Log.Warn("WorldEngine could not describe an unmapped error: " + ex.Message); }
        }

        private int _unmappedLogged;
        private int _preExistingLogged;
        private const int MaxUnmappedLogged = 25;

        private static float2 Xz(RoadPoint p) => new float2((float)p.X, (float)p.Z);

        // Error notification icons are owned by the entity in error and refer to an error prefab
        // carrying the error type (ValidationSystem, IconCommandSystem).
        // Also gives where each error icon sits (Icon.m_Location, Game.Notifications, verified in 1.6.4f1).
        private Dictionary<Entity, string> ErrorReasons(out Dictionary<Entity, float3> locations, Census? census = null)
        {
            var result = new Dictionary<Entity, string>();
            locations = new Dictionary<Entity, float3>();
            using (NativeArray<Owner> owners = _icons.ToComponentDataArray<Owner>(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = _icons.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            using (NativeArray<Icon> icons = _icons.ToComponentDataArray<Icon>(Allocator.Temp))
            {
                for (int i = 0; i < owners.Length; i++)
                {
                    if (!EntityManager.HasComponent<ToolErrorData>(prefabs[i].m_Prefab)) continue;
                    if (!locations.ContainsKey(owners[i].m_Owner)) locations.Add(owners[i].m_Owner, icons[i].m_Location);
                    string type = EntityManager.GetComponentData<ToolErrorData>(prefabs[i].m_Prefab).m_Error.ToString();
                    if (census != null)
                    {
                        if (!census.Icons.TryGetValue(owners[i].m_Owner, out var marks))
                            census.Icons.Add(owners[i].m_Owner, marks = new List<(string, float3)>());
                        marks.Add((type, icons[i].m_Location));
                    }
                    string name = Words(type);
                    result[owners[i].m_Owner] = result.TryGetValue(owners[i].m_Owner, out string? previous) && previous != name ? previous + ", " + name : name;
                }
            }
            return result;
        }

        // "TightCurve" -> "tight curve".
        private static string Words(string name)
        {
            var b = new StringBuilder(name.Length + 8);
            for (int i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i])) b.Append(' ');
                b.Append(char.ToLowerInvariant(name[i]));
            }
            return b.ToString();
        }
    }
}
