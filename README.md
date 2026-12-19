# Probably Stolen ShopBridge

ShopBridge 是《深空当铺：可能是偷的》（Probably Stolen）的本地 HTTP 桥接 mod。它把游戏里能观察和能做的操作暴露成本机 JSON 接口（`http://127.0.0.1:17890`），供本地工具或 AI 助手读取状态、排队执行动作。

仓库内还包含一个可选的 **Coopanion 扩展**，让 Coo 可以通过同一套接口玩这个游戏。

> 非官方项目，与 Questing Goose Studio 无关。本仓库不包含游戏本体、游戏 DLL 或反编译得到的游戏资源；使用它需要自备正版游戏。

## 当前版本

- **mod**：`0.116.0`，manifest `13.22.0`，按 Probably Stolen v1.0.1.5 开发。
- **Coopanion 扩展**：`0.3.0`，73 个工具，对齐 mod `0.116.0`。
- `release/ShopBridge-0.116.0/` 提供预编译的 mod 文件；`mod/` 是源码和构建脚本。
- 变更历史见 [CHANGELOG.md](CHANGELOG.md)，完整接口表见 [docs/API.md](docs/API.md)，扩展说明见 [coopanion-extension/README.md](coopanion-extension/README.md)。

## 目录结构

```text
mod/                      ShopBridge mod 源码、manifest 和构建脚本
  src/ShopBridgeMod.cs    主实现
  src/Capture.cs          物品/库存捕获的 Harmony 钩子
  manifest.xml            模组清单
  build-mod.bat           编译器调用脚本
docs/API.md               HTTP 接口速查
coopanion-extension/      Coopanion 世界扩展（73 个工具）
release/ShopBridge-0.116.0/
                         预编译 DLL + manifest（可直接安装）
CHANGELOG.md
LICENSE
```

## 安装 mod（玩家）

1. 退出游戏，确认没有游戏进程占用 DLL。
2. 把 `release/ShopBridge-0.116.0/ShopBridge.dll` 和 `manifest.xml` 复制到游戏目录下的 `Mods/ShopBridge/`（例如 Steam 默认安装位置是 `<Steam>/steamapps/common/Probably Stolen/Mods/ShopBridge/`）。
3. 启动游戏，在模组页批准/启用 ShopBridge，然后按游戏提示重启。
4. 验证：浏览器打开 `http://127.0.0.1:17890/ping`，应返回类似：

```json
{"ok":true,"version":"0.116.0","debugApi":false}
```

- 游戏运行时不能覆盖 DLL；每次替换 DLL 都要先退出游戏。
- 模组只监听 `127.0.0.1:17890`，不联网、不上传。请勿把该端口暴露到公网。
- 执行日志写在 `%LOCALAPPDATA%\ShopBridge\shopbridge.log`（运行时按当前 Windows 用户生成），不在仓库里，也不会包含到发布包中。
- 调试接口（直接改液体/温度/跳过正常校验）默认全部返回 403；`debugApi` 为 `false` 是正常状态。

## 构建 mod

需要 Windows、.NET Framework 4 的 `csc.exe`，以及游戏自带 `Managed` 目录下的 `Assembly-CSharp.dll`、`UnityEngine.*.dll`、`0Harmony.dll` 等程序集。仓库不包含这些游戏文件。

```bat
set "PROBABLY_STOLEN_MANAGED=C:\Path\To\Probably Stolen\Probably Stolen_Data\Managed"
cd mod
build-mod.bat
```

- 不设置 `PROBABLY_STOLEN_MANAGED` 时，脚本会尝试使用 Steam 默认路径 `%ProgramFiles(x86)%\Steam\steamapps\common\Probably Stolen\Probably Stolen_Data\Managed`。
- 产物在 `mod/out/ShopBridge.dll` 和 `mod/out/manifest.xml`；`mod/out/` 不提交到仓库。
- 构建脚本只编译源码，不修改游戏文件。

## HTTP 接口

- **只监听本机**：`http://127.0.0.1:17890`。
- **读接口**立即返回 JSON；**动作接口**排队后立刻返回 `{"ok":true,"queued":"..."}`，真正副作用在游戏主线程执行。动作是否成功通常要过一会儿重新查状态，或看 `%LOCALAPPDATA%\ShopBridge\shopbridge.log`。
- 常用入口：`/ping`、`/state`、`/guard`、`/tags`、`/captures`、`/find?q=`、`/machine?name=`、`/item?m=`、`/useon`、`/slotput`、`/mbuttons`、`/mpress` 等。完整列表见 [docs/API.md](docs/API.md)。
- 索引会随着物品移动变化：搬动后重新查询 `/tags` 或 `/captures`，不要一直用旧下标。
- 开始游玩前建议备份存档。这个 mod 会真实修改游戏状态（卖货、开枪、使用物品等）。

### 调试接口

源码顶部有 `DebugApiEnabled`，默认 `false`。它打开的是直接写液体/温度/跳过正常流程的接口，只适合调试；正常游玩不要打开，否则会做出“来源不明”的产物。接口列表在源码的 `DebugApiPaths` 里。

## Coopanion 扩展（可选）

`coopanion-extension/` 是一个 Coopanion 世界扩展，面向 Coo。它只和本机的 ShopBridge 通信，不访问网络。

- 安装：把 `coopanion-extension/` 复制为 Coopanion 扩展目录下的 `cortico-world-probably-stolen`，然后重启 Coopanion 核心。扩展文件更新后也需要重启 Coopanion 才会重新读取 `index.ts`；只重启世界不够。
- 前置：mod 已经启动并在 `127.0.0.1:17890` 监听；否则所有扩展工具都会明确返回“ShopBridge 没响应”。
- 工具列表、使用说明和已知限制见 [coopanion-extension/README.md](coopanion-extension/README.md) 与 [coopanion-extension/src/ENV_PROMPT.md](coopanion-extension/src/ENV_PROMPT.md)。
- 扩展版本 `0.3.0` 共 73 个工具，覆盖店铺经营、物品/子库存、机器操作、养殖/水产、酿酒、网格摆放、仓储管理器预设、水质检测、垃圾场储物、报废机器拆解和枪械操作等。旧的 `ps_watertreat`、`ps_fillwater`、`ps_chem`、`ps_filter` 因对应调试接口停用已删除。

扩展中的 `ps_ruined`、`ps_gun`、`ps_waterlab` 等进阶工具会把参数传给 mod 的对应接口；它们的大部分只读路径做过验证，但部分写操作还没有在所有道具/场景下逐一实测。使用前请先备份存档。

## 状态与已知限制

- mod 的核心操作在 v0.116.0 做过游戏内回归；仍可能存在未发现的边界问题。
- 部分读接口目前在 HTTP 线程直接访问 Unity 对象，属于已知架构限制；`Capture` 的静态集合也不会在读档时自动清空。长期多读档后，捕获列表可能累积旧对象。
- 少数旧读接口在异常路径下可能输出不完整的 JSON。
- 游戏更新可能改变内部类型/字段/私有方法，导致 mod 无法加载或部分接口失效。本仓库只针对 Probably Stolen v1.0.1.5 开发和验证。
- Coopanion 扩展的 `ps_ruined`、`ps_gun`、`ps_waterlab` 等进阶工具的状态修改路径尚未在真实存档中全部走通。

## 开发说明

代码主要由 AI 辅助生成，之后经过游戏内功能测试和若干轮代码审计。欢迎通过 issue 或 PR 指出问题；提交问题时请尽量写明游戏版本、mod 版本、复现步骤和 `%LOCALAPPDATA%\ShopBridge\shopbridge.log` 中相关日志（请先自行删掉不想公开的内容）。

本仓库只提交自己的源码、文档和预编译 mod DLL；不包含游戏本体、游戏程序集、反编译 dump、存档或带个人路径的日志。

## 许可证

本仓库代码采用 [MIT License](LICENSE)。游戏名称、游戏资源及其相关权利归其权利人所有；本许可证不授予游戏本身或任何游戏资源的权利。
