using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>One tile of a larger area, as another mod asks for it. No editor state or saved options are changed by parsing it.</summary>
    public sealed class RegionTile
    {
        [DataContract]
        private sealed class Message
        {
            [DataMember] public string latitude = "";
            [DataMember] public string longitude = "";
            [DataMember] public string scale = "";
            [DataMember] public string layers = "";
        }

        private RegionTile(double latitude, double longitude, int scale, Layer[] layers)
        {
            Latitude = latitude;
            Longitude = longitude;
            ScalePercent = scale;
            Layers = Array.AsReadOnly(layers);
        }

        public double Latitude { get; }
        public double Longitude { get; }
        public int ScalePercent { get; }
        public IReadOnlyList<Layer> Layers { get; }

        public static RegionTile? Parse(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > 2048) return null;
            Message? data;
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                data = new DataContractJsonSerializer(typeof(Message)).ReadObject(stream) as Message;
            }
            catch (SerializationException) { return null; }
            catch (System.Xml.XmlException) { return null; }
            if (data == null || string.IsNullOrEmpty(data.layers) ||
                !PanelModel.HasPlace(new PanelInput { Latitude = data.latitude, Longitude = data.longitude })) return null;
            int scale = PanelModel.ScaleSteps.FirstOrDefault(step => PanelTexts.ScaleLabel(step) == data.scale);
            if (scale == 0) return null;
            var layers = new HashSet<Layer>();
            foreach (string id in data.layers.Split(','))
                if (!Enum.TryParse(id, out Layer layer) || layer.ToString() != id ||
                    !ImportPlan.ApplyOrder.Contains(layer) || !layers.Add(layer)) return null;
            return new RegionTile(Number(data.latitude), Number(data.longitude), scale,
                ImportPlan.ApplyOrder.Where(layers.Contains).ToArray());
        }

        private static double Number(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

        public bool Matches(PanelInput panel) => PanelModel.HasPlace(panel) && panel.ScalePercent == ScalePercent &&
            Number(panel.Latitude) == Latitude && Number(panel.Longitude) == Longitude;

        public ImportRequest Request(double mapSize) =>
            new ImportRequest(Latitude, Longitude, Layers, mapSize, ScalePercent / 100d);
    }
}
