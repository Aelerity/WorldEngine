using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using WorldEngine.Core.Capabilities;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Vegetation;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.Registry;

namespace WorldEngine.Core.Tests
{
    internal static class Checkpoint18AVegetationRegionsCapabilitiesTests
    {
        public static int Run()
        {
            int n = 0;
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(38.5816, -121.4944), 1000d, 0d, 1d);

            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Forest), "18A canonical model represents Forest", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Woodland), "18A canonical model represents Woodland", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Grass), "18A canonical model represents Grass", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Shrub), "18A canonical model represents Shrub", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Wetland), "18A canonical model represents Wetland", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Cropland), "18A canonical model represents Cropland", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Orchard), "18A canonical model represents Orchard", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.UrbanVegetation), "18A canonical model represents UrbanVegetation", ref n);
            Check(Enum.GetValues(typeof(VegetationClass)).Cast<VegetationClass>().Contains(VegetationClass.Unknown), "18A canonical model retains explicit Unknown", ref n);

            Check(MapOsm("natural", "wood") == VegetationClass.Woodland, "18A OSM natural=wood maps to Woodland without forest overgeneralization", ref n);
            Check(MapOsm("landuse", "forest") == VegetationClass.Forest, "18A OSM landuse=forest maps to Forest", ref n);
            Check(MapOsm("landuse", "orchard") == VegetationClass.Orchard, "18A OSM orchard remains distinct", ref n);
            Check(MapOsm("landuse", "meadow") == VegetationClass.Grass, "18A OSM meadow maps to Grass", ref n);
            Check(MapOsm("natural", "grassland") == VegetationClass.Grass, "18A OSM natural grassland maps to Grass", ref n);
            Check(MapOsm("natural", "scrub") == VegetationClass.Shrub, "18A OSM scrub maps to Shrub", ref n);
            Check(MapOsm("natural", "wetland") == VegetationClass.Wetland, "18A OSM wetland maps to Wetland", ref n);
            Check(MapOsm("landuse", "farmland") == VegetationClass.Cropland, "18A OSM farmland maps to Cropland", ref n);
            Check(MapOsm("leisure", "park") == VegetationClass.UrbanVegetation, "18A OSM park remains urban vegetation rather than forest", ref n);
            VegetationClass unknown; Check(!VegetationClassMapper.TryMapOsm(new Dictionary<string, string> { { "amenity", "parking" } }, out unknown) && unknown == VegetationClass.Unknown, "18A unrelated OSM class remains Unknown", ref n);

            VegetationClass rasterClass;
            Check(VegetationClassMapper.TryMapRaster(VegetationSourceFamily.EsaWorldCoverRaster, "tree-cover", out rasterClass) && rasterClass == VegetationClass.Forest, "18A provider-neutral global raster tree-cover maps to Forest", ref n);
            Check(VegetationClassMapper.TryMapRaster(VegetationSourceFamily.EsaWorldCoverRaster, "shrubland", out rasterClass) && rasterClass == VegetationClass.Shrub, "18A provider-neutral global raster shrubland maps to Shrub", ref n);
            Check(VegetationClassMapper.TryMapRaster(VegetationSourceFamily.NlcdRaster, "herbaceous-wetland", out rasterClass) && rasterClass == VegetationClass.Wetland, "18A provider-neutral U.S. raster wetland maps explicitly", ref n);
            Check(VegetationClassMapper.TryMapRaster(VegetationSourceFamily.NlcdRaster, "developed-open-space", out rasterClass) && rasterClass == VegetationClass.UrbanVegetation, "18A developed open space maps to UrbanVegetation", ref n);
            Check(!VegetationClassMapper.TryMapRaster(VegetationSourceFamily.NlcdRaster, "open-water", out rasterClass) && rasterClass == VegetationClass.Unknown, "18A unsupported raster class remains explicit Unknown", ref n);
            Check(!VegetationClassMapper.TryMapRaster(VegetationSourceFamily.UsTreeCanopyRaster, "forest", out rasterClass), "18A canopy source cannot masquerade as land-cover class", ref n);

            string osm = VegetationOsmFixture(context);
            VegetationModel parsed = new OsmXmlVegetationParser().Parse(new MemoryStream(Encoding.UTF8.GetBytes(osm)), context);
            Check(parsed.Regions.Count == 3, "18A OSM fixture produces three canonical vegetation regions", ref n);
            Check(parsed.Regions.Any(x => x.VegetationClass == VegetationClass.Forest), "18A OSM fixture retains forest class", ref n);
            Check(parsed.Regions.Any(x => x.VegetationClass == VegetationClass.Orchard), "18A OSM fixture retains orchard class", ref n);
            Check(parsed.Regions.Any(x => x.VegetationClass == VegetationClass.Wetland), "18A OSM multipolygon retains wetland class", ref n);
            VegetationRegion wetland = parsed.Regions.Single(x => x.VegetationClass == VegetationClass.Wetland);
            Check(wetland.Rings.Count == 2, "18A OSM multipolygon preserves outer ring plus inner hole", ref n);
            Check(wetland.Rings.Count(x => x.Role == VegetationRingRole.Inner) == 1, "18A OSM multipolygon preserves exact inner-hole role", ref n);
            Check(wetland.SourceEvidence[0].Lineage.Any(x => x.ElementType == "relation" && x.StableSourceId == "300"), "18A OSM relation positive lineage preserved", ref n);
            Check(wetland.SourceEvidence[0].Lineage.Any(x => x.ElementType == "way" && x.StableSourceId == "201"), "18A OSM multipolygon member way lineage preserved", ref n);
            Check(wetland.SourceEvidence[0].Tags.Any(x => x.Key == "natural" && x.Value == "wetland"), "18A OSM source tags remain lossless evidence", ref n);
            Check(wetland.Density == null && wetland.Canopy == null, "18A OSM parser fabricates no density or canopy evidence", ref n);
            string nestedOsm=osm.Replace("</osm>","<relation id=\"301\"><member type=\"relation\" ref=\"300\" role=\"outer\"/><tag k=\"type\" v=\"multipolygon\"/><tag k=\"natural\" v=\"wood\"/></relation></osm>");VegetationModel nestedParsed=new OsmXmlVegetationParser().Parse(new MemoryStream(Encoding.UTF8.GetBytes(nestedOsm)),context);
            Check(parsed.Dispositions.Any(x => x.SourceIdentity == "osm:way:999" && x.Disposition == VegetationSourceDispositionKind.SkippedByPolicy)&&nestedParsed.Dispositions.Any(x=>x.SourceIdentity=="osm:relation:301"&&x.Disposition==VegetationSourceDispositionKind.Invalid&&x.Reason.IndexOf("nested member type relation",StringComparison.Ordinal)>=0), "18A unrelated and unsupported nested-relation OSM source records receive explicit accounting without aborting valid vegetation", ref n);
            string brokenMultipolygon = "<osm version=\"0.6\"><node id=\"1\" lat=\"38.5815\" lon=\"-121.4945\"/><node id=\"2\" lat=\"38.5817\" lon=\"-121.4943\"/><way id=\"720665420\"><nd ref=\"1\"/><nd ref=\"2\"/></way><relation id=\"18903173\"><member type=\"way\" ref=\"720665420\" role=\"outer\"/><tag k=\"type\" v=\"multipolygon\"/><tag k=\"natural\" v=\"grassland\"/></relation></osm>";
            VegetationModel brokenParsed = new OsmXmlVegetationParser().Parse(new MemoryStream(Encoding.UTF8.GetBytes(brokenMultipolygon)), context);
            Check(brokenParsed.Regions.Count == 0 && brokenParsed.Dispositions.Any(x => x.SourceIdentity == "osm:relation:18903173" && x.Disposition == VegetationSourceDispositionKind.Invalid && x.Reason.Contains("not closable", StringComparison.Ordinal)) && brokenParsed.Dispositions.Any(x => x.SourceIdentity == "osm:way:720665420" && x.Disposition == VegetationSourceDispositionKind.Invalid), "18A one malformed optional vegetation multipolygon is explicitly invalid and skipped without aborting the full vegetation dataset", ref n);
            Check(VegetationIdentity.IsSha256(parsed.CanonicalFingerprint), "18A canonical OSM vegetation model identity is SHA-256", ref n);

            string reordered = VegetationOsmFixture(context, true);
            VegetationModel parsedReordered = new OsmXmlVegetationParser().Parse(new MemoryStream(Encoding.UTF8.GetBytes(reordered)), context);
            Check(parsed.CanonicalFingerprint == parsedReordered.CanonicalFingerprint, "18A OSM source record ordering does not change canonical vegetation identity", ref n);
            Check(parsed.Regions.Select(x => x.CanonicalFingerprint).SequenceEqual(parsedReordered.Regions.Select(x => x.CanonicalFingerprint)), "18A OSM region identities are source-order independent", ref n);

            VegetationRegion clipped = VectorRegion(context, "clip", VegetationClass.Forest, -700, -100, 100, 100, 401);
            Check(clipped.Rings[0].Vertices.All(v => Math.Abs(v.Local.X) <= 500.000001 && Math.Abs(v.Local.Z) <= 500.000001), "18A vector region clips to exact canonical AOI", ref n);
            Check(clipped.AreaSquareMeters > 0d && clipped.AreaSquareMeters < 160001d, "18A clipped vector region retains bounded positive area", ref n);
            Check(clipped.GeometryFingerprint.Length == 64, "18A region geometry fingerprint is SHA-256", ref n);
            Check(clipped.CanonicalFingerprint.Length == 64, "18A region semantic fingerprint is SHA-256", ref n);

            VegetationSourceEvidence esa = RasterEvidence(VegetationSourceFamily.EsaWorldCoverRaster, "esa", 200, 10d);
            VegetationSourceEvidence nlcd = RasterEvidence(VegetationSourceFamily.NlcdRaster, "nlcd", 300, 30d);
            VegetationSourceEvidence canopyEvidence = RasterEvidence(VegetationSourceFamily.UsTreeCanopyRaster, "canopy", 350, 30d);
            LandCoverRasterGrid globalRaster = new LandCoverRasterGrid(esa, -100, -100, 50, 4, 4, Enumerable.Repeat("tree-cover", 16));
            LandCoverRasterGrid nationalRaster = new LandCoverRasterGrid(nlcd, -100, -100, 50, 4, 4, Enumerable.Repeat("grass", 16));
            VegetationCanopyGrid canopy = new VegetationCanopyGrid(canopyEvidence, -100, -100, 50, 4, 4, Enumerable.Repeat<double?>(0.65d, 16));
            VegetationRegion vector = VectorRegion(context, "specific-osm", VegetationClass.Orchard, -50, -50, 50, 50, 501);
            VegetationFusionResult fusion = VegetationFusionEngine.Fuse(context, new[] { vector }, new[] { globalRaster, nationalRaster }, canopy);
            Check(fusion.Model.Regions.Any(x => x.StableId == vector.StableId), "18A specific vector region survives source fusion as primary", ref n);
            Check(fusion.SuppressedRasterCells > 0, "18A raster cells under higher-authority vector evidence are suppressed", ref n);
            Check(fusion.Model.Dispositions.Any(x => x.Disposition == VegetationSourceDispositionKind.SupersededByHigherAuthority), "18A source fusion records superseded lower-authority evidence", ref n);
            Check(fusion.Model.Regions.Where(x => x.GeometryKind == VegetationGeometryKind.RasterAggregate).All(x => x.VegetationClass == VegetationClass.Grass), "18A higher-authority national raster wins over generic global raster", ref n);
            Check(fusion.Model.Regions.Count(x => x.GeometryKind == VegetationGeometryKind.RasterAggregate) < 16, "18A raster aggregation avoids one VegetationRegion per source pixel", ref n);
            Check(fusion.Model.Regions.All(x => x.Rings[0].Vertices.Count >= 4), "18A fused raster regions retain bounded polygon geometry", ref n);
            Check(fusion.Model.Regions.Any(x => x.Canopy != null && Math.Abs(x.Canopy.NormalizedCanopyFraction - 0.65d) < 1e-9), "18A canopy evidence refines emitted vegetation density", ref n);
            Check(fusion.Model.Dispositions.Any(x => x.Family == VegetationSourceFamily.UsTreeCanopyRaster && x.Disposition == VegetationSourceDispositionKind.RepresentedDensityRefinement), "18A canopy is accounted as density refinement rather than duplicate geometry", ref n);
            Check(!fusion.Model.Regions.Any(x => x.SourceEvidence.All(e => e.Family == VegetationSourceFamily.UsTreeCanopyRaster)), "18A canopy pixels never become standalone duplicate vegetation regions", ref n);

            VegetationRegion partialVector = VectorRegion(context, "partial-vector", VegetationClass.Orchard, -5, 0, 5, 20, 502);
            LandCoverRasterGrid partialRaster = new LandCoverRasterGrid(esa, 0, 0, 20, 1, 1, new[] { "forest" });
            VegetationFusionResult partialOverlap = VegetationFusionEngine.Fuse(context, new[] { partialVector }, new[] { partialRaster });
            Check(!partialOverlap.Model.Regions.Any(x => x.GeometryKind == VegetationGeometryKind.RasterAggregate), "18A vector/raster fusion suppresses partial cell overlap even when raster cell center lies outside the vector", ref n);

            VegetationSourceEvidence equalA = RasterEvidence(VegetationSourceFamily.EsaWorldCoverRaster, "equal-a", 250, 20d);
            VegetationSourceEvidence equalB = RasterEvidence(VegetationSourceFamily.NlcdRaster, "equal-b", 250, 20d);
            LandCoverRasterGrid conflictA = new LandCoverRasterGrid(equalA, 200, 200, 20, 1, 1, new[] { "grass" });
            LandCoverRasterGrid conflictB = new LandCoverRasterGrid(equalB, 200, 200, 20, 1, 1, new[] { "forest" });
            VegetationFusionResult conflict = VegetationFusionEngine.Fuse(context, Array.Empty<VegetationRegion>(), new[] { conflictA, conflictB });
            Check(conflict.ConflictCells == 1, "18A equal-authority raster disagreement is explicit conflict", ref n);
            Check(conflict.Model.Regions.Count == 0, "18A equal-authority class conflict cannot silently average into a region", ref n);
            Check(conflict.Model.Dispositions.Any(x => x.Disposition == VegetationSourceDispositionKind.DeferredConflict), "18A raster conflict receives explicit deferred disposition", ref n);

            VegetationSourceEvidence fineAuthority = RasterEvidence(VegetationSourceFamily.NlcdRaster, "fine-authority", 400, 10d);
            VegetationSourceEvidence coarseFallback = RasterEvidence(VegetationSourceFamily.EsaWorldCoverRaster, "coarse-fallback", 100, 20d);
            LandCoverRasterGrid fineGrid = new LandCoverRasterGrid(fineAuthority, 300, 300, 10, 2, 2, Enumerable.Repeat("grass", 4));
            LandCoverRasterGrid coarseGrid = new LandCoverRasterGrid(coarseFallback, 300, 300, 20, 1, 1, new[] { "forest" });
            VegetationFusionResult differentResolution = VegetationFusionEngine.Fuse(context, Array.Empty<VegetationRegion>(), new[] { coarseGrid, fineGrid });
            Check(differentResolution.Model.Regions.Where(x => x.GeometryKind == VegetationGeometryKind.RasterAggregate).All(x => x.SourceEvidence.Any(e => e.Lineage.Any(l => l.StableSourceId == "fine-authority"))), "18A differing raster resolutions never stack lower-authority area over selected higher-authority coverage", ref n);
            Check(differentResolution.SuppressedRasterCells == 1, "18A coarse fallback cell overlapping finer authoritative coverage is explicitly suppressed", ref n);

            VegetationFusionResult fusionReordered = VegetationFusionEngine.Fuse(context, new[] { vector }, new[] { nationalRaster, globalRaster }, canopy);
            Check(fusion.Model.CanonicalFingerprint == fusionReordered.Model.CanonicalFingerprint, "18A source fusion is independent of source enumeration order", ref n);
            Check(fusion.Model.Regions.Select(x => x.CanonicalFingerprint).SequenceEqual(fusionReordered.Model.Regions.Select(x => x.CanonicalFingerprint)), "18A fused region ordering is deterministic", ref n);

            OpenStreetMapVegetationProvider osmProvider = new OpenStreetMapVegetationProvider();
            Check(osmProvider.Descriptor.Supports(ProviderLayerKind.LandCover), "18A OSM provider exposes LandCover capability", ref n);
            Check(osmProvider.Descriptor.Supports(ProviderLayerKind.Vegetation), "18A OSM provider exposes Vegetation capability", ref n);
            Check(!osmProvider.Descriptor.CredentialRequirement.Required, "18A OSM vegetation provider requires no credential", ref n);
            Check(osmProvider.Descriptor.License.Identifier == "ODbL-1.0", "18A OSM vegetation provider retains ODbL license authority", ref n);
            ProviderRegistry registry = new ProviderRegistry(); registry.Register(osmProvider.Descriptor);
            Check(registry.Discover(ProviderLayerKind.LandCover).Any(x => x.ProviderId.Value == "openstreetmap-vegetation"), "18A existing ProviderRegistry discovers OSM vegetation provider", ref n);
            OsmVegetationRequestPlan requestPlan = osmProvider.Plan(context, "2026-08-19");
            Check(requestPlan.Slices.Count == 1, "18A ordinary AOI yields one bounded OSM vegetation query slice", ref n);
            Check(requestPlan.Slices[0].Query.Contains("natural\"~\"^(wood|grassland|scrub|wetland)$", StringComparison.Ordinal), "18A OSM query requests supported natural vegetation classes", ref n);
            Check(requestPlan.Slices[0].Query.Contains("landuse\"~\"^(forest|orchard|meadow|grass|farmland)$", StringComparison.Ordinal), "18A OSM query requests supported landuse vegetation classes", ref n);
            Check(!requestPlan.Slices[0].Query.Contains("highway", StringComparison.Ordinal), "18A OSM vegetation query does not reopen transport scope", ref n);
            Check(!requestPlan.Slices[0].Query.Contains("waterway", StringComparison.Ordinal), "18A OSM vegetation query does not reopen hydrology scope", ref n);
            Check(!requestPlan.Slices[0].Request.Identity.CanonicalMetadata.Contains("overpass-api.de", StringComparison.OrdinalIgnoreCase), "18A OSM raw request identity remains endpoint-independent", ref n);
            Check(!requestPlan.Slices[0].Request.Identity.CanonicalMetadata.Contains("credential", StringComparison.OrdinalIgnoreCase), "18A OSM vegetation request identity contains no credential secret", ref n);

            const string build = "1.6.0f1 (419.d6c6) [6216.19404]";
            VegetationPrefabCapability apple = new VegetationPrefabCapability("StaticObjectPrefab:AppleTree01", VegetationSpeciesSemantics.Unknown, true);
            VegetationPrefabCapability spruce = new VegetationPrefabCapability("StaticObjectPrefab:SpruceTree01", VegetationSpeciesSemantics.Unknown, true);
            VegetationPrefabCapabilitySet treeSet = new VegetationPrefabCapabilitySet(build, new[] { apple });
            Check(treeSet.Capabilities.Count == 1, "18A tree capability set keeps the given tree capabilities", ref n);
            Check(treeSet.Capabilities[0].StablePrefabId == "StaticObjectPrefab:AppleTree01", "18A stable PrefabID remains tree capability authority", ref n);
            Check(treeSet.HasGenericTreeCapability, "18A tree capability set supplies generic tree capability", ref n);
            Check(treeSet.Capabilities[0].SpeciesSemantics == VegetationSpeciesSemantics.Unknown, "18A exact species semantics remain UNKNOWN when current stable evidence does not prove them", ref n);
            Check(VegetationIdentity.IsSha256(treeSet.Fingerprint), "18A tree capability fingerprint is deterministic SHA-256", ref n);
            VegetationPrefabCapabilitySet pair = new VegetationPrefabCapabilitySet(build, new[] { apple, spruce });
            VegetationPrefabCapabilitySet pairReordered = new VegetationPrefabCapabilitySet(build, new[] { spruce, apple });
            Check(pair.Fingerprint == pairReordered.Fingerprint, "18A tree capability fingerprint is discovery-order independent", ref n);
            VegetationPrefabCapabilitySet changedBuild = new VegetationPrefabCapabilitySet("different-build", new[] { apple });
            Check(treeSet.Fingerprint != changedBuild.Fingerprint, "18A tree capability fingerprint is game-build sensitive", ref n);
            Check(!treeSet.ToCanonicalMetadata().Contains("Apple Tree", StringComparison.Ordinal), "18A display names are absent from tree capability identity", ref n);
            Check(!treeSet.ToCanonicalMetadata().Contains("Entity.Index", StringComparison.Ordinal), "18A raw ECS identity is absent from tree capability identity", ref n);

            VegetationPlanningSettings settings = new VegetationPlanningSettings(0.55d, 8d, 2d, "phase9-exclusions/1", "showcase-default");
            VegetationExclusionAuthority exclusions = new VegetationExclusionAuthority(true, true, true, true, false, true, false, "phase9-exclusions/1");
            string rwmp = VegetationIdentity.Sha256("rwmp-fixture");
            VegetationPlan plan = VegetationPlanBuilder.Build(rwmp, fusion.Model, treeSet, settings, exclusions);
            Check(plan.Items.Count == fusion.Model.Regions.Count, "18A realization plan has exactly one explicit disposition per canonical region", ref n);
            Check(plan.Items.Where(x => x.Region.VegetationClass == VegetationClass.Orchard).All(x => x.Disposition == VegetationPlanDisposition.PlannedGenericTreeScatter), "18A orchard uses generic tree scatter only with explicit current tree capability", ref n);
            Check(plan.Items.Where(x => x.Region.VegetationClass == VegetationClass.Grass).All(x => x.Disposition == VegetationPlanDisposition.MetadataOnly), "18A grass remains metadata-only when no current placeable grass object family is proven", ref n);
            Check(plan.Items.Where(x => x.Disposition == VegetationPlanDisposition.PlannedGenericTreeScatter).All(x => x.SelectedPrefabSetIdentity.Length == 64), "18A planned tree regions retain stable current prefab-set identity", ref n);
            Check(plan.Items.All(x => x.ScatterSeed.Length == 64), "18A every region receives deterministic SHA-256 scattering seed input", ref n);
            Check(VegetationIdentity.IsSha256(plan.PlanFingerprint), "18A vegetation plan identity is deterministic SHA-256", ref n);
            VegetationPlan planAgain = VegetationPlanBuilder.Build(rwmp, fusion.Model, treeSet, settings, exclusions);
            Check(plan.PlanFingerprint == planAgain.PlanFingerprint, "18A vegetation plan is input/capability-order deterministic", ref n);
            VegetationPlanningSettings changedSettings = new VegetationPlanningSettings(0.65d, 8d, 2d, "phase9-exclusions/1", "showcase-default");
            VegetationPlan changedPlan = VegetationPlanBuilder.Build(rwmp, fusion.Model, treeSet, changedSettings, exclusions);
            Check(plan.Items[0].ScatterSeed != changedPlan.Items[0].ScatterSeed, "18A settings change changes deterministic region scattering seed", ref n);
            VegetationPlan changedRwmp = VegetationPlanBuilder.Build(VegetationIdentity.Sha256("different-rwmp"), fusion.Model, treeSet, settings, exclusions);
            Check(plan.Items[0].ScatterSeed != changedRwmp.Items[0].ScatterSeed, "18A RWMP identity change changes deterministic region scattering seed", ref n);
            Check(!plan.ToCanonicalMetadata().Contains("UtcNow", StringComparison.Ordinal) && !plan.ToCanonicalMetadata().Contains("createdUtc", StringComparison.OrdinalIgnoreCase), "18A scattering identity has no system-time dependency", ref n);
            Check(exclusions.Roads && exclusions.Rail && exclusions.Paths && exclusions.Water, "18A exclusion authority hooks accepted road rail path and water families", ref n);
            Check(!exclusions.Buildings && !exclusions.UtilityCorridors, "18A future building/utility exclusion hooks remain explicitly unavailable rather than fabricated", ref n);


            CultureInfo old = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
                VegetationPlan culturePlan = VegetationPlanBuilder.Build(rwmp, fusion.Model, treeSet, settings, exclusions);
                Check(culturePlan.PlanFingerprint == plan.PlanFingerprint, "18A vegetation planning identity is culture independent", ref n);
                Check(VegetationIdentity.Sha256(fusion.Model.ToCanonicalMetadata()) == fusion.Model.CanonicalFingerprint, "18A vegetation model canonical identity remains culture independent", ref n);
            }
            finally { CultureInfo.CurrentCulture = old; }

            VegetationRegion materialChanged = VectorRegion(context, "specific-osm", VegetationClass.Forest, -50, -50, 50, 50, 501);
            Check(materialChanged.CanonicalFingerprint != vector.CanonicalFingerprint, "18A material vegetation-class change changes region identity", ref n);
            VegetationRegion geometryChanged = VectorRegion(context, "specific-osm", VegetationClass.Orchard, -50, -50, 60, 50, 501);
            Check(geometryChanged.CanonicalFingerprint != vector.CanonicalFingerprint, "18A material region geometry change changes identity", ref n);
            VegetationSourceEvidence changedSource = RasterEvidence(VegetationSourceFamily.EsaWorldCoverRaster, "changed-source", 200, 10d);
            Check(changedSource.ToCanonicalMetadata() != esa.ToCanonicalMetadata(), "18A source provenance change is explicit canonical evidence", ref n);
            Check(!fusion.Model.ToCanonicalMetadata().Contains("Entity.Index", StringComparison.Ordinal), "18A canonical VegetationRegion model contains no raw ECS Entity authority", ref n);
            Check(!fusion.Model.ToCanonicalMetadata().Contains("PrefabID", StringComparison.Ordinal), "18A source-derived RWMP vegetation model contains no current-installation prefab selection", ref n);
            Check(!typeof(VegetationModel).Assembly.GetReferencedAssemblies().Any(x => x.Name == "Game" || x.Name == "Unity.Entities"), "18A GeoCore vegetation model remains Game/Unity-free", ref n);
            Check(!typeof(OpenStreetMapVegetationProvider).Assembly.GetReferencedAssemblies().Any(x => x.Name == "Game" || x.Name == "Unity.Entities"), "18A vegetation providers remain Game/Unity-free", ref n);

            Check(VegetationPlanningSettings.PolicyVersion == "vegetation-planning/1", "18A realization planning policy is explicitly versioned", ref n);
            Check(VegetationFusionPolicy.DefaultVersion == "vegetation-source-fusion/1", "18A source-fusion policy is explicitly versioned", ref n);
            Check(VegetationClassMapper.PolicyVersion == "vegetation-class-mapping/1", "18A vegetation class mapping policy is explicitly versioned", ref n);
            Check(VegetationPrefabCapabilitySet.PolicyVersion == "phase0-tree-capability-adapter/1", "18A tree capability planning explicitly reuses Phase-0 authority", ref n);
            Check(!plan.ToCanonicalMetadata().Contains("phase9Acceptance", StringComparison.OrdinalIgnoreCase), "18A does not emit PHASE9 acceptance", ref n);
            Check(!plan.ToCanonicalMetadata().Contains("rock", StringComparison.OrdinalIgnoreCase), "18A does not introduce Phase-10 rock/cliff realization", ref n);
            Check(!plan.ToCanonicalMetadata().Contains("building-placement", StringComparison.OrdinalIgnoreCase), "18A does not introduce Phase-11 building placement", ref n);
            Check(!plan.ToCanonicalMetadata().Contains("zone", StringComparison.OrdinalIgnoreCase), "18A does not introduce Phase-12 zoning/POI realization", ref n);
            Check(!plan.ToCanonicalMetadata().Contains("utility-resource", StringComparison.OrdinalIgnoreCase), "18A does not introduce Phase-13 utility/resource realization", ref n);
            Check(!plan.ToCanonicalMetadata().Contains("CreationManifest", StringComparison.Ordinal), "18A does not add vegetation save/reload ownership", ref n);
            Check(plan.Items.All(x => x.Disposition != VegetationPlanDisposition.PlannedVegetationScatter), "18A does not fabricate unsupported shrub/grass/crop object placement capability", ref n);
            Check(parsed.Regions.All(x => x.SourceEvidence.All(e => e.SourceResolutionMeters == null)), "18A OSM vector evidence does not fabricate source raster resolution", ref n);
            Check(fusion.Model.Regions.Where(x => x.SourceEvidence.Any(e => e.Family == VegetationSourceFamily.NlcdRaster)).All(x => x.SourceEvidence.Any(e => e.SourceResolutionMeters == 30d)), "18A raster source resolution survives fusion", ref n);
            Check(canopy.SourceEvidence.SourceResolutionMeters == 30d, "18A canopy source resolution is retained as density evidence", ref n);
            Check(plan.Items.All(x => x.Region.Disposition != VegetationRegionDisposition.InvalidSourceEvidence), "18A valid fused fixture has no silently invalid source regions", ref n);

            Console.WriteLine($"Checkpoint 18A vegetation-region/capability tests: PASS ({n}/{n})");
            return n;
        }

        private static VegetationClass MapOsm(string key, string value)
        {
            VegetationClass c; if (!VegetationClassMapper.TryMapOsm(new Dictionary<string, string> { { key, value } }, out c)) throw new InvalidOperationException("Fixture mapping failed."); return c;
        }

        private static VegetationSourceEvidence RasterEvidence(VegetationSourceFamily family, string id, int authority, double resolution)
            => new VegetationSourceEvidence(family, id + "-provider", id + "-dataset", "fixture/1", authority, resolution, new[] { new VegetationSourceReference(family, "fixture", id) });

        private static VegetationRegion VectorRegion(MapCoordinateContext context, string id, VegetationClass cls, double x0, double z0, double x1, double z1, long sourceId)
        {
            LocalCoordinate[] local = { new LocalCoordinate(x0, z0), new LocalCoordinate(x1, z0), new LocalCoordinate(x1, z1), new LocalCoordinate(x0, z1), new LocalCoordinate(x0, z0) };
            IReadOnlyList<VegetationVertex> clipped = VegetationGeometry.ClipRingToAoi(context, local.Select(context.LocalToReal));
            VegetationSourceReference source = new VegetationSourceReference(VegetationSourceFamily.OsmVector, "way", sourceId.ToString(CultureInfo.InvariantCulture));
            VegetationRing ring = new VegetationRing("ring:" + id, VegetationRingRole.Outer, clipped, new[] { source });
            VegetationSourceEvidence evidence = new VegetationSourceEvidence(VegetationSourceFamily.OsmVector, "openstreetmap-vegetation", "osm-landcover", "fixture/1", 400, null, new[] { source }, new[] { new VegetationTag("fixture", id) });
            return new VegetationRegion("veg:" + id, cls, VegetationGeometryKind.Polygon, new[] { ring }, new[] { evidence }, VegetationRegionDisposition.AcceptedPrimary, "fixture vector vegetation");
        }


        private static string VegetationOsmFixture(MapCoordinateContext context, bool reverseRecords = false)
        {
            Wgs84Coordinate A(double x, double z) => context.LocalToReal(new LocalCoordinate(x, z));
            List<string> records = new List<string>();
            Dictionary<long, Wgs84Coordinate> nodes = new Dictionary<long, Wgs84Coordinate>();
            Action<long, double, double> node = (n, x, z) => nodes[n] = A(x, z);
            node(1, -300, -300); node(2, -100, -300); node(3, -100, -100); node(4, -300, -100);
            node(5, 100, -300); node(6, 300, -300); node(7, 300, -100); node(8, 100, -100);
            node(9, -250, 100); node(10, 250, 100); node(11, 250, 350); node(12, -250, 350);
            node(13, -80, 170); node(14, 80, 170); node(15, 80, 280); node(16, -80, 280);
            foreach (KeyValuePair<long, Wgs84Coordinate> p in nodes)
                records.Add("<node id=\"" + p.Key.ToString(CultureInfo.InvariantCulture) + "\" lat=\"" + p.Value.LatitudeDegrees.ToString("R", CultureInfo.InvariantCulture) + "\" lon=\"" + p.Value.LongitudeDegrees.ToString("R", CultureInfo.InvariantCulture) + "\" />");
            records.Add("<way id=\"100\"><nd ref=\"1\"/><nd ref=\"2\"/><nd ref=\"3\"/><nd ref=\"4\"/><nd ref=\"1\"/><tag k=\"landuse\" v=\"forest\"/><tag k=\"name\" v=\"Fixture Forest\"/></way>");
            records.Add("<way id=\"110\"><nd ref=\"5\"/><nd ref=\"6\"/><nd ref=\"7\"/><nd ref=\"8\"/><nd ref=\"5\"/><tag k=\"landuse\" v=\"orchard\"/></way>");
            records.Add("<way id=\"201\"><nd ref=\"9\"/><nd ref=\"10\"/><nd ref=\"11\"/><nd ref=\"12\"/><nd ref=\"9\"/></way>");
            records.Add("<way id=\"202\"><nd ref=\"13\"/><nd ref=\"14\"/><nd ref=\"15\"/><nd ref=\"16\"/><nd ref=\"13\"/></way>");
            records.Add("<way id=\"999\"><nd ref=\"1\"/><nd ref=\"2\"/><tag k=\"highway\" v=\"service\"/></way>");
            records.Add("<relation id=\"300\"><member type=\"way\" ref=\"201\" role=\"outer\"/><member type=\"way\" ref=\"202\" role=\"inner\"/><tag k=\"type\" v=\"multipolygon\"/><tag k=\"natural\" v=\"wetland\"/></relation>");
            if (reverseRecords) records.Reverse();
            return "<osm version=\"0.6\">" + string.Join(string.Empty, records) + "</osm>";
        }

        private static bool Throws(Action action)
        {
            try { action(); return false; } catch { return true; }
        }

        private static void Check(bool condition, string name, ref int count)
        {
            if (!condition) throw new InvalidOperationException("FAIL  " + name);
            Console.WriteLine("PASS  " + name); count++;
        }
    }
}
