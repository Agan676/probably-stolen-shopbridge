# 变更记录

本文件记录 ShopBridge mod 和 Coopanion 扩展的版本变化。版本号以 `/ping` 和 `package.json` 为准。

## Coopanion 扩展 0.3.0（2026-12-19）

对齐 ShopBridge 0.116.0，共 73 个工具。

- 删除已失效的调试工具：`ps_watertreat`、`ps_fillwater`、`ps_chem`、`ps_filter`。
- 新增：`ps_item`、`ps_machine`、`ps_use`、`ps_brew`、`ps_farm`、`ps_device`、`ps_place`、`ps_preset`、`ps_waterlab`、`ps_stash`、`ps_ruined`、`ps_gun`。
- `ps_device` 支持 `kind=printer`；`ps_use` 增加倒液/倒空容器动作；`ps_item` 增加子库存、捕获物取出和机器槽搬出动作。
- 更新 ENV_PROMPT 和 README，补全新工具的使用说明。
- 扩展文件更新后需要重启 Coopanion 核心才会重新读取源码。

## mod 0.116.0（2026-12-18，manifest 13.22.0）

接口整合与全量代码审计版本。

- 删除 14 条旧/重复/危险接口：`/items`（等同 `/captures`）、`/canon`（改用 `/useon?...&check=1`）、`/blend`（空桩）、`/blend2`、`/move`、`/move2`、`/buttons`、`/click`、`/nodeclick`、`/pointer`（HTTP 线程直接做 UI 拖拽）、`/take`、`/use`、`/usemachine`、`/openitem`。
- `/spawngunbuyer`、`/setbudget`、`/clientarrive` 归入门控调试接口（默认 403）。
- `/useon` 支持 `check=1`（只检查不执行）；`/move3`、`/moveslot`、`/moveout` 改用 `SafeMove`；`SafeMove` 不再向已占用的单件槽兜底调用 `UncheckedAccept`，避免覆盖物品。
- 校验类修复：`/gunact refurbish/servicerepair` 只接受拥有的 `gun_part`；`/printerupgrade`、`/applyvending` 先检查 `mat.MayTarget/CanTarget`；`/buytech` 现金不足不再解锁；`/boostmachine` 需 `CanBoostNow`；`/press` 需 `CanOutput`；`/toggle`、`/activate`、`/ruinedact activate` 需 `may && can`。
- 正常流程一致性修复：`/ruineduse`、`/ruinedact target` 改走 `GameItem` 钩子；`/shutter` 严格校验 `mode`，状态已匹配时不重复触发，并调用 `StoreShutterButton.OnClick()`；`/sleep` 要求店铺状态为 `CLOSED`；`/endday`、`/outside`、`/travel` 的 `force` 编码进队列命令，不再用共享静态字段；`_dayEnded` 绑定到具体天数，换天后自动失效。
- 边界与安全修复：`/bargaindo` 百分比必须在游戏档位内；灯牌和 `/heattemp` 增加循环上限；`/estimate`、`/bargain`、`/openmachine` 参数非法不再静默落到 0/12 号目标；`/afterhourmove` 区域名统一小写；`AppendTagDict` double 用 InvariantCulture；`/placeat`、`/placeadj` 失败时按原形状回退到原格；`/presetadd` 使用 `GetUniqueID()`；预设名含 `|` 可从两端正确解析；预设/养殖/酿酒等新接口的参数和 JSON 异常路径修复。
- 公开仓库版本：日志路径改为 `%LOCALAPPDATA%\ShopBridge\shopbridge.log`（运行时按当前用户生成），不改变玩法。
- 已知限制：部分读接口仍在 HTTP 线程直接访问 Unity 对象；`Capture` 的静态集合不会在读档时清空；少数旧读接口在异常路径下可能输出不完整 JSON。

## mod 0.115.0（2026-12-18，manifest 13.21.0）

- 仓储管理器接入：`/presets`、`/presetnew`、`/presetrename`、`/presetdelete`、`/presetadd`、`/presetremove`、`/presetbind`、`/presettoggle`；直接读写 `MachineStorageCoordinator.Preset`，不再依赖鼠标选择容器或按键捕获。

## mod 0.114.1（2026-12-18，manifest 13.20.1）

- 修复 `/placeadj`/`/placeat` 越界摆放：加入 `inventoryShape` 网格边界检查；`inv` 网格范围 (0,0)-(23,9)。
- 实测能量阵列相邻充电（0 电电池过夜后 +2）和新反应堆夜间衰减/发电；摆放失败后物品保持原位。

## mod 0.114.0（2026-12-18，manifest 13.20.0）

- 新增物品坐标和摆放接口：`/itempos`、`/placeat`、`/placeadj`。

## mod 0.113.0（2026-12-18，manifest 13.19.0）

- 酿酒：`/brewstate`、`/brewstart`、`/brewcycle`；反应堆：`/reactor`、`/reactorspend`。
- 水龙头/磁带机：`/faucetuse`、`/cassette`；售货机/进料斗：`/vendcash`、`/applyvending`、`/hopperinfo`、`/hopperset`、`/hopperunlink`。
- `/find` 支持固定物 `faucet`、`cassette_player`；`/useon`、`/invuseon` 等互动补齐。

## mod 0.112.0（2026-12-18，manifest 13.18.0）

- 养殖与水产：笼子、循环水养殖系统、喂食器、屠宰台、背包/仓库物品、切换开关等接口。
- `ItemJson` 增加生物摘要；标签支持 float。

## mod 0.111.0（2026-12-18，manifest 13.17.0）

- 调试接口默认全部关闭（`DebugApiEnabled=false`）；正常游戏不暴露调试路由。
- 加入净水药片 `/usetablet`；`/useon` 改走 `GameItem.MayTarget/CanTarget/Target`；`/useon` 的 may/can 不全为 true 时不执行。

## mod 0.110.0 及更早

- 第一批店铺、库存、机器、水、过滤、枪械、顾客等基础接口。
