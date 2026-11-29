using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Game.Common;
using Game.Prefabs;
using Game.Prefabs.Climate;
using Game.Simulation;
using Game.UI.Editor;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using WorldEngine.Mod.Import;
using SeasonInfo = Game.Simulation.ClimateSystem.SeasonInfo;

namespace WorldEngine.Mod.Bridge
{
    /// <summary>Applies a map-local climate through the Map Editor's prefab selection path.</summary>
    internal static class ClimateWriter
    {
        private static ClimateWeather? _weatherReference;

        public static ReportEntry TryWrite(World world, ClimatePlan plan)
        {
            try
            {
                return new ReportEntry(Outcome.Approximated, ClimatePlan.ReportFeature, Write(world, plan));
            }
            catch (Exception ex)
            {
                // The call boundary also catches missing public members when the game loads a different API.
                string reason = ex.GetBaseException().Message;
                ImportLog.Write("climate skipped reason=" + reason);
                return new ReportEntry(Outcome.Skipped, ClimatePlan.ReportFeature, reason);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string Write(World world, ClimatePlan plan)
        {
            PrefabSystem prefabs = world.GetExistingSystemManaged<PrefabSystem>()
                ?? throw new InvalidOperationException("PrefabSystem is unavailable.");
            ClimateSystem climate = world.GetExistingSystemManaged<ClimateSystem>()
                ?? throw new InvalidOperationException("ClimateSystem is unavailable.");
            ClimatePanelSystem panel = world.GetExistingSystemManaged<ClimatePanelSystem>()
                ?? throw new InvalidOperationException("The Map Editor ClimatePanelSystem is unavailable.");
            PlanetarySystem planet = world.GetExistingSystemManaged<PlanetarySystem>()
                ?? throw new InvalidOperationException("PlanetarySystem is unavailable.");

            // Game.dll 1.6.4f1: Duplicate calls the private setter after AddPrefab. It sets
            // ClimateSystem.currentClimate, marks the viewport dirty and rebuilds the inspector.
            var setter = typeof(ClimatePanelSystem).GetProperty(nameof(ClimatePanelSystem.currentClimate))?.GetSetMethod(true)
                ?? throw new MissingMethodException("ClimatePanelSystem.currentClimate private setter is unavailable.");
            var inspectedPrefab = typeof(ClimatePanelSystem).GetField("m_ClimatePrefab", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException("ClimatePanelSystem.m_ClimatePrefab is unavailable.");
            if (inspectedPrefab.GetValue(panel) is ClimatePrefab)
                throw new InvalidOperationException("The Climate panel is inspecting a separate prefab. Close that prefab inspector and retry the Climate Layer.");

            Entity previousEntity = climate.currentClimate;
            if (!prefabs.TryGetPrefab(previousEntity, out ClimatePrefab previous))
                throw new InvalidOperationException("ClimateSystem has no registered active ClimatePrefab to clone.");

            ClimatePrefab[] stock = StockClimates(world, prefabs);
            if (!_weatherReference.HasValue)
            {
                ClimateWeather wet = ClimateWeather.Calibrate(stock.Select(preset => preset.m_Seasons.Select(WeatherOf)));
                foreach (ClimatePrefab preset in stock)
                {
                    ImportLog.Write(FormattableString.Invariant($"climate stock prefab=\"{preset.name}\" latitude={preset.m_Latitude:R} longitude={preset.m_Longitude:R} seasonCount={preset.m_Seasons.Length}"));
                    foreach (SeasonInfo season in preset.m_Seasons.Where(season => season != null))
                        ImportLog.Write($"climate stock season prefab=\"{preset.name}\" " + SeasonValues(season));
                }
                ImportLog.Write(FormattableString.Invariant($"climate calibration referenceMm={ClimateWeather.ReferenceRainMillimetres:0} ") + WeatherValues(wet));
                _weatherReference = wet;
            }

            // Choose stable season identities from stock assets so a second import cannot rotate a
            // previous import's southern calendar again. The active climate supplies everything else.
            ClimatePrefab template = stock.OrderBy(preset => preset.m_Latitude < 0f)
                .ThenBy(preset => Math.Abs(preset.m_Seasons.Length - 4))
                .FirstOrDefault(preset => preset.m_Seasons.All(s => s?.m_Prefab != null && prefabs.TryGetEntity(s.m_Prefab, out _)))
                ?? throw new InvalidOperationException("No built-in climate has registered SeasonPrefabs for the editor.");
            _ = template.GetSeasonAndMidTime(0); // Initialize the game's season order for FindSeasonByTime.
            var seasons = plan.Seasons(_weatherReference.Value);
            SeasonInfo[] settings = seasons.Select(target =>
            {
                float position = (float)((target.TemplatePosition + (template.m_Latitude < 0f ? 0.5d : 0d)) % 1d);
                return CreateSeason(target, template.FindSeasonByTime(position).Item1);
            }).ToArray();

            float oldLatitude = planet.latitude, oldLongitude = planet.longitude;
            double2 oldSunLimit = planet.sunLimit;
            var clone = (ClimatePrefab)previous.Clone("WorldEngine Climate " + Guid.NewGuid().ToString("N"));
            if (clone == null || ReferenceEquals(clone, previous) || clone.isReadOnly || clone.asset != null)
                throw new InvalidOperationException("PrefabBase.Clone did not return an editable map-local ClimatePrefab.");
            try
            {
                clone.m_Latitude = (float)plan.Centre.LatitudeDegrees;
                clone.m_Longitude = (float)plan.Centre.LongitudeDegrees;
                clone.m_Seasons = settings;
                clone.RebuildCurves();
                if (!prefabs.AddPrefab(clone) || !prefabs.TryGetEntity(clone, out Entity registered))
                    throw new InvalidOperationException("PrefabSystem could not register the map-local ClimatePrefab.");

                setter.Invoke(panel, new object[] { clone });
                // The editor's OnValueChanged updates these public properties separately from selection.
                planet.latitude = clone.m_Latitude;
                planet.longitude = clone.m_Longitude;
                planet.sunLimit = clone.sunLimitRadians;

                Entity active = climate.currentClimate;
                if (active != registered || !prefabs.TryGetPrefab(active, out ClimatePrefab actual)
                    || !ReferenceEquals(actual, clone) || !ReferenceEquals(panel.currentClimate, actual)
                    || planet.latitude != actual.m_Latitude || planet.longitude != actual.m_Longitude)
                    throw new InvalidOperationException("ClimateSystem, the editor panel and PlanetarySystem disagree after selecting the clone.");

                ImportLog.Write(FormattableString.Invariant($"climate read-back prefab=\"{actual.name}\" latitude={actual.m_Latitude:R} longitude={actual.m_Longitude:R} planetaryLatitude={planet.latitude:R} planetaryLongitude={planet.longitude:R} sunLimitRadians={planet.sunLimit.x:R},{planet.sunLimit.y:R} seasonCount={actual.m_Seasons.Length} seasonTemplate=\"{template.name}\""));
                for (int i = 0; i < plan.Months.Count; i++)
                {
                    ClimateMonth month = plan.Months[i];
                    ClimateSystem.ClimateSample sample = climate.SampleClimate(actual, (float)month.YearMidpoint);
                    ImportLog.Write(FormattableString.Invariant($"climate read-back season month={month.Month:00} ") + SeasonValues(actual.m_Seasons[i]));
                    ImportLog.Write(FormattableString.Invariant($"climate read-back midpoint month={month.Month:00} yearPosition={month.YearMidpoint:0.0000} temperatureC={sample.temperature:0.00} precipitation={sample.precipitation:0.000} cloudiness={sample.cloudiness:0.000}"));
                }
                string written = string.Join(" | ", actual.m_Seasons.Select((season, i) =>
                    FormattableString.Invariant($"{i + 1:00} start={season.m_StartTime:0.0000} day/night={season.m_TempNightDay.y:0.0}/{season.m_TempNightDay.x:0.0} °C rain chance={season.m_PrecipitationChance:0.0}%")));
                return ClimatePlan.ApproximationReason + " · " + plan.Summary() + " · Wrote " + written;
            }
            catch (Exception writeError)
            {
                try
                {
                    planet.latitude = oldLatitude;
                    planet.longitude = oldLongitude;
                    planet.sunLimit = oldSunLimit;
                    if (climate.currentClimate != previousEntity)
                    {
                        try { setter.Invoke(panel, new object[] { previous }); }
                        catch
                        {
                            // The public setter can restore the active climate if the editor refresh failed.
                            if (climate.currentClimate != previousEntity) climate.currentClimate = previousEntity;
                            throw;
                        }
                    }
                }
                catch (Exception rollback)
                {
                    throw new InvalidOperationException(writeError.GetBaseException().Message
                        + " Climate rollback also failed: " + rollback.GetBaseException().Message);
                }
                finally
                {
                    if (climate.currentClimate == previousEntity && prefabs.TryGetEntity(clone, out _) && !prefabs.RemovePrefab(clone))
                        ImportLog.Write("climate rollback could not unregister the unused clone " + clone.name);
                }
                throw;
            }
        }

        private static ClimatePrefab[] StockClimates(World world, PrefabSystem prefabs)
        {
            using EntityQuery query = world.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ClimateData>(), ComponentType.ReadOnly<PrefabData>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            return entities.ToArray()
                .Select(entity => prefabs.TryGetPrefab(entity, out ClimatePrefab prefab) ? prefab : null)
                .OfType<ClimatePrefab>().Where(prefab => prefab.isBuiltin && prefab.m_Seasons?.Length > 0)
                .OrderBy(prefab => prefab.name, StringComparer.Ordinal).ToArray();
        }

        private static SeasonInfo CreateSeason(ClimateSeason target, SeasonInfo template)
        {
            ClimateWeather weather = target.Weather;
            return new SeasonInfo
            {
                m_Prefab = template.m_Prefab,
                m_StartTime = (float)target.Start,
                m_TempNightDay = new float2((float)target.NightCelsius, (float)target.DayCelsius),
                m_TempDeviationNightDay = new float2((float)target.TemperatureDeviation, (float)target.TemperatureDeviation),
                m_PrecipitationChance = (float)weather.RainChance,
                m_PrecipitationAmount = (float)weather.RainAmount,
                m_PrecipitationAmountDeviation = AmountDeviation(weather.RainAmount, template.m_PrecipitationAmountDeviation),
                m_CloudChance = (float)weather.CloudChance,
                m_CloudAmount = (float)weather.CloudAmount,
                m_CloudAmountDeviation = AmountDeviation(weather.CloudAmount, template.m_CloudAmountDeviation),
                m_Turbulence = template.m_Turbulence,
                m_AuroraAmount = template.m_AuroraAmount,
                m_AuroraChance = template.m_AuroraChance
            };
        }

        private static float AmountDeviation(double amount, float stockDeviation) =>
            stockDeviation >= 1f && stockDeviation <= 100f ? (float)Math.Max(1d, Math.Min(stockDeviation, amount / 2d)) : 1f;

        private static ClimateWeather WeatherOf(SeasonInfo season) => season == null ? default : new ClimateWeather(
            season.m_PrecipitationChance, season.m_PrecipitationAmount, season.m_CloudChance, season.m_CloudAmount);

        private static string WeatherValues(ClimateWeather weather) => FormattableString.Invariant(
            $"precipitationChance={weather.RainChance:0.0} precipitationAmount={weather.RainAmount:0.0} cloudChance={weather.CloudChance:0.0} cloudAmount={weather.CloudAmount:0.0}");

        private static string SeasonValues(SeasonInfo season) => FormattableString.Invariant(
            $"seasonPrefab=\"{season.m_Prefab?.name}\" start={season.m_StartTime:0.0000} dayC={season.m_TempNightDay.y:0.0} nightC={season.m_TempNightDay.x:0.0} dayDeviationC={season.m_TempDeviationNightDay.y:0.0} nightDeviationC={season.m_TempDeviationNightDay.x:0.0} precipitationAmountDeviation={season.m_PrecipitationAmountDeviation:0.0} cloudAmountDeviation={season.m_CloudAmountDeviation:0.0} ")
            + WeatherValues(WeatherOf(season));
    }
}
