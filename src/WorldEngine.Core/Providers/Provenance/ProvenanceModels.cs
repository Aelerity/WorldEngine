using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace WorldEngine.Core.Providers.Provenance
{
    public enum LicenseClass { Unknown, PublicDomain, Permissive, AttributionRequired, ShareAlike, Restricted }

    public sealed class LicenseDescriptor : IEquatable<LicenseDescriptor>
    {
        public LicenseDescriptor(string identifier, LicenseClass licenseClass, string reference, string requiredAttribution)
        {
            Identifier = Require(identifier, nameof(identifier));
            LicenseClass = licenseClass;
            Reference = reference ?? string.Empty;
            RequiredAttribution = requiredAttribution ?? string.Empty;
        }
        public string Identifier { get; }
        public LicenseClass LicenseClass { get; }
        public string Reference { get; }
        public string RequiredAttribution { get; }
        public string ToCanonicalMetadata() => "license.id=" + Escape(Identifier) + "\nlicense.class=" + LicenseClass + "\nlicense.reference=" + Escape(Reference) + "\nlicense.attribution=" + Escape(RequiredAttribution) + "\n";
        public bool Equals(LicenseDescriptor? other) => other != null && StringComparer.Ordinal.Equals(Identifier, other.Identifier) && LicenseClass == other.LicenseClass && StringComparer.Ordinal.Equals(Reference, other.Reference) && StringComparer.Ordinal.Equals(RequiredAttribution, other.RequiredAttribution);
        public override bool Equals(object? obj) => Equals(obj as LicenseDescriptor);
        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Identifier);
        private static string Require(string value, string name) { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Value is required.", name); return value.Trim(); }
        internal static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("=", "\\=");
    }

    public sealed class SourceProvenanceRecord
    {
        public SourceProvenanceRecord(string providerId, string datasetId, string datasetVersion, string stableResourceIdentity, string requestIdentity, string contentSha256, LicenseDescriptor license, string sourceVersionMetadata = "")
        {
            ProviderId = Require(providerId, nameof(providerId)); DatasetId = Require(datasetId, nameof(datasetId)); DatasetVersion = Require(datasetVersion, nameof(datasetVersion)); StableResourceIdentity = Require(stableResourceIdentity, nameof(stableResourceIdentity)); RequestIdentity = Require(requestIdentity, nameof(requestIdentity)); ContentSha256 = ValidateSha256(contentSha256); License = license ?? throw new ArgumentNullException(nameof(license)); SourceVersionMetadata = sourceVersionMetadata ?? string.Empty;
        }
        public string ProviderId { get; }
        public string DatasetId { get; }
        public string DatasetVersion { get; }
        public string StableResourceIdentity { get; }
        public string RequestIdentity { get; }
        public string ContentSha256 { get; }
        public LicenseDescriptor License { get; }
        public string SourceVersionMetadata { get; }
        public string StableKey => ProviderId + "|" + DatasetId + "|" + DatasetVersion + "|" + StableResourceIdentity + "|" + ContentSha256;
        public string ToCanonicalMetadata()
        {
            var b = new StringBuilder();
            b.Append("provider=").Append(LicenseDescriptor.Escape(ProviderId)).Append('\n');
            b.Append("dataset=").Append(LicenseDescriptor.Escape(DatasetId)).Append('\n');
            b.Append("datasetVersion=").Append(LicenseDescriptor.Escape(DatasetVersion)).Append('\n');
            b.Append("resource=").Append(LicenseDescriptor.Escape(StableResourceIdentity)).Append('\n');
            b.Append("requestIdentity=").Append(LicenseDescriptor.Escape(RequestIdentity)).Append('\n');
            b.Append("contentSha256=").Append(ContentSha256).Append('\n');
            b.Append("sourceVersionMetadata=").Append(LicenseDescriptor.Escape(SourceVersionMetadata)).Append('\n');
            b.Append(License.ToCanonicalMetadata()); return b.ToString();
        }
        private static string Require(string value, string name) { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Value is required.", name); return value.Trim(); }
        private static string ValidateSha256(string value) { if (value == null || value.Length != 64 || value.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("SHA-256 must be 64 hexadecimal characters.", nameof(value)); return value.ToUpperInvariant(); }
    }

    public sealed class AttributionSummary
    {
        public AttributionSummary(IReadOnlyList<SourceProvenanceRecord> sources, IReadOnlyList<LicenseDescriptor> licenses, IReadOnlyList<string> notices) { Sources = sources; Licenses = licenses; Notices = notices; }
        public IReadOnlyList<SourceProvenanceRecord> Sources { get; }
        public IReadOnlyList<LicenseDescriptor> Licenses { get; }
        public IReadOnlyList<string> Notices { get; }
        public string ToCanonicalMetadata()
        {
            var b = new StringBuilder("attribution.schema=worldengine.attribution.v1\n");
            for (var i = 0; i < Sources.Count; i++) b.Append("source[").Append(i.ToString(CultureInfo.InvariantCulture)).Append("]=").Append(LicenseDescriptor.Escape(Sources[i].StableKey)).Append('\n');
            for (var i = 0; i < Licenses.Count; i++) b.Append("license[").Append(i.ToString(CultureInfo.InvariantCulture)).Append("]=").Append(LicenseDescriptor.Escape(Licenses[i].Identifier)).Append('|').Append(Licenses[i].LicenseClass).Append('|').Append(LicenseDescriptor.Escape(Licenses[i].Reference)).Append('\n');
            for (var i = 0; i < Notices.Count; i++) b.Append("notice[").Append(i.ToString(CultureInfo.InvariantCulture)).Append("]=").Append(LicenseDescriptor.Escape(Notices[i])).Append('\n');
            return b.ToString();
        }
    }

    public sealed class AttributionAggregator
    {
        public AttributionSummary Aggregate(IEnumerable<SourceProvenanceRecord> records)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            var sources = records.GroupBy(r => r.StableKey, StringComparer.Ordinal).Select(g => g.First()).OrderBy(r => r.ProviderId, StringComparer.Ordinal).ThenBy(r => r.DatasetId, StringComparer.Ordinal).ThenBy(r => r.DatasetVersion, StringComparer.Ordinal).ThenBy(r => r.StableResourceIdentity, StringComparer.Ordinal).ThenBy(r => r.ContentSha256, StringComparer.Ordinal).ToArray();
            var licenses = sources.Select(r => r.License).GroupBy(l => l.Identifier + "\u001f" + l.LicenseClass + "\u001f" + l.Reference + "\u001f" + l.RequiredAttribution, StringComparer.Ordinal).Select(g => g.First()).OrderBy(l => l.Identifier, StringComparer.Ordinal).ThenBy(l => l.Reference, StringComparer.Ordinal).ToArray();
            var notices = licenses.Select(l => l.RequiredAttribution).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            return new AttributionSummary(sources, licenses, notices);
        }
    }
}
