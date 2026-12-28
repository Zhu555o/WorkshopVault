# WorkshopVault 工程交接文档（Engineering Handover）

> **最后更新**：2026-12-28 | **仓库**：https://github.com/Zhu555o/WorkshopVault | **已发布版本**：`v0.1.0` | **分支**：`main`
>
> **AI 创作说明**：本项目主体代码、Material Design 3 WPF 界面、测试与文档由 **Antigravity（Google DeepMind AI 助手 / Gemini 多智能体 Swarm）** 在 **Zhu555o** 指导下完成，并经过多轮独立代码审查与视觉渲染核验。交接时请重点关注下文的并发不变量与待实网验证清单。

---

## 1. 项目背景与定位

- **来源**：从 `RimArcho` 仓库的 `connector/`（RimArcho Steam Connector, RSC，`.NET 10 + SteamKit2 3.5.0`）完整抽离并通用化，原 `RimArcho` 仓库保持零改动。
- **目标**：构建面向全 Steam 创意工坊的独立历史版本浏览、差异对比与高速下载工具，以单个 Windows x64 `.NET 10` 可执行文件（`WorkshopVault.exe`）同时提供 **Material Design 3 桌面 GUI** 与 **CLI 命令行** 双模式。
- **核心解耦项**：
  - 移除 RimWorld `AppID = 294100` 硬编码，改为从 `PublishedFile.GetDetails` 自动识别 `consumer_appid` 与对应 `workshopdepot`（按 `(appId, depotId)` 缓存解密密钥）。
  - 移除 `About/About.xml` 强制校验、`.rimarcho` 文件名禁令及 `.archo-tmp-*` 耦合前缀。
  - 将硬编码上限放宽为可配置项（默认 64 GiB / 50 万文件 / 5 万条历史，可配无上限）。
  - 将匿名限制解除：所有操作（`details` / `collection` / `history` / `compare` / `download` / `verify`）均支持匿名或登录态。
  - 补齐合集解析、旧版非 Depot `file_url` UGC 下载、本地历史缓存与 BBCode 检索、自定义目录命名模板、`.workshopvault-meta.json` 侧车文件。

---

## 2. 仓库结构与模块职责

```text
WorkshopVault/
├── WorkshopVault.sln               # 解决方案（Core + App + 2 个测试项目）
├── Directory.Build.props           # 版本号 (0.1.0)、版权、通用编译属性
├── LICENSE                         # MITNC-1.1 (MIT + No Capture License)
├── README.md / README.zh-CN.md     # 英文与简体中文说明
├── docs/HANDOVER.md                # 本交接文档
├── notices/                        # 内置许可与上游声明（编译时自动嵌入 exe）
│   ├── rimarcho-mit.txt            # 保留原 RimArcho MIT 声明 (Copyright (c) 2026 Touman Lin)
│   ├── lgpl-2.1.txt / steamkit.txt # SteamKit2 3.5.0 GNU LGPL 2.1
│   ├── apache-2.0.txt / qrcoder.txt / zstdsharp.txt / dotnet.txt / sources.txt
├── src/
│   ├── WorkshopVault.Core/         # 纯 .NET 10 核心库 (net10.0)
│   │   ├── WorkshopVaultClient.cs  # 会话生命周期、SteamKit2 CM/PICS/CDN 调度主入口
│   │   ├── WorkshopOptions.cs      # 全局选项与安全上限
│   │   ├── WorkshopModels.cs       # 详情/合集/历史/对比/下载/校验数据模型
│   │   ├── WorkshopErrors.cs       # 强类型错误分类与 URL Token 脱敏
│   │   ├── WorkshopUrlParser.cs    # 物品/合集 URL、ws:<id>、批量 ID 解析
│   │   ├── BbCodeStripper.cs       # BBCode 剥离与摘要提取
│   │   ├── HistoryCache.cs         # SHA-256 封装的本地历史索引缓存与增量合并/检索
│   │   ├── OutputNaming.cs         # 目录命名模板与 Windows 保留名/路径净化
│   │   ├── WorkshopMetadataSidecar.cs # .workshopvault-meta.json 读写
│   │   ├── Auth/
│   │   │   ├── ILoginPrompt.cs     # UI/CLI 可注入登录交互接口
│   │   │   ├── SteamAuthService.cs # QR 扫码 + 账密/Steam Guard (IAuthenticator) + Token 登录
│   │   │   └── CredentialStore.cs  # Windows DPAPI (CurrentUser) + 兄弟锁 + 内存清零
│   │   └── Engine/
│   │       ├── DirectoryCache.cs   # CM 列表缓存 (steam-cm-v1.bin) + ProxyHelper
│   │       ├── CdnPool.cs          # HTTPS-only CDN 选路、EWMA、ServerAccess 懒加载 Token
│   │       ├── CdnTiming.cs        # PlaintextStreamFilter 首次 TLS 建连计时
│   │       ├── TransferWindow.cs   # 4–24 自适应并发分片窗口
│   │       ├── PublicCache.cs      # 匿名态单飞 LRU 缓存（Chunk/Manifest）
│   │       ├── PartialStore.cs     # .wv-<id>-<guid>.partial 断点目录与独占 .lock
│   │       ├── FileMaterializer.cs # 路径安全、SHA-1 校验、增量 Chunk 复用、原子发布
│   │       ├── LegacyDownloader.cs # 非 Depot file_url 下载（If-Range/416/禁降级重定向）
│   │       └── VersionResolver.cs  # 严格 Manifest 钉死解析器
│   └── WorkshopVault.App/          # 单文件双模式 WinExe (net10.0-windows, UseWPF=true)
│       ├── Program.cs / ConsoleHost.cs # 无参/--gui 走 WPF，有参走 CLI（非重定向时 AttachConsole）
│       ├── Settings/AppSettings.cs # %LOCALAPPDATA%\WorkshopVault\settings.json 原子持久化
│       ├── Services/               # WorkshopBackend、Format/OutputPathPlanner、QrAndLicenses
│       ├── Cli/                    # CliParser、CliRunner、CliOutput、ConsoleIo、CliHelp
│       ├── ViewModels/             # Observable、Rows、MainViewModel、LoginAndSettingsViewModels
│       └── Gui/                    # Icons.xaml、Theme.xaml、WindowChromeHelper.cs、WpfServices.cs、
│                                   # GuiApp.xaml[.cs]、MainWindow.xaml[.cs]、LoginDialog.xaml[.cs]、SettingsDialog.xaml[.cs]
└── tests/
    ├── WorkshopVault.Tests/        # 68 项 Core 单元、环回 HTTP 与并发压测
    └── WorkshopVault.App.Tests/    # 28 项 CLI、设置、ViewModel 与路由测试
```

---

## 3. 关键架构与并发不变量（切勿回退！）

以下不变量均来自 10 轮独立审查（Core/App 4 轮 Helium XHigh + 2 轮 Neon XHigh；M3 UI 3 轮 Helium XHigh + 1 轮 Neon XHigh）所暴露的真实并发或边界问题，后续修改务必保留：

### Core 引擎不变量
1. **同物品并发下载 `.partial` 独占锁（`Engine/PartialStore.cs`）**：
   - 每个进行中的 `.wv-<id>-<guid>.partial` 目录必须持有兄弟 `.lock`（Windows 上 `FileShare.None` + `DeleteOnClose`），复用或清理旧 `.partial` 时必须跳过带锁目录，防止并发下载同一 Mod 的两个历史版本互相删除在途文件。
2. **会话状态机与防静默降级（`WorkshopVaultClient.cs`）**：
   - 使用显式 `ConnectionPhase`（`Disconnected` → `Connecting` → `ConnectedAwaitingAuth` → `LoggingOn` → `LoggedOn`）、`_sessionGeneration` 与 `LogOnAttempt` 隔离过期回调。
   - `HandleLoggedOn` 在 `EResult.OK` 时必须先清 `_logOnAttempt = null`，`ConnectAndLoginLockedAsync` 在提交 `_phase = LoggedOn` / `_activeSession` 前后必须核验 `_isConnected && _phase == LoggingOn && _sessionGeneration == expectedGeneration`。
   - 登录态掉线/被踢（`LoggedOffCallback`）后置 `_authenticatedSessionLost`，`EnsureLoggedInAsync` 只允许用匹配的保存凭据重登或抛 `RequiresLogin`，**绝不静默降级为匿名**。
   - 在途 CDN 请求通过引用计数 `SessionHandle`/`SessionLease` 保活 `CdnClient`，避免重连/登出中途销毁 `_cdnClient`。
3. **`PublicCache` 跨下载取消隔离（`Engine/PublicCache.cs`）**：
   - `PublicCache` 仅在匿名模式启用（登录态禁用）。
   - 单飞共享 chunk 时，owner 取消或抛错不得传染搭便车的 waiter：waiter `await flight.Value.WaitAsync(ct)`，捕获异常且 `!ct.IsCancellationRequested` 时，**必须先在 `lock (_pending)` 下用 `ReferenceEquals` 驱逐已死的 `flight` (`RemoveFlight`)** 再回退重试一次（避免与 owner `finally` 竞态重新搭到死 flight）。
   - `WorkshopVaultClient.ExecuteDepotJobsAsync`、`MainViewModel.RunDownloadTaskAsync`、`CliRunner.RunAsync` 捕获 `OperationCanceledException` 均必须带 `when (ct.IsCancellationRequested)` 守卫。
4. **缓存与 Token 失败驱逐（`WorkshopVaultClient.cs`、`Engine/CdnPool.cs`）**：
   - `GetOrFetchCachedAsync` 与 `ServerAccess` 必须传递每次请求的 `CancellationToken`（绝不在构造期捕获首个调用方 `ct`），并在同步/异步异常或取消时移除失败 `Lazy`。
5. **批量严格钉死预取（`WorkshopVaultClient.cs`）**：
   - `CreateIndexedLookahead` 必须按任务索引 `pos` 而非 `PublishedFileId` 建键，确保 `[A@m1, B, A@m2]` 不串版本。
6. **非 OK `PublishedFileDetails.ResultCode` 校验**：
   - Steam 对不存在/无权限物品会返回 `result = 9 (FileNotFound)` / `15 (AccessDenied)` 的空白对象。`GetCollectionDetailsAsync` 必须先 `EnsureItemAccessible(details)` 再检查 `!IsCollection`，并过滤非 OK 子项；`CliRunner.RunDetailsAsync` 返回对应退出码 `4`/`3`；`MainViewModel.QueryAsync` 校验 `ResultCode == 1` 后再更新 `CurrentItem`。
7. **`LegacyDownloader` 安全边界**：
   - `_legacyHttp` 禁用 `AllowAutoRedirect`，由 `SendWithSafeRedirectsAsync` 手动最多追踪 5 跳，拒绝 `https → http` 降级重定向；拒绝 `ReparsePoint` 断点文件；使用 `If-Range`/ETag 侧车校验、处理 HTTP `416`、HTTP `206` 缺 `Content-Range` 时安全重下、防 `long` 溢出。

### WPF M3 UI 与 App 不变量
1. **并发连接合并与防降级（`MainViewModel.EnsureConnectedAsync`）**：
   - 使用 `_connectGate` 信号量串行重连并在锁内二次检查 `IsLoggedIn`；非匿名会话掉线不回退匿名；启动自动登录兜底仅捕获 `AuthExpired | AuthFailed | RequiresLogin`。
2. **未捕获异常与退出防死锁（`Observable.cs`、`GuiApp.xaml.cs`）**：
   - 所有 `AsyncRelayCommand` 绑定 `onError`；注册 `DispatcherUnhandledException` 与 `TaskScheduler.UnobservedTaskException`；`OnExit` 在后台线程 `Task.Run(...).Wait(5s)` 释放后端，Core 关闭链路使用 `.ConfigureAwait(false)`。
3. **Material Design 3 WPF 模板细节（`Theme.xaml`、`MainWindow.xaml`、`LoginDialog.xaml.cs`）**：
   - `M3OutlinedTextBox` / `PasswordBox` / 可编辑 `ComboBox` 的 `PART_ContentHost` 禁止加 `Margin="{TemplateBinding Padding}"`（否则水平内边距翻倍）。
   - `LoginDialog` 切换扫码/账密页签时必须调用 `_vm.CancelActive()` 释放 `IsBusy`。
   - `AvailableManifestIds.Clear()` 前必须快照并在重填后恢复 `DiffBaseManifest` / `DiffTargetManifest`。
   - 最小窗口 `1024x680`（含 6 条长 URL 最近查询、欢迎态空历史遮罩、合集 8 列、队列长报错换行）已实测 0px 溢出；空历史遮罩需保留 `Margin="0,40,0,0"` 避开 `40px` 表头；队列报错横幅使用 2 列 `Grid`（`Auto` + `*`）保证 `TextWrapping="Wrap"` 生效。
   - 左侧导航栏 4 个同级 `RadioButton` 不设全局 `GroupName`，避免跨窗口互斥污染。

---

## 4. 构建、测试与发布指南

### 环境要求
- Windows 11 / 10 x64，已安装 **.NET 10 SDK**（当前开发环境为 `10.0.405`）。
- 依赖包：`SteamKit2 3.5.0`、`System.Security.Cryptography.ProtectedData 10.0.0`、`QRCoder 1.9.0`、`xunit`（仅测试项目）。无任何第三方 WPF UI 库依赖。

### 常用命令
```powershell
# 1. 构建（在受限并行/沙箱环境下建议加 -m:1 -nodeReuse:false）
dotnet build WorkshopVault.sln -v minimal

# 2. 运行全部 96 项测试（68 Core + 28 App）
# 注意：如果本机环境变量设置了 http_proxy 拦截 localhost，环回测试会报 HTTP 400，需绕过代理或清除 http_proxy
dotnet test WorkshopVault.sln --no-build --verbosity minimal

# 3. 发布单文件自包含 win-x64 -> dist\WorkshopVault.exe（无多余 .pdb）
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist

# 离线打包提示（如本地 NuGet 缓存的运行包版本为 10.0.15 而非最新补丁版）：
# dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 --no-restore -p:RuntimeFrameworkVersion=10.0.15 -p:NuGetAudit=false -o dist
```

### 已发布的 Release 信息（`v0.1.0`）
- 仓库：`https://github.com/Zhu555o/WorkshopVault`
- Release：`https://github.com/Zhu555o/WorkshopVault/releases/tag/v0.1.0`
- 产物：`WorkshopVault.exe`（`64,883,564` bytes）
- SHA-256：`8e3570cdb92e0bc50d1424aa81fb150858d7fb448f22e7f391309a776f10924f`

---

## 5. 已知边界与后续演进建议

1. **实网端到端测试（高优先级）**：目前 96 项测试全部为离线/本机环回测试。建议人工使用真实 Steam 账号与公开/私有工坊物品实测以下路径：
   - 匿名拉取热门大型 Mod（如 RimWorld Harmony）历史列表、搜索日志、双版本 Diff、下载两个历史版本验证增量 Chunk 复用；
   - 手机扫码登录与账密 + Email/TOTP Steam Guard 登录、DPAPI 记住登录重启续用、登出清理；
   - 需拥有游戏本体的私有/好友可见物品的历史与下载；
   - 大型合集（50+ 项）解析与批量下载；
   - 旧版 `file_url` 非 Depot 物品下载。
2. **自动化 CI/CD**：目前尚未添加 `.github/workflows/ci.yml`，后续可补充 Windows runner 自动运行 `dotnet test` 及打 tag 自动发布单文件 Release 与 SHA-256。
3. **跨平台扩展（可选）**：`WorkshopVault.Core` 已瞄准 `net10.0`，仅 `DpapiCredentialStore` 依赖 Windows DPAPI；如需 Linux/macOS CLI，可补充 Secret Service / Keychain 的 `ICredentialStore` 实现与无 WPF 的纯 CLI 入口项目。
4. **轻量 UI 细节（非阻塞）**：
   - 可在 `Theme.xaml` 为按钮/单选/开关补充 `IsKeyboardFocused` 键盘焦点环；
   - 许可证 679 行长文本下，WPF `Track` 会把垂直滚动条滑块压得较短（水平滑块正常），后续如需更易拖动可自定义 `Track` 或最小视口比例。

---

## 6. 许可证合规检查清单

发布新版本或修改依赖时务必确认：
- [ ] 根目录 [`LICENSE`](../LICENSE) 保持 **MITNC-1.1** 原文与正确版权归属（`Copyright (c) 2026 Zhu555o`）。
- [ ] [`notices/rimarcho-mit.txt`](../notices/rimarcho-mit.txt) 完整保留原 RimArcho MIT 声明（`Copyright (c) 2026 Touman Lin`）。
- [ ] `SteamKit2` 保持未修改 NuGet 引用，[`notices/lgpl-2.1.txt`](../notices/lgpl-2.1.txt)、[`notices/steamkit.txt`](../notices/steamkit.txt)、[`notices/sources.txt`](../notices/sources.txt) 与 README 中的 LGPL 2.1 重链接说明随版本同步。
- [ ] 新打包的 `WorkshopVault.exe --licenses` 与设置页「许可证」标签完整输出上述全部声明。
