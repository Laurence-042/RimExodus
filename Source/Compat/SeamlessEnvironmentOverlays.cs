using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodus
{
    [HarmonyPatch]
    internal static class SeamlessEnvironmentOverlays
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(SectionLayer_Darkness), nameof(SectionLayer_Darkness.DrawLayer));
            yield return AccessTools.Method(typeof(MapEdgeClipDrawer), nameof(MapEdgeClipDrawer.DrawClippers));
            yield return AccessTools.Method(typeof(SkyOverlay), nameof(SkyOverlay.DrawWorldOverlay),
                new[] { typeof(Map), typeof(Material), typeof(float), typeof(int) });
            yield return AccessTools.Method(typeof(SkyOverlay), nameof(SkyOverlay.DrawScreenOverlay),
                new[] { typeof(Material), typeof(float), typeof(int), typeof(Camera) });
        }

        [HarmonyPriority(Priority.First)]
        private static void Prefix(out (bool, Material) __state) => Enter(null, out __state);

        // SS also submits pawn labels and ping arrows from this method. Soft fog has its own nested Draw.
        private static void HardFog(Material ___DarkFogMat, out (bool, Material) __state) => Enter(___DarkFogMat, out __state);

        private static void Enter(Material only, out (bool, Material) state)
        {
            var plan = MapRenderPlan.CurrentNativeView;
            state = default;
            if (plan?.HorizonArea == null) return;
            state = plan.ClipEnvironment;
            plan.ClipEnvironment = (true, only);
        }

        private static void Finalizer((bool, Material) __state)
        {
            var plan = MapRenderPlan.CurrentNativeView;
            if (plan?.HorizonArea != null) plan.ClipEnvironment = __state;
        }

        internal static void Register(Harmony harmony)
        {
            try
            {
                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    Bind("SurveillanceShift.MapComponent_FogOfWar", "MapComponentUpdate", true);
                    Bind("SurveillanceShift.SoftFogRenderer", "Draw");
#if RIMWORLD_1_7
                    Bind("GravTide.SectionLayer_Flooded", "DrawLayer");
                    Bind("GravTide.SectionLayer_SeabedDarkness", "DrawLayer");
                    Bind("GravTide.MapComponent_Caustics", "MapComponentUpdate");
#endif
                });
            }
            catch (Exception e) { Log.Warning("[RimExodus:Compat] Environment overlays: " + e); }

            void Bind(string name, string method, bool hardFog = false)
            {
                try
                {
                    var type = AccessTools.TypeByName(name);
                    if (type == null)
                    {
                        var mod = name.StartsWith("GravTide.", StringComparison.Ordinal)
                            ? "GravTide.GravTideMod" : "SurveillanceShift.SurveillanceShiftMod";
                        if (AccessTools.TypeByName(mod) == null) return;
                        throw new TypeLoadException(name);
                    }
                    var target = AccessTools.DeclaredMethod(type, method, Type.EmptyTypes);
                    if (target == null || target.IsStatic || target.ReturnType != typeof(void))
                        throw new MissingMethodException(name, method);
                    if (hardFog && !(AccessTools.DeclaredField(type, "DarkFogMat") is { IsStatic: true } field
                        && field.FieldType == typeof(Material))) throw new MissingFieldException(name, "DarkFogMat");
                    harmony.Patch(target, new HarmonyMethod(typeof(SeamlessEnvironmentOverlays), hardFog ? nameof(HardFog) : nameof(Prefix)),
                        finalizer: new HarmonyMethod(typeof(SeamlessEnvironmentOverlays), nameof(Finalizer)));
                    Log.Message($"[RimExodus:Compat] Bound environment overlay {name}.{method}");
                }
                catch (Exception e) { Log.Warning($"[RimExodus:Compat] Skipped {name}.{method}: {e}"); }
            }
        }
    }
}
