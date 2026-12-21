using System.Runtime.CompilerServices;
using HarmonyLib;
using RimExodus.Maps;
using UnityEngine;
using Verse;

internal static class SurfaceLayoutChecks
{
    internal static Action<IReadOnlyList<MapRenderPlan>, Func<Map, IntVec3, bool>> Create()
    {
        var type = typeof(RimExodus.RimExodusMod).Assembly.GetType("RimExodus.SeamlessSurfaceLayout", true);
        return AccessTools.Method(type, "Prepare").CreateDelegate<Action<IReadOnlyList<MapRenderPlan>, Func<Map, IntVec3, bool>>>(
            Activator.CreateInstance(type, true));
    }

    internal static void Run(MapRenderPlan host, Action<bool, string> check)
    {
        T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        Map Other()
        {
            var map = Empty<Map>();
            map.info = new MapInfo { Size = host.Source.Size };
            return map;
        }
        var prepare = Create();
        var fog = Empty<SectionLayer_FogOfWar>();
        var light = Empty<SectionLayer_LightingOverlay>();
        var snow = Empty<SectionLayer_Snow>();
        var sand = Empty<SectionLayer_Sand>();
        var other = Other();
        var view = new MapRenderPlan(other, Matrix4x4.Translate(new Vector3(15.5f, 0, 0)), default);
        var pair = new[] { host, view };
        prepare(pair, (_, _) => true);
        var region = host.HorizonArea;
        prepare(pair, (_, _) => true);
        var area = host.LayerOptions(light).Footprint;
        check(ReferenceEquals(region, host.HorizonArea) && ReferenceEquals(area, host.LayerOptions(fog).Footprint)
            && Math.Abs(area.Max(p => p.x) - 17.75f) < .001f && area.Max(p => p.y) == 20
            && Math.Abs(view.LayerOptions(fog).Footprint.Min(p => p.x) - 2.25f) < .001f && region.Max(p => p.y) > 20,
            "Lighting and fog share a stable fractional bisector while EH extends past the map");
        check(view.LayerOptions(snow).ClipToTerrain && view.LayerOptions(sand).ClipToTerrain
            && !view.LayerOptions(fog).ClipToTerrain && view.LayerOptions(Empty<SectionLayer_Terrain>()) == null
            && view.SuppressExteriorLighting, "RE selects cell masks, planar regions and exterior suppression independently");
        check(view.LayerOptions(light).TextureTransform == Matrix4x4.identity
            && view.LayerOptions(fog).TextureTransform == view.Transform.Matrix
            && view.LayerOptions(sand).TextureTransform == view.LayerOptions(snow).TextureTransform,
            "Only the requested layers follow the texture frame");
        var pose = Matrix4x4.TRS(new Vector3(15.5f, 0, -7.25f), Quaternion.Euler(0, 30, 0), Vector3.one);
        var moved = new MapRenderPlan(other, pose, default);
        var next = new MapRenderPlan(other, Matrix4x4.identity, default);
        var reverse = new MapRenderPlan(host.Source, pose.inverse, default);
        var third = new MapRenderPlan(Other(), Matrix4x4.Translate(new Vector3(0, 0, 20)), default);
        var fromNext = new MapRenderPlan(third.Source, pose.inverse * third.Transform.Matrix, default);
        for (int i = 0; i < 8; i++)
        {
            prepare(new[] { host, moved, third }, (_, _) => true);
            prepare(new[] { next, reverse, fromNext }, (_, _) => true);
            check(MapSurfaceLayout.SamePhase(next.LayerOptions(fog).TextureTransform, pose)
                && MapSurfaceLayout.SamePhase(next.LayerOptions(snow).TextureTransform, pose)
                && MapSurfaceLayout.SamePhase(next.LayerOptions(sand).TextureTransform, pose)
                && MapSurfaceLayout.SamePhase(fromNext.LayerOptions(fog).TextureTransform, third.Transform.Matrix),
                "Repeated focus changes preserve the shared texture frame including a third map");
        }
        prepare(new[] { new MapRenderPlan(Other(), Matrix4x4.identity, default) }, (_, _) => true);
        prepare(new[] { host }, (_, _) => true);
        check(host.LayerOptions(fog).TextureTransform == Matrix4x4.identity
            && host.LayerOptions(light).Footprint.Max(p => p.x) == 20, "Unrelated focus and removed neighbors reset layout");
    }
}
