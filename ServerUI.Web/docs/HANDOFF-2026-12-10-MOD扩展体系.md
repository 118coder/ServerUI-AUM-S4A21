# 交接文档 · DLL 扩展升级为 MOD 扩展体系（统一 ZIP 合集格式）

日期：2026-12-10
工作目录：`E:\Game\S4A21_CN\AUM管理组件`
涉及工程：`ServerUI.Web`（管理器 Web 版，主改动）、`ServerUI`（旧工程服务，仅链接）
参考规范：`E:\Game\JP-ARAD\登录器二次开发包\MOD开发文档.md`（90JP 统一 ZIP 合集格式）

---

## 一、结论先行

在现有「DLL 扩展」架构旁新增并行的 **MOD 扩展体系**，严格遵循 90JP 稳定 MOD 规范：

- **统一 ZIP 合集格式**：根 `version.json(kind=collection)` + 一级子项目录各一个 `version.json(kind=mod)`；
  子项资源四类：`PVF/`（任意内部路径）、`NPK/ImagePacks2|SoundPacks/*.npk`、`DLL/*.dll`、`OTHER/dstr.txt`。
- **识别**：扫描 `AUM管理组件\MOD\*.zip`，解析两级元数据，做结构校验（阻止/警告分级）。
- **加载/应用**：整文件覆盖 + 靠前优先；PVF 用仓库自带 `PvfLib` 合并进 Script.pvf；NPK/DLL/OTHER 复制到位。
- **启用/禁用**：子项开关；**行首手柄拖拽排序（越靠前越先读取/使用，同路径 PVF 取靠前）**；齿轮（`pvfParameters` 整数参数）。
- **保持服务端流程兼容**：**不修改服务端二进制**，通过环境变量 `PVF_ARCHIVE_PATH` 让 DfoServer 读取合并后的 PVF；
  客户端 `Script.pvf` 覆盖前自动备份，可一键恢复。
- **便利性**：服务端运行中应用 MOD 时，前端弹窗询问「是否立即重启服务端并应用」。

样例：`MOD\示例-赛丽亚商店珊瑚果冻.zip`（已放入实际 MOD 目录），在**赛丽亚商店**（NPC 2 / 商店 ID 15 /
`itemshop/(r)EquipmentShop7.shp`）的**第 3 页「其他」加入珊瑚果冻（物品 ID 1059），售价 500 金币**，
并附带**齿轮参数示例**（`etc/raid/anton.etc` 的 `[RAID START MINIMUM MEMBER]`，默认 5）。

---

## 二、关键落点（按交接文档确认）

- 赛丽亚（Seria）NPC ID = `2`（`npc/npc.lst`）；其商店由 `itemshop/itemshop.lst` 的仓库 ID `15` 指向
  `itemshop/(r)EquipmentShop7.shp`（`[NPC] 2`，`[etc shop]`，含多个 `[tab]`）。样例把珊瑚果冻(1059)插入第 3 页「其他」，并把 `[price]` 改为 500。
- 珊瑚果冻 = `stackable/food_coraljelly.stk`，`[name] 珊瑚果冻`，在 `stackable/stackable.lst` 中 ID = **1059**；
  其 `[price] 800` 即商店售价，样例改为 **500**（同时背包里显示的出售/参考价按比例回落）。
- 齿轮（`pvfParameters`）落点采用 90JP 文档示例：`etc/raid/anton.etc` 的 `[RAID START MINIMUM MEMBER]`（原值 10）。

---

## 三、架构与数据流

```
MOD 目录 (Ad\MOD\*.zip)
   │  ModRepository.ScanAll()  ── 解析两级 version.json + 校验组件结构
   ▼
ModController.State()  ── 给前端返回 合集/子项/校验问题/齿轮参数/启用状态
   │  用户勾选(mod.setEnabled) / 排序(mod.setOrder) / 齿轮(mod.saveParams)
   │  持久化：Ad\mod-state.json（启用列表 + 排序 + 参数）
   ▼
mod.build  → ModBuilder.Build(按 90JP 有效顺序)
   ├─ PVF：PvfArchive.Open(服务端 Script.pvf) → SetFileContent(整文件覆盖, 靠前优先) → SaveAs
   │        → 写 Ad\MOD运行时\Script.pvf；再覆盖客户端 Gr\Script.pvf（先备份到 Ad\MOD运行时\备份）
   ├─ NPK：解压到 Gr\ImagePacks2 / Gr\SoundPacks（原文件先备份）
   ├─ DLL：解压到 Gr\ 并登记 GameGaurd.ini [Plugins]
   └─ OTHER(dstr.txt)：覆盖 Gr\dstr.txt（先备份）
   → 写 Ad\MOD运行时\build.json（记录应用了哪些 MOD、复制/备份清单）
   ▼
服务端启动前 AppController.ServerStartAsync / ServerRestartAsync → ModRuntime.ApplyEnv()
   → 有运行方案则设置 PVF_ARCHIVE_PATH=Ad\MOD运行时\Script.pvf（DfoServer 直接读取）
   → 无则清空该环境变量（用默认 Data\Pvf\Script.pvf）
```

清除（mod.clear）按 `build.json` 反向恢复：客户端 Script.pvf 还原、删除复制进来的 NPK/DLL、还原 dstr、移除登记插件、删合并 PVF。

---

## 四、改动文件清单

### 后端（新增，`ServerUI.Web\Bridge\Mod\`）
- `ModModels.cs`：两级元数据模型 + 容错 JSON 解析（camelCase/snake_case）+ 点分版本比较。
- `ModRepository.cs`：扫描/校验（ZIP 穿越与大小限制、根 version.json 位置、组件位置、ID 唯一、依赖、
  `pvfParameters` 标签唯一性等）+ 状态持久化 `mod-state.json`。
- `ModBuilder.cs`：运行方案构建/清除（PVF 合并、NPK/DLL/OTHER 复制、备份清单）+ `ModRuntime`（PVF_ARCHIVE_PATH 注入）。
- `ModController.cs`：桥命令 `mod.*`（state/detail/setEnabled/setOrder/saveParams/readParams/build/clear/import/delete/openDir）。

### 后端（修改）
- `ServerUI.Web\Bridge\Paths.cs`：新增 `ModDir / ModRuntimeDir / ModRuntimePvf / ModBuildManifest / ModBackupDir`。
- `ServerUI.Web\Bridge\Commands.cs`：挂 `ModController`，新增 `mod.*` 路由；`Args` 新增 `StrMap`。
- `ServerUI.Web\Bridge\NativeBridge.cs`：`IUi` 新增 `ModChanged()`，推送 `mod.changed`。
- `ServerUI.Web\Bridge\AppController.cs`：`ServerStartAsync` / `ServerRestartAsync` 两处启动前调用 `ModRuntime.ApplyEnv()`。
- `ServerUI.Web\ServerUI.Web.csproj`：`ProjectReference` 引用 `..\ServerS4A21-AUM\Tool\PvfLib\PvfLib.csproj`。
- `ServerUI.Web\App.xaml.cs`：新增 `--modtest` 入口。
- `ServerUI.Web\SelfTest.cs` / `PlayProbe.cs` / `DllTests.cs`：`IUi` 补 `ModChanged()`（空实现）。

### 后端（新增测试）
- `ServerUI.Web\ModTests.cs`：`--modtest` 沙箱验收（含可选真实 PVF 集成构建）。
- `ServerUI.Web\tools\app-shots.js`：真实宿主离屏验收新增 `mod.state` 探针、`mod` 导航（8 项）、
  以及 MOD 页空态/非空渲染断言与截图（`--modzip` 可带入真实合集）。

### 前端（新增）
- `ServerUI.Web\web\js\pages\mod.js`：MOD 管理页（合集/子项列表、开关、齿轮弹窗、应用/清除、运行中重启提示、导入）。
- `ServerUI.Web\web\css\mod.css`：MOD 页样式（复用 dll.css 的页头/卡片/操作行）。

### 前端（修改）
- `ServerUI.Web\web\js\app.js`：导入并注册 `mod` 页；NAV 增加「MOD 管理」；SUB 文案；处理 `mod.changed` 推送。
- `ServerUI.Web\web\index.html`：引入 `css/mod.css`。

### 交付样例（新增）
- `ServerUI.Web\MOD样例\示例-赛丽亚商店珊瑚果冻.zip` 与同名解压源目录（含两级 version.json、PVF 覆盖文件）。
- `AUM管理组件\MOD\示例-赛丽亚商店珊瑚果冻.zip`（已放入实际 MOD 目录，管理器打开即可见）。

---

## 五、验证记录（本机实跑）

| 项 | 结果 |
|---|---|
| `dotnet build ServerUI.Web.csproj -c Release` | **0 错误** |
| `dotnet ServerUI.dll --modtest`（含真实 Script.pvf 集成构建） | **22 / 22 通过** |
| `dotnet ServerUI.dll --dlltest`（回归） | **12 / 12 通过** |
| `dotnet ServerUI.dll --selftest` | 退出码 0 |
| 样例 ZIP 扫描 | 识别 2 个子项（PVF），无阻止项 |
| PVF 合并（真实 72MB Script.pvf） | 合并后可重新打开；赛丽亚商店第 3 页含 `1059`；珊瑚果冻 `[price]=500`；安东标签值随齿轮参数变为 `5`/`7` |
| 客户端覆盖与恢复 | 覆盖前备份 `.bak`，`mod.clear` 后可还原 |
| `node tools/app-shots.js`（真实 WPF + WebView2 + 真实 IPC，离屏） | **42 行 / 0 失败**，`consoleErrors: []`；8 个导航全部正常；MOD 页空态渲染正确 |
| `node tools/app-shots.js --modzip=<示例ZIP>` | MOD 页渲染 1 合集 / 2 子项 / 2 手柄 / 1 齿轮按钮，`consoleErrors: []`，0 失败 |
| `node tools/app-shots.js --modzip` 内真实鼠标拖拽 | 顺序 `[shop,anton] → [anton,shop]`，`mod.setOrder` 调用 1 次，序号重排为 1/2，状态提示「已保存排序：越靠前越先读取/使用」，0 失败 |

`--modtest` 覆盖：合法合集识别、嵌套外壳拦截、NPK 位置拦截、启用/排序/参数持久化、导入/删除、
无 Script.pvf 时安全失败、真实 PVF 集成构建（参数化新增文件 + 客户端覆盖/备份 + 清除还原）。

> 集成构建参数：`MODTEST_BASE_PVF=<真实 Script.pvf 路径> dotnet ServerUI.dll --modtest`（缺省则跳过集成段，只跑校验段）。

---

## 六、90JP 规则对齐与已知边界

- **PVF 整文件覆盖、靠前优先**：多子项同路径时只取靠前（`moduleOrder`/用户拖拽顺序）那份，其余记警告；
  不会自动拼接同文件不同标签（与 90JP 文档一致）。
- **排序语义**：子项只能在所属合集内拖拽排序（90JP 规则，不跨合集穿插）；越靠前 = 越先读取/使用、优先级越高。
  合集之间按 ZIP 文件名顺序处理。排序持久化在 `Ad\mod-state.json`。
- **NPK 只允许** `NPK/ImagePacks2/*.npk`、`NPK/SoundPacks/*.npk`；**OTHER 只允许** `dstr.txt`；**DLL** 为 `*.dll` 且 `dll.entry` 必须存在。
- **齿轮参数**：仅非语言、无 DLL 的 PVF 子项；标签必须唯一且后跟单个整数；最多 32 个；越界自动夹到 [min,max]。
- **语言包**：根 `languagePack:true` 会被识别；完整语言底包 `PVF/` 只能是唯一 `.pvf`（当前样例未含语言包）。
- **DLL 组件**：当前实现为「复制到游戏根 + 登记 GameGaurd.ini [Plugins]」，清除时移除登记；未做进程内挂载。
- **运行方案生效依赖启动方式**：服务端须经本管理器启动（才能注入 `PVF_ARCHIVE_PATH`）；手动双击 DfoServer 不会带上 MOD。
- **客户端 PVF 覆盖**：应用前需完全退出游戏（代码已检测 `DNF.exe` 运行则拒绝）；原文件自动备份，`mod.clear` 还原。
- **生产 exe 未替换**：本次只改源码并完成构建验证（产物在 `ServerUI.Web\bin\Release\net10.0-windows\win-x64`）。
  按既有发版流程（CI `ci-test` → 合 main → 打 tag）发布后再替换 `ServerUI-有依赖版.exe` 即可。
   > 更新（2026-12-10 本地部署）：已按官方 `make-release.ps1` 同款参数（`--self-contained false -p:PublishSingleFile=true
   > -p:IncludeNativeLibrariesForSelfExtract=true`，版本 2.29）单文件发布，并部署到本机：
   > - `E:\Game\S4A21_CN\AUM管理组件\ServerUI-有依赖版.exe`（2.6MB，旧版备份 `.bak-before-mod-20261210`）
   > - `E:\Game\S4A21_CN\ServerUI-有依赖版.exe`（游戏根快捷方式指向，旧版同样备份）
   > 部署前 `--selftest` 退出码 0；部署后同目录 `--selftest` 退出码 0。**未改 CI、未发版**，属本机试用部署。
- 未改动服务端 `ServerS4A21-AUM` 任何源码/二进制，仅引用其 `PvfLib` 工程。

---

## 七、快速自测命令

```powershell
# 校验 + 真实 PVF 集成构建
$env:MODTEST_BASE_PVF="E:\Game\S4A21_CN\AUM管理组件\ServerS4A21-AUM\dist\win-x64\Data\Pvf\Script.pvf"
ServerUI.Web\bin\Release\net10.0-windows\win-x64\ServerUI.exe --modtest
ServerUI.Web\bin\Release\net10.0-windows\win-x64\ServerUI.exe --dlltest
```

界面：管理器 →「MOD 管理」→ 勾选「赛丽亚商店·第三页加入珊瑚果冻(500金币)」→（可选）齿轮调「安徒恩最低开团人数」→
「应用 MOD」→（若服务端在跑）弹窗选「立即重启服务端」→ 进游戏找赛丽亚，商店第 3 页「其他」可见珊瑚果冻，售价 500 金币。

---

## 八、GM 工具启动修复（2026-12-10）

**现象**：管理器点「GM 工具」后浏览器打开 `localhost:5051` 报 `ERR_CONNECTION_REFUSED`，工具没起来。

**根因**（已实证）：`dfogmtool\publish` 目录是**混合残留**——Dec 7 的更新只覆盖了 `DfoGmTool.dll/.exe/deps/runtimeconfig`（框架依赖版），
但目录里还遗留着一整套 7 月的 **自包含运行时文件**（`coreclr.dll`、`hostfxr.dll`、`hostpolicy.dll`、`System.Private.CoreLib.dll` 等）。
apphost 启动时看到同目录有 `hostfxr.dll` 就当自包含用，结果用错了运行时 → 报
`You must install or update .NET to run this application ... No frameworks were found`。用 `dotnet DfoGmTool.dll` 启动则正常。

**修复**：从源码干净重发布（框架依赖，`-r win-x64 --self-contained false`）并替换 `dfogmtool\publish`：
- 旧目录备份：`dfogmtool\publish.bak-before-mod-20261210`（可回滚）
- 新目录只含应用/依赖（无 app-local `hostfxr/coreclr`），保留原 `config.ini`
- 验证：`DfoGmTool.exe` 直接启动监听 `http://localhost:5051`，`curl` 返回 **HTTP 200**；已结束测试进程

**注意**：以后若走「更新服务端/GM 工具」通道再次覆盖 `dfogmtool\publish`，可能重新带入同类残留；届时同样按
`dotnet publish DfoGmTool.csproj -c Release -r win-x64 --self-contained false -o publish` 干净重发即可，
或让管理器改用 `dotnet DfoGmTool.dll` 启动。

---

## 九、GM 工具「长期彻底修复」（用户无需懂源码：自愈 + 原子更新）

针对「以后更新又把 publish 覆盖成同类残留」，做了**根因级**修复，不再依赖人工重编译：

**根因**：两条更新路径都是「逐文件覆盖、不清理旧文件」——
- `ServerPackage.cs` 对 `dfogmtool\publish` 用 `CopyOver`（只覆盖同名，旧的自包含运行时文件残留）；
- `SelfUpdateService.SyncRepoToAumDir` 同步仓库子目录时也会把 `dfogmtool\publish` 里旧文件带进来。
于是「新的框架依赖程序 + 旧的自包含运行时」混合 → apphost 报 `No frameworks were found`。

**三处修复**：
1. **运行期自愈** `Bridge/GmToolLauncher.cs`（新增）：点【GM 工具】时，先判断 `DfoGmTool.runtimeconfig.json` 是否框架依赖；
   是则删除残留运行时文件（`hostfxr.dll/hostpolicy.dll/coreclr.dll/clrjit.dll/System.Private.CoreLib.dll/...`）；
   然后按 **apphost → dotnet `DfoGmTool.dll`** 顺序尝试，**谁真正监听 5051 就用谁**；记录 PID 便于下次清理。
   `AppController.LaunchGmToolAsync` 改用它，并等端口就绪再开浏览器、失败回显日志尾部。
2. **更新期原子替换** `ServerPackage.cs`：GM 工具目录改为 `ReplaceDirectoryClean`（**先清空再复制**，保留用户 `config.ini`），
   从此不会再产生混合目录。
3. **源码同步排除构建产物** `SelfUpdateService.SyncDirectory`：同步仓库时跳过 `publish/`（以及原有 `bin/obj`），
   不让旧的 publish 覆盖本地 GM 工具。

**验证** `--gmtest`（`AUM_AD_ROOT` 指向真实目录）：
故意在 publish 塞入假 `hostfxr.dll/coreclr.dll/hostpolicy.dll`（模拟混合残留）→
输出 `repaired=hostfxr.dll,hostpolicy.dll,coreclr.dll`、`method=apphost`、`listening=True`、`staleGone=True`、**GMTOOL TEST PASS**，退出后端口释放。

**结论**：用户之后无论更新多少次，点【GM 工具】都会自动修好并启动；不需要懂源码或重编译。

---

## 十、主题化确认框「按钮空白」修复（2026-12-10）

**现象**：还原-原版PVF 等确认框右下角按钮是空白的（有按钮框、没文字），点也没反应。

**根因**：宿主 `AppController.AskAsync` 推送的 `buttons` 是**字符串数组**（如 `["yes","no"]`）+ `labels{yes,no,ok,cancel}`；
而前端 `ui/dialog.js` 把 `buttons` 原样传给 `openModal`，后者按 `b.text / b.value` 渲染 → 字符串没有 `text`/`value`
→ 标签空白、点击回传 `undefined`。协议注释虽写的是对象数组，但实际宿主走的是字符串+labels。

**修复**：
- `web/js/ui/dialog.js`：新增 `normalizeButtons(raw, labels)`，把字符串按钮按 `labels`（缺省映射 是/否/确定/取消）
  转成 `{text,value,primary}` 对象；`handleAsk` 一并保存 `labels`。
- `web/js/ui/modal.js`：按钮按 `primary` 追加 `primary` 样式类（主按钮高亮），保留 `kind`。

**验证**：真实宿主 UI 触发（`app-shots` 点【还原-原版PVF】，沙箱缺原版 PVF → 单按钮提示框）：
`ask-dialog: {"open":true,"texts":["确定"],"classes":["btn primary"]}`，截图按钮显示「确定」且主色高亮，**0 失败 / consoleErrors 空**。
（真实机器上两按钮时显示为「是 / 否」，同样生效。）

---

## 十一、DLL 扩展页正式并入「扩展管理」+ 消除 DLL 冲突（2026-12-10）

**是否冲突（改造前）**：会。MOD 的 DLL 组件与 DLL 扩展页都直接写 `GameGaurd.ini [Plugins]`，
DLL 页「应用更改」整段重写会挤掉 MOD 携带的 DLL，反之亦然。

**改造成果**：
- 导航去掉独立「DLL扩展」，改为一个「**扩展管理**」页，内含两个标签：**MOD 合集** / **DLL 插件**（`web/js/pages/mod.js` 引入 `renderDll` 惰性渲染）。
- `DllController` 新增：`LoadModDlls()`（读 `MOD运行时\build.json` 的 `DllPlugins` + Active）、`SyncModPlugins()`（按“受管+自定义+MOD携带”统一重建 `[Plugins]`）；`State()` 增加 `mod` 分组。
- `ModBuilder` 不再直接写 `GameGaurd.ini`；`ModController` 构建/清除后调用 `DllController.SyncModPlugins()`；`DllController.Apply` 也会自动并入 MOD 携带 DLL。
- 结果：**MOD 携带 DLL 与 DLL 页插件共存，互不覆盖**；MOD 清除时自动从 `[Plugins]` 移除。

**验证**：`--modtest` 增至 **24/24**，新增两条：
- `MOD 携带 DLL 并入 [Plugins]` → 得到 `Plugin0=GameNative.dll … Plugin2=ModCarry.dll`；
- `DLL 页应用后 MOD DLL 不被覆盖` → 应用后 `ModCarry.dll` 仍在。
- `app-shots`：导航 7 项；「扩展管理」MOD/DLL 两标签均正常；DLL 标签内真实拖拽排序 1 次调用、顺序改变；`consoleErrors: []`，**0 失败**。

**新文档**：`E:\Game\S4A21_CN\AUM管理组件\ServerUI.Web\docs\MOD开发文档-2026-12-10.md`
（含 PVF 解包/写入方式、DLL 合并说明、珊瑚果冻完整范例）。
