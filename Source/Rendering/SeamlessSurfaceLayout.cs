using System;
using System.Collections.Generic;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodus
{
    // All candidates participate before view culling. The first plan is the frame host.
    internal sealed class SeamlessSurfaceLayout
    {
        private sealed class Region
        {
            internal readonly Map Map;
            internal readonly Matrix4x4 Transform;
            internal readonly List<Vector2> Horizon;
            internal readonly MapLayerRenderOptions Environment;
            private readonly MapLayerRenderOptions fog, ground;
#if RIMWORLD_1_7
            private readonly MapLayerRenderOptions repeatingGround;
#endif
            internal readonly Func<MapDrawLayer, MapLayerRenderOptions> Select;

            internal Region(MapRenderPlan plan, List<Vector2> horizon, List<Vector2> area, Matrix4x4 textureFrame)
            {
                Map = plan.Source;
                Transform = plan.Transform.Matrix;
                Horizon = horizon;
                Environment = new() { Footprint = area };
                fog = new() { Footprint = area };
                ground = new() { ClipToTerrain = true };
#if RIMWORLD_1_7
                repeatingGround = new() { ClipToTerrain = true };
                fog.TextureTransform = ground.TextureTransform = repeatingGround.TextureTransform = textureFrame * Transform;
                fog.TexturePeriod = repeatingGround.TexturePeriod = 64f;
#endif
                Select = ForLayer;
            }

            private MapLayerRenderOptions ForLayer(MapDrawLayer layer)
            {
                if (layer is SectionLayer_LightingOverlay) return Environment;
                if (layer is SectionLayer_FogOfWar) return fog;
                if (layer.GetType() != typeof(SectionLayer_Snow) && layer.GetType() != typeof(SectionLayer_Sand)) return null;
#if RIMWORLD_1_7
                // Only the Snow shader guarantees that every sampler repeats after 64 cells.
                if (layer.subMeshes?.Count == 1 && layer.subMeshes[0].material?.engineMaterial is { } material
                    && material.Shader == MatBases.Snow.engineMaterial.Shader) return repeatingGround;
#endif
                return ground;
            }
        }

        private readonly List<Region> regions = new();
        private Matrix4x4 textureFrame = Matrix4x4.identity;

        // Both the composite layout and the isolated EH fallback use the same outer extent.
        internal static List<Vector2> HorizonRegion(IntVec3 size, IReadOnlyList<Vector2> centers, int index)
        {
            const float far = 2000f;
            return MapSurfaceLayout.Region(new List<Vector2> { new(-far, -far), new(size.x + far, -far),
                new(size.x + far, size.z + far), new(-far, size.z + far) }, centers, index);
        }

#if RIMWORLD_1_7
        // Carry the new host's old texture coordinates across focus changes, before culling.
        private void ChangeHost(IReadOnlyList<MapRenderPlan> plans)
        {
            if (plans.Count != 0 && regions.Count != 0)
            {
                var host = plans[0];
                if (regions[0].Map == host.Source) return;
                foreach (var old in regions)
                    if (old.Map == host.Source)
                    {
                        textureFrame = textureFrame * old.Transform * host.Transform.Inverse;
                        // A round trip through a rotated host can leave a small inverse residual.
                        if (MapSurfaceLayout.SamePhase(textureFrame, Matrix4x4.identity))
                            textureFrame = Matrix4x4.identity;
                        return;
                    }
            }
            textureFrame = Matrix4x4.identity;
        }
#endif

        internal void Clear()
        {
            regions.Clear();
#if RIMWORLD_1_7
            textureFrame = Matrix4x4.identity;
#endif
        }

        internal void Prepare(IReadOnlyList<MapRenderPlan> plans, Func<Map, IntVec3, bool> hasTerrain)
        {
            if (hasTerrain == null) throw new ArgumentNullException(nameof(hasTerrain));
            bool rebuild = regions.Count != plans.Count;
            for (int i = 0; !rebuild && i < plans.Count; i++)
                rebuild = plans[i].Source != regions[i].Map || !plans[i].Transform.Matrix.Equals(regions[i].Transform);
            if (rebuild)
            {
#if RIMWORLD_1_7
                ChangeHost(plans);
#endif
                regions.Clear();
                var centers = new Vector2[plans.Count];
                for (int i = 0; i < plans.Count; i++)
                {
                    var size = plans[i].Source.Size;
                    var p = plans[i].Transform.ToDisplay(new Vector3(size.x * .5f, 0f, size.z * .5f));
                    centers[i] = new Vector2(p.x, p.z);
                }
                for (int i = 0; i < plans.Count; i++)
                {
                    var plan = plans[i];
                    var size = plan.Source.Size;
                    var horizon = HorizonRegion(plans[0].Source.Size, centers, i);
                    for (int j = 0; j < horizon.Count; j++)
                    {
                        var p = plan.Transform.ToLocal(new Vector3(horizon[j].x, 0f, horizon[j].y));
                        horizon[j] = new Vector2(p.x, p.z);
                    }
                    // A distant horizon can extend beyond the map. Ordinary world-wide effects cannot.
                    var area = MapSurfaceLayout.ClipToMap(horizon, size);
                    regions.Add(new Region(plan, horizon, area, textureFrame));
                }
            }
            for (int i = 0; i < plans.Count; i++)
            {
                var region = regions[i];
                plans[i].SetSurface(hasTerrain, region.Horizon, region.Environment.Footprint);
                plans[i].LayerOptions = region.Select;
                plans[i].SuppressExteriorLighting = true;
            }
        }
    }
}
