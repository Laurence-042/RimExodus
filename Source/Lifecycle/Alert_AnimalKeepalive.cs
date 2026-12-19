using System.Collections.Generic;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 驯养动物保活持续告警（2026-12）：
    /// 地图没有玩家阵营人类殖民者、但仍有玩家阵营动物（Faction == OfPlayer 且非 humanlike）时，
    /// <see cref="SeamlessMapGovernance.HasPlayerPawn"/> 仍把这些动物算作玩家 pawn —— governor 因此
    /// 让该图保持活跃/全速，世界图 tile 仍画橙色；但顶部 ColonistBar 不显示动物，玩家看不出空图
    /// 为什么是橙的。本告警按地图列出该原因（与 <see cref="Alert_ThreatKeepalive"/> 同档 Medium，
    /// 原版 AlertsReadout.AllLeafSubclasses 自动发现，零注册），点击聚焦该图的玩家动物，多次点击按
    /// uniqueID 稳定顺序轮换。快照 culprit 死亡/离开时 GetCulprits 在该图重找 live 玩家动物；该图
    /// 已无 live 动物时不再列入（不回退地图中心，避免把图心尸体/杂物当成目标）。
    ///
    /// 只读 UI 说明：不改 HasPlayerPawn、governor 保活、橙色语义或威胁告警。无设置开关，始终启用。
    /// 数据来自 <see cref="AnimalKeepaliveCache"/>：按 TicksGame 每 250 tick 生成一次非休眠地图快照；
    /// 点击目标在 GetReport 时 live 校验/重找；无每帧扫描、无反射。
    /// </summary>
    public class Alert_AnimalKeepalive : Alert
    {
        public Alert_AnimalKeepalive()
        {
            defaultPriority = AlertPriority.Medium;
        }

        public override AlertReport GetReport()
        {
            var culprits = AnimalKeepaliveCache.GetCulprits();
            if (culprits.Count == 0) return AlertReport.Inactive;
            return AlertReport.CulpritsAre(culprits);
        }

        public override string GetLabel()
        {
            return AnimalKeepaliveCache.GetLabel();
        }

        public override TaggedString GetExplanation()
        {
            return AnimalKeepaliveCache.GetExplanation();
        }
    }

    /// <summary>
    /// <see cref="Alert_AnimalKeepalive"/> 与世界图地块检查面板（<see cref="MapParent_SeamlessTile.GetInspectString"/>）
    /// 共用的只读快照（2026-12）。
    ///
    /// 目标图口径：Find.Maps 中
    /// - 未休眠（<see cref="SeamlessDormancyManager.IsDormant"/> 为 false）；
    /// - 无玩家阵营 humanlike（<see cref="SeamlessMapGovernance.HasPlayerColonist"/>）——有人的图顶部
    ///   殖民者栏可见，跳过不重复提示；
    /// - 至少 1 只玩家阵营非 humanlike spawned pawn（<see cref="SeamlessMapGovernance.GetPlayerAnimals"/>）。
    /// 有敌人的图不排除，可同时出现 <see cref="Alert_ThreatKeepalive"/>。
    ///
    /// 缓存：每 <see cref="RefreshIntervalTicks"/> 游戏 tick 重建一次条目列表（按 uniqueID 稳定排序），
    /// 每张目标图保留第一个 live 玩家动物作 culprit 及动物名；标签/说明/检查面板文案随快照缓存。
    /// GetCulprits 每次复用同一 List 并 live 校验缓存动物仍在图；不 live 时在该图重找一次 live 动物
    /// 并刷新快照，该图无 live 动物则跳过（**不回退 map.Center**，避免点击落到图心尸体/杂物），无每帧分配。
    /// 快照不序列化，换档/读档（Game 引用变化或 TicksGame 回退）自动重建。
    /// </summary>
    internal static class AnimalKeepaliveCache
    {
        internal const int RefreshIntervalTicks = 250;

        private sealed class Entry
        {
            public Map map;
            public Pawn culprit;
            public int animalCount;
            public string animalNames;
            public string inspectLine;
        }

        private static readonly List<Entry> entries = new List<Entry>();
        private static readonly List<Pawn> tmpAnimals = new List<Pawn>();
        private static readonly List<GlobalTargetInfo> culprits = new List<GlobalTargetInfo>();
        private static readonly StringBuilder namesBuilder = new StringBuilder();
        private static readonly StringBuilder explanationBuilder = new StringBuilder();

        private static Game snapshotGame;
        private static int lastRefreshTick = int.MinValue;
        private static bool hasSnapshot;
        private static string cachedLabel;
        private static TaggedString cachedExplanation;
        private static bool hasCachedExplanation;

        /// <summary>
        /// 告警点击目标（按 uniqueID 顺序；只收 live 玩家动物）。
        /// 缓存 culprit 已死亡/离开时在该图重找 live 玩家动物（每图 1 次，复用 tmpAnimals），找到即用；
        /// 该图没有 live 动物时跳过且**不回退 map.Center**，并刷新快照让告警/名单收敛（告警可消失）。
        /// 复用静态列表，无 live 变化时零分配、不扫全图 pawn。
        /// </summary>
        internal static List<GlobalTargetInfo> GetCulprits()
        {
            EnsureSnapshot();
            culprits.Clear();
            if (entries.Count == 0) return culprits;
            if (!FillCulprits()) return culprits;

            // 有 culprit/map 已不 live：快照可能已过期（dead 不应再算动物）。立即重建一次，
            // 再按新快照填目标；新快照只含 live 玩家动物，无 live 动物的图自然不入列。
            RefreshNow();
            culprits.Clear();
            if (entries.Count > 0) FillCulprits();
            return culprits;
        }

        /// <summary>
        /// 按当前 entries 填 culprits；返回 true 表示发现过期项（culprit 不 live / 地图已移除），
        /// 调用方应重建快照。缓存 culprit 不 live 时每图只重扫一次 AllPawnsSpawned（经 GetPlayerAnimals），
        /// 不回退 map.Center（避免把图心尸体/杂物当目标）。
        /// </summary>
        private static bool FillCulprits()
        {
            var maps = Find.Maps;
            var player = Faction.OfPlayerSilentFail;
            if (maps == null || player == null) return entries.Count > 0;

            bool stale = false;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var map = entry.map;
                if (map == null || map.Disposed || !maps.Contains(map))
                {
                    stale = true;
                    continue;
                }

                if (IsLivePlayerAnimal(entry.culprit, map, player))
                {
                    culprits.Add(new GlobalTargetInfo(entry.culprit));
                    continue;
                }

                // 快照 culprit 已死亡/离开/不再满足条件：在本图重找 live 玩家动物（每图 1 次）。
                SeamlessMapGovernance.GetPlayerAnimals(map, tmpAnimals);
                if (tmpAnimals.Count > 0)
                {
                    entry.culprit = tmpAnimals[0];
                    entry.animalCount = tmpAnimals.Count;
                    entry.animalNames = BuildNames(tmpAnimals);
                    entry.inspectLine = null;
                    culprits.Add(new GlobalTargetInfo(entry.culprit));
                }
                // 没有 live 动物：跳过该图，绝不 fallback map.Center。
                stale = true;
            }
            return stale;
        }

        private static void RefreshNow()
        {
            var game = Current.Game;
            if (game == null)
            {
                ResetSnapshot();
                return;
            }
            var tickManager = Find.TickManager;
            if (tickManager == null)
            {
                ResetSnapshot();
                return;
            }
            Refresh(game, tickManager.TicksGame);
        }

        internal static string GetLabel()
        {
            EnsureSnapshot();
            if (cachedLabel == null)
            {
                cachedLabel = "RimExodus_AnimalKeepaliveLabel".Translate(entries.Count).ToString();
            }
            return cachedLabel;
        }

        internal static TaggedString GetExplanation()
        {
            EnsureSnapshot();
            if (!hasCachedExplanation)
            {
                // 固定说明段 + 按地图（uniqueID 稳定序）的条目列表：经纬度 + 地图标签 + 动物名
                // （多地图时用于区分）。按快照缓存，避免每帧重复拼装。
                explanationBuilder.Clear();
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    string latLong = "?";
                    var tile = SeamlessTileRegistry.GetMapWorldTile(entry.map);
                    if (tile.Valid && Find.WorldGrid != null)
                    {
                        var v = Find.WorldGrid.LongLatOf(tile);
                        latLong = $"{v.x:0.0}, {v.y:0.0}";
                    }
                    explanationBuilder.AppendLine("RimExodus_AnimalKeepaliveEntry".Translate(
                        latLong, entry.map.Parent?.Label ?? "?", entry.animalNames));
                }
                cachedExplanation = "RimExodus_AnimalKeepaliveExplanation".Translate(
                    explanationBuilder.ToString().TrimEnd());
                hasCachedExplanation = true;
            }
            return cachedExplanation;
        }

        /// <summary>
        /// 世界图地块说明用：map 命中当前快照（= 无人类殖民者、有玩家动物、未休眠）时，
        /// 懒计算并缓存“活跃：1 只驯养动物（名称）”/“Active: 1 tamed animal (name)”。
        /// 无动物或有人类的图返回 false（不显示额外行）。
        /// </summary>
        internal static bool TryGetWorldTileReason(Map map, out string reason)
        {
            reason = null;
            if (map == null) return false;
            EnsureSnapshot();
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.map != map) continue;
                if (entry.inspectLine == null)
                {
                    entry.inspectLine = entry.animalCount == 1
                        ? "RimExodus_WorldTileAnimalReason".Translate(entry.animalNames).ToString()
                        : "RimExodus_WorldTileAnimalReasonPlural".Translate(entry.animalCount, entry.animalNames).ToString();
                }
                reason = entry.inspectLine;
                return true;
            }
            return false;
        }

        private static void EnsureSnapshot()
        {
            // Find.TickManager => Current.Game.tickManager：不先判空会 NRE。
            var game = Current.Game;
            if (game == null)
            {
                if (hasSnapshot) ResetSnapshot();
                return;
            }
            var tickManager = Find.TickManager;
            if (tickManager == null)
            {
                if (hasSnapshot) ResetSnapshot();
                return;
            }

            int ticks = tickManager.TicksGame;
            if (hasSnapshot
                && ReferenceEquals(snapshotGame, game)
                && ticks >= lastRefreshTick
                && ticks - lastRefreshTick < RefreshIntervalTicks)
            {
                return;
            }
            Refresh(game, ticks);
        }

        private static void Refresh(Game game, int ticks)
        {
            snapshotGame = game;
            lastRefreshTick = ticks;
            hasSnapshot = true;
            entries.Clear();
            cachedLabel = null;
            cachedExplanation = default;
            hasCachedExplanation = false;

            var maps = Find.Maps;
            if (maps == null) return;
            var player = Faction.OfPlayerSilentFail;
            if (player == null) return;

            for (int i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed) continue;
                if (SeamlessDormancyManager.IsDormant(map)) continue;
                if (SeamlessMapGovernance.HasPlayerColonist(map)) continue;
                SeamlessMapGovernance.GetPlayerAnimals(map, tmpAnimals);
                if (tmpAnimals.Count == 0) continue;

                entries.Add(new Entry
                {
                    map = map,
                    culprit = tmpAnimals[0],
                    animalCount = tmpAnimals.Count,
                    animalNames = BuildNames(tmpAnimals),
                });
            }
            tmpAnimals.Clear();
            entries.Sort((a, b) => a.map.uniqueID.CompareTo(b.map.uniqueID));
        }

        private static string BuildNames(List<Pawn> animals)
        {
            namesBuilder.Clear();
            for (int i = 0; i < animals.Count; i++)
            {
                if (i > 0) namesBuilder.Append(", ");
                namesBuilder.Append(animals[i].LabelShortCap);
            }
            return namesBuilder.ToString();
        }

        private static bool IsLivePlayerAnimal(Pawn pawn, Map map, Faction player)
        {
            return pawn != null
                && !pawn.Dead
                && !pawn.Destroyed
                && pawn.Spawned
                && pawn.Map == map
                && pawn.Faction == player
                && !pawn.RaceProps.Humanlike;
        }

        private static void ResetSnapshot()
        {
            entries.Clear();
            tmpAnimals.Clear();
            culprits.Clear();
            snapshotGame = null;
            lastRefreshTick = int.MinValue;
            hasSnapshot = false;
            cachedLabel = null;
            cachedExplanation = default;
            hasCachedExplanation = false;
        }
    }
}
