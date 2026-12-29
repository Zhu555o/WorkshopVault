# WorkshopVault 工程交接文档（Engineering Handover）

> **最后更新**：2026-12-29 | **仓库**：https://github.com/Zhu555o/WorkshopVault | **已发布版本**：`v0.1.0`（当前 `main` 在 `v0.1.0` 后新增 CI/CD、跨平台 CLI、UI 完善与 3 项实网缺陷修复） | **分支**：`main`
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
├── WorkshopVault.sln               # 解决方案（6 个项目：Core + App + Cli + 3 个测试项目）
├── Directory.Build.props           # 版本号 (0.1.0)、版权、通用编译属性
├── LICENSE                         # MITNC-1.1 (MIT + No Capture License)
├── README.md / README.zh-CN.md     # 英文与简体中文说明
├── docs/HANDOVER.md                # 本交接文档
├── .github/workflows/ci.yml        # CI/CD（Windows 构建测试发布 + Linux/macOS CLI 矩阵 + Tag Release）
├── notices/                        # 内置许可与上游声明（编译时自动嵌入 exe / Cli）
│   ├── rimarcho-mit.txt            # 保留原 RimArcho MIT 声明 (Copyright (c) 2026 Touman Lin)
│   ├── lgpl-2.1.txt / steamkit.txt # SteamKit2 3.5.0 GNU LGPL 2.1
│   ├── apache-2.0.txt / qrcoder.txt / zstdsharp.txt / dotnet.txt / sources.txt
├── src/
│   ├── WorkshopVault.Core/         # 纯 .NET 10 核心库 (net10.0)
│   │   ├── WorkshopVaultClient.cs  # 会话生命周期、CM 有限重试、SteamKit2 CM/PICS/CDN 调度主入口
│   │   ├── WorkshopOptions.cs      # 全局选项、跨平台默认数据目录解析与安全上限
│   │   ├── WorkshopModels.cs       # 详情（含 /ugc/{handle}/ 旧版判定）/合集/历史/对比/下载/校验模型
│   │   ├── WorkshopErrors.cs       # 强类型错误分类与 URL Token 脱敏
│   │   ├── WorkshopUrlParser.cs    # 物品/合集 URL、ws:<id>、批量 ID 解析
│   │   ├── BbCodeStripper.cs       # BBCode 剥离与摘要提取
│   │   ├── HistoryCache.cs         # SHA-256 封装的本地历史索引缓存与增量合并/检索
│   │   ├── OutputNaming.cs         # 目录命名模板与 Windows 保留名/路径净化
│   │   ├── WorkshopMetadataSidecar.cs # .workshopvault-meta.json 读写
│   │   ├── Auth/
│   │   │   ├── ILoginPrompt.cs     # UI/CLI 可注入登录交互接口
│   │   │   ├── SteamAuthService.cs # QR 扫码 + 账密/Steam Guard (IAuthenticator) + Token 登录
│   │   │   ├── CredentialStore.cs  # Windows DPAPI (CurrentUser) + 兄弟锁 + 内存清零
│   │   │   └── PlatformCredentialStores.cs # Linux Secret Service (secret-tool) / macOS Keychain / Unsupported 工厂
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
│   ├── WorkshopVault.App/          # 单文件双模式 WinExe (net10.0-windows, UseWPF=true)
│   │   ├── Program.cs / ConsoleHost.cs # 无参/--gui 走 WPF，有参走 CLI（非重定向时 AttachConsole）
│   │   ├── Settings/AppSettings.cs # %LOCALAPPDATA%\WorkshopVault\settings.json 原子持久化
│   │   ├── Services/               # WorkshopBackend、Format/OutputPathPlanner、QrAndLicenses
│   │   ├── Cli/                    # CliParser、CliRunner、CliOutput、ConsoleIo、CliHelp（含 GitHub 仓库链接）
│   │   ├── ViewModels/             # Observable、Rows、MainViewModel、LoginAndSettingsViewModels（含关于元数据与 HTTPS 安全打开）
│   │   └── Gui/                    # Icons.xaml、Theme.xaml（含 M3 键盘焦点环与 32px 最小垂直滚动条滑块）、
│   │                               # WindowChromeHelper.cs、WpfServices.cs、GuiApp.xaml[.cs]、MainWindow.xaml[.cs]、
│   │                               # LoginDialog.xaml[.cs]、SettingsDialog.xaml[.cs]（4 页签：通用设置 / 下载与网络 / 许可证 / 关于）
│   └── WorkshopVault.Cli/          # 跨平台无 WPF CLI 入口 (net10.0, Exe；链接 App 的 Cli/Services/Settings)
│       ├── Program.cs              # 独立 CLI 宿主（拒绝 --gui，嵌入 notices/*）
│       └── WorkshopVault.Cli.csproj
└── tests/
    ├── WorkshopVault.Tests/        # 83 项 Core 单元、环回 HTTP、并发压测与回归测试
    │   ├── CoreRegressionTests.cs  # 3 项实网缺陷回归（旧版 UGC 路由、进度单调性、CM 重试）
    │   └── PlatformCredentialStoreTests.cs # 12 项跨平台凭据后端与 XDG/macOS 路径测试
    ├── WorkshopVault.App.Tests/    # 30 项 CLI、设置、关于元数据/HTTPS 校验、ViewModel 与路由测试
    └── WorkshopVault.Cli.Tests/    # 5 项跨平台 CLI 进程级冒烟测试（--version/--help/--licenses/status --json/--gui）
        └── CliExecutableSmokeTests.cs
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
7. **`LegacyDownloader` 安全边界与 `IsLegacyUgc` `/ugc/{handle}/` 精确匹配**：
   - `_legacyHttp` 禁用 `AllowAutoRedirect`，由 `SendWithSafeRedirectsAsync` 手动最多追踪 5 跳，拒绝 `https → http` 降级重定向；拒绝 `ReparsePoint` 断点文件；使用 `If-Range`/ETag 侧车校验、处理 HTTP `416`、HTTP `206` 缺 `Content-Range` 时安全重下、防 `long` 溢出。
   - 真实旧版 UGC 物品（如 Portal 2 `68459208`、Skyrim `7375`）同时返回非零 `hcontent_file` 与 `file_url`。`WorkshopItemDetails.IsLegacyUgc` 必须校验 `!IsCollection && !string.IsNullOrWhiteSpace(FileUrl) && (!HasDepotManifest || FileUrlMatchesHandle(HContentFile))`（按路径段精确匹配 `/ugc/{handle}/`），避免误路由普通 Depot 物品或合集。
   - `TryValidateLegacyDownload` 允许未钉死或匹配 `HContentFile` 的请求走 `LegacyDownloader`，对不匹配的历史 `manifest_id` 仍抛出 `PurgedOrUnavailableManifest`（严格钉死不回退）；`CompareManifestsAsync` 同步拒绝 `details.IsLegacyUgc`。
8. **`ChunkProgressTracker` 单调非负进度不变量（`WorkshopVaultClient.cs`）**：
   - 增量 `--basis` 复用时，`onBytesReused` 可能先于 `RandomAccess.WriteAsync` 递增 `bytesWritten`。`ChunkProgressTracker` 必须确保上报的 `BytesDownloaded` 与 `BytesReused` 均非负且单调不减，二者之和等于已落盘 `bytesWritten`，最终收敛至精确总量。
9. **`ConnectCmWithRetryLockedAsync` 有限重试且不静默降级（`WorkshopVaultClient.cs`）**：
   - 仅在初始 CM 建连遇到可重试瞬态断连（`IsRetryableCmDisconnect`）时，通过 `ExecuteWithCmRetryAsync` 与 `ConnectCmWithRetryLockedAsync` 最多尝试 `MaxCmConnectAttempts = 4` 次，切换不同 `(ProtocolTypes, Host, Port)` 候选端点（失效缓存目录最多刷新一次、第 2 次尝试切换协议），并在 `HandleDisconnected(false)` 后维持 `_expectingDisconnect = false` 以便快速失败、推进 `_sessionGeneration`/`_pendingConnectGen`。
   - **禁止**重试 `LogOn`、致命鉴权/参数错误或已取消的 `CancellationToken`，且不得改动 `_isAnonymous` / `_authenticatedSessionLost`。
10. **跨平台凭据存储零命令行泄密与 Fail-Closed（`Auth/PlatformCredentialStores.cs`）**：
    - `SecretServiceCredentialStore`（Linux `secret-tool`）与 `MacKeychainCredentialStore`（macOS `/usr/bin/security`）严禁将密码、Refresh Token 或动态账号标识写入进程 `argv`（Linux 仅走 `stdin`；macOS 使用 `security -i` + 十六进制 `-X` 经 `stdin` 传递，并转义引号/反斜杠、拒绝 `\r`/`\n`/`\0`、即使退出码为 `0` 也检查 `stderr`）。
    - `CredentialPayloadCodec` 限制载荷 64 KiB、执行 `CryptographicOperations.ZeroMemory`、脱敏异常中的秘密/十六进制片段，并在 Unix 下以 `0600` 创建兄弟锁文件 `.wv-login.lock`。
    - 当系统守护进程或工具不可用时必须 **Fail-Closed**：`Load()` 返回 `null`，`Save()` 抛出可操作的 `WorkshopException(PlatformNotSupported)`，**绝不将明文凭据落盘**。

### WPF M3 UI 与 App 不变量
1. **并发连接合并与防降级（`MainViewModel.EnsureConnectedAsync`）**：
   - 使用 `_connectGate` 信号量串行重连并在锁内二次检查 `IsLoggedIn`；非匿名会话掉线不回退匿名；启动自动登录兜底仅捕获 `AuthExpired | AuthFailed | RequiresLogin`。
2. **未捕获异常与退出防死锁（`Observable.cs`、`GuiApp.xaml.cs`）**：
   - 所有 `AsyncRelayCommand` 绑定 `onError`；注册 `DispatcherUnhandledException` 与 `TaskScheduler.UnobservedTaskException`；`OnExit` 在后台线程 `Task.Run(...).Wait(5s)` 释放后端，Core 关闭链路使用 `.ConfigureAwait(false)`。
3. **Material Design 3 WPF 模板细节（`Theme.xaml`、`MainWindow.xaml`、`LoginDialog.xaml.cs`、`SettingsDialog.xaml[.cs]`）**：
   - `M3OutlinedTextBox` / `PasswordBox` / 可编辑 `ComboBox` 的 `PART_ContentHost` 禁止加 `Margin="{TemplateBinding Padding}"`（否则水平内边距翻倍）。
   - 键盘焦点环使用零布局偏移的 `FocusRing` 叠加层（主色描边；`M3FilledButton` 与选中态 `M3SwitchCheckBox` 使用高对比内嵌 `M3OnPrimaryBrush`）。
   - 垂直 `ScrollBar` 滑块最小高度 `32px` 通过 `Track.Resources` 设置 `SystemParameters.VerticalScrollBarButtonHeightKey = 64` 由 WPF 原生计算，避免长文本下滑块过短且不破坏水平滚动条。
   - `SettingsViewModel.TryOpenExternalHttpsUrl` 仅允许无控制字符的 `https://` URL，捕获启动异常并反馈到状态栏/弹窗。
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

# 2. 运行全部 118 项测试（83 Core + 30 App + 5 CLI）
# 注意：如果本机环境变量设置了 http_proxy 拦截 localhost，环回测试会报 HTTP 400，需绕过代理或清除 http_proxy
dotnet test WorkshopVault.sln --no-build --verbosity minimal

# 3. 发布单文件自包含 win-x64 -> dist\WorkshopVault.exe（无多余 .pdb）
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist

# 4. 发布跨平台无 WPF CLI（framework-dependent）
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-x64 --no-self-contained
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r osx-arm64 --no-self-contained

# 离线打包提示（如本地 NuGet 缓存的运行包版本为 10.0.15 而非最新补丁版）：
# dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 --no-restore -p:RuntimeFrameworkVersion=10.0.15 -p:NuGetAudit=false -o dist
```

### 已发布的 Release 信息（`v0.1.0`）
- 仓库：`https://github.com/Zhu555o/WorkshopVault`
- Release：`https://github.com/Zhu555o/WorkshopVault/releases/tag/v0.1.0`
- 产物：`WorkshopVault.exe`（`64,883,564` bytes）
- SHA-256：`8e3570cdb92e0bc50d1424aa81fb150858d7fb448f22e7f391309a776f10924f`

---

## 5. 已知边界与后续演进状态

### 5.1 实网端到端测试（匿名全通过 + 3 个缺陷已修复，登录态待人工实测）

2026-12-29 使用 `dist\WorkshopVault.exe`（`v0.1.0`，独立 `--data-dir %TEMP%\wv-live-e2e\data`）对真实 Steam 创意工坊完成匿名态全量 E2E 核验。实测确认一项 `WinExe` 特性：在 PowerShell 中将失败的 `WorkshopVault.exe` 管道给 `Out-String` 会把退出码折叠为 `1`，而 `Start-Process -Wait -PassThru` 可准确捕获 `0`/`3`/`4`/`5`/`6`。

| 测试项 | 目标 | 状态 | 退出码 | 耗时 | 关键指标 / 结论 |
| --- | --- | --- | ---: | ---: | --- |
| CLI 基础（本地） | `--version`、`--help`、`status --json` | PASS | 0 | <1s | `v0.1.0`；`--data-dir` 正确覆盖 `dataDirectory`（`settingsPath` 仍为 `%LOCALAPPDATA%\WorkshopVault\settings.json`） |
| 热门 Mod `details` | Harmony `2009463077` | PASS | 0 | ~3s | `appId=294100`、`manifestId=2123993332821278711`、`7,854,143 B`、`public` |
| `history --all`（冷） | `2009463077` | PASS | 0 | 3,878 ms | `total=33`、`fromCache=false`、`indexed=true`；写入 `index-v1.json`（17,863 B） |
| `history --all`（热） | `2009463077` | PASS | 0 | 3,819 ms | `total=33`、`fromCache=true`、`stale=false` |
| `search`（本地缓存） | `2009463077` `"1.6"` | PASS | 0 | <4s | `totalMatches=3`（v3.0.4、v3.0.3、v3.0.0） |
| `compare` | `4891523789687613207` → `2123993332821278711` | PASS | 0 | 13,818 ms | 新增 `5`、修改 `5`、删除 `2`、`estimatedDownloadBytes=4,603,286` |
| `download` 新版 | `2009463077@2123993332821278711` | PASS | 0 | 15,094 ms | `7,854,143 B`、17 文件、22 chunk、0 重试，生成有效 `.workshopvault-meta.json` |
| `download` 旧版 + `--basis` | `2009463077@4891523789687613207` | PASS（发现 Bug #2，已修） | 0 | 18,376 ms | 复用 `3,250,857 B` / `5,729,526 B`（56.7%），下载 `2,478,669 B` |
| `verify --check-extra` | `dl-new` / `dl-old` | PASS | 0 | 16.0s / 20.5s | 均为 `isValid=true`，0 损坏/缺失/多余（正确忽略 `.workshopvault-meta.json`） |
| `verify --check-extra`（异常） | `2583377522` + `extra-junk.txt` | PASS | 5 | <10s | 首次命中 Bug #3（已修）；重试返回 `Exit=5`、`extraFiles=1` |
| 大型合集（100+ 项） | `3404419891` | PASS | 0 | 5,182 ms | `childCount=103`、`items=102`；已过滤子项 `3205381921` 确认为 `Exit=4` |
| 批量并发下载 | `2583377522` + `2845980214` | PASS | 0 | 21,204 ms | 并发通道完成：38,220 B + 50,962 B，0 重试 |
| 旧版 `file_url` 元数据/历史 | Portal 2 `68459208`、Skyrim `7375` | PASS | 0 | <5s | `details` 与 `history` 均成功 |
| 旧版 `file_url` `download` | Portal 2 `68459208`、Skyrim `7375` | 发现 Bug #1/#3，**修复后已实网复测通过** | 0 | — | 复测 `68459208` 下载 `1333342242.bsp`（5,772,724 B）；`7375` 下载 `portal2mod.ckm`（31,151,261 B）；指定旧 handle `558690430797049932` 返回 `Exit=4` |
| 不存在物品 | `details 999999999999999 --json` | PASS | 4 | 3,087 ms | `kind="NotFound"`、`EResult.FileNotFound` |
| 登录态（QR / Guard / DPAPI / 私有物品） | 真实 Steam 账号 | **待人工实测** | — | — | 无真实账号凭据，见下方 PowerShell 手工清单 |

**发现并修复的 3 个实网缺陷**（提交 `741526f`，回归测试见 `tests/WorkshopVault.Tests/CoreRegressionTests.cs`）：
1. **[HIGH] 旧版 `file_url` UGC 物品同时带 `hcontent_file != 0` 时绕过 `LegacyDownloader`**：修复为 `IsLegacyUgc` 基于 `/ugc/{handle}/` 精确匹配 + `TryValidateLegacyDownload` 严格钉死（复测 `68459208`/`7375` 成功，不匹配旧 handle 返回 `Exit=4`）。
2. **[MEDIUM] `--basis` 增量复用期间进度事件出现负 `bytesDownloaded`/`speedBytesPerSecond`**：新增 `ChunkProgressTracker` 保证单调非负（复测 `negCount=0`、`nonMonoCount=0`）。
3. **[MEDIUM] 初始 CM 建连遇瞬态 `Disconnected from Steam.` 未重试**：新增 `ConnectCmWithRetryLockedAsync` / `ExecuteWithCmRetryAsync` 最多跨 4 个不同端点/协议重试，不重试 `LogOn`/鉴权/取消。

**人工登录态 / 私有物品 / Steam Guard 验证清单（直接复制 PowerShell 执行，使用独立 `--data-dir`）**：
```powershell
$wv = ".\dist\WorkshopVault.exe"
$data = "$env:TEMP\wv-auth-test"

# 1. QR 扫码登录 + DPAPI 记住登录
Start-Process $wv -ArgumentList 'login','--qr','--remember','--data-dir',$data -NoNewWindow -Wait

# 2. （备选）账密 + Email/TOTP Steam Guard
Start-Process $wv -ArgumentList 'login','--username','<user>','--remember','--data-dir',$data -NoNewWindow -Wait

# 3. 确认 DPAPI 保存凭据跨进程重启有效
& $wv status --data-dir $data --json | Out-String

# 4. 已拥有游戏的私有 / 好友可见物品历史与下载（--account 禁止匿名回退）
& $wv details <private_or_owned_id> --account --data-dir $data --json | Out-String
& $wv history <private_or_owned_id> --all --account --data-dir $data --json | Out-String
& $wv download <private_or_owned_id> --latest --account --out "$env:TEMP\wv-auth-dl" --data-dir $data --ndjson | Out-String

# 5. 登录态复核 Portal 2 旧版物品下载
& $wv download 68459208 --latest --account --out "$env:TEMP\wv-auth-p2" --data-dir $data --ndjson | Out-String

# 6. 登出并确认 DPAPI 清理
& $wv logout --data-dir $data --json | Out-String
& $wv status --data-dir $data --json | Out-String
```

### 5.2 自动化 CI/CD（已完成）
- 已新增 [`.github/workflows/ci.yml`](../.github/workflows/ci.yml)（提交 `9cfc9e3` + 集成跨平台 CLI 矩阵）：
  - `build-and-test`（`windows-latest`）：`Debug`/`Release` 构建、`dotnet test WorkshopVault.sln` + TRX 上传、发布单文件 `dist/WorkshopVault.exe`、校验无多余 `.pdb`、冒烟测试 `--version`/`--licenses`（含 13 项合规标记）、生成 `WorkshopVault.exe.sha256` 并上传 artifact。
  - `build-and-test-cli`（矩阵 `[ubuntu-latest, macos-latest]`）：仅还原/构建/测试跨平台项目（`WorkshopVault.Cli`、`WorkshopVault.Tests`、`WorkshopVault.Cli.Tests`），并在双平台冒烟测试 `--version`、`--licenses` 与 `status --json`（校验各自原生 `credentialBackend`）。
  - `release`（仅 tag `v*.*.*`，依赖 `build-and-test` 与 `build-and-test-cli` 均通过）：校验 tag 版本等于 `Directory.Build.props` `<Version>`、复核 SHA-256，使用 `gh` CLI 创建/幂等更新 GitHub Release。
  - 最小权限（顶层 `permissions: {}`）、全部 `checkout` 设置 `persist-credentials: false`、`run:` 块内零 `${{ ... }}` 插值。

### 5.3 跨平台扩展（已完成代码与构建；真实 Linux/macOS 守护进程实测待 CI/真机）
- 已新增 `src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs`（Linux `secret-tool` / macOS `/usr/bin/security` / `UnsupportedCredentialStore` + `CredentialStoreFactory`）、`WorkshopOptions.ResolveDefaultDataDirectory(...)` 与无 WPF 独立项目 `src/WorkshopVault.Cli/`（提交 `4c4d5f6`）。
- 已通过 `ISecretProcessRunner` 替身测试及 `linux-x64` / `osx-arm64` `--no-self-contained` 发布验证；真实 Linux Secret Service (`secret-tool`) 与 macOS Keychain 交互尚待真机或 CI 实测。

### 5.4 轻量 UI 细节（已完成）
- 已在提交 `5e7908a` 中完成：
  - `Theme.xaml` 补齐全部按钮、导航项、分段切换、复选框与开关的 `IsKeyboardFocused` 焦点环（零布局偏移叠加层）；
  - 许可证长文本垂直滚动条滑块通过 `SystemParameters.VerticalScrollBarButtonHeightKey = 64` 原生维持 `32px` 最小高度（水平滑块保持不变）；
  - `SettingsDialog` 升级为 `设置与关于`（4 页签），新增「关于」页展示版本、说明、可点击 GitHub 链接、复制按钮与安全外部打开，并在 `CliHelp.cs` 同步追加仓库 URL。

---

## 6. 许可证合规检查清单

发布新版本或修改依赖时务必确认：
- [ ] 根目录 [`LICENSE`](../LICENSE) 保持 **MITNC-1.1** 原文与正确版权归属（`Copyright (c) 2026 Zhu555o`）。
- [ ] [`notices/rimarcho-mit.txt`](../notices/rimarcho-mit.txt) 完整保留原 RimArcho MIT 声明（`Copyright (c) 2026 Touman Lin`）。
- [ ] `SteamKit2` 保持未修改 NuGet 引用，[`notices/lgpl-2.1.txt`](../notices/lgpl-2.1.txt)、[`notices/steamkit.txt`](../notices/steamkit.txt)、[`notices/sources.txt`](../notices/sources.txt) 与 README 中的 LGPL 2.1 重链接说明随版本同步。
- [ ] 新打包的 `WorkshopVault.exe --licenses` 与设置页「许可证」标签完整输出上述全部声明。
