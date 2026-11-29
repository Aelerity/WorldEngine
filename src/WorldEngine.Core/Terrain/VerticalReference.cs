using System;

namespace WorldEngine.Core.Terrain
{
    public enum VerticalDatumKind
    {
        Unknown=0,
        Navd88=1,
        Egm2008=2,
        Wgs84Ellipsoid=3
    }

    public enum VerticalReferenceFamily
    {
        Unknown=0,
        Orthometric=1,
        Ellipsoidal=2
    }

    /// <summary>
    /// Explicit vertical semantics for a terrain source. The original label is
    /// retained so provider provenance never silently changes datum identity.
    /// </summary>
    public sealed class VerticalReference
    {
        public VerticalReference(string sourceLabel,VerticalDatumKind datumKind,VerticalReferenceFamily family,int? epsgCode)
        {
            if(string.IsNullOrWhiteSpace(sourceLabel))throw new ArgumentException("Vertical reference label is required.",nameof(sourceLabel));
            SourceLabel=sourceLabel.Trim();DatumKind=datumKind;Family=family;EpsgCode=epsgCode;
        }
        public string SourceLabel{get;}
        public VerticalDatumKind DatumKind{get;}
        public VerticalReferenceFamily Family{get;}
        public int? EpsgCode{get;}
        public string CanonicalId=>DatumKind==VerticalDatumKind.Navd88?"NAVD88":DatumKind==VerticalDatumKind.Egm2008?"EGM2008/EPSG:3855":DatumKind==VerticalDatumKind.Wgs84Ellipsoid?"WGS84-ELLIPSOID":SourceLabel;

        public static VerticalReference ParseKnown(string label)
        {
            if(string.IsNullOrWhiteSpace(label))return new VerticalReference("UNKNOWN",VerticalDatumKind.Unknown,VerticalReferenceFamily.Unknown,null);
            string value=label.Trim();string upper=value.ToUpperInvariant();
            if(upper.Contains("NAVD88")||upper.Contains("NAVD 88")||upper.Contains("NORTH AMERICAN VERTICAL DATUM OF 1988"))return new VerticalReference(value,VerticalDatumKind.Navd88,VerticalReferenceFamily.Orthometric,5703);
            if(upper.Contains("EGM2008")||upper.Contains("EPSG:3855")||upper.Contains("EPSG 3855"))return new VerticalReference(value,VerticalDatumKind.Egm2008,VerticalReferenceFamily.Orthometric,3855);
            if(upper.Contains("ELLIPSOID")&&(upper.Contains("WGS84")||upper.Contains("WGS 84")))return new VerticalReference(value,VerticalDatumKind.Wgs84Ellipsoid,VerticalReferenceFamily.Ellipsoidal,4979);
            return new VerticalReference(value,VerticalDatumKind.Unknown,VerticalReferenceFamily.Unknown,null);
        }
    }

    /// <summary>
    /// Checkpoint 11B deliberately does not pretend that distinct orthometric
    /// datums are numerically identical. For a single-source terrain build it
    /// preserves the source orthometric values and records that semantic fact.
    /// Cross-datum numeric blending remains unsupported until a real geoid/grid
    /// transform is supplied.
    /// </summary>
    public sealed class VerticalNormalizationResult
    {
        public VerticalNormalizationResult(VerticalReference source,string canonicalReference,string transformId,double numericOffsetMeters,bool numericValuesChanged)
        {
            Source=source??throw new ArgumentNullException(nameof(source));if(string.IsNullOrWhiteSpace(canonicalReference))throw new ArgumentException("Canonical vertical reference is required.",nameof(canonicalReference));if(string.IsNullOrWhiteSpace(transformId))throw new ArgumentException("Vertical transform ID is required.",nameof(transformId));if(double.IsNaN(numericOffsetMeters)||double.IsInfinity(numericOffsetMeters))throw new ArgumentOutOfRangeException(nameof(numericOffsetMeters));CanonicalReference=canonicalReference.Trim();TransformId=transformId.Trim();NumericOffsetMeters=numericOffsetMeters;NumericValuesChanged=numericValuesChanged;
        }
        public VerticalReference Source{get;}
        public string CanonicalReference{get;}
        public string TransformId{get;}
        public double NumericOffsetMeters{get;}
        public bool NumericValuesChanged{get;}
    }

    public static class VerticalReferenceNormalizer
    {
        public const string PreservedOrthometricCanonical="orthometric-metres/source-datum-preserved";
        public const string PreservedOrthometricTransform="identity-single-source-orthometric-preserved/1";

        public static VerticalNormalizationResult NormalizeSingleSourceOrthometric(string sourceLabel)
        {
            VerticalReference source=VerticalReference.ParseKnown(sourceLabel);
            if(source.Family!=VerticalReferenceFamily.Orthometric||source.DatumKind==VerticalDatumKind.Unknown)throw new InvalidOperationException("Unsupported or unknown terrain vertical reference: "+source.SourceLabel+". Checkpoint 11B requires an explicitly recognized orthometric datum and will not guess a conversion.");
            return new VerticalNormalizationResult(source,PreservedOrthometricCanonical,PreservedOrthometricTransform,0d,false);
        }

        public static void EnsureBlendCompatible(VerticalNormalizationResult first,VerticalNormalizationResult second)
        {
            if(first==null)throw new ArgumentNullException(nameof(first));if(second==null)throw new ArgumentNullException(nameof(second));
            if(first.Source.DatumKind!=second.Source.DatumKind)throw new NotSupportedException("Cross-datum terrain blending is not supported without an explicit geoid/grid transform ("+first.Source.CanonicalId+" vs "+second.Source.CanonicalId+").");
        }
    }
}
