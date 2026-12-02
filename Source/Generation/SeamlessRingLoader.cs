using System;
using System.Collections.Generic;
using RimWorld.Planet;
using Verse;

namespace RimExodus
{
    /// <summary>
    /// 周边自动铺图（2026-12，移植自 RimExodus.Borderless）。
    ///
    /// 连续摄像头与"视野里永远不露虚空"要求镜头附近真的有地图。本体只在玩家下令/走近边界时
    /// 按需预加载，所以新档、读档或镜头拉远时，周围一圈可能还是空白地块（露黑）。
    ///
    /// 语义：每张**有效地图**（<see cref="SeamlessMapGovernance.IsEffectiveMap"/>：家园 / 有玩家
    /// 阵营 pawn）周围 N 圈（设置 <see cref="RimExodusSettings.autoLoadRing"/>，0–5）的空白地块
    /// 排队交给本体的唯一预加载入口 <see cref="SeamlessTilePreloader.QueuePreload(Map, int, IntVec3?)"/>
    /// 分帧生成。
    ///
    /// 纪律：
    /// - 只补世界里**还没有任何 MapParent** 的空白地块：派系基地、任务地点、营地、休眠图、封存
    ///   前哨一律跳过（不重复生成、不唤醒）。
    /// - 一次只向外推进"已经贴着某张已加载图"的那一圈：2 环及更远的地块要等 1 环生成完成后
    ///   的下一轮扫描才排队，保证新图生成时总有已加载的参考邻图参与接缝混合（Borderless 的
    ///   多环是同一轮全排，参考邻图可能还不存在；这里收窄为逐圈推进，代价是每圈多等约 3 秒）。
    /// - 同一 (源图, 目标地块) 失败后 2500 tick 内不重复排队；单次扫描最多排队 24 张。
    /// - 排队只登记、不在扫描栈里生成：生成由本体的队列消费，忙态自动重排队。
    /// </summary>
    public sealed class SeamlessRingLoader : GameComponent
    {
        /// <summary>扫描间隔（ticks）：3 游戏秒。新档/读档首轮立即跑一次（nextCheckTick 初值 0）。</summary>
        private const int CheckIntervalTicks = 180;

        /// <summary>同一 (源图, 目标地块) 两次尝试之间的最小间隔（ticks）：约 40 游戏秒 @1 倍速。</summary>
        private const int RetryIntervalTicks = 2500;

        /// <summary>单次扫描最多排队多少张（防止多张有效图 × 5 环一次刷出几百个生成任务）。</summary>
        private const int MaxQueuePerPass = 24;

        /// <summary>自动加载环数上限（与设置 UI 的滑条范围一致）。</summary>
        internal const int MaxRings = 5;

        private int nextCheckTick;
        private int lastPassTick = -1;

        /// <summary>失败退避表（运行态，不序列化）。key = 源 tileId &lt;&lt; 32 | 目标 tileId。</summary>
        private readonly Dictionary<long, int> nextAttemptTick = new Dictionary<long, int>();

        private static readonly List<PlanetTile> neighborBuffer = new List<PlanetTile>();
        private static readonly List<PlanetTile> ringFrontier = new List<PlanetTile>();
        private static readonly List<PlanetTile> ringNext = new List<PlanetTile>();
        private static readonly HashSet<int> ringSeen = new HashSet<int>();

        public SeamlessRingLoader(Game game) { }

        public override void ExposeData()
        {
            // 全部是运行态：读档后从首 tick 重新收敛。
            nextCheckTick = 0;
            lastPassTick = -1;
            nextAttemptTick.Clear();
        }

        public override void GameComponentTick()
        {
            if (!EndlessWorld.Enabled) return;
            if (Current.Game == null || Find.World == null || Find.WorldGrid == null
                || Find.TickManager == null) return;
            var rings = RimExodusMod.Settings?.autoLoadRing ?? 0;
            if (rings < 0) rings = 0;
            if (rings > MaxRings) rings = MaxRings;
            if (rings <= 0) return;

            var now = Find.TickManager.TicksGame;
            if (now < nextCheckTick) return;
            nextCheckTick = now + CheckIntervalTicks;

            // 新档/读档：TicksGame 回退 ⇒ 上一局的退避表失效，整体清空。
            if (now < lastPassTick) nextAttemptTick.Clear();
            lastPassTick = now;

            try
            {
                EnsureAroundEffectiveMaps(now, rings);
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[RimExodus] Automatic surrounding-ring pass failed: " + ex, 0x52455201);
            }
        }

        private void EnsureAroundEffectiveMaps(int now, int rings)
        {
            var maps = Find.Maps;
            var queued = 0;
            for (var i = 0; i < maps.Count && queued < MaxQueuePerPass; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || map.IsPocketMap) continue;
                if (!SeamlessMapGovernance.IsEffectiveMap(map)) continue;

                var tile = SeamlessTileRegistry.GetMapWorldTile(map);
                if (!tile.Valid) continue;

                // 从这张有效地图出发做世界网格 BFS，最多 rings 圈；只给"没有 MapParent 的空白地块"排队。
                // 中间经过的图（含敌袭图/前哨）允许穿过——BFS 只走地块、不改它们。
                ringSeen.Clear();
                ringSeen.Add(tile.tileId);
                ringFrontier.Clear();
                ringFrontier.Add(tile);
                for (var ring = 1; ring <= rings && queued < MaxQueuePerPass; ring++)
                {
                    ringNext.Clear();
                    for (var f = 0; f < ringFrontier.Count && queued < MaxQueuePerPass; f++)
                    {
                        var from = ringFrontier[f];
                        neighborBuffer.Clear();
                        Find.WorldGrid.GetTileNeighbors(from, neighborBuffer);
                        for (var j = 0; j < neighborBuffer.Count && queued < MaxQueuePerPass; j++)
                        {
                            var target = neighborBuffer[j];
                            if (!target.Valid || !ringSeen.Add(target.tileId)) continue;
                            ringNext.Add(target);

                            // 世界层已有对象（派系基地/任务地点/营地/休眠图/封存前哨）：不生成、不唤醒。
                            if (Find.World.worldObjects.MapParentAt(target) != null) continue;
                            // 逐圈推进：目标必须已经贴着某张已加载地图，接缝混合才有参考邻图。
                            if (!HasLoadedWorldNeighbor(target)) continue;

                            // 退避键用"源有效图 + 目标地块"：同一张空白地块不会被多张源图重复排队。
                            var key = ((long)tile.tileId << 32) | (uint)target.tileId;
                            if (nextAttemptTick.TryGetValue(key, out var retryAt) && now < retryAt) continue;

                            nextAttemptTick[key] = now + RetryIntervalTicks;
                            SeamlessTilePreloader.QueuePreload(map, target.tileId);
                            queued++;
                        }
                    }
                    ringFrontier.Clear();
                    ringFrontier.AddRange(ringNext);
                    if (ringFrontier.Count == 0) break;
                }
            }

            if (queued > 0 && RimExodusLog.Enabled(RimExodusLogModule.Generation))
                Log.Message("[RimExodus] Automatic ring loader queued " + queued
                    + " blank tile(s) via the preloader (rings=" + rings + ").");
        }

        /// <summary>该世界地块是否与至少一张已加载的地图相邻（= 现在生成它，接缝有参考邻图）。</summary>
        private static bool HasLoadedWorldNeighbor(PlanetTile tile)
        {
            neighborBuffer.Clear();
            Find.WorldGrid.GetTileNeighbors(tile, neighborBuffer);
            for (var i = 0; i < neighborBuffer.Count; i++)
            {
                if (!neighborBuffer[i].Valid) continue;
                var parent = Find.World.worldObjects.MapParentAt(neighborBuffer[i]);
                if (parent?.Map != null && !parent.Map.Disposed) return true;
            }
            return false;
        }
    }
}
