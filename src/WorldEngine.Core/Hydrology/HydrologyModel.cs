using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Hydrology
{
    public enum HydrologyFeatureClass { Ocean, Lake, Reservoir, River, Stream, Canal, Coastline, RiverBoundaryInflow, RiverBoundaryOutflow, SeaBoundary, StandingWaterOther }
    public enum HydrologyGeometryKind { Line, Polygon }
    public enum HydrologyRingRole { Outer, Inner }
    public enum HydrologyBoundarySide { None, West, East, South, North }
    public enum HydrologyBoundaryRole { Unresolved, Inflow, Outflow, Sea }
    public enum HydrologyFlowDirection { Unresolved }
    public enum HydrologySourceElementType { Node, Way, Relation }
    public enum HydrologySourceDispositionKind { Represented, SkippedByPolicy, Unsupported, Invalid }

    public sealed class HydrologyTag : IEquatable<HydrologyTag>
    {
        public HydrologyTag(string key, string value) { Key = Required(key, nameof(key)); Value = value ?? string.Empty; }
        public string Key { get; }
        public string Value { get; }
        public bool Equals(HydrologyTag? other) => other != null && StringComparer.Ordinal.Equals(Key, other.Key) && StringComparer.Ordinal.Equals(Value, other.Value);
        public override bool Equals(object? obj) => Equals(obj as HydrologyTag);
        public override int GetHashCode() => (StringComparer.Ordinal.GetHashCode(Key) * 397) ^ StringComparer.Ordinal.GetHashCode(Value);
        private static string Required(string s, string n) { if (string.IsNullOrWhiteSpace(s)) throw new ArgumentException("Value is required.", n); return s; }
    }

    public sealed class HydrologySourceReference : IComparable<HydrologySourceReference>, IEquatable<HydrologySourceReference>
    {
        public HydrologySourceReference(HydrologySourceElementType type, long id)
        { if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id)); Type = type; Id = id; }
        public HydrologySourceElementType Type { get; }
        public long Id { get; }
        public int CompareTo(HydrologySourceReference? other) { if (other == null) return 1; int c = Type.CompareTo(other.Type); return c != 0 ? c : Id.CompareTo(other.Id); }
        public bool Equals(HydrologySourceReference? other) => other != null && Type == other.Type && Id == other.Id;
        public override bool Equals(object? obj) => Equals(obj as HydrologySourceReference);
        public override int GetHashCode() => ((int)Type * 397) ^ Id.GetHashCode();
        public override string ToString() => Type.ToString().ToLowerInvariant() + ":" + Id.ToString(CultureInfo.InvariantCulture);
    }

    public sealed class HydrologyVertex
    {
        public HydrologyVertex(string stableId, long? sourceNodeId, Wgs84Coordinate wgs84, LocalCoordinate local, Cs2HorizontalCoordinate cs2, bool syntheticBoundary, HydrologyBoundarySide boundarySide = HydrologyBoundarySide.None, HydrologyBoundaryRole boundaryRole = HydrologyBoundaryRole.Unresolved)
        {
            if (string.IsNullOrWhiteSpace(stableId)) throw new ArgumentException("Stable vertex ID is required.", nameof(stableId));
            if (sourceNodeId.HasValue && sourceNodeId.Value <= 0) throw new ArgumentOutOfRangeException(nameof(sourceNodeId));
            if (!Finite(local.X) || !Finite(local.Z) || !Finite(cs2.X) || !Finite(cs2.Z)) throw new ArgumentOutOfRangeException(nameof(local), "Hydrology coordinates must be finite.");
            if (!syntheticBoundary && boundarySide != HydrologyBoundarySide.None) throw new ArgumentException("Only synthetic boundary vertices may carry a boundary side.", nameof(boundarySide));
            if (boundarySide == HydrologyBoundarySide.None && boundaryRole != HydrologyBoundaryRole.Unresolved) throw new ArgumentException("Non-boundary vertices cannot carry a resolved boundary role.", nameof(boundaryRole));
            StableId = stableId; SourceNodeId = sourceNodeId; Wgs84 = wgs84; Local = local; Cs2 = cs2; IsSyntheticBoundary = syntheticBoundary; BoundarySide = boundarySide; BoundaryRole = boundaryRole;
        }
        public string StableId { get; }
        public long? SourceNodeId { get; }
        public Wgs84Coordinate Wgs84 { get; }
        public LocalCoordinate Local { get; }
        public Cs2HorizontalCoordinate Cs2 { get; }
        public bool IsSyntheticBoundary { get; }
        public HydrologyBoundarySide BoundarySide { get; }
        public HydrologyBoundaryRole BoundaryRole { get; }
        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }

    public sealed class HydrologyLine
    {
        private readonly HydrologySourceReference[] _lineage; private readonly HydrologyVertex[] _vertices;
        public HydrologyLine(string stableId, IEnumerable<HydrologySourceReference> sourceLineage, IEnumerable<HydrologyVertex> vertices, bool sourceTraversalReversed = false)
        {
            StableId = Required(stableId, nameof(stableId)); _lineage = (sourceLineage ?? throw new ArgumentNullException(nameof(sourceLineage))).ToArray(); if (_lineage.Length == 0) throw new ArgumentException("Positive source lineage is required.", nameof(sourceLineage));
            _vertices = (vertices ?? throw new ArgumentNullException(nameof(vertices))).ToArray(); if (_vertices.Length < 2) throw new ArgumentException("Line requires at least two vertices.", nameof(vertices));
            for (int i = 1; i < _vertices.Length; i++) if (Same(_vertices[i - 1], _vertices[i])) throw new ArgumentException("Zero-length consecutive hydrology vertices are invalid.", nameof(vertices));
            SourceTraversalReversed = sourceTraversalReversed; SourceLineage = Array.AsReadOnly(_lineage); Vertices = Array.AsReadOnly(_vertices);
        }
        public string StableId { get; }
        public IReadOnlyList<HydrologySourceReference> SourceLineage { get; }
        public IReadOnlyList<HydrologyVertex> Vertices { get; }
        public bool SourceTraversalReversed { get; }
        private static bool Same(HydrologyVertex a, HydrologyVertex b) => a.Cs2.X == b.Cs2.X && a.Cs2.Z == b.Cs2.Z;
        private static string Required(string s, string n) { if (string.IsNullOrWhiteSpace(s)) throw new ArgumentException("Value is required.", n); return s; }
    }

    public sealed class HydrologyRing
    {
        private readonly HydrologySourceReference[] _lineage; private readonly HydrologyVertex[] _vertices; private readonly bool[] _sourceTraversalReversed;
        public HydrologyRing(string stableId, HydrologyRingRole role, IEnumerable<HydrologySourceReference> sourceLineage, IEnumerable<HydrologyVertex> vertices, IEnumerable<bool>? sourceTraversalReversed = null)
        {
            StableId = Required(stableId, nameof(stableId)); Role = role; _lineage = (sourceLineage ?? throw new ArgumentNullException(nameof(sourceLineage))).ToArray(); if (_lineage.Length == 0) throw new ArgumentException("Positive source lineage is required.", nameof(sourceLineage));
            _sourceTraversalReversed=(sourceTraversalReversed??Enumerable.Repeat(false,_lineage.Length)).ToArray();if(_sourceTraversalReversed.Length!=_lineage.Length)throw new ArgumentException("Ring source traversal evidence must align one-to-one with source way lineage.",nameof(sourceTraversalReversed));
            _vertices = (vertices ?? throw new ArgumentNullException(nameof(vertices))).ToArray(); if (_vertices.Length < 4) throw new ArgumentException("Ring requires at least four vertices including closure.", nameof(vertices));
            if (_vertices[0].Cs2.X != _vertices[_vertices.Length - 1].Cs2.X || _vertices[0].Cs2.Z != _vertices[_vertices.Length - 1].Cs2.Z) throw new ArgumentException("Hydrology ring must be closed.", nameof(vertices));
            for (int i = 1; i < _vertices.Length; i++) if (_vertices[i - 1].Cs2 == _vertices[i].Cs2) throw new ArgumentException("Zero-length consecutive hydrology ring vertices are invalid.", nameof(vertices));
            if (_vertices.Take(_vertices.Length - 1).Select(v => v.Cs2).Distinct().Count() < 3) throw new ArgumentException("Hydrology ring requires at least three distinct vertices.", nameof(vertices));
            SourceLineage = Array.AsReadOnly(_lineage); Vertices = Array.AsReadOnly(_vertices); SourceTraversalReversed=Array.AsReadOnly(_sourceTraversalReversed);
        }
        public string StableId { get; }
        public HydrologyRingRole Role { get; }
        public IReadOnlyList<HydrologySourceReference> SourceLineage { get; }
        public IReadOnlyList<HydrologyVertex> Vertices { get; }
        public IReadOnlyList<bool> SourceTraversalReversed { get; }
        private static string Required(string s, string n) { if (string.IsNullOrWhiteSpace(s)) throw new ArgumentException("Value is required.", n); return s; }
    }

    public sealed class HydrologyFeature
    {
        private readonly HydrologySourceReference[] _source; private readonly HydrologyTag[] _tags; private readonly HydrologyLine[] _lines; private readonly HydrologyRing[] _rings;
        public HydrologyFeature(string stableId, string providerId, string datasetId, HydrologyFeatureClass featureClass, HydrologyGeometryKind geometryKind, IEnumerable<HydrologySourceReference> sourceLineage, IEnumerable<HydrologyTag>? tags = null, IEnumerable<HydrologyLine>? lines = null, IEnumerable<HydrologyRing>? rings = null, HydrologyFlowDirection flowDirection = HydrologyFlowDirection.Unresolved)
        {
            StableId = Required(stableId, nameof(stableId)); ProviderId = Required(providerId, nameof(providerId)); DatasetId = Required(datasetId, nameof(datasetId)); FeatureClass = featureClass; GeometryKind = geometryKind;
            _source = (sourceLineage ?? throw new ArgumentNullException(nameof(sourceLineage))).Distinct().OrderBy(x => x).ToArray(); if (_source.Length == 0) throw new ArgumentException("Positive source lineage is required.", nameof(sourceLineage));
            _tags = (tags ?? Array.Empty<HydrologyTag>()).OrderBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => x.Value, StringComparer.Ordinal).ToArray();
            for (int i = 1; i < _tags.Length; i++) if (StringComparer.Ordinal.Equals(_tags[i - 1].Key, _tags[i].Key)) throw new ArgumentException("Hydrology tag keys must be unique.", nameof(tags));
            _lines = (lines ?? Array.Empty<HydrologyLine>()).OrderBy(x => x.StableId, StringComparer.Ordinal).ToArray(); _rings = (rings ?? Array.Empty<HydrologyRing>()).OrderBy(x => x.StableId, StringComparer.Ordinal).ToArray();
            if (geometryKind == HydrologyGeometryKind.Line && (_lines.Length == 0 || _rings.Length != 0)) throw new ArgumentException("Line feature must contain lines only.");
            if (geometryKind == HydrologyGeometryKind.Polygon && (_rings.Length == 0 || _lines.Length != 0)) throw new ArgumentException("Polygon feature must contain rings only.");
            FlowDirection = flowDirection; SourceLineage = Array.AsReadOnly(_source); Tags = Array.AsReadOnly(_tags); Lines = Array.AsReadOnly(_lines); Rings = Array.AsReadOnly(_rings);
        }
        public string StableId { get; } public string ProviderId { get; } public string DatasetId { get; } public HydrologyFeatureClass FeatureClass { get; } public HydrologyGeometryKind GeometryKind { get; } public HydrologyFlowDirection FlowDirection { get; }
        public IReadOnlyList<HydrologySourceReference> SourceLineage { get; } public IReadOnlyList<HydrologyTag> Tags { get; } public IReadOnlyList<HydrologyLine> Lines { get; } public IReadOnlyList<HydrologyRing> Rings { get; }
        public string? Name => Tag("name"); public string? Ref => Tag("ref");
        public string? Tag(string key) { for (int i = 0; i < _tags.Length; i++) if (StringComparer.Ordinal.Equals(_tags[i].Key, key)) return _tags[i].Value; return null; }
        public string ToCanonicalMetadata() => ToCanonicalMetadata(F);
        internal string ToCanonicalMetadata(Func<double,string> number)
        {
            StringBuilder b = new StringBuilder(); Add(b,"id",StableId); Add(b,"provider",ProviderId); Add(b,"dataset",DatasetId); Add(b,"class",FeatureClass.ToString()); Add(b,"geometry",GeometryKind.ToString()); Add(b,"flow",FlowDirection.ToString());
            for(int i=0;i<_source.Length;i++) Add(b,"source["+i+"]",_source[i].ToString()); for(int i=0;i<_tags.Length;i++) Add(b,"tag["+i+"]",Esc(_tags[i].Key)+"="+Esc(_tags[i].Value));
            for(int i=0;i<_lines.Length;i++) AppendLine(b,_lines[i],i,number); for(int i=0;i<_rings.Length;i++) AppendRing(b,_rings[i],i,number); return b.ToString();
        }
        private static void AppendLine(StringBuilder b,HydrologyLine line,int i,Func<double,string> number){Add(b,"line["+i+"].id",line.StableId);Add(b,"line["+i+"].reversed",line.SourceTraversalReversed?"true":"false");for(int j=0;j<line.SourceLineage.Count;j++)Add(b,"line["+i+"].source["+j+"]",line.SourceLineage[j].ToString());for(int j=0;j<line.Vertices.Count;j++)AppendVertex(b,"line["+i+"].vertex["+j+"]",line.Vertices[j],number);}
        private static void AppendRing(StringBuilder b,HydrologyRing ring,int i,Func<double,string> number){Add(b,"ring["+i+"].id",ring.StableId);Add(b,"ring["+i+"].role",ring.Role.ToString());for(int j=0;j<ring.SourceLineage.Count;j++){Add(b,"ring["+i+"].source["+j+"]",ring.SourceLineage[j].ToString());Add(b,"ring["+i+"].sourceReversed["+j+"]",ring.SourceTraversalReversed[j]?"true":"false");}for(int j=0;j<ring.Vertices.Count;j++)AppendVertex(b,"ring["+i+"].vertex["+j+"]",ring.Vertices[j],number);}
        private static void AppendVertex(StringBuilder b,string p,HydrologyVertex v,Func<double,string> number){Add(b,p+".id",v.StableId);Add(b,p+".sourceNode",v.SourceNodeId.HasValue?v.SourceNodeId.Value.ToString(CultureInfo.InvariantCulture):"none");Add(b,p+".lat",number(v.Wgs84.LatitudeDegrees));Add(b,p+".lon",number(v.Wgs84.LongitudeDegrees));Add(b,p+".localX",number(v.Local.X));Add(b,p+".localZ",number(v.Local.Z));Add(b,p+".cs2X",number(v.Cs2.X));Add(b,p+".cs2Z",number(v.Cs2.Z));Add(b,p+".syntheticBoundary",v.IsSyntheticBoundary?"true":"false");Add(b,p+".boundarySide",v.BoundarySide.ToString());Add(b,p+".boundaryRole",v.BoundaryRole.ToString());}
        private static string F(double v)=>v.ToString("R",CultureInfo.InvariantCulture); private static string Esc(string v)=>v.Replace("\\","\\\\").Replace("\n","\\n").Replace("\r","\\r").Replace("=","\\="); private static void Add(StringBuilder b,string k,string v){b.Append(k).Append('=').Append(Esc(v)).Append('\n');}
        private static string Required(string s,string n){if(string.IsNullOrWhiteSpace(s))throw new ArgumentException("Value is required.",n);return s;}
    }

    public sealed class HydrologySourceDisposition
    {
        public HydrologySourceDisposition(HydrologySourceElementType type,long sourceId,HydrologySourceDispositionKind disposition,string reason){if(sourceId<=0)throw new ArgumentOutOfRangeException(nameof(sourceId));if(string.IsNullOrWhiteSpace(reason))throw new ArgumentException("Disposition reason is required.",nameof(reason));ElementType=type;SourceId=sourceId;Disposition=disposition;Reason=reason;}
        public HydrologySourceElementType ElementType{get;} public long SourceId{get;} public HydrologySourceDispositionKind Disposition{get;} public string Reason{get;}
    }

    public sealed class HydrologyModel
    {
        public const string SchemaVersion="canonical-hydrology/1"; private readonly HydrologyFeature[] _features; private readonly HydrologySourceDisposition[] _dispositions;
        public HydrologyModel(MapCoordinateContext context,IEnumerable<HydrologyFeature> features,IEnumerable<HydrologySourceDisposition> dispositions)
        {
            if(context==null)throw new ArgumentNullException(nameof(context)); CoordinateContextCanonicalMetadata=context.ToCanonicalMetadata(); CoordinateContextFingerprint=Hash(CoordinateContextCanonicalMetadata);
            _features=(features??throw new ArgumentNullException(nameof(features))).OrderBy(x=>x.StableId,StringComparer.Ordinal).ToArray(); for(int i=1;i<_features.Length;i++)if(StringComparer.Ordinal.Equals(_features[i-1].StableId,_features[i].StableId))throw new ArgumentException("Duplicate stable hydrology feature ID.",nameof(features));
            _dispositions=(dispositions??throw new ArgumentNullException(nameof(dispositions))).OrderBy(x=>x.ElementType).ThenBy(x=>x.SourceId).ToArray(); for(int i=1;i<_dispositions.Length;i++)if(_dispositions[i-1].ElementType==_dispositions[i].ElementType&&_dispositions[i-1].SourceId==_dispositions[i].SourceId)throw new ArgumentException("Duplicate hydrology source disposition identity.",nameof(dispositions));
            Features=Array.AsReadOnly(_features);Dispositions=Array.AsReadOnly(_dispositions); CanonicalFingerprint=Hash(ToCanonicalMetadata());
        }
        public HydrologyModel(string contextMetadata,string contextFingerprint,IEnumerable<HydrologyFeature> features,IEnumerable<HydrologySourceDisposition> dispositions)
        {
            if(string.IsNullOrEmpty(contextMetadata))throw new ArgumentException(nameof(contextMetadata));if(!IsSha(contextFingerprint))throw new ArgumentException(nameof(contextFingerprint));if(!StringComparer.Ordinal.Equals(Hash(contextMetadata),contextFingerprint))throw new ArgumentException("Coordinate context hash mismatch.",nameof(contextFingerprint));CoordinateContextCanonicalMetadata=contextMetadata;CoordinateContextFingerprint=contextFingerprint;
            _features=(features??throw new ArgumentNullException(nameof(features))).OrderBy(x=>x.StableId,StringComparer.Ordinal).ToArray();for(int i=1;i<_features.Length;i++)if(StringComparer.Ordinal.Equals(_features[i-1].StableId,_features[i].StableId))throw new ArgumentException("Duplicate stable hydrology feature ID.",nameof(features));_dispositions=(dispositions??throw new ArgumentNullException(nameof(dispositions))).OrderBy(x=>x.ElementType).ThenBy(x=>x.SourceId).ToArray();for(int i=1;i<_dispositions.Length;i++)if(_dispositions[i-1].ElementType==_dispositions[i].ElementType&&_dispositions[i-1].SourceId==_dispositions[i].SourceId)throw new ArgumentException("Duplicate hydrology source disposition identity.",nameof(dispositions));Features=Array.AsReadOnly(_features);Dispositions=Array.AsReadOnly(_dispositions);CanonicalFingerprint=Hash(ToCanonicalMetadata());
        }
        public string CoordinateContextCanonicalMetadata{get;} public string CoordinateContextFingerprint{get;} public IReadOnlyList<HydrologyFeature> Features{get;} public IReadOnlyList<HydrologySourceDisposition> Dispositions{get;} public string CanonicalFingerprint{get;}
        public string ToCanonicalMetadata() => ToCanonicalMetadata(v=>v.ToString("R",CultureInfo.InvariantCulture));
        internal string ToCanonicalMetadata(Func<double,string> number){StringBuilder b=new StringBuilder();b.Append("schema=").Append(SchemaVersion).Append('\n');b.Append("contextSha256=").Append(CoordinateContextFingerprint).Append('\n');b.Append("contextMetadataSha256=").Append(Hash(CoordinateContextCanonicalMetadata)).Append('\n');for(int i=0;i<_features.Length;i++){b.Append("feature[").Append(i).Append("]{\n").Append(_features[i].ToCanonicalMetadata(number)).Append("}\n");}for(int i=0;i<_dispositions.Length;i++)b.Append("disposition[").Append(i).Append("]=").Append(_dispositions[i].ElementType).Append(':').Append(_dispositions[i].SourceId.ToString(CultureInfo.InvariantCulture)).Append(':').Append(_dispositions[i].Disposition).Append(':').Append(Esc(_dispositions[i].Reason)).Append('\n');return b.ToString();}
        public static HydrologyModel Merge(MapCoordinateContext context,IEnumerable<HydrologyModel> models){if(context==null)throw new ArgumentNullException(nameof(context));string c=context.ToCanonicalMetadata();List<HydrologyFeature> f=new List<HydrologyFeature>();List<HydrologySourceDisposition>d=new List<HydrologySourceDisposition>();foreach(var m in models??throw new ArgumentNullException(nameof(models))){if(!StringComparer.Ordinal.Equals(c,m.CoordinateContextCanonicalMetadata))throw new InvalidOperationException("Hydrology model coordinate contexts differ.");f.AddRange(m.Features);d.AddRange(m.Dispositions);}var unique=f.GroupBy(x=>x.StableId,StringComparer.Ordinal).Select(g=>{var a=g.First();string meta=a.ToCanonicalMetadata();if(g.Skip(1).Any(x=>!StringComparer.Ordinal.Equals(meta,x.ToCanonicalMetadata())))throw new InvalidOperationException("Conflicting hydrology feature identity during merge: "+g.Key);return a;}).ToArray();var du=d.GroupBy(x=>x.ElementType.ToString()+":"+x.SourceId.ToString(CultureInfo.InvariantCulture),StringComparer.Ordinal).Select(g=>{var a=g.First();if(g.Skip(1).Any(x=>x.Disposition!=a.Disposition||!StringComparer.Ordinal.Equals(x.Reason,a.Reason)))throw new InvalidOperationException("Conflicting hydrology source disposition during merge: "+g.Key);return a;}).ToArray();return new HydrologyModel(context,unique,du);}
        public static string StableFeatureId(string provider,string dataset,HydrologySourceElementType type,long id,HydrologyFeatureClass featureClass,string part="0")=>"hydro:"+Hash(provider+"\n"+dataset+"\n"+type+"\n"+id.ToString(CultureInfo.InvariantCulture)+"\n"+featureClass+"\n"+part).ToLowerInvariant();
        internal static string Hash(string text){using(SHA256 s=SHA256.Create()){byte[] h=s.ComputeHash(Encoding.UTF8.GetBytes(text));StringBuilder b=new StringBuilder(64);for(int i=0;i<h.Length;i++)b.Append(h[i].ToString("X2",CultureInfo.InvariantCulture));return b.ToString();}}
        private static bool IsSha(string s)=>s!=null&&s.Length==64&&s.All(c=>(c>='0'&&c<='9')||(c>='A'&&c<='F')||(c>='a'&&c<='f')); private static string Esc(string v)=>v.Replace("\\","\\\\").Replace("\n","\\n").Replace("\r","\\r");
    }
}
