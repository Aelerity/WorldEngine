using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>CS2 editor values in percent. The game uses these to generate weather curves.</summary>
    public readonly struct ClimateWeather
    {
        public ClimateWeather(double rainChance, double rainAmount, double cloudChance, double cloudAmount)
        {
            RainChance = rainChance;
            RainAmount = rainAmount;
            CloudChance = cloudChance;
            CloudAmount = cloudAmount;
        }

        public double RainChance { get; }
        public double RainAmount { get; }
        public double CloudChance { get; }
        public double CloudAmount { get; }

        public const double ReferenceRainMillimetres = 100d;

        /// <summary>
        /// Read one wet reference per built-in climate (highest rain chance times amount).
        /// Taking the median for each editor control gives each preset equal weight.
        /// </summary>
        public static ClimateWeather Calibrate(IEnumerable<IEnumerable<ClimateWeather>> builtInClimates)
        {
            var wet = builtInClimates.Select(seasons => seasons
                .Where(s => Usable(s.RainChance) && Usable(s.RainAmount) && Usable(s.CloudChance) && Usable(s.CloudAmount))
                .OrderByDescending(s => s.RainChance * s.RainAmount).FirstOrDefault())
                .Where(s => s.RainChance > 0d).ToArray();
            if (wet.Length == 0) throw new InvalidOperationException("No built-in climate has a usable wet season for calibration.");
            return new ClimateWeather(Median(s => s.RainChance), Median(s => s.RainAmount),
                Median(s => s.CloudChance), Median(s => s.CloudAmount));

            double Median(Func<ClimateWeather, double> get)
            {
                var values = wet.Select(get).OrderBy(value => value).ToArray();
                return (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2d;
            }
        }

        private static bool Usable(double value) => value > 0d && value <= 100d;
    }

    /// <summary>One calendar month as a CS2 season. Its weather is an approximation of the precipitation normal.</summary>
    public readonly struct ClimateSeason
    {
        internal ClimateSeason(ClimateMonth month, bool southernHemisphere, double diurnalRange, ClimateWeather wet)
        {
            Month = month.Month;
            Start = (Month - 1d) / 12d;
            // The observations are already in calendar order. Rotate only the stock season identity.
            TemplatePosition = (month.YearMidpoint + (southernHemisphere ? 0.5d : 0d)) % 1d;
            NightCelsius = ClampTemperature(month.TemperatureCelsius - diurnalRange / 2d);
            DayCelsius = ClampTemperature(month.TemperatureCelsius + diurnalRange / 2d);
            TemperatureDeviation = diurnalRange / 4d;

            // 100 mm/month maps to the median stock wet season. The response saturates towards twice that
            // value, with a quarter of the stock wet value retained as the cloud baseline in a dry month.
            double wetness = 2d * (month.PrecipitationMillimetres / (ClimateWeather.ReferenceRainMillimetres + month.PrecipitationMillimetres));
            Weather = new ClimateWeather(Percent(wet.RainChance * wetness), Percent(wet.RainAmount * wetness),
                Percent(wet.CloudChance * (0.25d + 0.75d * wetness)), Percent(wet.CloudAmount * (0.25d + 0.75d * wetness)));
        }

        public int Month { get; }
        public double Start { get; }
        public double TemplatePosition { get; }
        public double NightCelsius { get; }
        public double DayCelsius { get; }
        public double TemperatureDeviation { get; }
        public ClimateWeather Weather { get; }

        private static double Percent(double value) => Math.Min(100d, value);
        private static double ClampTemperature(double value) => Math.Max(-70d, Math.Min(70d, value));
    }
}
