（@dawndeath4、@Hezmana、@The Soulkeeper、@fentanyl等多人报告）远行队、商队有时候无法正常离场

机械体控制范围也需要使用REF的稳定坐标映射机制（C:/Users/Laure/Documents/workspace/rimworld/RimExodusFramework/doc/跨图空间查询.md）做兼容
无边世界（2026-12，RimExodus.Borderless 并入）待实机回归：
- 连续摄像头跨缝平移 + 焦点跟随：已编译、Harmony 绑定、单张空图可进入并停留；尚未取得焦点切换日志（logTransfer）与 A/B 截图。
- 休眠可见邻圈守卫：需 pawn 跨出当前图时观察接缝是否还黑（默认开，可关）。
- 家园一圈保活：需"唯一 pawn 死亡"的存档复现滚动删除是否被拦住。
- 接缝扣留：需对端未生成的接缝上走到边界，确认不被送进远行队。
- 跨图近战兜底 / 特殊树守卫：需一次跨图近战与一次新殖民地生成，确认对应红字消失。
