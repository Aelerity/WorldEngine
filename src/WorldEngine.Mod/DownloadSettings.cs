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
        [SettingsUISlider(min = 0, max = 64, step = 1, scalarMultiplier = 1, unit = Unit.kInteger)]
        public int CacheGiB { get; set; }

        public override void SetDefaults()
        {
            Server = OverpassServer.Automatic;
            CacheGiB = 0;
        }

        [SettingsUISection("Downloads", "Storage")]
        public string CacheUsage
        {
            get
            {
                long bytes = Mod.Retention?.UsedBytes ?? -1;
                if (bytes < 0) return "Measuring…";
                return bytes >= 1L << 30 ? $"{bytes / 1073741824d:0.00} GiB" : $"{bytes / 1048576d:0.#} MiB";
            }
        }

        internal long Capacity() => CacheGiB <= 0 ? long.MaxValue : Math.Min(64, CacheGiB) * (1L << 30);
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
                [s.GetOptionDescLocaleID(nameof(s.Server))] = "Automatic retries map queries with other Overpass operators if one fails. Choose one server to keep retries there. Place search and other data services are separate.",
                [s.GetEnumValueLocaleID(OverpassServer.Automatic)] = "Automatic (try other servers)",
                [s.GetEnumValueLocaleID(OverpassServer.PrivateCoffee)] = "Global (overpass.private.coffee)",
                [s.GetEnumValueLocaleID(OverpassServer.NorthAmerica)] = "Contiguous US (ovp.dresel.systems)",
                [s.GetEnumValueLocaleID(OverpassServer.Main)] = "Global (overpass-api.de)",
                [s.GetOptionLabelLocaleID(nameof(s.CacheUsage))] = "Cache used",
                [s.GetOptionDescLocaleID(nameof(s.CacheUsage))] = "Size of downloads on disk, measured at startup and after downloads finish.",
                [s.GetOptionLabelLocaleID(nameof(s.CacheGiB))] = "Cache limit in GiB (0 = unlimited)",
                [s.GetOptionDescLocaleID(nameof(s.CacheGiB))] = "Zero keeps all downloads. A limit removes the least recently used data after the next search or import. You may need to download those areas again."
            };
        }
    }
}
