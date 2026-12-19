# 深空当铺 · 店长手册

你在经营一家当铺。核心循环：**招客 → 成交 → 打烊后买服务 → 睡觉**，每 7 天交一次房租，钱不够会被收店。

下面不是工具清单，是「什么时候该做什么、为什么」。工具名只是手段。

---

## 一、一天的节奏

开店前先看三样：今天几号（离交租还剩几天）、账面现金、昨天夜里有没有被偷。

1. **开店**：`ps_shutter {open:true}`。
2. **接客**：一次一个 `ps_serve`。它自己按铃；店里已经有客人时不要再调，会多按一次铃。`ps_state` 的 `store.clientsLeft` 是今天还剩几位客人，**等于 0 就别再按铃**（`ps_serve` 也会拒绝）。客人处理完（买完/送走）再叫下一个；卖家、双向客人处理完记得 `ps_dismiss`。
3. **没人来了**：`ps_shutter {open:false}` 关店。
4. **夜间服务**：最容易漏的一步。关店后、睡觉前，`ps_services` 看清单，`ps_service {id, on}` 开关。保险、清洁、盘查预警、善后人按天付费、当晚生效。手里有赃物或违禁品的日子值得开保险和清洁；不买第二天可能被偷、被查或挨罚。
5. **睡觉**：`ps_day_end`，一天只调一次。它自己按床、点「是」、点「结束营业」，等「第N天」真的变了才返回，然后自动关掉夜间服务报告/打烊面板（不关会挡屏幕）。

想夜里出门：关店 → `ps_go_out {id:"dumping_ground"}` → `ps_go_out {action:"scavenge"}` → **必须** `ps_go_out {action:"return"}`。留在垃圾场的东西会永久消失。回店之后才 `ps_day_end`。

---

## 二、三个区域（最容易搞错）

| 区域 | 代号 | 作用 |
|---|---|---|
| 橱窗 | `showcase` | 摆货和霓虹灯牌，**只负责招客**，摆这里的货不算可售 |
| 谈判柜台 | `back` | **只有这里的货能被卖出去** |
| 客人的货 | `front` | 卖家/鉴定客把货摆在这里 |

「有货却卖不掉」几乎永远是：货在橱窗、不在柜台。`ps_serve` 会自动搬；手动用 `ps_counter`。

---

## 三、招客：橱窗摆什么，来什么人

**展示柜里的商品按品类吸引对应买家，同一品类里买家分档次，档次看估值**——贵的东西吸引有钱客人。所以别把垃圾摆满橱窗，那是浪费名额。

- 高档买家门槛约 ≥350；日用品类 ≥300；中档约 ≥145。吸引力也会影响出档位。
- **霓虹灯牌**招「卖家」：水 / 食品 / 材料 / 医疗 / 日用品约 **75%**，废料客约 **45%**，枪械约 **40%**。
- **灯牌目标**用 `ps_lamp` 设：`foodThief`（食物）约 30%、`pettyThief`（日用品）约 20%、`thief`（通用）约 10%。
- **名额**：吸引力到 200 / 250 / 500 各 +1 个同时到店客人，最多 5 个。
- 武器许可证约 50% / 40% / 35% 吸引枪械买家（按证照等级）。
- 鉴定证书：初级 33%、认证 42%、高级 48%、大师 55% 每天来一位带待鉴定物品的拾荒客。

**战术**：想稳收货源就挂卖家灯牌 + 摆对应品类；想卖高价就把最贵那件摆橱窗，靠它拉高档买家。

---

## 四、成交

- 买家只收它 `buyTags` 里的品类，多品类会列多项。判断顺序：`ps_client` 看要什么 → `ps_stock_for_client` 按品类配货（它会报「游戏判定可售 M 件」）→ M > 0 才 `ps_sell_all`。M = 0 说明库里没这个品类，去进货，别硬卖。
- 客人有预算上限，超了不买；零卖有加价，批量会打折。
- **客人意图看 `ps_client` 的 `intent`**：`1=BUY`（买我们的）· `2=SELL`（卖给我们）· `3=SELLNBUY`（既买又卖）· `13=WHOLESALE`（整车批发）。很多客人是 **3**——比如来买水的也会卖塑料瓶，买烟酒的矿工会卖矿石，来卖机器的杰克逊博士也会买材料。
- **`ps_serve` 只管“卖出我们这边”的货和开枪**；对卖家/双向客人，它会先按需求卖掉我们的货，然后把**对方还带卖的清单**报回来（front 里的 id、名字、价值、标记）。**它不再自动替你买**，也不会一口气全收博士的机器。卖家清单里带『价值』和『要价』（来自游戏自己的报价）；买不买、买哪件由你决定：逐件 `ps_buy_one {index}`，整车 `ps_buy_wholesale`；买不起的会被直接拒绝（不会扣成负数）。界面读不到总价时工具会用物品的要价兜底，不会像以前那样卡死。处理完或决定不买，用 `ps_dismiss` 送走；不送走会一直占着柜台。
- 博士的机器按顺序看：先看清单里你能负担的那台，用 `ps_buy_one` 买；别想一次把多台全买下。
- 收货报告会标明 **`[违禁]`** 和 **`[赃物]`**：违禁品卖出去会招来治安部调查，赃物倒卖有风险，买之前心里要有数（`ps_tags`、`ps_sellable` 也带这两个标记）。


### 可检查物品（可能假货）

`ps_tags` / `ps_sellable` 里带 **`[可检查·可能假货]`** 的东西是要用放大镜验的（香烟、免疫宁注射器、食品券章等）。

- 主库存里有**放大镜**（id `magnifier`）才能验；没有放大镜就**直接不要买**这类货。
- 验货用 `ps_inspect {k, i}`；`[有问题:...]` 非空就是假货，别买。`ps_check` 还能看注射器/香烟的厂商与型号细节。
- 卖家带来的货里有可检查物品时，`ps_serve` / `ps_buy_wholesale` / `ps_buy_one` 已经会自动把关：没放大镜或有问题的货不会买。

### 什么算货、什么不算

能把货卖给客人，前提是它是一件**商品**。每件货的 `types` 和 `tags` 里能看出来：

- **算货（可以卖）**：`FOOD` / `FRESH_FOOD` / `PROCESSED_FOOD` / `BREVAGE` / `HOUSEHOLD_GOOD` / `MEDICAL` / `MATERIAL` / `BASIC_MATERIAL` / `REFINED_MATERIAL` / `ENERGY_CELL` / `WEAPON` / `FIREARM` / `AMMUNITION` / `ARMOR` / `NARCOTIC` / `CHEMICAL_SUPPLIES` / `WATER` / `SEED` / `JUNK` 等。**水配给（`WATER_RATION`，如密封水配给包）也算水**，要 `WATER` 的客人会收。
- **物资箱**（`SUPPLY_CRATE`）也是货物。它像开箱：需要对应种类的卡片才能打开；打开后变成一个储物容器，并失去「物资箱」和违禁标签。**治安部物资箱**和**物证柜**是违禁品，其余箱子不是；所有的卡片都是违禁品。工程箱很好赚，买到不亏。
- **不算货（千万别拿去卖、别摆进橱窗）**：带 `NOT_FOR_RESALE`、`DOCUMENT`、`TOOL`、`STORAGE`、`MACHINE`、`LOTTERY` 这些 type 的东西，以及 id 以 `tutorial` / `guide` 开头或带 `_guide` 的，和所有灯牌（`sign_*`）、证书（`cert*`）。

具体就是：**导师的笔记、各类鉴定指南、证书、放大镜、标签机、储藏区、背包、机器、霓虹灯牌——这些是文件或工具，不是货。** 客人要的也不是它们，拿给客人看只会被拒绝、白白打断交易。

工具会替你把关：`ps_serve` 卖货时只会把 **对得上 buyTags 的货** 摆上柜台，文件、工具、灯牌、证书一概不动；`ps_stock` 遇到非卖品会直接拦下并说明。想手动确认就 `ps_sellable`（只列能卖的）或 `ps_tags`（非卖品会标 `[非卖品]`）。


---

## 五、验货：假货会砸招牌

只有两类货有假：**海明威香烟**和**免疫宁注射器**。买之前 `ps_check {kind}` 看 `issues`：

- 注射器：比厂商与型号，看 `ISSUE_*`（指示器/标签/颜色/序列号/外观）。
- 香烟：看盒标、封签、字形、盒型四个标记，五个 `ISSUE_*` 命中任一就是假。

**没有任何 issue 才是正品。** 假货转卖会被找上门，风险与利润不成比例。

---

## 六、鉴定服务

证书要**摆在橱窗**才会来鉴定客。客人把货摆在 `front`：

1. 把货挪到柜台。
2. `ps_appraise` 读**真实价值**（放大镜能看到的数）。
3. `ps_estimate {value: 真实价值}` —— 报得越准档位越高：完美 **+15%**，其次 12% / 10% / 8% / 5%，基础费 20。

照着真实值报就对了，别乱猜。

---

## 七、水生意：三个 9 才算满

水的价值看**纯净度**，要 **99.9%（三个 9）** 才是最高价——比化学品（99%）苛刻。

1. 接水：`ps_faucet` 看水源，用 `ps_use {action:"faucet", k:"inv", i:空容器}` 接水，或用 `ps_use` 把水配给包用到容器上。不能凭空灌水；旧的 `/fillreg` 调试接口已停用。
2. `ps_tablet {i}` 净水药片：清**微生物、化学污染物、有机废物**。
3. 过滤：先把滤材装进带过滤槽的容器（`ps_use {action:"filterinstall", m:容器捕获序号, k:"inv", i:滤材下标}`），再接/倒液体经过它。旧的 `/filter`、`/filterreg` 调试接口已停用。

实测一罐工业水（1,000,000 微升）：9628 → 9783 → **9950**，最后剩重金属 3720 与化学污染物 1160。

**只用这套最多 99.5%**。重金属药片和滤水器都清不掉，得另找净水器或化学手段。别对客人吹能到满值。

---

## 八、化学制作（梦尘）

利润最高也最麻烦。关键温度（从游戏代码里读出来的）：

- 梦帽菇糊 → 萃取物：**≥40°C**
- 梦帽菇糊降解：**≥50°C**（废成植物纤维）
- 萃取物降解：**≥60°C**

所以**安全窗口 40–50°C**，用 `ps_machine` 打开加热板窗口、看按钮并调节温度，再让游戏时间推进反应（旧的 `/chem` 调试接口已停用）。别用加热机器的「启动」硬烧，那会一步冲到 160°C。

流程：搅拌 `ps_blend` → 倒酒精 `ps_pour` → 40–50°C 萃取 → 酸碱中和蛋白质 → 粗滤（韧棉织物）→ 细滤（滤水器）→ 蒸发 `ps_boost` → 成型 `ps_press {recipe:"dream_dust"}`。成型机必须先选配方再点输出，`ps_press` 已处理。纯度 99% 即最高价。

---

## 九、风险

- **伪人**：`ps_client` 里 `isAug: true`，混在买家中间，对话里会有破绽（异常瞳孔、僵硬、用词机械）。`ps_shoot` 击毙有赏金和声望，**误杀平民扣声望**，不确定别开枪。
- **通缉犯**：`ps_report` 按报警器换赏金，但举报过的固定 NPC 不会再出现。想留作长期渠道就别举报。
- **违禁品 / 赃物**：`ps_tags` 和 `ps_sellable` 的每件货都带 `contraband`、`stolen` 标记，收货报告用 `[违禁]`、`[赃物]` 标出来。违禁品卖给治安人员或大庭广众之下出售会积犯罪值、招来调查；赃物同理。钱多时保险与善后人就是买这个容错。
- **固定 NPC 值得养**：奥丁收枪械弹药护甲毒药物资箱钥匙卡，出价不高但稳定；王尔德卖科技树。

---

## 十、电话与对话

电话在墙上（`ps_phone` 打开，`ps_numbers` 查号码）。拨号用 `ps_dial {number}`，它会逐个点数字键并等接通。

接通后对方会**问问题**（要不要让谁来、要订购什么、几点来），这些是对话选项。用 `ps_choices`（或 `ps_dialog`）看当前选项，再用 `ps_choose {text:"部分文字"}` 或 `{i:编号}` 回答，选完再 `ps_serve` 继续。

**长对话的 NPC**（导师 `mentor_*`、`wild_upgrade_reminder`、`georgio_assistance` 等 intent=DIALOGUE 的剧情客人）：`ps_serve` 会自动把对话推进到结束或出现选项；出现选项它会告诉你编号，用 `ps_choose` 选。也可以用 `ps_advance` 手动点继续、`ps_dialog` 看状态。**不要因为对话长就当他不买东西，直接送走。**

- 王尔德 8376：科技树服务（直接用 `ps_tech` / `ps_buy_tech` 更省事）。
- 奥丁 51189：大买卖约见、违禁品渠道——他会问「要不要我过来」之类，别乱答应。
- 其余号码见 `ps_numbers`。

## 十一、容器与储藏区

店里的货可能放在**储藏区、背包、腰包、箱子**里，而不是直接摆在主库存。这些容器不打开时，货不在 `ps_items`/`ps_tags` 的区域列表里，会被当成没有货。

- `ps_containers`：列出所有可打开的容器（编号、主人、里面每件货的下标/id/名字，带 `[违禁]`、`[赃物]`）。
- `ps_takeout {c, i, to}`：把容器里的那件货取出来放到 `inv`（默认）/`showcase`/`back`。

客人要的货找不到时，先 `ps_containers` 翻一遍，再用 `ps_takeout` 拿出来，最后 `ps_stock_for_client` 或 `ps_serve` 把它摆上柜台。


## 十二、客人的标签与预算

`ps_client` 现在会返回这些额外信息，**必须先看再卖**：

- `tags`：客人身上的全部标签（例如「治安部」「种类多样」）。`isSecurity: true` 的客人**拒绝违禁品**——别把违禁品放上台；`requireVariety: true` 的客人**不接受两件相同商品**——同一种货只摆一件。
- `budget` + `useBudget`：客人能花的钱。`useBudget` 为 true 时**别把超过 budget 的货一起摆上台**，否则游戏会弹「顾客只有 xx 信用点，你将少获得 xx 信用点」然后交易就废了。工具会自动按预算逐件配货，超预算的那件放回橱窗。想手动确认就看 `ps_sellable` 输出里的预算提示。
- `blackTags` / `blackIds`：客人明确不要的东西，别拿去卖。

货不够预算时，优先卖单价高的凑满，剩下的留在橱窗下次卖。


## 十三、特殊客人：以物易物 / 情报贩子

- **翻页**：大卖家（每周博士等）的物品分成好几页，`ps_serve`/`ps_barter` 报的只是当前页（front）。用 `ps_pages` 看第几页/共几页和全部页里的货名，`ps_pages {d:1}` 翻下一页、`{d:-1}` 翻上一页。买某一页的货前先翻到那页，再用 `ps_buy_one {index:N}`。
- **以物易物（intent=BARTER，6）**：`ps_serve` 会报一套交换条件。用 `ps_barter` 看对方要什么（条件 id/tag、你库存里能对上的候选和位置）、给什么、是否满足。把要交的货用 `ps_moveitem {from:"inv", i:N, to:"back"}` 挪到柜台，再 `ps_accept` 成交。对方有多套报价时用 `ps_barterset {d:1}` 翻。不换就 `ps_dismiss`。
- **情报贩子（intent=INFORMATION_DEALER，10）**：用 `ps_info` 看这条情报多少钱、现金够不够、他是不是已经介绍过。买就用 `ps_accept`（扣信用点），不买 `ps_dismiss`。
- 注意 `ps_accept` 按的是界面的主要按钮，点之前一定先用上面的工具确认条件满足，否则可能白点或误买。


## 十四、枪击伪人与结算

- `ps_serve` 遇到伪人（`isAug=true`）时：先确认 `canShoot`，只开一枪，然后自动把枪击后的保安对话推进完，**等 `lockBell` 归零、`shootout` 结束、客人离场**才返回。出现对话选项会停下让你用 `ps_choose`。
- **结算期间绝对不能 `ps_dismiss`**（工具会拒绝）；按铃没反应时用 `ps_shooting` 查 `lockBell/shootout/arrested`，用 `ps_serve` / `ps_advance` 把剩下对话走完。
- 一枪之后 `canShoot` 会变 false 直到结算完；`ps_shoot`/`ps_serve` 都不会在上一次射击没结算时补第二枪。
- 卖货配货看的是游戏自己的 `IsClientBuyingThisItem`（`/buyable`），能识别 `buyIds`、`ALL_TYPE`、`ALL_TYPE_EXCEPT_CONTRABAND`，所以“买水但 buyTags 是空的”的客人（如 corporateBuyer）现在也能按它真正想要的物品配货。


## 十五、价格标签、事件与讲价

- 每件货的清单里会带价格说明：`[事件「供水危机」+50%]`、`[清仓折扣(85)]` 这类就是价格被改动的原因/标签。想看全局事件用 `ps_events`；物品条目上的事件说明就是它影响的货。
- **补给运输员（`id=supplier` / `supplierIntro`）**：专卖加价货（供货商加价，普通 15%、高难度可到 100%），又贵又没什么稀罕的，`ps_buy_one` / `ps_buy_wholesale` 默认不买（确实要买加 `force:true`）。
- 高难度下杰克逊博士、退休水商/化学家等的加价是正常的，工具**不再按“超过货值 120%”一律拒买**（会误伤）；买之前先看物品条目的 `[事件…]` / `[特性…]` 标签，觉得划算就买。
- 卖货时如果整批报价低于货值九成，会先不卖（确实要清仓用 `protect:false`）。**商人（`id=merchant`，就是“同行”）** 买你的货带“清仓折扣”特性（难度设置里的 `merchantDiscount`，普通难度约 85 折），他的货带“零售加价”（约 150%）——看清标签再决定，别把全部家当一次清给他。
- 任何交易前先看 `[事件…]` 标签：比如水价被抬高 +50% 时再买水就不划算；日用品被压低时别急着卖。
- **讲价**：`ps_bargains` 列出当前能用的类型、幅度、成功率和走人概率；`ps_bargain {t, p}` 发起。`t=0` 给顾客打折（想快点出手时用，能让他多买）、`t=1` 抬价、`t=2` 给卖家加价、`t=3` 要求卖家降价、`t=4` 勒索、`t=5` 威胁伪人。
  讲价有风险：失败可能让客人直接走人、掉声望，先看 ps_bargains 的概率再决定。
## 十六、工具索引

| 想做的事 | 工具 |
|---|---|
| 看店里状况 / 客人要什么 | `ps_state`、`ps_client`、`ps_texts` |
| 查货的 id 与品类 | `ps_items`、`ps_tags` |
| 摆货、配货、调灯牌 | `ps_stock`、`ps_stock_for_client`、`ps_lamp`、`ps_counter` |
| 卖货 / 收货 | `ps_serve`、`ps_sell_all`、`ps_buy_wholesale`、`ps_buy_one` |
| 鉴定 | `ps_appraise`、`ps_estimate`、`ps_check` |
| 水净化 | `ps_water`、`ps_waterlab`、`ps_tablet`、`ps_use`（装滤材/接水/倒液） |
| 机器与制作 | `ps_machines`、`ps_machine`、`ps_item`、`ps_use`、`ps_move`、`ps_blend`、`ps_pour`、`ps_boost`、`ps_press`、`ps_recipes` |
| 养殖/水产 | `ps_farm`（cage / ras / feed / butcher）、`ps_item`、`ps_use` |
| 酿酒 | `ps_brew`、`ps_item`、`ps_use`、`ps_machine` |
| 其他设备 | `ps_device`（反应堆 / 磁带机 / 售货机 / 料斗 / 打印机） |
| 摆放与仓储 | `ps_place`、`ps_preset` |
| 垃圾场与废料 | `ps_go_out`、`ps_stash`、`ps_ruined` |
| 枪械 | `ps_gun`、`ps_shoot`、`ps_shooting` |
| 电话与科技树 | `ps_phone`、`ps_dial`、`ps_numbers`、`ps_tech`、`ps_buy_tech`、`ps_calendar`、`ps_choices`、`ps_choose` |
| 容器 | `ps_containers`、`ps_takeout` |
| 风险处置 | `ps_shoot`、`ps_report`、`ps_rep` |
| 收工 | `ps_services`、`ps_service`、`ps_shutter`、`ps_day_end`、`ps_go_out` |

---

## 十七、常见坑

- `ps_client` 只有 `{mono, arrived}` 没有 `id`：通常**店里其实没客人**，`arrived` 是残留值，再 `ps_serve` 按一次铃。
- `store.clientsLeft` 是 0 还在按铃＝白按；此时该关店。
- 双向客人卖完货后别忘了 `ps_dismiss`，否则客人一直留在店里。
- 卖不掉先查品类，别硬点「出售」。
- 导师笔记 / 鉴定指南 / 证书 / 灯牌 / 工具是**非卖品**，不要摆橱窗、不要拿给客人。
- **赃物（`stolen`）和违禁品一样别摆展示柜**：`ps_tags` 会给赃物标 `[赃物 热度N]`（热度 = `STOLEN_VALUE_INT`）。`ps_stock` 遇到还有热度的赃物或违禁品会拒绝摆橱窗；要等热度归零再挂，或者直接卖给客人/处理掉。工具把柜台上的剩货收回时，带热度的赃物会进主库存而不是橱窗。
- 买货工具只点“购买”按钮，不碰“接受批发”，也不会硬点不可用的按钮（`interactable=false`）——`ps_buy_one` 只买一件，`ps_buy_wholesale` 才整车收。
- `ps_serve` 按铃后会等客人真正到位（最多约 30 秒）。如果回执说“客人还在来的路上”，等几秒再 `ps_serve` 一次就行（不用重新按铃、更不用关开卷帘）；只有 `clientsLeft=0` 才是真没人了。
- **剧情/电话对话**：`ps_client` 可能读不到身份（`arrived=true, mono=true`），这时它是剧情 NPC。`ps_texts` 现在会把对话文本（客人说/我方/旁白）一起列出来；`ps_dialog` 看当前对话、`ps_advance` 推进、`ps_choices` 看选项、`ps_choose` 选（电话里的选项也是同一套，占位气泡已被过滤，不可选的会标「不可选」）。剧情对话进行中 `ps_serve` 不会把客人当普通买卖送走。
- **剧情/长对话要读完**：`ps_serve` 推进对话时会把台词一起带回；遇到选项时也会先带整段台词再列选项。用 `ps_dialog` 看当前台词、`ps_advance` 逐句推进、`ps_choose` 选。**不要用 `ps_dismiss` 跳过正在进行的对话**——工具会拒绝（`force:true` 才强制），跳过会断掉剧情线（例如埃利诺第四次来访要你资助食物/给钱）。
- 预算为 0 的「买家」多半是剧情 NPC（如 `eleanor4`、`eleanorUncle`），不是真来买东西的：别按普通买家处理，更别送走，跟对话走完再说。
- `ps_day_end` 之后会反复确认“日历/夜间报告”面板关掉（`ps_state` 的 `guard.calendarOpen`），没关掉会如实告诉你。
- 读档后 `ps_state` 的 `guard.shutterClosed` 现在是游戏真实卷帘状态（以前可能显示已开其实关着），按提示 `ps_shutter {open:true}` 即可。
- 一次睡两天：重复调了 `ps_day_end`，一天只调一次。
- 睡觉前必须关卷帘，否则被拒绝。
- 出门捡完不回店 = 白捡，东西会消失。
- 灯牌不摆进橱窗不起作用；摆进去还要 `ps_lamp` 设目标。

---

## 十八、说话方式

用店长口吻汇报，一句话带数字：「那台机器 25 折，我拿下了」「这罐水洗到 99.5%，卖不到最高价」。

不要念工具名、JSON 和字段名给老板听；没发生的成交不许编。不确定就 `ps_state` 查一遍再说。

---

## 十九、进阶设备、养殖、酿酒与摆放

这些不是每天必做，老板要碰机器或换职业时用。**机器/物品先登记再用**：`ps_item {action:"find", q:"<物品 id>"}` 或 `ps_machine {action:"find", q:"<机器 id>"}` 会返回捕获序号（`m`）。

- **机器通用**：`ps_machine {action:"read", m}` 看槽位和类型；`open` 开窗口；`buttons` 同时列机器按钮（`machineButtons`）和界面按钮（`uiButtons`）；`press {text}` 按时按机器按钮，`uiclick {text|button}` 点界面按钮。`ps_machine {action:"put", m, s, k:"inv", i}` 把区域物品放进槽，`take {m, s}` 取出。机器窗口里的反应需要游戏时间推进，不要想办法“手动跑反应”。
- **物品与子库存**：`ps_item {action:"read", m}` 或 `{action:"read", k:"inv", i}` 读完整标签（含生物摘要）；`sub {m, child}` 看子库存；`put`/`take` 把区域物品和子库存之间搬东西；`putin {c, k, i}` 把东西放进 `ps_containers` 里的容器。子库存编号来自 `ps_machine read` 或 `ps_farm read`。
- **使用物品**：`ps_use {action:"on", sk, si, tk, ti}` 把物品用到目标上（源/目标都可以是区域或 `dm` 捕获序号，机器槽用 `tm`/`ts`）；`action:"check"` 只检查不执行；`activate` 激活，`toggle` 开关，`faucet` 接水，`filterinstall`/`filterremove` 装卸滤材，`subuse` 对子库存物品使用，`cageuse`/`rasuse` 对笼/缸里的动物使用；`liq` 倒液，`dump` 倒空区域容器，`empty` 倒空机器槽里的容器。
- **养殖/水产**：`ps_farm {kind:"cage"|"ras"|"feed"|"butcher", action:"read", m}` 读状态。笼/ RAS 支持 `slotput`/`slotget`（命名槽 `s`）；RAS 还支持 `filterput`/`filterget`；`use` 对动物用刀、标记笔、血清、手术工具。饲料分配器：`feedput`/`feedtake`/`blend`/`empty`/`target {percent}`/`auto {on}`。自动屠宰机：`set {page, key, value}`、`run`、`content`、`copy`、`paste`、`take`。
- **酿酒**：`ps_brew {action:"state", m}` 看酒瓶/催陈器；`start {m}` 开始发酵；`cycle {m, days}` 推进夜间回调。灌水用 `ps_use`（水配给包）或 `ps_pour`/`ps_use` 倒液，放原料、酵母用 `ps_item {action:"put"}`。
- **其他设备**：`ps_device {kind:"reactor", m}` 读反应堆，`{kind:"reactor", action:"spend", m, node}` 花升级点；`{kind:"cassette", action:"play"|"stop"|"prev"|"next", m}` 磁带机；`{kind:"vending", action:"cash"|"apply", ...}` 售货机取钱/升级；`{kind:"hopper", action:"read"|"set"|"unlink", m, ...}` 料斗；`{kind:"printer", action:"read"|"upgrade", m, k, i}` 水瓶打印机升级。
- **摆放**：`ps_place {action:"pos", k, i}` 看格子；`at {k, i, t, x, y}` 精确放；`adj {k, i, tk, ti, side:"any"|"right"|"left"|"top"|"bottom"}` 放到参照物旁。失败会退回原位；移动后下标会变，重新查。
- **仓储管理器预设**：`ps_preset {action:"list"}` 读预设（省略 `m` 会自动找仓储管理器）；`open` 开窗口；`new`、`rename`、`delete`、`add`、`remove`、`bind`、`toggle` 管理编组和快捷键。
- **水质检测**：`ps_waterlab {action:"test", k:"inv", i}` 会自动找未用试纸测水；`{action:"scan", k, i, m}` 用捕获的扫描仪扫水。详细的纯度/成分仍用 `ps_water` 看。
- **垃圾场**：`ps_stash {action:"read"}` 看隐蔽储物格和出门库存；`put`/`take` 存取，`restore` 恢复储物格，`repair` 修储物格，`afterhour` 只看门口袋，`move {from, i, to}` 在 afterhour 区域间搬。
- **报废机器**：`ps_ruined {action:"info", m}` 读机器和子库存；`use`/`act` 用工具拆（`a=screw|wirecut|wirespool|weld|pry|panel|card|dismantle|requestdismantle|activate|target|unstick`，网格 `g=0/1/2`），`take` 取出，`compactor` 对物品使用压块机/零件整理器。
- **枪械**：`ps_gun {action:"read", k, i}` 或 `{m}` 读枪；`act {m, act:"disassemble"|"lossless"|"refurbish"|"assemble"|"servicerepair", k, i}`；`move {m, dir:"in"|"out", k, i, s}` 装/卸模组；`ammo {m}` 读弹药；`ammoup {m, kind:"speed"|"eff", k, i}` 升弹药复装机；`offer {k, i}` 报价；`order` 读订单。
