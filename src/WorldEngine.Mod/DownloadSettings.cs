using System;
using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;
using WorldEngine.Core.Providers.OSM;

namespace WorldEngine.Mod
{
    [FileLocation("WorldEngine")]
    public sealed class DownloadSettings : ModSetting
    {
        public DownloadSettings(IMod mod) : base(mod) { SetDefaults(); }

        [SettingsUISection("Downloads", "Network")]
        public OverpassServer Server { get; set; }

        [SettingsUISection("Downloads", "Storage")]
        [SettingsUISlider(min = 1, max = 64, step = 1, scalarMultiplier = 1, unit = Unit.kInteger)]
        public int CacheGiB { get; set; }

        public override void SetDefaults()
        {
            Server = OverpassServer.PrivateCoffee;
            CacheGiB = 4;
        }

        internal long Capacity() => Math.Max(1, Math.Min(64, CacheGiB)) * 1024L * 1024 * 1024;
    }

    internal sealed class DownloadLocale : IDictionarySource
    {
        private readonly DownloadSettings _settings;
        public DownloadLocale(DownloadSettings settings) { _settings = settings; }
        public void Unload() { }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            var s = _settings;
            return new Dictionary<string, string>
            {
                [s.GetSettingsLocaleID()] = "World Engine",
                [s.GetOptionTabLocaleID("Downloads")] = "Downloads",
                [s.GetOptionGroupLocaleID("Network")] = "OpenStreetMap",
                [s.GetOptionGroupLocaleID("Storage")] = "Local storage",
                [s.GetOptionLabelLocaleID(nameof(s.Server))] = "Overpass server",
                [s.GetOptionDescLocaleID(nameof(s.Server))] = "Only this server receives Overpass queries for the next map. For maps outside the contiguous US, choose a global server. Place search and other data providers are separate.",
                [s.GetEnumValueLocaleID(OverpassServer.PrivateCoffee)] = "Global (overpass.private.coffee)",
                [s.GetEnumValueLocaleID(OverpassServer.NorthAmerica)] = "Contiguous US (ovp.dresel.systems)",
                [s.GetEnumValueLocaleID(OverpassServer.Main)] = "Global (overpass-api.de)",
                [s.GetOptionLabelLocaleID(nameof(s.CacheGiB))] = "Download cache limit (GiB)",
                [s.GetOptionDescLocaleID(nameof(s.CacheGiB))] = "Keep recently used map data between sessions. Older downloads are removed once searches and imports finish. Active downloads may temporarily exceed this limit."
            };
        }
    }
}
