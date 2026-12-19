# ShopBridge 接口速查（v0.116.0 / manifest 13.22.0）

监听 `http://127.0.0.1:17890/`。读接口立即返回；动作接口"排队 → 主线程执行"，先回 `{"ok":true,"queued":"..."}`，真正的副作用看 `shopbridge.log`。

`/ping` 返回 `{"ok":true,"version":"0.116.0","debugApi":false}`。

> **调试接口默认禁用**：见文末"调试接口"一节，默认返回 403。

## 读

| 接口 | 作用 |
|---|---|
| `/ping` | 版本与 `debugApi` 开关 |
| `/state` | 钱、天数、顾客是否到店、卷帘/结束营业状态等 |
| `/guard` | 前置状态（`shutterClosed`、`dayEnded` 等） |
| `/tags` | 各区域（`inv`/`back`/`showcase`/`front` 等）物品清单与 tag，**移动后必须重查** |
| `/captures` | 登记在册的物品（序号 → 名字），`/machine` 用的就是这个序号 |
| `/containers` `/bag?index=N` | 容器清单 / 某个容器的直接内容 |
| `/find?q=<id>` | 按物品 id 在店里查找并登记，**机器登记优先用它** |
| `/machine?name=N` | 某台机器所有槽位的内容 |
| `/slottypes?m=N` | 逐槽打印真实类型：`GameGridInventory` = 网格，`GameSlotInventory` = 单件槽 |
| `/item?m=N[&s=S]` | 物品全部 tag + 水体积 + 化学体积；不给 `s` 就是机器本体 |
| `/childinv?m=N` | 某物品的子库存（容器/机器内部物品） |
| `/mbuttons` | 当前打开的机器窗口里的可点按钮（序号 + 文字） |
| `/texts` `/ui` `/nodes` `/hier` `/screen` `/objects?q=` | 场景/UI 诊断 |
| `/allitems` `/recipes` | 店里全部物品（EmporiumEntry.GetAllItems）/ 成型机全部配方 id |
| `/water?m=&s=` `/waterreg?k=&i=` | 水体积、容量、纯度、成分 |
| `/rep` `/calendar` `/faucet` `/showcase` `/client` `/dialog` `/barter` `/pages` `/buyable` `/events` `/bargains` `/info` `/order` `/ammo?m=` `/gun` `/wanted` `/shooting` `/appraise` `/inject` `/cigarette` `/tech` `/numbers` `/regions` `/lamps` `/mapinfo` `/afterhour` `/stash` `/printerinfo` `/services` `/interactables` `/components?name=` | 其余只读状态 |

## 找机器 / 开窗口

- `/find?q=<itemId>` — 在店里所有物品里按 id 找并登记。**最可靠的机器登记方式**：`evaporator` / `blender` / `heating_plate` / `chem_finisher` / `large_bottled_water` 都能这样拿到。
- `/openbuilder?type=blender|heating|evaporator|finisher` — 走"建窗口"静态方法，返回新实例，槽位可能是空的（幽灵机器），优先用 `/find`。
- `/opencontent?m=N` — 对已登记物品调用 `OpenContentAction`（等于双击打开）。
- `/closeall` `/closeeod` `/close` — 关闭界面。

## 搬东西

| 接口 | 说明 |
|---|---|
| `/slotput?k=inv&i=I&m=M&s=S` | 区域第 I 件 → 机器 M 的槽 S |
| `/slottake?m=M&s=S&to=inv` | 机器槽 → 区域 |
| `/moveslot?from=M&fs=S&to=M&ts=S` | 机器槽 → 机器槽（跨机器也行） |
| `/moveout?m=M&s=S&c=C` | 机器槽 → 容器 C（储藏区是 0） |
| `/move3?container=C&item=I&machine=M&slot=S` | 储藏区第 I 件 → 机器 M 的槽 S |
| `/dmtake?i=&to=` `/takeout?c=&i=&to=` `/putin` `/unstick` `/compactor` `/stashput` `/stashtake` `/stashrepair` `/stashrestore` `/afterhourmove` | 其他搬运 |

搬物品走 `Expel` + `UncheckedAccept`，绕过部分回调；必要时手动 `/inittemp`（该接口默认禁用）。

## 液体与化学（正常流程）

| 接口 | 说明 |
|---|---|
| `/liq?sk=inv&si=N&tk=inv&ti=N&tm=-1&ts=0` | 正常倒液：`WaterHelper.TransferLiquid`。源/目标可以是区域（`inv`/`dm`）或机器槽（`tm`/`ts`）；目标带滤芯会过滤 |
| `/dump?k=inv&i=N` | 倒空容器（正常倒掉） |
| `/empty?m=M&s=S` | 清空机器槽里容器液体（同上，走机器槽） |
| `/pour?ci=I&m=M&s=S&c=C` | 把储藏区第 I 件的液体全倒进机器槽里的容器 |
| `/filterinstall?m=M&k=inv&i=I` | 把区域里的滤材装进带过滤槽的容器子库存 |
| `/filterremove?m=M&to=inv` | 从容器过滤槽取出滤材 |
| `/watertest?k=&i=` `/waterscan?k=&i=&m=` `/faucetfill` `/faucettoggle` | 测水/扫描/接水龙头 |
| `/useon` `/useitem` `/activate` | 物品互动；`/useon?...&check=1` 只检查 may/can 不执行（旧 `/canon` 已删除） |
| `/usetablet` | 正常使用净水药片（见下） |

### 净水药片：`/usetablet`

```
/usetablet?sk=inv&si=<药片序号>&tk=inv&ti=<水容器序号>
/usetablet?sk=inv&si=<药片序号>&tm=<机器>&ts=<槽>
```

校验：药片带 `WATER_PURIFICATION_TABLET`（或 id 为 `water_tablet`）；目标带 `LIQUID_CONTAINER_TAG` 且非空。通过后调用 `WaterHelper.OnWaterPurificationTabletAdded`，并消耗一片（堆叠减一，单片销毁）。

游戏本体里这个效果函数没有接到任何物品使用入口，所以 `/usetablet` 是按正常使用语义补齐的入口：**有校验、调用游戏原函数、真消耗药片**。只去微生物和化学污染物，去不掉重金属。

实测：150ml 脏水 `CHEMICAL_CONTAMINANT 720→74`、`HEAVY_METAL 240` 不变，纯度 `9936→9979`，药片 5→4。`/useon` 对药片只走游戏自带的溶解逻辑（加 15ml 氯），不做净化。

### 反应 tick

游戏反应在机器槽/容器里由游戏 tick 推进，可以开关加热、把容器放机器槽里等。历史会话用 `/chem` 手动推进反应，那属于调试接口，正式版已禁用；正常流程请用机器本身的操作（`/opencontent`、`/mbuttons`、`/mpress`、`/recipe`、`/blend3`、`/boost` 等）。

## 机器 / 成型机 / 经营

- `/recipe?m=M&id=<recipe>` — 成型机选配方（不选 `CanOutput` 永远 False）。
- `/mbuttons` → `/mpress?i=N` 或 `/mpresstext?t=<文字>` — 点机器按钮（如"输出"）。
- `/blend3?m=M&grid=1&slot=2` — 搅拌机打碎。
- `/boost?m=M` `/boostmachine?m=M` — 触发涡轮增压/机器回调。
- `/shutter?mode=open|close` → 查 `/ui` 按确认 → `/guard` 确认 `shutterClosed:true` → `/endday`。
- `/ring` `/accept` `/sell` `/sellall` `/buy` `/buyall` `/report` `/aim` `/unaim` `/shoot` `/appraise` `/estimate` `/dialog` `/advance` `/dlgchoice` `/bargains` `/bargaindo` `/travel` `/outside` `/scavenge` `/returnnow` `/phone` `/buytech` `/service` 等经营动作。

## 养殖 / 水产接口（v0.112+）

| 接口 | 说明 |
|---|---|
| `/cage?m=N` | 动物笼读取：耐久、逃脱概率、升级/修理、笼内物品（带 creature 摘要）、分配器/屠宰机槽 |
| `/cageslotput?m=N&s=dispenser\|butcher&k=inv&i=I` `/cageslotget?m=N&s=...&to=inv` | 装卸分配器/屠宰机 |
| `/cageuseon?sk=inv&si=I&m=N&i=J[&check=1]` | 对笼内第 J 件（鼠/食物等）使用区域源物品（刀/标记笔/血清/手术工具） |
| `/ras?m=N` | 循环水养殖系统读取：水量、活鱼、过滤槽 0..3、水箱/分配器/屠宰机槽、升级次数、`tankChild` |
| `/rasslotput?m=N&s=water\|dispenser\|butcher&k=inv&i=I` `/rasslotget?...&to=inv` | 装卸水箱/分配器/屠宰机 |
| `/rasfilter?m=N&k=inv&i=I[&s=0..3]` `/rasfilterget?m=N&s=S&to=inv` | 装/取过滤槽 |
| `/rasuseon?sk=inv&si=I&m=N&i=J[&check=1]` | 对鱼缸内第 J 件使用刀/标记笔/取卵工具 |
| `/feed?m=N` `/feedput?m=N&k=inv&i=I` `/feedtake?m=N&i=I&to=inv` `/feedblend?m=N` `/feedempty?m=N` `/feedtarget?m=N&percent=P` `/feedauto?m=N&on=1\|0` | 牲畜饲料分配器：读取、进出原料、混合、清空储备、设置投喂比例、开关自动混合 |
| `/butcher?m=N` `/butcherset?m=N&page=cage\|tank&k=KEY&v=V` `/butcherrun?m=N` `/butchercontent?m=N` `/butchercopy?m=N` `/butcherpaste?m=N` `/butchertake?m=N&i=I&to=inv` | 自动屠宰机：读取全部设置/托盘、改设置、立即屠宰、切托盘内容、复制粘贴设置、取托盘 |
| `/itemat?k=inv&i=N` | 任意区域单品的完整 ItemJson（含 creature 摘要：鼠的年龄/体重/饥饿/健康/怀孕/疾病/朊病毒/是否标记，鱼的种类/阶段/体重/饥饿/健康/卵/是否标记） |
| `/invitems?m=N&c=K` | 捕获物品第 K 个子库存内的完整物品列表 |
| `/invput?m=N&c=K&k=inv&i=I` `/invtake?m=N&c=K&i=I&to=inv` | 把区域物品搬进/搬出任意子库存（等同正常 TryAcceptAll 流程，回调会跑） |
| `/invuseon?sk=inv&si=I&m=N&c=K&i=J[&check=1]` | 对任意子库存第 J 件使用源物品 |
| `/toggle?m=N` 或 `/toggle?k=inv&i=I` 或 `/toggle?m=N&s=S` | 调物品的 ToggleSlotItem（分配器自动混合、清洁机器人焚化炉/开关、DNA 弹盘、电流转换器、模组等） |

装/卸宿主槽和子库存索引可以先用 `/childinv?m=N`、`/machine?name=N` 看。`/ras` 的 `tankChild`、`/cage` 的 `gridChild` 就是 `/invput` 用的 c。

## 酿酒接口（v0.113+）

| 接口 | 说明 |
|---|---|
| `/brewstate?m=N` | 酒瓶状态：`state` 0 空/1 发酵/2 成品、`remainingNights`、`wineScore`、`yeastPower`、`age`、`qualityTier`、`counterfeit`、`canAge`、`volume`、`purity`、`waterScore`、酒精/浸出物/污染物 |
| `/brewstart?m=N[&force=0\|1]` | 开始发酵：`force=0` 走 `WineHelper.TryStartFermentation` 自检；`force=1` 直接 `StartFermentation` |
| `/brewcycle?m=N&days=N` | 直接调用该物品的 `onCycleEndSlotItemFunc` N 次：酒瓶推进发酵/自然陈化；催陈器跑一次催陈（含电量结算） |
| `/find?q=wine_rack` 等 | 通用；酒瓶/催陈器/酵母生物反应器 getId 按实际，酒成品 id 仍是 `wine_bottle` |

酿酒流程要点：酒瓶灌水 ≥749mL（`/useon` 水配给包到酒瓶，或 `/liq` 往空瓶倒）；原料/酵母放进子库存 0；`/brewstart`；用 `/brewcycle` 或正常过夜推进发酵；完成后 `wine_rack` 槽 0 放电池、槽 2 放酒，`/brewcycle?m=<rack>&days=1` 可额外陈化。酒瓶 `state=1/2` 时不能再补水/加料。酵母：普通 power2（2 夜），超级酵母 power4（1 夜），合成酵母（`wine_yeast_red`）会产出伪造酒（分数固定、不能陈化、带违禁标签）；酵母生物反应器（`wine_yeast_infinite`）不消耗并回到背包。

## 其他补充接口（v0.113+）

| 接口 | 说明 |
|---|---|
| `/reactor?m=N` | 简易微型核反应堆：完整性/衰减/发电/储电/升级点 + 全部节点等级/可用/可花费 |
| `/reactorspend?m=N&node=<id>` | 花 1 点升级节点（先 CanSpend；`/reactor` 输出可花费节点）；电子元件/废金属/垃圾对反应堆 `/useon` 可升级/修复，`/activate` 打开升级窗口 |
| `/faucetuse?k=inv&i=N[&check=1]` | 对水龙头接水（源容器自带的 Target 钩子） |
| `/cassette?act=play\|stop\|prev\|next` | 磁带播放器；需先用 `/find?q=cassette_player` 捕获（固定物，已支持）并用 `/slotput?k=inv&i=N&m=<播放器>&s=0` 放磁带（s=0 播放格，s=1 存放格） |
| `/vendcash?m=N` | 售货机/售水机取回现金；`/applyvending` 现支持 `metal_ingot` 升容量、其他材料升吸引力 |
| `/hopperinfo?m=N` `/hopperset?m=N&order=&keep=&mode=&filter=&color=&onAdd=&onMove=` `/hopperunlink?m=N` | 料斗配置读取/修改/断开；连接仍用 `/useon` 料斗对料斗（`filter=*` 不改、`filter=` 清空） |
| `/find?q=faucet` `/find?q=cassette_player` | 现在也能登记这两个不在 GetAllItems 里的固定场景物 |

## 摆放位置接口（v0.114+）

| 接口 | 说明 |
|---|---|
| `/itempos?k=inv&i=N` | 读区域物品当前占用的格子坐标：`minX/minY/maxX/maxY/w/h` |
| `/placeat?k=inv&i=N&t=inv&x=X&y=Y` | 把物品放进区域 `t` 的网格库存指定坐标（走 `TryInventorySlot` 校验） |
| `/placeadj?k=inv&i=N&tk=inv&ti=M&side=any` | 把物品摆到参照物 `M` 相邻的空位；side 可用 `any/right/left/top/bottom` |
| `/presets?m=N` | 读仓储管理器的预设（名称、keyCode/按键名、itemIds + 物品名） |
| `/presetnew?m=N&name=&key=F1` `/presetrename?m=N&preset=K&name=` `/presetdelete?m=N&preset=K` | 新建/改名/删除预设；key 可省略（None），支持 `F1` 或数字 KeyCode |
| `/presetadd?m=N&preset=K&item=<捕获序号>`（也可 `k=inv&i=N`） `/presetremove?m=N&preset=K&idx=I` | 往预设编组加入/移除容器或机器（存 uniqueId） |
| `/presetbind?m=N&preset=K&key=F1` `/presettoggle?m=N&preset=K` | 改预设快捷键 / 模拟按下快捷键打开整组窗口 |

用于能量阵列贴能量电池/机器、以及其他需要相邻或固定格位的效果。失败会退回原来的位置；移动后物品在区域里的下标可能变化，重新 `/tags`/`/itempos` 查。

## 调试接口（默认禁用，返回 403）

`/addliquid` `/setpart` `/setctemp` `/chem` `/heat` `/heattemp` `/filter` `/filterreg` `/tabletreg` `/tablet` `/fillwater` `/fillreg` `/wateract` `/tankexpand` `/inittemp` `/settag` `/autotag` `/flushblend` `/night` `/skipnight` `/waterlabel` `/faucetfill` `/spawngunbuyer` `/setbudget` `/clientarrive`

这些接口直接写化学/温度/液体、凭空灌水、跳过反应条件或直接把物品登记进机器。源码顶部 `ShopBridgeMod.DebugApiEnabled` 默认 `false`；需要时改 `true` 重新构建，`/ping` 的 `debugApi` 会变成 `true`。正常制作不要打开。

- 旧 `/tablet?m=&s=`：往机器槽容器套净水药片、不消耗药片，已禁用；用 `/usetablet`。
- 旧 `/tabletreg?k=&i=`：往区域容器套净水药片、不消耗药片，已禁用。
- `/chem` `/filter` `/filterreg` `/addliquid` `/setctemp` `/setpart` `/heattemp` 等都禁用。

## 机器槽位对照（实测）

| 机器 | 槽 0 | 槽 1 | 槽 2 | 槽 3 | 槽 4 |
|---|---|---|---|---|---|
| 搅拌机 | 化学模组网格 | 原料网格 | 容器 | | |
| 加热板 | 化学模组网格 | 容器 | | | |
| 蒸发器 | 电池 | 模组网格 | 容器 | 馏出液 | ? |
| 成型机 | 化学模组网格 | 容器 | 产出 | | |

## 已知偏差 / 踩过的坑

- 索引每次移动都会变；必须重新 `/tags`。
- `/slotput` 的 `k` 必须是区域名（如 `inv`），用 `k=dm` 不生效。
- 背包约 80 格；满了 `slottake` 会失败。
- 带滤芯的容器会过滤倒进去的东西。
- 蒸发器电池不够时夜里不蒸发；先查 `machine?name=15`。
- 梦尘成品瓶不能直接倒（`/liq`、`/useon` 都不行）。
- 净水药片去不了重金属；芬太尼靠现有前体只能到药用级（约 93%）。
- `/useon` 从 v0.111 起走 `GameItem.MayTarget/CanTarget/Target`；旧 `ItemBehaviourManager` 不再使用。
- 成型机查询/输出有排队竞争，等 1–2 秒再看。

## 逆向工具

- `CecilDump.exe <类型> [方法过滤]` — 用游戏自带的 `DseCecil.dll` 反编译 IL。
- `Callers.exe <名字>` — 反查谁调用了某个方法/字段。
- `DumpAll.exe` / `allmem.txt` — 全量类型成员表。
- `SearchIL.exe <字符串>` — 扫 IL 里的字符串/调用/字段引用（源码 `SearchIL.cs`）。
- 编译：`build-mod.bat`（csc + 游戏 Managed 里的 dll）。
