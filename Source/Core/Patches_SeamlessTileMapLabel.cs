using HarmonyLib;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 大地图 / 世界对象面板上的「Seamless Tile Map」是本体在 C# 里**硬编码**的
    /// （<see cref="MapParent_SeamlessTile.Label"/> 直接返回字符串），DefInjected 改不到它。
    /// 这里补一个 getter Postfix，换成 Keyed 词条（中英都有；其它语言取不到词条时保留原文）。
    /// 词条：`RimExodus_SeamlessTileMapLabel`。
    /// </summary>
    [HarmonyPatch(typeof(MapParent_SeamlessTile), nameof(MapParent_SeamlessTile.Label), MethodType.Getter)]
    internal static class Patch_MapParent_SeamlessTile_Label
    {
        private const string Key = "RimExodus_SeamlessTileMapLabel";

        private static void Postfix(ref string __result)
        {
            // Translate() 在缺词条时会回落到 key 本身——此时保留硬编码原文，不显示 key。
            var text = Key.Translate();
            if (!text.NullOrEmpty() && text != Key) __result = text;
        }
    }
}
