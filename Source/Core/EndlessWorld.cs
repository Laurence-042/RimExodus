using Verse;

namespace RimExodus
{
    /// <summary>
    /// 无边世界总开关（2026-12）。
    ///
    /// 设置页「无边世界」整页受这一个布尔门控：关掉后所有子选项保留原值但一律不生效，
    /// 等价于完全回到原版（只是少装了一个功能，不需要逐项去关）。
    /// 消费方统一读这里，不要各自再判一次 `endlessWorldEnabled`。
    /// </summary>
    internal static class EndlessWorld
    {
        internal static bool Enabled => RimExodusMod.Settings?.endlessWorldEnabled ?? false;
    }
}
