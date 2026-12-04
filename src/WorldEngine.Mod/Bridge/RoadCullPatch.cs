using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Game.Simulation;
using HarmonyLib;
using Unity.Entities;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>
    /// The mod's one patch of game code (docs/adr/0002-road-cull-patch.md). The game's
    /// <c>TerrainSystem.CullForCascades</c> makes room in its terrain lane-section list for six
    /// sections per road entity (<c>m_RoadsGroup.CalculateEntityCountWithoutFiltering() * 6</c>),
    /// while its <c>CullRoadsJob</c> adds up to thirty per edge (two edge segments and up to four
    /// per end node, each up to three sections) through <c>AddNoResize</c>, which never grows or
    /// checks. A large imported network overruns the list and the game dies in a Burst job. This
    /// patch turns the six into thirty.
    /// </summary>
    /// <remarks>
    /// Fails safe: the method's code must hold the sizing exactly once (entity count, the
    /// constant 6, multiply), otherwise nothing is patched and an error is logged. When the code
    /// already multiplies by thirty (another mod such as Network Tools patched it), nothing is
    /// done. Technique adapted from CS2-NetworkTools <c>Tests/Utils/LaneCullRoom.cs</c> (MIT, see
    /// THIRD_PARTY_NOTICES.md).
    /// </remarks>
    public static class RoadCullPatch
    {
        /// <summary>The game version whose code the pattern was checked against.</summary>
        public const string VerifiedGameVersion = "1.6.4f1 (1097.158a)";

        /// <summary>Most lane sections one road edge adds in CullRoadsJob.</summary>
        public const int SectionsPerEdge = 30;

        private const int GameSectionsPerEdge = 6;
        private const string HarmonyId = "WorldEngine.RoadCullPatch";

        /// <summary>The first game version seen sizing the list itself (TerrainSystem.CullForCascades read from its Game.dll).</summary>
        public const string SelfSizingGameVersion = "1.7.0f1 (1452.d68f)";

        private static Harmony? _harmony;
        private static bool _gameSizesTheList;

        /// <summary>What happened when the patch was tried, for the log and the Import report.</summary>
        public static string Status { get; private set; } = "not tried";

        /// <summary>
        /// Patches the game, once for the session. Never throws; the outcome is in
        /// <see cref="Status"/> and <see cref="IsActive"/>.
        /// </summary>
        public static void Apply()
        {
            if (_harmony != null) return;
            try
            {
                MethodBase? cull = Cull();
                if (cull == null) { NotApplied("TerrainSystem.CullForCascades is gone"); return; }
                List<CodeInstruction> current = PatchProcessor.GetCurrentInstructions(cull);
                Sizing sizing = Find(current);
                // Game 1.7.0 (2 December 2026) no longer guesses: CullRoadsJob first counts the sections each chunk adds and a
                // ResizeLaneSectionsJob sizes the list for them, then the job fills it. Nothing to patch, and nothing to overrun.
                if (sizing.Sixes == 0 && sizing.Thirties == 0 && GameSizesTheList(current))
                {
                    _gameSizesTheList = true;
                    Status = "not needed: the game sizes its road-cull list itself (from game " + SelfSizingGameVersion + ")";
                    Mod.Log.Info("WorldEngine road-cull patch " + Status);
                    return;
                }
                if (sizing.Thirties == 1 && sizing.Sixes == 0)
                {
                    Status = "already active: another mod sizes the road-cull list for " + SectionsPerEdge + " sections per road (" + Owners(cull) + ")";
                    Mod.Log.Info("WorldEngine road-cull patch " + Status);
                    return;
                }
                if (sizing.Sixes != 1 || sizing.Thirties != 0)
                {
                    NotApplied("expected the sizing once, found " + sizing.Sixes + " x6 and " + sizing.Thirties + " x30");
                    return;
                }
                var harmony = new Harmony(HarmonyId);
                harmony.Patch(cull, transpiler: new HarmonyMethod(typeof(RoadCullPatch), nameof(Transpile)));
                _harmony = harmony;
                if (!IsActive())
                {
                    Remove();
                    NotApplied("the patched code does not size for " + SectionsPerEdge + " sections");
                    return;
                }
                Status = "applied (code verified on game " + VerifiedGameVersion + ")";
                Mod.Log.Info("WorldEngine road-cull patch " + Status);
            }
            catch (Exception ex)
            {
                NotApplied(ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// True when the game's code, as it runs now, sizes the list for thirty sections per road
        /// (this patch or another mod's). Reads the current code each call; never throws.
        /// </summary>
        public static bool IsActive()
        {
            try
            {
                if (_gameSizesTheList) return true;
                MethodBase? cull = Cull();
                if (cull == null) return false;
                Sizing sizing = Find(PatchProcessor.GetCurrentInstructions(cull));
                return sizing.Thirties == 1 && sizing.Sixes == 0;
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not read the road-cull sizing: " + ex.Message);
                return false;
            }
        }

        /// <summary>Removes this patch only (other mods' patches stay). Called when the mod is disposed.</summary>
        public static void Remove()
        {
            Harmony? harmony = _harmony;
            _harmony = null;
            if (harmony == null) return;
            try
            {
                MethodBase? cull = Cull();
                if (cull != null) harmony.Unpatch(cull, HarmonyPatchType.Transpiler, HarmonyId);
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine could not remove the road-cull patch: " + ex);
            }
        }

        // Turns the 6 into 30 in place, so a label on the instruction stays on it. Leaves the code
        // unchanged unless the sizing is there exactly once.
        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            Sizing sizing = Find(code);
            if (sizing.Sixes != 1 || sizing.Thirties != 0) return code;
            code[sizing.SixIndex].opcode = OpCodes.Ldc_I4;
            code[sizing.SixIndex].operand = SectionsPerEdge;
            return code;
        }

        private static MethodBase? Cull() => AccessTools.Method(typeof(TerrainSystem), "CullForCascades");

        private struct Sizing
        {
            public int Sixes;
            public int Thirties;
            public int SixIndex;
        }

        // Every "call EntityQuery.CalculateEntityCountWithoutFiltering(); ldc <n>; mul" in the code.
        private static Sizing Find(IList<CodeInstruction> code)
        {
            MethodInfo count = AccessTools.Method(typeof(EntityQuery), nameof(EntityQuery.CalculateEntityCountWithoutFiltering), Type.EmptyTypes)
                ?? throw new MissingMethodException("EntityQuery.CalculateEntityCountWithoutFiltering()");
            var sizing = new Sizing { SixIndex = -1 };
            for (int i = 0; i + 2 < code.Count; i++)
            {
                if (!code[i].Calls(count) || code[i + 2].opcode != OpCodes.Mul) continue;
                if (code[i + 1].LoadsConstant(GameSectionsPerEdge)) { sizing.Sixes++; sizing.SixIndex = i + 1; }
                else if (code[i + 1].LoadsConstant(SectionsPerEdge)) sizing.Thirties++;
            }
            return sizing;
        }

        // The game's own fix: the method sets up a ResizeLaneSectionsJob (a nested job type of TerrainSystem).
        private static bool GameSizesTheList(IEnumerable<CodeInstruction> code) =>
            code.Any(c => (c.operand is Type t && t.Name == "ResizeLaneSectionsJob")
                || (c.operand is MemberInfo m && m.DeclaringType != null && m.DeclaringType.Name == "ResizeLaneSectionsJob"));

        private static string Owners(MethodBase cull)
        {
            Patches? info = Harmony.GetPatchInfo(cull);
            return info == null || info.Owners.Count == 0 ? "no Harmony owner recorded" : "patched by " + string.Join(", ", info.Owners);
        }

        private static void NotApplied(string why)
        {
            Status = "not applied: game code changed (" + why + "); checked against game " + VerifiedGameVersion;
            Mod.Log.Error("road-cull patch not applied: game code changed. World Engine " + Status);
        }
    }
}
