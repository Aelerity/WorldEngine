using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Net;
using Game.Serialization;
using Game.Tools;
using Game.UI;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// Gives the built roads their source street names. CS2 joins connected edges of one kind into
    /// a street: an entity with <see cref="Aggregate"/> listing its edges (<see cref="AggregateElement"/>),
    /// each edge pointing back through <see cref="Aggregated"/>. The street's name is the custom
    /// name of that aggregate entity (<see cref="NameSystem.SetCustomName"/>; buildings take their
    /// address from it), and <see cref="NameSystem"/> saves its names with the map.
    /// </summary>
    /// <remarks>
    /// The game gives no handle from a road submission to the edges it built: later roads split
    /// earlier edges at new junctions and the game merges edges at existing nodes, so the edges are
    /// matched to submissions by position once all roads are built (<see cref="BuiltEdgeMatcher"/>:
    /// each stretch of an edge belongs to the planned curve it lies on).
    /// The game forms streets by the straightest continuation at each node, whatever the names, so
    /// a street can hold several source roads: <see cref="StreetNamer"/> picks its name (longest
    /// share, never a side street that only ends at it). Every street of road edges is the
    /// Import's unless it holds a road that was on the map before the Import (ticket-129,
    /// <see cref="RememberRoadsBeforeImport"/>; Core <see cref="ImportStreets{TStreet}"/>): an edge
    /// lying on no planned piece no longer leaves a street with the game's random name. The streets
    /// are read back <see cref="VerifyFrames"/> frames later and once more <see cref="LateCheckFrames"/>
    /// frames after all show their label; a street the game re-formed meanwhile is named again (at
    /// most <see cref="MaxPasses"/> passes), and the report gets what the game shows.
    /// Game.Net.AggregateSystem (1.6.4f1) keeps a street's aggregate entity, and so its custom name,
    /// when its edges are updated (ValidateAggregate), but gives edges it splits off a new aggregate
    /// (CreateAggregate) and deletes an aggregate merged into another (CombineAggregate), whose
    /// custom name NameSystem then drops.
    /// Splitting the game's streets to give each source road its own name is not done: the game
    /// rebuilds a street from its edges whenever one of them is updated, so such a split would not last.
    /// Runs in MainLoop after <c>AllowBarrier&lt;EndFrameBarrier&gt;</c>, because SetCustomName
    /// records its component changes in an EndFrameBarrier command buffer (the window the old
    /// pipeline's road naming used in the game).
    /// </remarks>
    public sealed partial class RoadNamingSystem : GameSystemBase
    {
        // Frames to wait after the last road was applied, so the game has formed its streets.
        private const int SettleFrames = 4;

        // Frames to wait after naming before reading the streets back, and how often a street the game
        // re-formed meanwhile (AggregateSystem rebuilds the streets of every updated edge) is named again.
        private const int VerifyFrames = 8;
        private const int MaxPasses = 3;

        // Once every street shows its label, frames to wait before one last read-back (ticket-129): a
        // street the game re-formed meanwhile (AggregateSystem gives the edges it splits off a new,
        // unnamed aggregate, and deletes the aggregate merged into another with its name) is named again.
        private const int LateCheckFrames = 120;

        /// <summary>
        /// The custom name given to a street none of whose roads has a name (ticket #117), so the game
        /// shows no label instead of a random street name. The game (Game.dll, checked 2026-11-14) offers no blank name:
        /// <see cref="NameSystem.SetCustomName"/> treats a null or white-space name as "remove the custom
        /// name", and <see cref="NameSystem.GetRenderedLabelName"/> then falls back to the aggregate
        /// prefab's RandomLocalization entry picked by the street's RandomLocalizationIndex (the random
        /// name). A zero-width space (U+200B) is not white space (char.IsWhiteSpace), so it is kept;
        /// Game.Rendering.AggregateMeshSystem lays the label out with TextMeshPro.GetTextInfo, and
        /// TextMeshPro gives U+200B no visible glyph (TMP_FontAsset.AddSynthesizedCharactersAndFaceMetrics
        /// adds an empty glyph for it to every font; TextMeshPro.GenerateTextMesh never marks it visible),
        /// so the label has no vertices. Building addresses on such a street read as the bare number.
        /// </summary>
        internal const string HiddenName = GameStreet.NoLabel;

        private EntityQuery _edges;
        private EntityQuery _roads;
        private RoadNamesPlan? _plan;
        private RoadsBeforeImport _before = RoadsBeforeImport.None;
        private int _wait;
        private int _passes;
        private bool _lateChecked;
        private readonly List<GameStreet> _streets = new List<GameStreet>();

        public bool IsBusy => _plan != null;

        /// <summary>The streets found for the plan's roads, with the name each took (null: none).</summary>
        public IReadOnlyList<GameStreet> Streets => _streets;

        /// <summary>Why naming failed as a whole, or null.</summary>
        public string? Failure { get; private set; }

        /// <summary>How many streets showed the name chosen for them when last read back.</summary>
        public int Named { get; private set; }

        /// <summary>How many streets of the Import showed no label when last read back.</summary>
        public int Unlabelled { get; private set; }

        /// <summary>How many streets of the Import showed one of the game's random names when last read back.</summary>
        public int WithGameName { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            _edges = GetEntityQuery(new EntityQueryDesc
            {
                // Roads only (Game.Net.Road): a path the Paths Layer joined to a street is not that street.
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<Aggregated>(), ComponentType.ReadOnly<Road>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
            _roads = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<Road>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() }
            });
        }

        /// <summary>
        /// Remembers the roads on the map before the Import's roads are built (ticket-129): a street
        /// holding one keeps the game's name unless one of the Import's roads in it has a name. Every
        /// other street of road edges found after the Import is the Import's, matched to a planned
        /// piece or not (the game moves, splits and rebuilds edges).
        /// </summary>
        public void RememberRoadsBeforeImport()
        {
            using (NativeArray<Curve> curves = _roads.ToComponentDataArray<Curve>(Allocator.Temp))
            {
                var before = new List<RoadPoint[]>(curves.Length);
                for (int i = 0; i < curves.Length; i++)
                {
                    Bezier4x3 b = curves[i].m_Bezier;
                    before.Add(new[] { new RoadPoint(b.a.x, b.a.z), new RoadPoint(b.b.x, b.b.z), new RoadPoint(b.c.x, b.c.z), new RoadPoint(b.d.x, b.d.z) });
                }
                _before = new RoadsBeforeImport(before);
            }
        }

        /// <summary>Starts naming the streets built from the plan's roads.</summary>
        public void Begin(RoadNamesPlan plan)
        {
            if (IsBusy) throw new InvalidOperationException("Road names are already being applied.");
            _plan = plan ?? throw new ArgumentNullException(nameof(plan));
            _streets.Clear();
            Failure = null;
            Named = 0; Unlabelled = 0; WithGameName = 0;
            _passes = 0;
            _lateChecked = false;
            _wait = SettleFrames;
        }

        /// <summary>Stops naming at once: the roads it would name belong to the map being left.</summary>
        public void Abandon()
        {
            if (_plan == null) return;
            _plan = null;
            Failure = "the Import was abandoned before the streets were named";
        }

        /// <summary>A map is about to load (GameSystemBase.OnGamePreload): nothing of the old plan is named on it.</summary>
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Abandon();
        }

        protected override void OnUpdate()
        {
            if (_plan == null || _wait-- > 0) return;
            bool done;
            try
            {
                done = NameStreets(_plan.Roads);
            }
            catch (Exception ex)
            {
                // Never fails a road or the Import: the names are reported as skipped.
                Mod.Log.Error("WorldEngine road naming failed: " + ex);
                Failure = ex.Message;
                done = true;
            }
            if (!done) return;
            Mod.Log.Info("WorldEngine road names: " + _streets.Count + " streets of the Import found: " + Named + " show their name, " + Unlabelled + " no label, "
                + WithGameName + " the game's random name; " + _passes + " naming passes");
            Import.ImportLog.Write("road names: " + _streets.Count + " streets of the Import found: " + Named + " show their name, " + Unlabelled + " no label, "
                + WithGameName + " the game's random name; " + _passes + " naming passes; " + _before.Count + " road edges were on the map before the Import");
            _plan = null;
        }

        /// <summary>
        /// One pass: reads the game's streets, and gives each the label <see cref="ImportStreets{TStreet}"/>
        /// chooses where it does not show it yet. True when every street already showed its label at the
        /// late check (or the last pass was used): <see cref="Streets"/> then holds what the game shows.
        /// </summary>
        private bool NameStreets(RoadsPlan roads)
        {
            NameSystem names = World.GetOrCreateSystemManaged<NameSystem>();
            IReadOnlyList<(Entity Street, GameStreet Game, string? Label)> streets = FindStreets(roads);

            var unnamed = streets.Where(s => s.Label != null && !(names.TryGetCustomName(s.Street, out string shown) && shown == s.Label)).ToList();
            if (unnamed.Count == 0 && !_lateChecked && _passes < MaxPasses)
            {
                // Everything shows its label: one last read-back a little later, in case the game re-formed a street meanwhile.
                _lateChecked = true;
                _wait = LateCheckFrames;
                return false;
            }
            if (unnamed.Count == 0 || _passes >= MaxPasses)
            {
                _streets.Clear();
                foreach ((Entity aggregate, GameStreet street, _) in streets)
                    _streets.Add(street.AsShown(names.TryGetCustomName(aggregate, out string shown) ? shown : null));
                Named = _streets.Count(s => s.Name != null && s.Shown == s.Name);
                Unlabelled = _streets.Count(s => s.Shown == null && !s.ShowsGameName);
                WithGameName = _streets.Count(s => s.ShowsGameName);
                if (unnamed.Count > 0)
                    Mod.Log.Warn("WorldEngine road names: " + unnamed.Count + " streets still do not show their label after " + _passes + " passes");
                return true;
            }

            _passes++;
            foreach ((Entity aggregate, _, string? label) in unnamed)
                names.SetCustomName(aggregate, label!);
            World.GetOrCreateSystemManaged<SerializerSystem>().SetDirty();
            _wait = VerifyFrames;
            return false;
        }

        // The game's live streets holding the Import's roads, each with the planned pieces its edges
        // lie on and the label to give it (Core ImportStreets decides).
        private IReadOnlyList<(Entity Street, GameStreet Game, string? Label)> FindStreets(RoadsPlan roads)
        {
            var streets = new ImportStreets<Entity>(roads, _before);
            using (NativeArray<Curve> curves = _edges.ToComponentDataArray<Curve>(Allocator.Temp))
            using (NativeArray<Aggregated> aggregated = _edges.ToComponentDataArray<Aggregated>(Allocator.Temp))
            {
                for (int i = 0; i < curves.Length; i++)
                {
                    Entity aggregate = aggregated[i].m_Aggregate;
                    if (aggregate == Entity.Null || !EntityManager.Exists(aggregate) || !EntityManager.HasComponent<Aggregate>(aggregate)
                        || EntityManager.HasComponent<Deleted>(aggregate)) continue;
                    streets.Add(aggregate, Polyline(curves[i].m_Bezier, curves[i].m_Length));
                }
            }
            return streets.Streets();
        }

        // The built edge as a polyline, a point about every 4 m (a stretch is credited to one piece).
        private static RoadPoint[] Polyline(Bezier4x3 curve, float length)
        {
            int count = math.clamp((int)math.ceil(length / 4f), 4, 128);
            var points = new RoadPoint[count + 1];
            for (int k = 0; k <= count; k++)
            {
                float3 p = MathUtils.Position(curve, k / (float)count);
                points[k] = new RoadPoint(p.x, p.z);
            }
            return points;
        }
    }
}
