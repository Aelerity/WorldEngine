using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WorldEngine.Core.Capabilities;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Vegetation
{
    public enum VegetationClass
    {
        Unknown = 0,
        Forest = 1,
        Woodland = 2,
        Grass = 3,
        Shrub = 4,
        Wetland = 5,
        Cropland = 6,
        Orchard = 7,
        UrbanVegetation = 8
    }

    public enum VegetationSourceFamily
    {
        OsmVector = 0,
        EsaWorldCoverRaster = 1,
        NlcdRaster = 2,
        UsTreeCanopyRaster = 3
    }

    public enum VegetationGeometryKind
    {
        Polygon = 0,
        RasterAggregate = 1
    }

    public enum VegetationRingRole
    {
        Outer = 0,
        Inner = 1
    }

    public enum VegetationRegionDisposition
    {
        AcceptedPrimary = 0,
        AcceptedDensityRefinement = 1,
        SplitByHigherAuthority = 2,
        DeferredConflict = 3,
        DeferredUnsupportedClass = 4,
        OutsideAoi = 5,
        InvalidSourceEvidence = 6,
        MetadataOnly = 7
    }

    public enum VegetationSourceDispositionKind
    {
        RepresentedPrimary = 0,
        RepresentedDensityRefinement = 1,
        SupersededByHigherAuthority = 2,
        DeferredConflict = 3,
        DeferredUnsupportedClass = 4,
        OutsideAoi = 5,
        Invalid = 6,
        SkippedByPolicy = 7
    }

    public enum VegetationPlanDisposition
    {
        PlannedGenericTreeScatter = 0,
        PlannedVegetationScatter = 1,
        DeferredNoCurrentPrefabCapability = 2,
        DeferredUnsupportedClass = 3,
        DeferredSourceConflict = 4,
        DeferredNoDensityAuthority = 5,
        MetadataOnly = 6
    }

    public enum VegetationSpeciesSemantics
    {
        Unknown = 0,
        GenericTreeOnly = 1
    }

    public sealed class VegetationTag
    {
        public VegetationTag(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Vegetation tag key is required.", nameof(key));
            Key = key.Trim();
            Value = value ?? string.Empty;
        }
        public string Key { get; }
        public string Value { get; }
    }

    public sealed class VegetationSourceReference
    {
        public VegetationSourceReference(VegetationSourceFamily family, string elementType, string stableSourceId)
        {
            Family = family;
            if (string.IsNullOrWhiteSpace(elementType)) throw new ArgumentException("Source element type is required.", nameof(elementType));
            if (string.IsNullOrWhiteSpace(stableSourceId)) throw new ArgumentException("Stable source ID is required.", nameof(stableSourceId));
            ElementType = elementType.Trim();
            StableSourceId = stableSourceId.Trim();
        }
        public VegetationSourceFamily Family { get; }
        public string ElementType { get; }
        public string StableSourceId { get; }
        public string Canonical => ((int)Family).ToString(CultureInfo.InvariantCulture) + ":" + ElementType + ":" + StableSourceId;
    }

    public sealed class VegetationSourceEvidence
    {
        private readonly VegetationSourceReference[] _lineage;
        private readonly VegetationTag[] _tags;

        public VegetationSourceEvidence(
            VegetationSourceFamily family,
            string providerId,
            string datasetId,
            string datasetVersion,
            int authorityRank,
            double? sourceResolutionMeters,
            IEnumerable<VegetationSourceReference> lineage,
            IEnumerable<VegetationTag>? tags = null)
        {
            if (string.IsNullOrWhiteSpace(providerId)) throw new ArgumentException("Provider ID is required.", nameof(providerId));
            if (string.IsNullOrWhiteSpace(datasetId)) throw new ArgumentException("Dataset ID is required.", nameof(datasetId));
            if (string.IsNullOrWhiteSpace(datasetVersion)) throw new ArgumentException("Dataset version is required.", nameof(datasetVersion));
            if (sourceResolutionMeters.HasValue && (!Finite(sourceResolutionMeters.Value) || sourceResolutionMeters.Value <= 0d)) throw new ArgumentOutOfRangeException(nameof(sourceResolutionMeters));
            Family = family;
            ProviderId = providerId.Trim();
            DatasetId = datasetId.Trim();
            DatasetVersion = datasetVersion.Trim();
            AuthorityRank = authorityRank;
            SourceResolutionMeters = sourceResolutionMeters;
            _lineage = (lineage ?? throw new ArgumentNullException(nameof(lineage))).OrderBy(x => x.Canonical, StringComparer.Ordinal).ToArray();
            if (_lineage.Length == 0) throw new ArgumentException("Positive source lineage is required.", nameof(lineage));
            if (_lineage.Select(x => x.Canonical).Distinct(StringComparer.Ordinal).Count() != _lineage.Length) throw new ArgumentException("Duplicate vegetation source lineage is invalid.", nameof(lineage));
            _tags = (tags ?? Array.Empty<VegetationTag>()).OrderBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => x.Value, StringComparer.Ordinal).ToArray();
        }

        public VegetationSourceFamily Family { get; }
        public string ProviderId { get; }
        public string DatasetId { get; }
        public string DatasetVersion { get; }
        public int AuthorityRank { get; }
        public double? SourceResolutionMeters { get; }
        public IReadOnlyList<VegetationSourceReference> Lineage => _lineage;
        public IReadOnlyList<VegetationTag> Tags => _tags;

        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("family=").Append((int)Family).Append('\n');
            b.Append("provider=").Append(E(ProviderId)).Append('\n');
            b.Append("dataset=").Append(E(DatasetId)).Append('\n');
            b.Append("datasetVersion=").Append(E(DatasetVersion)).Append('\n');
            b.Append("authorityRank=").Append(AuthorityRank.ToString(CultureInfo.InvariantCulture)).Append('\n');
            b.Append("resolution=").Append(SourceResolutionMeters.HasValue ? F(SourceResolutionMeters.Value) : "unknown").Append('\n');
            for (int i = 0; i < _lineage.Length; i++) b.Append("lineage[").Append(i).Append("]=").Append(E(_lineage[i].Canonical)).Append('\n');
            for (int i = 0; i < _tags.Length; i++) b.Append("tag[").Append(i).Append("]=").Append(E(_tags[i].Key)).Append('=').Append(E(_tags[i].Value)).Append('\n');
            return b.ToString();
        }

        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
        internal static string E(string value) => (value ?? string.Empty).Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("=", "\\=");
        internal static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    }

    public sealed class VegetationVertex
    {
        public VegetationVertex(Wgs84Coordinate wgs84, LocalCoordinate local)
        {
            Wgs84 = wgs84;
            Local = local;
        }
        public Wgs84Coordinate Wgs84 { get; }
        public LocalCoordinate Local { get; }
    }

    public sealed class VegetationRing
    {
        private readonly VegetationVertex[] _vertices;
        private readonly VegetationSourceReference[] _lineage;

        public VegetationRing(string stableId, VegetationRingRole role, IEnumerable<VegetationVertex> vertices, IEnumerable<VegetationSourceReference> lineage)
        {
            if (string.IsNullOrWhiteSpace(stableId)) throw new ArgumentException("Ring stable ID is required.", nameof(stableId));
            StableId = stableId.Trim();
            Role = role;
            _vertices = (vertices ?? throw new ArgumentNullException(nameof(vertices))).ToArray();
            if (_vertices.Length < 4) throw new ArgumentException("Vegetation ring requires at least four vertices including closure.", nameof(vertices));
            if (_vertices[0].Local != _vertices[_vertices.Length - 1].Local) throw new ArgumentException("Vegetation ring must be explicitly closed.", nameof(vertices));
            _lineage = (lineage ?? throw new ArgumentNullException(nameof(lineage))).OrderBy(x => x.Canonical, StringComparer.Ordinal).ToArray();
            if (_lineage.Length == 0) throw new ArgumentException("Vegetation ring source lineage is required.", nameof(lineage));
        }

        public string StableId { get; }
        public VegetationRingRole Role { get; }
        public IReadOnlyList<VegetationVertex> Vertices => _vertices;
        public IReadOnlyList<VegetationSourceReference> SourceLineage => _lineage;
    }

    public sealed class VegetationDensityEvidence
    {
        public VegetationDensityEvidence(bool sourceDerived, double normalizedDensity, string policyOrSource)
        {
            if (!Finite(normalizedDensity) || normalizedDensity < 0d || normalizedDensity > 1d) throw new ArgumentOutOfRangeException(nameof(normalizedDensity));
            if (string.IsNullOrWhiteSpace(policyOrSource)) throw new ArgumentException("Density evidence source/policy is required.", nameof(policyOrSource));
            SourceDerived = sourceDerived;
            NormalizedDensity = normalizedDensity;
            PolicyOrSource = policyOrSource.Trim();
        }
        public bool SourceDerived { get; }
        public double NormalizedDensity { get; }
        public string PolicyOrSource { get; }
        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }

    public sealed class VegetationCanopyEvidence
    {
        public VegetationCanopyEvidence(double normalizedCanopyFraction, string sourceIdentity)
        {
            if (double.IsNaN(normalizedCanopyFraction) || double.IsInfinity(normalizedCanopyFraction) || normalizedCanopyFraction < 0d || normalizedCanopyFraction > 1d) throw new ArgumentOutOfRangeException(nameof(normalizedCanopyFraction));
            if (string.IsNullOrWhiteSpace(sourceIdentity)) throw new ArgumentException("Canopy source identity is required.", nameof(sourceIdentity));
            NormalizedCanopyFraction = normalizedCanopyFraction;
            SourceIdentity = sourceIdentity.Trim();
        }
        public double NormalizedCanopyFraction { get; }
        public string SourceIdentity { get; }
    }

    public sealed class VegetationRegion
    {
        private readonly VegetationRing[] _rings;
        private readonly VegetationSourceEvidence[] _evidence;

        public VegetationRegion(
            string stableId,
            VegetationClass vegetationClass,
            VegetationGeometryKind geometryKind,
            IEnumerable<VegetationRing> rings,
            IEnumerable<VegetationSourceEvidence> sourceEvidence,
            VegetationRegionDisposition disposition,
            string reason,
            VegetationDensityEvidence? density = null,
            VegetationCanopyEvidence? canopy = null)
        {
            if (string.IsNullOrWhiteSpace(stableId)) throw new ArgumentException("Vegetation region stable ID is required.", nameof(stableId));
            StableId = stableId.Trim();
            VegetationClass = vegetationClass;
            GeometryKind = geometryKind;
            Disposition = disposition;
            Reason = reason ?? string.Empty;
            Density = density;
            Canopy = canopy;
            _rings = (rings ?? throw new ArgumentNullException(nameof(rings))).OrderBy(x => x.Role).ThenBy(x => x.StableId, StringComparer.Ordinal).ToArray();
            if (_rings.Length == 0 || !_rings.Any(x => x.Role == VegetationRingRole.Outer)) throw new ArgumentException("Vegetation region requires an outer ring.", nameof(rings));
            _evidence = (sourceEvidence ?? throw new ArgumentNullException(nameof(sourceEvidence))).OrderBy(x => x.ToCanonicalMetadata(), StringComparer.Ordinal).ToArray();
            if (_evidence.Length == 0) throw new ArgumentException("Vegetation region requires source evidence.", nameof(sourceEvidence));
            AreaSquareMeters = ComputeArea(_rings);
            if (!(AreaSquareMeters > 0d)) throw new ArgumentException("Vegetation region area must be positive.", nameof(rings));
            GeometryFingerprint = VegetationIdentity.Sha256(GeometryCanonical(_rings));
            CanonicalFingerprint = VegetationIdentity.Sha256(ToCanonicalMetadata());
        }

        public string StableId { get; }
        public VegetationClass VegetationClass { get; }
        public VegetationGeometryKind GeometryKind { get; }
        public VegetationRegionDisposition Disposition { get; }
        public string Reason { get; }
        public VegetationDensityEvidence? Density { get; }
        public VegetationCanopyEvidence? Canopy { get; }
        public double AreaSquareMeters { get; }
        public string GeometryFingerprint { get; }
        public string CanonicalFingerprint { get; }
        public IReadOnlyList<VegetationRing> Rings => _rings;
        public IReadOnlyList<VegetationSourceEvidence> SourceEvidence => _evidence;

        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("schema=vegetation-region/1\n");
            b.Append("stableId=").Append(VegetationSourceEvidence.E(StableId)).Append('\n');
            b.Append("class=").Append((int)VegetationClass).Append('\n');
            b.Append("geometryKind=").Append((int)GeometryKind).Append('\n');
            b.Append("disposition=").Append((int)Disposition).Append('\n');
            b.Append("reason=").Append(VegetationSourceEvidence.E(Reason)).Append('\n');
            b.Append("area=").Append(VegetationSourceEvidence.F(AreaSquareMeters)).Append('\n');
            if (Density != null)
            {
                b.Append("densitySourceDerived=").Append(Density.SourceDerived ? "true" : "false").Append('\n');
                b.Append("density=").Append(VegetationSourceEvidence.F(Density.NormalizedDensity)).Append('\n');
                b.Append("densityAuthority=").Append(VegetationSourceEvidence.E(Density.PolicyOrSource)).Append('\n');
            }
            else b.Append("density=unknown\n");
            if (Canopy != null)
            {
                b.Append("canopy=").Append(VegetationSourceEvidence.F(Canopy.NormalizedCanopyFraction)).Append('\n');
                b.Append("canopyAuthority=").Append(VegetationSourceEvidence.E(Canopy.SourceIdentity)).Append('\n');
            }
            else b.Append("canopy=unknown\n");
            b.Append(GeometryCanonical(_rings));
            for (int i = 0; i < _evidence.Length; i++) b.Append("evidence[").Append(i).Append("]{\n").Append(_evidence[i].ToCanonicalMetadata()).Append("}\n");
            return b.ToString();
        }

        public VegetationRegion WithDensity(VegetationDensityEvidence density, VegetationCanopyEvidence? canopy, IEnumerable<VegetationSourceEvidence> evidence)
            => new VegetationRegion(StableId, VegetationClass, GeometryKind, _rings, evidence, Disposition, Reason, density, canopy);

        public bool Contains(LocalCoordinate point)
        {
            bool insideOuter = false;
            for (int i = 0; i < _rings.Length; i++)
            {
                bool inside = PointInRing(point, _rings[i].Vertices);
                if (_rings[i].Role == VegetationRingRole.Outer && inside) insideOuter = true;
                if (_rings[i].Role == VegetationRingRole.Inner && inside) return false;
            }
            return insideOuter;
        }

        private static bool PointInRing(LocalCoordinate p, IReadOnlyList<VegetationVertex> ring)
        {
            bool inside = false;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
            {
                double xi = ring[i].Local.X, zi = ring[i].Local.Z;
                double xj = ring[j].Local.X, zj = ring[j].Local.Z;
                bool intersects = ((zi > p.Z) != (zj > p.Z)) && (p.X < (xj - xi) * (p.Z - zi) / ((zj - zi) == 0d ? double.Epsilon : (zj - zi)) + xi);
                if (intersects) inside = !inside;
            }
            return inside;
        }

        private static double ComputeArea(IEnumerable<VegetationRing> rings)
        {
            double area = 0d;
            foreach (VegetationRing ring in rings)
            {
                double a = Math.Abs(SignedArea(ring.Vertices));
                area += ring.Role == VegetationRingRole.Outer ? a : -a;
            }
            return Math.Max(0d, area);
        }

        private static double SignedArea(IReadOnlyList<VegetationVertex> vertices)
        {
            double sum = 0d;
            for (int i = 0; i < vertices.Count - 1; i++) sum += vertices[i].Local.X * vertices[i + 1].Local.Z - vertices[i + 1].Local.X * vertices[i].Local.Z;
            return 0.5d * sum;
        }

        private static string GeometryCanonical(IEnumerable<VegetationRing> rings)
        {
            StringBuilder b = new StringBuilder();
            int r = 0;
            foreach (VegetationRing ring in rings.OrderBy(x => x.Role).ThenBy(x => x.StableId, StringComparer.Ordinal))
            {
                b.Append("ring[").Append(r).Append("].id=").Append(VegetationSourceEvidence.E(ring.StableId)).Append('\n');
                b.Append("ring[").Append(r).Append("].role=").Append((int)ring.Role).Append('\n');
                for (int i = 0; i < ring.SourceLineage.Count; i++) b.Append("ring[").Append(r).Append("].source[").Append(i).Append("]=").Append(VegetationSourceEvidence.E(ring.SourceLineage[i].Canonical)).Append('\n');
                for (int i = 0; i < ring.Vertices.Count; i++)
                {
                    VegetationVertex v = ring.Vertices[i];
                    b.Append("ring[").Append(r).Append("].v[").Append(i).Append("]=")
                        .Append(VegetationSourceEvidence.F(v.Wgs84.LatitudeDegrees)).Append(',')
                        .Append(VegetationSourceEvidence.F(v.Wgs84.LongitudeDegrees)).Append(',')
                        .Append(VegetationSourceEvidence.F(v.Local.X)).Append(',')
                        .Append(VegetationSourceEvidence.F(v.Local.Z)).Append('\n');
                }
                r++;
            }
            return b.ToString();
        }
    }

    public sealed class VegetationSourceDisposition
    {
        public VegetationSourceDisposition(string sourceIdentity, VegetationSourceFamily family, VegetationSourceDispositionKind disposition, string reason)
        {
            if (string.IsNullOrWhiteSpace(sourceIdentity)) throw new ArgumentException("Source identity is required.", nameof(sourceIdentity));
            SourceIdentity = sourceIdentity.Trim();
            Family = family;
            Disposition = disposition;
            Reason = reason ?? string.Empty;
        }
        public string SourceIdentity { get; }
        public VegetationSourceFamily Family { get; }
        public VegetationSourceDispositionKind Disposition { get; }
        public string Reason { get; }
    }

    public sealed class VegetationModel
    {
        public const string SchemaVersion = "vegetation-region-model/1";
        private readonly VegetationRegion[] _regions;
        private readonly VegetationSourceDisposition[] _dispositions;

        public VegetationModel(MapCoordinateContext context, IEnumerable<VegetationRegion> regions, IEnumerable<VegetationSourceDisposition> dispositions)
            : this(ContextMetadata(context), ContextFingerprint(context), regions, dispositions) { }

        public VegetationModel(string coordinateContextCanonicalMetadata, string coordinateContextFingerprint, IEnumerable<VegetationRegion> regions, IEnumerable<VegetationSourceDisposition> dispositions)
        {
            if (string.IsNullOrWhiteSpace(coordinateContextCanonicalMetadata)) throw new ArgumentException("Coordinate context metadata is required.", nameof(coordinateContextCanonicalMetadata));
            if (!VegetationIdentity.IsSha256(coordinateContextFingerprint)) throw new ArgumentException("Coordinate context fingerprint must be SHA-256.", nameof(coordinateContextFingerprint));
            CoordinateContextCanonicalMetadata = coordinateContextCanonicalMetadata;
            CoordinateContextFingerprint = coordinateContextFingerprint;
            _regions = (regions ?? throw new ArgumentNullException(nameof(regions))).OrderBy(x => x.StableId, StringComparer.Ordinal).ToArray();
            if (_regions.Select(x => x.StableId).Distinct(StringComparer.Ordinal).Count() != _regions.Length) throw new ArgumentException("Duplicate vegetation region stable ID.", nameof(regions));
            _dispositions = (dispositions ?? throw new ArgumentNullException(nameof(dispositions))).OrderBy(x => x.SourceIdentity, StringComparer.Ordinal).ThenBy(x => x.Disposition).ToArray();
            CanonicalFingerprint = VegetationIdentity.Sha256(ToCanonicalMetadata());
        }

        private static string ContextMetadata(MapCoordinateContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            return context.ToCanonicalMetadata();
        }

        private static string ContextFingerprint(MapCoordinateContext context)
        {
            return VegetationIdentity.Sha256(ContextMetadata(context));
        }

        public string CoordinateContextCanonicalMetadata { get; }
        public string CoordinateContextFingerprint { get; }
        public IReadOnlyList<VegetationRegion> Regions => _regions;
        public IReadOnlyList<VegetationSourceDisposition> Dispositions => _dispositions;
        public string CanonicalFingerprint { get; }

        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("schema=").Append(SchemaVersion).Append('\n');
            b.Append("coordinateContextFingerprint=").Append(CoordinateContextFingerprint).Append('\n');
            b.Append("coordinateContext{\n").Append(CoordinateContextCanonicalMetadata).Append("}\n");
            for (int i = 0; i < _regions.Length; i++) b.Append("region[").Append(i).Append("]{\n").Append(_regions[i].ToCanonicalMetadata()).Append("}\n");
            for (int i = 0; i < _dispositions.Length; i++)
            {
                VegetationSourceDisposition d = _dispositions[i];
                b.Append("sourceDisposition[").Append(i).Append("]=")
                    .Append(VegetationSourceEvidence.E(d.SourceIdentity)).Append('|').Append((int)d.Family).Append('|').Append((int)d.Disposition).Append('|').Append(VegetationSourceEvidence.E(d.Reason)).Append('\n');
            }
            return b.ToString();
        }

        public static VegetationModel Merge(MapCoordinateContext context, IEnumerable<VegetationModel> models)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            string ctx = context.ToCanonicalMetadata();
            string hash = VegetationIdentity.Sha256(ctx);
            Dictionary<string, VegetationRegion> regions = new Dictionary<string, VegetationRegion>(StringComparer.Ordinal);
            List<VegetationSourceDisposition> dispositions = new List<VegetationSourceDisposition>();
            foreach (VegetationModel model in models ?? throw new ArgumentNullException(nameof(models)))
            {
                if (!StringComparer.Ordinal.Equals(model.CoordinateContextFingerprint, hash)) throw new InvalidOperationException("Vegetation models use different coordinate authority.");
                foreach (VegetationRegion region in model.Regions)
                {
                    if (regions.TryGetValue(region.StableId, out VegetationRegion? existing) && !StringComparer.Ordinal.Equals(existing.CanonicalFingerprint, region.CanonicalFingerprint)) throw new InvalidOperationException("Conflicting vegetation region stable ID.");
                    regions[region.StableId] = region;
                }
                dispositions.AddRange(model.Dispositions);
            }
            return new VegetationModel(ctx, hash, regions.Values, dispositions.GroupBy(x => x.SourceIdentity + "|" + (int)x.Family + "|" + (int)x.Disposition + "|" + x.Reason, StringComparer.Ordinal).Select(g => g.First()));
        }
    }

    public sealed class LandCoverRasterGrid
    {
        private readonly string[] _classes;
        public LandCoverRasterGrid(VegetationSourceEvidence sourceEvidence, double originLocalX, double originLocalZ, double cellSizeMeters, int width, int height, IEnumerable<string> classLabels)
        {
            SourceEvidence = sourceEvidence ?? throw new ArgumentNullException(nameof(sourceEvidence));
            if (sourceEvidence.Family == VegetationSourceFamily.UsTreeCanopyRaster) throw new ArgumentException("Tree canopy must use VegetationCanopyGrid.", nameof(sourceEvidence));
            if (!Finite(originLocalX) || !Finite(originLocalZ) || !Finite(cellSizeMeters) || cellSizeMeters <= 0d) throw new ArgumentOutOfRangeException(nameof(cellSizeMeters));
            if (width <= 0 || height <= 0 || (long)width * height > 100_000_000L) throw new ArgumentOutOfRangeException(nameof(width));
            OriginLocalX = originLocalX; OriginLocalZ = originLocalZ; CellSizeMeters = cellSizeMeters; Width = width; Height = height;
            _classes = (classLabels ?? throw new ArgumentNullException(nameof(classLabels))).ToArray();
            if (_classes.Length != width * height) throw new ArgumentException("Raster class count must equal width*height.", nameof(classLabels));
        }
        public VegetationSourceEvidence SourceEvidence { get; }
        public double OriginLocalX { get; }
        public double OriginLocalZ { get; }
        public double CellSizeMeters { get; }
        public int Width { get; }
        public int Height { get; }
        public string ClassLabel(int x, int y) => _classes[y * Width + x] ?? string.Empty;
        public LocalCoordinate CellCenter(int x, int y) => new LocalCoordinate(OriginLocalX + (x + 0.5d) * CellSizeMeters, OriginLocalZ + (y + 0.5d) * CellSizeMeters);
        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }

    public sealed class VegetationCanopyGrid
    {
        private readonly double?[] _values;
        public VegetationCanopyGrid(VegetationSourceEvidence sourceEvidence, double originLocalX, double originLocalZ, double cellSizeMeters, int width, int height, IEnumerable<double?> normalizedCanopyFractions)
        {
            SourceEvidence = sourceEvidence ?? throw new ArgumentNullException(nameof(sourceEvidence));
            if (sourceEvidence.Family != VegetationSourceFamily.UsTreeCanopyRaster) throw new ArgumentException("Canopy grid source family must be U.S. tree canopy.", nameof(sourceEvidence));
            if (!Finite(originLocalX) || !Finite(originLocalZ) || !Finite(cellSizeMeters) || cellSizeMeters <= 0d) throw new ArgumentOutOfRangeException(nameof(cellSizeMeters));
            if (width <= 0 || height <= 0 || (long)width * height > 100_000_000L) throw new ArgumentOutOfRangeException(nameof(width));
            OriginLocalX = originLocalX; OriginLocalZ = originLocalZ; CellSizeMeters = cellSizeMeters; Width = width; Height = height;
            _values = (normalizedCanopyFractions ?? throw new ArgumentNullException(nameof(normalizedCanopyFractions))).ToArray();
            if (_values.Length != width * height) throw new ArgumentException("Canopy value count must equal width*height.", nameof(normalizedCanopyFractions));
            for (int i = 0; i < _values.Length; i++)
            {
                var canopy = _values[i];
                if (!canopy.HasValue) continue;

                double value = canopy.GetValueOrDefault();
                if (!Finite(value) || value < 0d || value > 1d)
                {
                    throw new ArgumentOutOfRangeException(nameof(normalizedCanopyFractions));
                }
            }
        }
        public VegetationSourceEvidence SourceEvidence { get; }
        public double OriginLocalX { get; }
        public double OriginLocalZ { get; }
        public double CellSizeMeters { get; }
        public int Width { get; }
        public int Height { get; }
        public double? Value(int x, int y) => _values[y * Width + x];
        public LocalCoordinate CellCenter(int x, int y) => new LocalCoordinate(OriginLocalX + (x + 0.5d) * CellSizeMeters, OriginLocalZ + (y + 0.5d) * CellSizeMeters);
        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }

    public static class VegetationClassMapper
    {
        public const string PolicyVersion = "vegetation-class-mapping/1";

        public static bool TryMapOsm(IReadOnlyDictionary<string, string> tags, out VegetationClass vegetationClass)
        {
            if (tags == null) throw new ArgumentNullException(nameof(tags));
            string natural = Get(tags, "natural"), landuse = Get(tags, "landuse"), leisure = Get(tags, "leisure");
            if (natural == "wood") { vegetationClass = VegetationClass.Woodland; return true; }
            if (landuse == "forest") { vegetationClass = VegetationClass.Forest; return true; }
            if (landuse == "orchard") { vegetationClass = VegetationClass.Orchard; return true; }
            if (landuse == "meadow" || landuse == "grass" || natural == "grassland") { vegetationClass = VegetationClass.Grass; return true; }
            if (natural == "scrub") { vegetationClass = VegetationClass.Shrub; return true; }
            if (natural == "wetland") { vegetationClass = VegetationClass.Wetland; return true; }
            if (landuse == "farmland") { vegetationClass = VegetationClass.Cropland; return true; }
            if (leisure == "park") { vegetationClass = VegetationClass.UrbanVegetation; return true; }
            vegetationClass = VegetationClass.Unknown;
            return false;
        }

        public static bool TryMapRaster(VegetationSourceFamily family, string classLabel, out VegetationClass vegetationClass)
        {
            string label = Normalize(classLabel);
            if (family == VegetationSourceFamily.UsTreeCanopyRaster) { vegetationClass = VegetationClass.Unknown; return false; }
            if (label == "forest" || label == "tree-cover" || label == "trees") { vegetationClass = VegetationClass.Forest; return true; }
            if (label == "woodland") { vegetationClass = VegetationClass.Woodland; return true; }
            if (label == "grass" || label == "grassland" || label == "herbaceous" || label == "pasture") { vegetationClass = VegetationClass.Grass; return true; }
            if (label == "shrub" || label == "shrubland" || label == "scrub") { vegetationClass = VegetationClass.Shrub; return true; }
            if (label == "wetland" || label == "woody-wetland" || label == "herbaceous-wetland") { vegetationClass = VegetationClass.Wetland; return true; }
            if (label == "cropland" || label == "crops" || label == "cultivated") { vegetationClass = VegetationClass.Cropland; return true; }
            if (label == "orchard") { vegetationClass = VegetationClass.Orchard; return true; }
            if (label == "urban-vegetation" || label == "developed-open-space") { vegetationClass = VegetationClass.UrbanVegetation; return true; }
            vegetationClass = VegetationClass.Unknown;
            return false;
        }

        private static string Get(IReadOnlyDictionary<string, string> tags, string key) => tags.TryGetValue(key, out string? value) ? Normalize(value) : string.Empty;
        private static string Normalize(string value) => (value ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
    }

    public sealed class VegetationFusionPolicy
    {
        public const string DefaultVersion = "vegetation-source-fusion/1";
        public VegetationFusionPolicy(string version = DefaultVersion, int maximumRasterCells = 2_000_000)
        {
            if (string.IsNullOrWhiteSpace(version)) throw new ArgumentException("Fusion policy version is required.", nameof(version));
            if (maximumRasterCells <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRasterCells));
            Version = version.Trim(); MaximumRasterCells = maximumRasterCells;
        }
        public string Version { get; }
        public int MaximumRasterCells { get; }
    }

    public sealed class VegetationFusionResult
    {
        public VegetationFusionResult(VegetationModel model, int sourceRecords, int emittedRegions, int suppressedRasterCells, int conflictCells)
        { Model = model; SourceRecords = sourceRecords; EmittedRegions = emittedRegions; SuppressedRasterCells = suppressedRasterCells; ConflictCells = conflictCells; }
        public VegetationModel Model { get; }
        public int SourceRecords { get; }
        public int EmittedRegions { get; }
        public int SuppressedRasterCells { get; }
        public int ConflictCells { get; }
    }

    public static class VegetationFusionEngine
    {
        private sealed class CellChoice
        {
            public int X; public int Y; public VegetationClass Class; public VegetationSourceEvidence Source = null!; public LandCoverRasterGrid Grid = null!; public bool Conflict;
        }
        private sealed class Run
        {
            public int X0; public int X1; public int Y0; public int Y1; public VegetationClass Class; public VegetationSourceEvidence Source = null!;
        }

        public static VegetationFusionResult Fuse(MapCoordinateContext context, IEnumerable<VegetationRegion> vectorRegions, IEnumerable<LandCoverRasterGrid> rasterGrids, VegetationCanopyGrid? canopyGrid = null, VegetationFusionPolicy? policy = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            VegetationFusionPolicy p = policy ?? new VegetationFusionPolicy();
            List<VegetationRegion> vectors = (vectorRegions ?? Array.Empty<VegetationRegion>()).OrderByDescending(MaxAuthority).ThenBy(x => x.StableId, StringComparer.Ordinal).ToList();
            List<LandCoverRasterGrid> rasters = (rasterGrids ?? Array.Empty<LandCoverRasterGrid>()).OrderByDescending(x => x.SourceEvidence.AuthorityRank).ThenBy(x => x.SourceEvidence.ToCanonicalMetadata(), StringComparer.Ordinal).ToList();
            long cells = rasters.Sum(x => (long)x.Width * x.Height);
            if (cells > p.MaximumRasterCells) throw new InvalidOperationException("Vegetation raster fusion exceeds bounded cell policy.");

            List<VegetationSourceDisposition> dispositions = new List<VegetationSourceDisposition>();
            List<VegetationRegion> result = new List<VegetationRegion>();
            int suppressed = 0, conflicts = 0, sourceRecords = vectors.Sum(v => v.SourceEvidence.Count) + rasters.Count + (canopyGrid == null ? 0 : 1);

            foreach (VegetationRegion v in vectors)
            {
                VegetationRegion withCanopy = RefineCanopy(v, canopyGrid);
                result.Add(withCanopy);
                foreach (VegetationSourceEvidence e in v.SourceEvidence) dispositions.Add(new VegetationSourceDisposition(PrimaryIdentity(e), e.Family, VegetationSourceDispositionKind.RepresentedPrimary, "specific vector vegetation evidence retained as canonical primary"));
            }

            Dictionary<LandCoverRasterGrid, CellChoice?[]> selectedByGrid = new Dictionary<LandCoverRasterGrid, CellChoice?[]>();
            foreach (LandCoverRasterGrid grid in rasters)
            {
                CellChoice?[] selected = new CellChoice?[grid.Width * grid.Height];
                foreach (KeyValuePair<LandCoverRasterGrid, CellChoice?[]> prior in selectedByGrid)
                {
                    if (prior.Key.SourceEvidence.AuthorityRank < grid.SourceEvidence.AuthorityRank)
                        throw new InvalidOperationException("Vegetation raster fusion priority ordering is inconsistent.");
                }

                for (int y = 0; y < grid.Height; y++)
                {
                    for (int x = 0; x < grid.Width; x++)
                    {
                        LocalCoordinate center = grid.CellCenter(x, y);
                        if (!InsideAoi(context, center)) continue;
                        VegetationClass cls;
                        if (!VegetationClassMapper.TryMapRaster(grid.SourceEvidence.Family, grid.ClassLabel(x, y), out cls))
                        {
                            dispositions.Add(new VegetationSourceDisposition(CellIdentity(grid, x, y), grid.SourceEvidence.Family, VegetationSourceDispositionKind.DeferredUnsupportedClass, "raster class label is not mapped by current vegetation-class policy"));
                            continue;
                        }
                        VegetationRegion? vector = vectors.FirstOrDefault(v => RegionOverlapsCell(v, grid, x, y));
                        if (vector != null)
                        {
                            suppressed++;
                            dispositions.Add(new VegetationSourceDisposition(CellIdentity(grid, x, y), grid.SourceEvidence.Family, VegetationSourceDispositionKind.SupersededByHigherAuthority, "raster cell overlaps accepted higher-authority vector region " + vector.StableId + "; duplicate area stacking is forbidden"));
                            continue;
                        }

                        List<CellChoice> overlaps = FindSelectedRasterOverlaps(grid, x, y, selectedByGrid);
                        if (overlaps.Count > 0)
                        {
                            if (overlaps.Any(c => c.Conflict))
                            {
                                dispositions.Add(new VegetationSourceDisposition(CellIdentity(grid, x, y), grid.SourceEvidence.Family, VegetationSourceDispositionKind.DeferredConflict, "raster cell overlaps an unresolved higher/equal-authority conflict and cannot backfill disputed coverage"));
                                continue;
                            }

                            int priorAuthority = overlaps.Max(c => c.Source.AuthorityRank);
                            if (priorAuthority > grid.SourceEvidence.AuthorityRank)
                            {
                                suppressed++;
                                dispositions.Add(new VegetationSourceDisposition(CellIdentity(grid, x, y), grid.SourceEvidence.Family, VegetationSourceDispositionKind.SupersededByHigherAuthority, "raster cell overlaps already-selected higher-authority raster evidence; duplicate area stacking is forbidden"));
                                continue;
                            }

                            CellChoice[] conflicting = overlaps.Where(c => c.Source.AuthorityRank == grid.SourceEvidence.AuthorityRank && c.Class != cls).ToArray();
                            if (conflicting.Length > 0)
                            {
                                foreach (CellChoice prior in conflicting)
                                {
                                    prior.Conflict = true;
                                    dispositions.Add(new VegetationSourceDisposition(CellIdentity(prior.Grid, prior.X, prior.Y), prior.Source.Family, VegetationSourceDispositionKind.DeferredConflict, "equal-authority overlapping raster sources disagree on vegetation class"));
                                }
                                conflicts++;
                                dispositions.Add(new VegetationSourceDisposition(CellIdentity(grid, x, y), grid.SourceEvidence.Family, VegetationSourceDispositionKind.DeferredConflict, "equal-authority overlapping raster sources disagree on vegetation class"));
                                continue;
                            }

                            suppressed++;
                            dispositions.Add(new VegetationSourceDisposition(CellIdentity(grid, x, y), grid.SourceEvidence.Family, VegetationSourceDispositionKind.SupersededByHigherAuthority, "equal-authority duplicate raster coverage is resolved by deterministic source order and cannot stack"));
                            continue;
                        }

                        selected[y * grid.Width + x] = new CellChoice { X = x, Y = y, Class = cls, Source = grid.SourceEvidence, Grid = grid };
                    }
                }
                selectedByGrid.Add(grid, selected);
            }

            foreach (LandCoverRasterGrid grid in rasters)
            {
                CellChoice[] own = selectedByGrid[grid].Where(c => c != null && !c.Conflict).Select(c => c!).ToArray();
                foreach (Run run in Aggregate(grid, own))
                {
                    VegetationRegion region = RectangleRegion(context, grid, run, p.Version);
                    region = RefineCanopy(region, canopyGrid);
                    result.Add(region);
                }
                if (own.Length > 0) dispositions.Add(new VegetationSourceDisposition(PrimaryIdentity(grid.SourceEvidence), grid.SourceEvidence.Family, VegetationSourceDispositionKind.RepresentedPrimary, "raster source fused after vector priority and deterministic run aggregation"));
            }

            if (canopyGrid != null)
                dispositions.Add(new VegetationSourceDisposition(PrimaryIdentity(canopyGrid.SourceEvidence), canopyGrid.SourceEvidence.Family, VegetationSourceDispositionKind.RepresentedDensityRefinement, "canopy evidence refines density only and never emits duplicate vegetation geometry"));

            VegetationModel model = new VegetationModel(context, result.OrderBy(x => x.StableId, StringComparer.Ordinal), dispositions);
            return new VegetationFusionResult(model, sourceRecords, result.Count, suppressed, conflicts);
        }

        private static int MaxAuthority(VegetationRegion region) => region.SourceEvidence.Max(x => x.AuthorityRank);
        private static string PrimaryIdentity(VegetationSourceEvidence e) => e.Lineage[0].Canonical;
        private static string CellIdentity(LandCoverRasterGrid g, int x, int y) => PrimaryIdentity(g.SourceEvidence) + ":cell:" + x.ToString(CultureInfo.InvariantCulture) + ":" + y.ToString(CultureInfo.InvariantCulture);

        private static bool RegionOverlapsCell(VegetationRegion region, LandCoverRasterGrid grid, int x, int y)
        {
            double minX = grid.OriginLocalX + x * grid.CellSizeMeters;
            double maxX = minX + grid.CellSizeMeters;
            double minZ = grid.OriginLocalZ + y * grid.CellSizeMeters;
            double maxZ = minZ + grid.CellSizeMeters;
            LocalCoordinate[] corners =
            {
                new LocalCoordinate(minX, minZ), new LocalCoordinate(maxX, minZ),
                new LocalCoordinate(maxX, maxZ), new LocalCoordinate(minX, maxZ)
            };
            if (region.Contains(grid.CellCenter(x, y)) || corners.Any(region.Contains)) return true;

            foreach (VegetationRing ring in region.Rings)
            {
                foreach (VegetationVertex vertex in ring.Vertices)
                    if (vertex.Local.X > minX + 1e-9 && vertex.Local.X < maxX - 1e-9 && vertex.Local.Z > minZ + 1e-9 && vertex.Local.Z < maxZ - 1e-9) return true;

                for (int i = 0; i < ring.Vertices.Count - 1; i++)
                {
                    LocalCoordinate a = ring.Vertices[i].Local, b = ring.Vertices[i + 1].Local;
                    if (SegmentIntersectsRectangle(a, b, minX, maxX, minZ, maxZ)) return true;
                }
            }
            return false;
        }

        private static bool SegmentIntersectsRectangle(LocalCoordinate a, LocalCoordinate b, double minX, double maxX, double minZ, double maxZ)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z;
            double t0 = 0d, t1 = 1d;
            if (!Clip(-dx, a.X - minX, ref t0, ref t1)) return false;
            if (!Clip(dx, maxX - a.X, ref t0, ref t1)) return false;
            if (!Clip(-dz, a.Z - minZ, ref t0, ref t1)) return false;
            if (!Clip(dz, maxZ - a.Z, ref t0, ref t1)) return false;
            return t1 - t0 > 1e-9;
        }

        private static bool Clip(double p, double q, ref double t0, ref double t1)
        {
            if (Math.Abs(p) <= 1e-15) return q >= 0d;
            double r = q / p;
            if (p < 0d)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        private static List<CellChoice> FindSelectedRasterOverlaps(LandCoverRasterGrid candidateGrid, int candidateX, int candidateY, IReadOnlyDictionary<LandCoverRasterGrid, CellChoice?[]> selectedByGrid)
        {
            List<CellChoice> overlaps = new List<CellChoice>();
            double minX = candidateGrid.OriginLocalX + candidateX * candidateGrid.CellSizeMeters;
            double maxX = minX + candidateGrid.CellSizeMeters;
            double minZ = candidateGrid.OriginLocalZ + candidateY * candidateGrid.CellSizeMeters;
            double maxZ = minZ + candidateGrid.CellSizeMeters;

            foreach (KeyValuePair<LandCoverRasterGrid, CellChoice?[]> entry in selectedByGrid)
            {
                LandCoverRasterGrid priorGrid = entry.Key;
                int x0 = Math.Max(0, (int)Math.Floor((minX - priorGrid.OriginLocalX) / priorGrid.CellSizeMeters));
                int x1 = Math.Min(priorGrid.Width - 1, (int)Math.Ceiling((maxX - priorGrid.OriginLocalX) / priorGrid.CellSizeMeters) - 1);
                int y0 = Math.Max(0, (int)Math.Floor((minZ - priorGrid.OriginLocalZ) / priorGrid.CellSizeMeters));
                int y1 = Math.Min(priorGrid.Height - 1, (int)Math.Ceiling((maxZ - priorGrid.OriginLocalZ) / priorGrid.CellSizeMeters) - 1);
                if (x0 > x1 || y0 > y1) continue;

                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        CellChoice? prior = entry.Value[y * priorGrid.Width + x];
                        if (prior == null) continue;
                        double priorMinX = priorGrid.OriginLocalX + x * priorGrid.CellSizeMeters;
                        double priorMaxX = priorMinX + priorGrid.CellSizeMeters;
                        double priorMinZ = priorGrid.OriginLocalZ + y * priorGrid.CellSizeMeters;
                        double priorMaxZ = priorMinZ + priorGrid.CellSizeMeters;
                        if (Math.Min(maxX, priorMaxX) - Math.Max(minX, priorMinX) > 1e-9 && Math.Min(maxZ, priorMaxZ) - Math.Max(minZ, priorMinZ) > 1e-9)
                            overlaps.Add(prior);
                    }
                }
            }
            return overlaps;
        }

        private static bool InsideAoi(MapCoordinateContext context, LocalCoordinate point)
        {
            IReadOnlyList<LocalCoordinate> p = context.MapBoundaryLocal;
            bool sign = false, initialized = false;
            for (int i = 0; i < p.Count; i++)
            {
                LocalCoordinate a = p[i], b = p[(i + 1) % p.Count];
                double cross = (b.X - a.X) * (point.Z - a.Z) - (b.Z - a.Z) * (point.X - a.X);
                if (Math.Abs(cross) < 1e-8) continue;
                bool current = cross > 0d;
                if (!initialized) { sign = current; initialized = true; }
                else if (sign != current) return false;
            }
            return true;
        }

        private static IEnumerable<Run> Aggregate(LandCoverRasterGrid grid, IEnumerable<CellChoice> choices)
        {
            Dictionary<int, List<CellChoice>> byRow = choices.GroupBy(c => c.Y).ToDictionary(g => g.Key, g => g.OrderBy(c => c.X).ToList());
            List<Run> active = new List<Run>();
            List<Run> finished = new List<Run>();
            for (int y = 0; y < grid.Height; y++)
            {
                List<Run> rowRuns = new List<Run>();
                if (byRow.TryGetValue(y, out List<CellChoice> row))
                {
                    int i = 0;
                    while (i < row.Count)
                    {
                        CellChoice start = row[i]; int x0 = start.X, x1 = start.X; i++;
                        while (i < row.Count && row[i].X == x1 + 1 && row[i].Class == start.Class && ReferenceEquals(row[i].Source, start.Source)) { x1 = row[i].X; i++; }
                        rowRuns.Add(new Run { X0 = x0, X1 = x1, Y0 = y, Y1 = y, Class = start.Class, Source = start.Source });
                    }
                }
                List<Run> nextActive = new List<Run>();
                foreach (Run rr in rowRuns)
                {
                    Run? merge = active.FirstOrDefault(a => a.X0 == rr.X0 && a.X1 == rr.X1 && a.Class == rr.Class && ReferenceEquals(a.Source, rr.Source));
                    if (merge != null) { merge.Y1 = y; nextActive.Add(merge); active.Remove(merge); }
                    else nextActive.Add(rr);
                }
                finished.AddRange(active);
                active = nextActive;
            }
            finished.AddRange(active);
            return finished.OrderBy(r => r.Y0).ThenBy(r => r.X0).ThenBy(r => r.Class);
        }

        private static VegetationRegion RectangleRegion(MapCoordinateContext context, LandCoverRasterGrid grid, Run run, string policyVersion)
        {
            double x0 = grid.OriginLocalX + run.X0 * grid.CellSizeMeters;
            double x1 = grid.OriginLocalX + (run.X1 + 1) * grid.CellSizeMeters;
            double z0 = grid.OriginLocalZ + run.Y0 * grid.CellSizeMeters;
            double z1 = grid.OriginLocalZ + (run.Y1 + 1) * grid.CellSizeMeters;
            LocalCoordinate[] local = { new LocalCoordinate(x0, z0), new LocalCoordinate(x1, z0), new LocalCoordinate(x1, z1), new LocalCoordinate(x0, z1), new LocalCoordinate(x0, z0) };
            VegetationVertex[] vv = local.Select(x => new VegetationVertex(context.LocalToReal(x), x)).ToArray();
            VegetationSourceReference sourceRef = new VegetationSourceReference(grid.SourceEvidence.Family, "raster-aggregate", run.X0 + "," + run.Y0 + "-" + run.X1 + "," + run.Y1);
            VegetationRing ring = new VegetationRing("raster-ring:" + VegetationIdentity.Sha256(sourceRef.Canonical).Substring(0, 16), VegetationRingRole.Outer, vv, new[] { sourceRef });
            string stable = "veg:raster:" + VegetationIdentity.Sha256(grid.SourceEvidence.ToCanonicalMetadata() + "|" + run.X0 + "|" + run.Y0 + "|" + run.X1 + "|" + run.Y1 + "|" + (int)run.Class + "|" + policyVersion).Substring(0, 32);
            return new VegetationRegion(stable, run.Class, VegetationGeometryKind.RasterAggregate, new[] { ring }, new[] { grid.SourceEvidence }, VegetationRegionDisposition.AcceptedPrimary, "deterministic raster run aggregate after source fusion");
        }

        private static VegetationRegion RefineCanopy(VegetationRegion region, VegetationCanopyGrid? canopy)
        {
            if (canopy == null) return region;
            double sum = 0d; int count = 0;
            for (int y = 0; y < canopy.Height; y++) for (int x = 0; x < canopy.Width; x++)
            {
                double? v = canopy.Value(x, y); if (!v.HasValue) continue;
                if (region.Contains(canopy.CellCenter(x, y))) { sum += v.Value; count++; }
            }
            if (count == 0) return region;
            double average = sum / count;
            List<VegetationSourceEvidence> evidence = region.SourceEvidence.Concat(new[] { canopy.SourceEvidence }).ToList();
            return region.WithDensity(new VegetationDensityEvidence(true, average, "tree-canopy-density-refinement/1"), new VegetationCanopyEvidence(average, PrimaryIdentity(canopy.SourceEvidence)), evidence);
        }
    }

    public sealed class VegetationPrefabCapability
    {
        public VegetationPrefabCapability(string stablePrefabId, VegetationSpeciesSemantics speciesSemantics, bool genericTreeEligible)
        {
            if (string.IsNullOrWhiteSpace(stablePrefabId)) throw new ArgumentException("Stable PrefabID is required.", nameof(stablePrefabId));
            StablePrefabId = stablePrefabId.Trim(); SpeciesSemantics = speciesSemantics; GenericTreeEligible = genericTreeEligible;
        }
        public string StablePrefabId { get; }
        public VegetationSpeciesSemantics SpeciesSemantics { get; }
        public bool GenericTreeEligible { get; }
    }

    public sealed class VegetationPrefabCapabilitySet
    {
        private readonly VegetationPrefabCapability[] _capabilities;
        public const string PolicyVersion = "phase0-tree-capability-adapter/1";

        public VegetationPrefabCapabilitySet(string gameBuildIdentity, IEnumerable<VegetationPrefabCapability> capabilities)
        {
            if (string.IsNullOrWhiteSpace(gameBuildIdentity)) throw new ArgumentException("Game build identity is required.", nameof(gameBuildIdentity));
            GameBuildIdentity = gameBuildIdentity.Trim();
            _capabilities = capabilities.OrderBy(x => x.StablePrefabId, StringComparer.Ordinal).ToArray();
            Fingerprint = VegetationIdentity.Sha256(ToCanonicalMetadata());
        }
        public string GameBuildIdentity { get; }
        public IReadOnlyList<VegetationPrefabCapability> Capabilities => _capabilities;
        public string Fingerprint { get; }
        public bool HasGenericTreeCapability => _capabilities.Any(x => x.GenericTreeEligible);

        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("policy=").Append(PolicyVersion).Append('\n');
            b.Append("gameBuild=").Append(VegetationSourceEvidence.E(GameBuildIdentity)).Append('\n');
            for (int i = 0; i < _capabilities.Length; i++)
                b.Append("capability[").Append(i).Append("]=").Append(VegetationSourceEvidence.E(_capabilities[i].StablePrefabId)).Append('|').Append((int)_capabilities[i].SpeciesSemantics).Append('|').Append(_capabilities[i].GenericTreeEligible ? "true" : "false").Append('\n');
            return b.ToString();
        }
    }

    public sealed class VegetationPlanningSettings
    {
        public const string PolicyVersion = "vegetation-planning/1";
        public VegetationPlanningSettings(double defaultTreeDensity, double minimumSpacingMeters, double edgeBufferMeters, string exclusionPolicyVersion, string settingsIdentity = "default")
        {
            if (!Finite(defaultTreeDensity) || defaultTreeDensity < 0d || defaultTreeDensity > 1d) throw new ArgumentOutOfRangeException(nameof(defaultTreeDensity));
            if (!Finite(minimumSpacingMeters) || minimumSpacingMeters <= 0d) throw new ArgumentOutOfRangeException(nameof(minimumSpacingMeters));
            if (!Finite(edgeBufferMeters) || edgeBufferMeters < 0d) throw new ArgumentOutOfRangeException(nameof(edgeBufferMeters));
            if (string.IsNullOrWhiteSpace(exclusionPolicyVersion)) throw new ArgumentException("Exclusion policy version is required.", nameof(exclusionPolicyVersion));
            if (string.IsNullOrWhiteSpace(settingsIdentity)) throw new ArgumentException("Settings identity is required.", nameof(settingsIdentity));
            DefaultTreeDensity = defaultTreeDensity; MinimumSpacingMeters = minimumSpacingMeters; EdgeBufferMeters = edgeBufferMeters; ExclusionPolicyVersion = exclusionPolicyVersion.Trim(); SettingsIdentity = settingsIdentity.Trim();
        }
        public double DefaultTreeDensity { get; }
        public double MinimumSpacingMeters { get; }
        public double EdgeBufferMeters { get; }
        public string ExclusionPolicyVersion { get; }
        public string SettingsIdentity { get; }
        public string CanonicalIdentity => VegetationIdentity.Sha256("policy=" + PolicyVersion + "\ndensity=" + VegetationSourceEvidence.F(DefaultTreeDensity) + "\nspacing=" + VegetationSourceEvidence.F(MinimumSpacingMeters) + "\nedgeBuffer=" + VegetationSourceEvidence.F(EdgeBufferMeters) + "\nexclusion=" + VegetationSourceEvidence.E(ExclusionPolicyVersion) + "\nsettings=" + VegetationSourceEvidence.E(SettingsIdentity) + "\n");
        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }

    public sealed class VegetationExclusionAuthority
    {
        public VegetationExclusionAuthority(bool roads, bool rail, bool paths, bool water, bool buildings, bool hardSurfaces, bool utilityCorridors, string policyVersion)
        {
            if (string.IsNullOrWhiteSpace(policyVersion)) throw new ArgumentException("Exclusion policy version is required.", nameof(policyVersion));
            Roads = roads; Rail = rail; Paths = paths; Water = water; Buildings = buildings; HardSurfaces = hardSurfaces; UtilityCorridors = utilityCorridors; PolicyVersion = policyVersion.Trim();
        }
        public bool Roads { get; }
        public bool Rail { get; }
        public bool Paths { get; }
        public bool Water { get; }
        public bool Buildings { get; }
        public bool HardSurfaces { get; }
        public bool UtilityCorridors { get; }
        public string PolicyVersion { get; }
    }

    public sealed class VegetationPlanItem
    {
        public VegetationPlanItem(VegetationRegion region, VegetationPlanDisposition disposition, string reason, string scatterSeed, string capabilitySetFingerprint, string selectedPrefabSetIdentity, double normalizedDensity)
        {
            Region = region ?? throw new ArgumentNullException(nameof(region)); Disposition = disposition; Reason = reason ?? string.Empty; ScatterSeed = scatterSeed ?? string.Empty; CapabilitySetFingerprint = capabilitySetFingerprint ?? string.Empty; SelectedPrefabSetIdentity = selectedPrefabSetIdentity ?? string.Empty; NormalizedDensity = normalizedDensity;
        }
        public VegetationRegion Region { get; }
        public VegetationPlanDisposition Disposition { get; }
        public string Reason { get; }
        public string ScatterSeed { get; }
        public string CapabilitySetFingerprint { get; }
        public string SelectedPrefabSetIdentity { get; }
        public double NormalizedDensity { get; }
    }

    public sealed class VegetationPlan
    {
        private readonly VegetationPlanItem[] _items;
        public VegetationPlan(string rwmpIdentity, VegetationModel model, VegetationPrefabCapabilitySet capabilities, VegetationPlanningSettings settings, VegetationExclusionAuthority exclusions, IEnumerable<VegetationPlanItem> items)
        {
            if (!VegetationIdentity.IsSha256(rwmpIdentity)) throw new ArgumentException("RWMP/build identity must be SHA-256.", nameof(rwmpIdentity));
            RwmpIdentity = rwmpIdentity; ModelFingerprint = model?.CanonicalFingerprint ?? throw new ArgumentNullException(nameof(model)); CapabilitySetFingerprint = capabilities?.Fingerprint ?? throw new ArgumentNullException(nameof(capabilities)); SettingsIdentity = settings?.CanonicalIdentity ?? throw new ArgumentNullException(nameof(settings)); ExclusionPolicyVersion = exclusions?.PolicyVersion ?? throw new ArgumentNullException(nameof(exclusions));
            _items = (items ?? throw new ArgumentNullException(nameof(items))).OrderBy(x => x.Region.StableId, StringComparer.Ordinal).ToArray();
            if (_items.Select(x => x.Region.StableId).Distinct(StringComparer.Ordinal).Count() != _items.Length) throw new ArgumentException("Plan requires exactly one item per vegetation region.", nameof(items));
            PlanFingerprint = VegetationIdentity.Sha256(ToCanonicalMetadata());
        }
        public string RwmpIdentity { get; }
        public string ModelFingerprint { get; }
        public string CapabilitySetFingerprint { get; }
        public string SettingsIdentity { get; }
        public string ExclusionPolicyVersion { get; }
        public IReadOnlyList<VegetationPlanItem> Items => _items;
        public string PlanFingerprint { get; }
        public string ToCanonicalMetadata()
        {
            StringBuilder b = new StringBuilder();
            b.Append("policy=").Append(VegetationPlanningSettings.PolicyVersion).Append('\n');
            b.Append("rwmp=").Append(RwmpIdentity).Append('\n'); b.Append("model=").Append(ModelFingerprint).Append('\n'); b.Append("capabilities=").Append(CapabilitySetFingerprint).Append('\n'); b.Append("settings=").Append(SettingsIdentity).Append('\n'); b.Append("exclusion=").Append(VegetationSourceEvidence.E(ExclusionPolicyVersion)).Append('\n');
            for (int i = 0; i < _items.Length; i++)
            {
                VegetationPlanItem x = _items[i];
                b.Append("item[").Append(i).Append("]=").Append(VegetationSourceEvidence.E(x.Region.StableId)).Append('|').Append((int)x.Disposition).Append('|').Append(VegetationSourceEvidence.E(x.Reason)).Append('|').Append(x.ScatterSeed).Append('|').Append(x.CapabilitySetFingerprint).Append('|').Append(x.SelectedPrefabSetIdentity).Append('|').Append(VegetationSourceEvidence.F(x.NormalizedDensity)).Append('\n');
            }
            return b.ToString();
        }
    }

    public static class VegetationPlanBuilder
    {
        public static VegetationPlan Build(string rwmpIdentity, VegetationModel model, VegetationPrefabCapabilitySet capabilities, VegetationPlanningSettings settings, VegetationExclusionAuthority exclusions)
        {
            if (model == null) throw new ArgumentNullException(nameof(model)); if (capabilities == null) throw new ArgumentNullException(nameof(capabilities)); if (settings == null) throw new ArgumentNullException(nameof(settings)); if (exclusions == null) throw new ArgumentNullException(nameof(exclusions));
            string prefabSet = VegetationIdentity.Sha256(string.Join("\n", capabilities.Capabilities.Select(x => x.StablePrefabId).OrderBy(x => x, StringComparer.Ordinal)));
            List<VegetationPlanItem> items = new List<VegetationPlanItem>();
            foreach (VegetationRegion region in model.Regions)
            {
                double density = region.Density != null ? region.Density.NormalizedDensity : settings.DefaultTreeDensity;
                string seed = VegetationIdentity.Sha256(rwmpIdentity + "\n" + region.CanonicalFingerprint + "\n" + settings.CanonicalIdentity);
                VegetationPlanDisposition disposition; string reason; string selected = string.Empty;
                if (region.Disposition == VegetationRegionDisposition.DeferredConflict)
                { disposition = VegetationPlanDisposition.DeferredSourceConflict; reason = "source fusion conflict remains unresolved"; }
                else if (region.VegetationClass == VegetationClass.Unknown)
                { disposition = VegetationPlanDisposition.DeferredUnsupportedClass; reason = "canonical vegetation class is unknown"; }
                else if (TreeScatterClass(region.VegetationClass))
                {
                    if (capabilities.HasGenericTreeCapability) { disposition = VegetationPlanDisposition.PlannedGenericTreeScatter; reason = "current Phase-0 tree placement is proven; exact species semantics remain unknown"; selected = prefabSet; }
                    else { disposition = VegetationPlanDisposition.DeferredNoCurrentPrefabCapability; reason = "no current selectable generic tree PrefabID capability"; }
                }
                else
                {
                    disposition = VegetationPlanDisposition.MetadataOnly;
                    reason = "current accepted CS2 object evidence proves generic tree placement only; this vegetation class remains canonical metadata until a placeable object family is proven";
                    density = region.Density != null ? region.Density.NormalizedDensity : 0d;
                }
                items.Add(new VegetationPlanItem(region, disposition, reason, seed, capabilities.Fingerprint, selected, density));
            }
            return new VegetationPlan(rwmpIdentity, model, capabilities, settings, exclusions, items);
        }

        private static bool TreeScatterClass(VegetationClass c) => c == VegetationClass.Forest || c == VegetationClass.Woodland || c == VegetationClass.Orchard || c == VegetationClass.UrbanVegetation;
    }

    public static class VegetationGeometry
    {
        public static IReadOnlyList<VegetationVertex> ClipRingToAoi(MapCoordinateContext context, IEnumerable<Wgs84Coordinate> sourceVertices)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            List<LocalCoordinate> polygon = (sourceVertices ?? throw new ArgumentNullException(nameof(sourceVertices))).Select(context.RealToLocal).ToList();
            if (polygon.Count > 1 && polygon[0] == polygon[polygon.Count - 1]) polygon.RemoveAt(polygon.Count - 1);
            if (polygon.Count < 3) return Array.Empty<VegetationVertex>();
            IReadOnlyList<LocalCoordinate> clip = context.MapBoundaryLocal;
            for (int edge = 0; edge < clip.Count && polygon.Count > 0; edge++)
            {
                LocalCoordinate a = clip[edge], b = clip[(edge + 1) % clip.Count];
                List<LocalCoordinate> output = new List<LocalCoordinate>();
                LocalCoordinate s = polygon[polygon.Count - 1];
                bool sInside = InsideEdge(clip, a, b, s);
                foreach (LocalCoordinate e in polygon)
                {
                    bool eInside = InsideEdge(clip, a, b, e);
                    if (eInside)
                    {
                        if (!sInside) output.Add(Intersection(s, e, a, b));
                        output.Add(e);
                    }
                    else if (sInside) output.Add(Intersection(s, e, a, b));
                    s = e; sInside = eInside;
                }
                polygon = output;
            }
            if (polygon.Count < 3) return Array.Empty<VegetationVertex>();
            if (polygon[0] != polygon[polygon.Count - 1]) polygon.Add(polygon[0]);
            return polygon.Select(x => new VegetationVertex(context.LocalToReal(x), x)).ToArray();
        }

        private static bool InsideEdge(IReadOnlyList<LocalCoordinate> clip, LocalCoordinate a, LocalCoordinate b, LocalCoordinate p)
        {
            double orientation = 0d;
            for (int i = 0; i < clip.Count; i++)
            {
                LocalCoordinate c = clip[i], d = clip[(i + 1) % clip.Count];
                orientation += c.X * d.Z - d.X * c.Z;
            }
            double cross = (b.X - a.X) * (p.Z - a.Z) - (b.Z - a.Z) * (p.X - a.X);
            return orientation >= 0d ? cross >= -1e-8 : cross <= 1e-8;
        }

        private static LocalCoordinate Intersection(LocalCoordinate s, LocalCoordinate e, LocalCoordinate a, LocalCoordinate b)
        {
            double dx1 = e.X - s.X, dz1 = e.Z - s.Z, dx2 = b.X - a.X, dz2 = b.Z - a.Z;
            double den = dx1 * dz2 - dz1 * dx2;
            if (Math.Abs(den) < 1e-12) return e;
            double t = ((a.X - s.X) * dz2 - (a.Z - s.Z) * dx2) / den;
            t = Math.Max(0d, Math.Min(1d, t));
            return new LocalCoordinate(s.X + t * dx1, s.Z + t * dz1);
        }
    }

    public static class VegetationIdentity
    {
        public static string Sha256(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty));
                StringBuilder b = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) b.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
                return b.ToString();
            }
        }
        public static bool IsSha256(string value)
        {
            if (value == null || value.Length != 64) return false;
            for (int i = 0; i < value.Length; i++) if (!Uri.IsHexDigit(value[i])) return false;
            return true;
        }
    }
}
