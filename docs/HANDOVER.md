# WorkshopVault 工程交接文档（Engineering Handover）

> **最后更新**：2027-01-03 | **仓库**：https://github.com/Zhu555o/WorkshopVault | **版本基线**：`0.2.0`（已正式发布 Tag `v0.2.0` → 提交 `2d51a10`，GitHub Actions Run [`#53316815274`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53316815274) 7/7 全绿，14 项资产与双语发布说明 [`docs/releases/v0.2.0.md`](./releases/v0.2.0.md) 全部上线；此前已发布 Tag `v0.1.0` / `v0.1.1` [`e468b87`]；后续已在 `main` 补齐收尾门禁、历史脱敏与模型溯源治理 [`d2acd01`、`4b990f4`、`4a0b162` 及本轮]；历史审计与模型溯源台账见 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md)） | **分支**：`main`
>
> **AI 创作说明**：本项目主体代码、Material Design 3 WPF / Android MAUI 界面、测试与文档由 **Antigravity（Google DeepMind AI 助手 / Gemini 多智能体 Swarm，含 Gemini Neon / Helium，以及集成联调阶段协作模型 Claude Opus 5.5 (High)）** 与 **Codex（OpenAI Codex / GPT-6.3-Astra xhigh）** 在 **Zhu555o** 指导下协作完成，并经过多轮独立只读代码审查与视觉渲染核验。`r5-review-07` 检出的 5 项边界问题及全部历史 CI 失败原因均已根因修复并连同完整模型发现/修复溯源归档至 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md)；交接时请重点关注 [`docs/INVARIANTS.md`](./INVARIANTS.md) 中的并发与安全不变量，以及 [`docs/KNOWN_ISSUES.md`](./KNOWN_ISSUES.md) 中仅剩的实机/实网手工验证清单。

---

## 1. 项目背景与定位

- **来源**：从 `RimArcho` 仓库的 `connector/`（RimArcho Steam Connector, RSC，`.NET 10 + SteamKit2 3.5.0`）完整抽离并通用化，原 `RimArcho` 仓库保持零改动。
- **目标**：构建面向全 Steam 创意工坊的独立历史版本浏览、差异对比与高速下载工具，同时提供 Windows 单文件双模式可执行程序（`WorkshopVault.exe` / `WorkshopVault-win-arm64.exe`，纯 WPF **Material Design 3** 桌面 GUI + CLI）、跨平台无头 CLI（`WorkshopVault.Cli`）以及 Android **`.NET 10 MAUI` Material Design 3** 客户端（`WorkshopVault.Mobile`）。
- **核心解耦项**：
  - 移除 RimWorld `AppID = 294100` 硬编码，改为从 `PublishedFile.GetDetails` 自动识别 `consumer_appid` 与对应 `workshopdepot`（按 `(appId, depotId)` 缓存解密密钥）。
  - 移除 `About/About.xml` 强制校验、`.rimarcho` 文件名禁令及 `.archo-tmp-*` 耦合前缀。
  - 将硬编码上限放宽为可配置项（默认 64 GiB / 50 万文件 / 5 万条历史，可配无上限）。
  - 将匿名限制解除：所有操作（`details` / `collection` / `history` / `compare` / `download` / `verify`）均支持匿名或登录态。
  - 补齐合集解析、旧版非 Depot `file_url` UGC 下载、本地历史缓存与 BBCode 检索、自定义目录命名模板、`.workshopvault-meta.json` 侧车文件及历史版本原始修改时间保留（`PreserveTimestamps`，默认开启，可经设置或 CLI 覆盖）。

---

## 2. 仓库结构与模块职责

```text
WorkshopVault/
├── WorkshopVault.sln               # 主解决方案（8 个项目：Core + App + Cli + Mobile.Core + 4 个测试项目）
├── WorkshopVault.Mobile.sln        # Android 移动端独立解决方案（Core + Mobile.Core + Mobile + Mobile.Tests，避免无 maui-android 时破坏桌面/Unix 构建）
├── Directory.Build.props           # 版本号 (0.2.0)、版权、通用编译属性
├── .gitattributes                  # 自动统一文本行尾与二进制标记
├── LICENSE                         # MITNC-1.1 (MIT + No Capture License)
├── AGENTS.md                       # 仓根项目路由地图、工作原则与高危红线
├── README.md / README.zh-CN.md     # 英文与简体中文说明
├── scripts/
│   └── verify.ps1                  # 一键验收脚本（清代理、零警告构建、4 套测试、CLI 冒烟、YAML 校验、git diff、Markdown 文档卫生校验）
├── docs/
│   ├── INVARIANTS.md               # 模块级架构与实现不变量权威源（含 Android Bionic/Keystore/SAF/MAUI 与 CI/文档门禁）
│   ├── KNOWN_ISSUES.md             # 遗留问题与历史 CI 闭环归档索引（零未决代码/CI 缺陷）及待实机验证项
│   ├── HANDOVER.md                 # 本交接文档
│   ├── AUDIT_LOG.md                # 历次审计与演进里程碑历史台账
│   └── releases/v0.2.0.md          # v0.2.0 双语发布说明（CI 自动载入 GitHub Release）
├── .github/workflows/ci.yml        # CI/CD（7 目标矩阵：win-x64/win-arm64 + linux-x64/linux-arm64/osx-arm64/osx-x64 + Android APK + Tag Release）
├── notices/                        # 内置许可与上游声明（编译时自动嵌入 exe / Cli / Mobile.Core）
│   ├── rimarcho-mit.txt            # 保留原 RimArcho MIT 声明 (Copyright (c) 2026 Touman Lin)
│   ├── lgpl-2.1.txt / steamkit.txt # SteamKit2 3.5.0 GNU LGPL 2.1
│   ├── apache-2.0.txt / qrcoder.txt / zstdsharp.txt / dotnet.txt / sources.txt
├── src/
│   ├── WorkshopVault.Core/         # 纯 .NET 10 核心库 (net10.0)
│   │   ├── WorkshopVaultClient.cs  # 会话生命周期、CM 有限重试、SteamKit2 CM/PICS/CDN 调度主入口
│   │   ├── WorkshopOptions.cs      # 全局选项、跨平台/Android 默认数据目录解析与安全上限
│   │   ├── WorkshopModels.cs       # 详情（含 /ugc/{handle}/ 旧版判定）/合集/历史/对比/下载（含 PreserveTimestamps）/校验模型
│   │   ├── WorkshopErrors.cs       # 强类型错误分类与 URL Token 脱敏
│   │   ├── WorkshopUrlParser.cs    # 物品/合集 URL、ws:<id>、批量 ID 解析
│   │   ├── BbCodeStripper.cs       # BBCode 剥离与摘要提取
│   │   ├── HistoryCache.cs         # SHA-256 封装的本地历史索引缓存与增量合并/检索
│   │   ├── OutputNaming.cs         # 目录命名模板与 Windows 保留名/路径净化
│   │   ├── UnicodeCaseFolding.cs   # 保留文件名和 macOS 凭据范围共用的完整 Unicode 折叠
│   │   ├── WorkshopMetadataSidecar.cs # .workshopvault-meta.json 读写
│   │   ├── Auth/
│   │   │   ├── ILoginPrompt.cs     # UI/CLI 可注入登录交互接口
│   │   │   ├── SteamAuthService.cs # QR 扫码 + 账密/Steam Guard (IAuthenticator) + Token 登录
│   │   │   ├── CredentialStore.cs  # Windows DPAPI (CurrentUser) + 兄弟锁 + 内存清零
│   │   │   └── PlatformCredentialStores.cs # Linux Secret Service (secret-tool) / macOS Keychain / IPlatformCredentialStore 钩子 / Unsupported 工厂
│   │   └── Engine/
│   │       ├── DirectoryCache.cs   # CM 列表缓存 (steam-cm-v1.bin) + ProxyHelper
│   │       ├── CdnPool.cs          # HTTPS-only CDN 选路、EWMA、ServerAccess 懒加载 Token
│   │       ├── CdnTiming.cs        # PlaintextStreamFilter 首次 TLS 建连计时
│   │       ├── TransferWindow.cs   # 4–24 自适应并发分片窗口
│   │       ├── PublicCache.cs      # 匿名态单飞 LRU 缓存（Chunk/Manifest）
│   │       ├── PartialStore.cs     # .wv-<id>-<guid>.partial 断点目录与独占 .lock
│   │       ├── FileMaterializer.cs # 路径安全、SHA-1 校验、增量 Chunk 复用、Fail-Safe 句柄/自底向上目录时间戳保留、原子发布
│   │       ├── LegacyDownloader.cs # 非 Depot file_url 下载（If-Range/416/禁降级重定向/Last-Modified 保留/Android Bionic O_PATH）
│   │       └── VersionResolver.cs  # 严格 Manifest 钉死解析器
│   ├── WorkshopVault.App/          # 单文件双模式 WinExe (net10.0-windows, UseWPF=true)
│   │   ├── Program.cs / ConsoleHost.cs # 无参/--gui 走 WPF，有参走 CLI（按需 AttachConsole，分别保留各流的重定向）
│   │   ├── Settings/AppSettings.cs # 各平台默认数据目录内的 settings.json 原子持久化
│   │   ├── Services/               # WorkshopBackend、Format/OutputPathPlanner、QrAndLicenses
│   │   ├── Cli/                    # CliParser、CliRunner、CliOutput、ConsoleIo、CliHelp（含 GitHub 仓库链接）
│   │   ├── ViewModels/             # Observable、Rows、MainViewModel、LoginAndSettingsViewModels（含关于元数据与 HTTPS 安全打开）
│   │   └── Gui/                    # Icons.xaml、Theme.xaml（含 M3 键盘焦点环与按区域设置的垂直滚动条滑块最小高度）、
│   │                               # WindowChromeHelper.cs、WpfServices.cs、GuiApp.xaml[.cs]、MainWindow.xaml[.cs]、
│   │                               # LoginDialog.xaml[.cs]、SettingsDialog.xaml[.cs]（4 页签：通用设置 / 下载与网络 / 许可证 / 关于）
│   ├── WorkshopVault.Cli/          # 跨平台无 WPF CLI 入口 (net10.0, Exe；链接 App 的 Cli/Services/Settings)
│   │   ├── Program.cs              # 独立 CLI 宿主（拒绝 --gui，嵌入 notices/*）
│   │   └── WorkshopVault.Cli.csproj
│   ├── WorkshopVault.Mobile.Core/  # 纯 net10.0 移动端核心（Keystore 凭据、SAF 导出、异步 ViewModels、内置许可证）
│   │   ├── Auth/AndroidKeystoreCredentialStore.cs # IPlatformCredentialStore 硬件 AES-256-GCM Fail-Closed 实现
│   │   ├── Storage/SafExportService.cs # 80 KiB 流式 SAF 导出（逐级拒绝符号链接）
│   │   ├── Services/LicenseTextProvider.cs # 嵌入 LICENSE + notices/*.txt
│   │   └── ViewModels/             # MobileMainViewModel / MobileLoginViewModel / MobileSettingsViewModel / IMobileUiServices
│   └── WorkshopVault.Mobile/       # Android .NET 10 MAUI Material Design 3 客户端 (net10.0-android, UseMaterial3=true)
│       ├── MauiProgram.cs / App.xaml[.cs] / AppShell.xaml[.cs] # 5 页签 M3 TabBar + login 路由
│       ├── Converters/MobileValueConverters.cs # M3 状态/可见性/图标几何/二维码字节转换器
│       ├── Pages/                  # HistoryPage / ComparePage / CollectionPage / QueuePage / LoginPage / SettingsPage
│       ├── Resources/              # Deep Cobalt Dark/Light M3 配色与图标矢量资源
│       └── Platforms/Android/      # AndroidManifest.xml / AndroidPlatformBootstrap / AndroidKeystoreCipher / AndroidSafDocumentTree / AndroidMobileUiServices / MainActivity / MainApplication
└── tests/
    ├── WorkshopVault.Tests/        # 568 项 Core 单元、环回 HTTP、并发压测、时间戳保留、Android 兼容与回归测试
    │   ├── AndroidCoreCompatibilityTests.cs # 43 项 Android 数据目录、IPlatformCredentialStore 工厂与 Bionic 路径/O_PATH/FUSE 回归
    │   ├── CoreRegressionTests.cs  # 旧版 UGC、进度单调性、CM 重试、登录回滚与异步凭据清理回归
    │   ├── LegacyHardeningRegressionTests.cs # 112 项旧版保留名 HFS+ 可忽略字符与 255 B UTF-8 控制名/代理对回归
    │   ├── PlatformCredentialStoreTests.cs # 154 项跨平台凭据后端、进程、锁及 macOS APFS/HFS+ 卷探测测试
    │   ├── SessionLeaseRegressionTests.cs # 20 项 SessionLease 前置与跨账号切代零越期发包回归
    │   └── TimestampPreservationTests.cs # 12 项历史版本原始修改时间保留（Depot/复用/符号链接防护/Fail-Safe 句柄/Legacy 200/206/416/回退/关闭）测试
    ├── WorkshopVault.App.Tests/    # 79 项 CLI、设置、关于元数据/HTTPS 校验、ViewModel 与路由测试
    ├── WorkshopVault.Cli.Tests/    # 7 项跨平台 CLI 进程测试（命令、超时清理及终端输入）
    │   └── CliExecutableSmokeTests.cs
    └── WorkshopVault.Mobile.Tests/ # 33 项移动端核心测试（AndroidKeystore AES-GCM/锁内加密/工厂集成、SAF 导出、ViewModels 与 13 项许可标记）
```

---

## 3. 关键架构与并发不变量

为避免多份文档漂移，来自多轮独立审查的全部模块级技术不变量已统一收口至 [`docs/INVARIANTS.md`](./INVARIANTS.md)，按以下六个子系统组织：

1. **Steam 会话代次、并发与缓存隔离**：`ConnectionPhase` / `_sessionGeneration` / `SessionLease`（前置至 `GetDetails` 之前并贯穿全部公开 Steam 操作与 `VersionResolver`）、`HandleLoggedOn`/`HandleLoggedOff` 非阻塞与锁外取消、`PublicCache` 跨下载取消隔离、`GetOrFetchCachedAsync`/`ServerAccess` 失败驱逐、`CreateIndexedLookahead` 按索引建键、`ChunkProgressTracker` 单调非负、非 OK `ResultCode` 与 CM 有限重试。
2. **文件系统安全、断点续传与旧版 UGC 下载**：`PartialStore` `.lock` 互斥、`IsLegacyUgc` `/ugc/{handle}/` 精确匹配与严格钉死、目录句柄（Windows `0x81` / Unix `openat` + `O_NOFOLLOW` + `flock` 并在 `renameat` 成功后立即 `flock(fd, LOCK_UN)`）、Unicode 保留内部文件名改写与 255 B UTF-8 控制名有界化、`.partial.meta` v3 与 RFC 9110 `Content-Range` / 强 ETag 校验，以及历史版本原始修改时间保留（`PreserveTimestamps`、`ResolveDepotTimestamp` / `LegacyDownloader` `Last-Modified` → `TimeUpdated`、Fail-Safe `SafeFileHandle` 与自底向上无符号链接目录遍历及侧车同步）。
3. **跨平台凭据存储与隐私零泄露**：零 `argv` 传密与内存清零、`stdin`/`stdout`/`stderr` 字节上限与截断标记、`LoadStrict` 预检/CAS、macOS APFS/HFS+ `statfs` + `pathconf` 卷感知规范化（不区分大小写 HFS+ 与未知文件系统 Fail-Closed）与单向迁移标记、Linux `ForgetMatching` 唯一完整属性块校验、Fail-Closed 策略。
4. **WPF Material Design 3 UI 与控制台宿主**：`ConsoleHost` 三槽句柄归属与统一回滚、`_connectGate` 并发重连与后台释放、M3 模板/焦点环/滚动条/外部 HTTPS 校验与 `1024×680` 布局边界。
5. **Android Bionic `libc`、Android Keystore 凭据、SAF 导出与 `.NET 10 MAUI` Material Design 3**：Android 默认数据目录与 Bionic `O_LARGEFILE`/`O_PATH`/SELinux 锚点回退及 FUSE 安全 `/proc/self/fd` 校验、`AndroidKeystoreCredentialStore`（硬件 AES-256-GCM/AAD/锁内加密/CAS/Fail-Closed 与禁备份明文）、`SafExportService` 80 KiB 流式无符号链接导出（`application/octet-stream` MIME 与 SAF `COLUMN_LAST_MODIFIED` 只读说明），以及 `WorkshopVault.Mobile.Core` / `WorkshopVault.Mobile.sln` 隔离与 M3 ViewModel/页面约束（`ComparePage` `Picker` 解耦、`LoginPage` `!IsBusy` 清理入口、`SettingsPage` `PreserveTimestamps` 开关与 `MainThread` 剪贴板）。
6. **CI/CD、交叉发布与仓内文档卫生门禁**：`scripts/verify.ps1` 第 7 步全仓 Markdown 相对链接及 `README.md`/`docs/releases/*.md` 英文半段零中文/全角校验、ARM64 `macos-latest` 交叉发布 `osx-x64` 的 Mach-O（`0x01000007`）/产物完整性/`WorkshopVault.Cli.deps.json` 元数据验证、`CdnTiming` 本地环回 `30s` CI 并发超时，以及「先推 `main` 确认全绿 → 再单推 `v*.*.*` 标签」配合 `--notes-file docs/releases/<tag>.md` 自动载入中英双语发布说明。

修改上述任一模块前请直接查阅 [`docs/INVARIANTS.md`](./INVARIANTS.md)。

---

## 4. 构建、测试与发布指南

### 环境要求
- **.NET 10 SDK**（当前开发环境为 `10.0.405`）支持 Windows、Linux、macOS 上的 Core 和纯 CLI。完整解决方案、WPF 应用及 App 测试需要 Windows，桌面发布目标为 `win-x64` 与 `win-arm64`。
- Windows 默认数据目录为 `%LOCALAPPDATA%\WorkshopVault`，Linux 为 `$XDG_DATA_HOME/WorkshopVault`（未设置或非绝对路径时使用 `~/.local/share/WorkshopVault`），macOS 为 `~/Library/Application Support/WorkshopVault`，Android 为应用私有目录 `Context.FilesDir/WorkshopVault`（下载落盘于应用私有 Downloads 目录）。`settings.json` 固定存放在默认目录，`--data-dir` 只改变缓存、历史与凭据的作用范围。
- 依赖包：`SteamKit2 3.5.0`、`System.Security.Cryptography.ProtectedData 10.0.0`、`QRCoder 1.9.0`、`Microsoft.Maui.Controls $(MauiVersion)`（仅 Android 移动端 `WorkshopVault.Mobile`，SAF 直接基于 Android 内置 `Android.Provider.DocumentsContract`，零外部 AndroidX 依赖）、`xunit`（仅测试项目）。无任何第三方 WPF UI 库依赖。

### 常用命令
```powershell
# 一键全量验收（清代理、Debug/Release 零警告构建、全量测试、CLI 合规冒烟、YAML 重复键、git diff --check 与 Markdown 文档卫生校验）
pwsh -NoProfile -File scripts/verify.ps1

# 1. 手动验证两种构建配置（零警告）
dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true

# 2. 清除当前进程的代理变量，运行全部 687 项测试（568 Core + 79 App + 7 CLI + 33 Mobile）
Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release --no-build

# Linux / macOS 直接构建并测试跨平台项目
dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release

# 3. 发布单文件自包含 Windows 二进制 -> dist\WorkshopVault.exe（支持 win-x64 与 win-arm64，无多余 .pdb）
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-arm64 -o dist-arm64

# 4. 发布跨平台无 WPF CLI（framework-dependent，覆盖 4 个 Unix RID）
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-x64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-arm64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r osx-arm64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r osx-x64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false

# 5. 构建 Android .NET 10 MAUI Release APK（需安装 maui-android 工作负载与 JDK 21；解决方案见 WorkshopVault.Mobile.sln；
#    若系统默认 JDK 为更高版本如 JDK 25，请追加 -p:JavaSdkDirectory="<JDK 21 路径>"）
dotnet build src/WorkshopVault.Mobile/WorkshopVault.Mobile.csproj -c Release -f net10.0-android -p:AndroidPackageFormat=apk -p:TreatWarningsAsErrors=true

# 离线打包提示（如本地 NuGet 缓存的运行包版本为 10.0.15 而非最新补丁版）：
# dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 --no-restore -p:RuntimeFrameworkVersion=10.0.15 -p:NuGetAudit=false -o dist
```

### 已发布的 Release 信息（`v0.1.0` / `v0.1.1` / `v0.2.0`）
- 仓库：`https://github.com/Zhu555o/WorkshopVault`
- **`v0.1.0`**（Tag `v0.1.0` → 提交 `168d260`，2026-12-28）：https://github.com/Zhu555o/WorkshopVault/releases/tag/v0.1.0
  - 产物：`WorkshopVault.exe`（`win-x64`，`64,883,564` bytes，SHA-256：`8e3570cdb92e0bc50d1424aa81fb150858d7fb448f22e7f391309a776f10924f`）
- **`v0.1.1`**（Tag `v0.1.1` → 提交 `e468b87`，2027-01-02）：https://github.com/Zhu555o/WorkshopVault/releases/tag/v0.1.1
  - 在 `v0.1.0` 基础上合入 Round 5 / Review Rounds 1–4 全套加固（`beb7cf3`）并在 CI Release 中新增 Linux (`linux-x64`) / macOS (`osx-arm64`) 无头 CLI 压缩包与 `.sha256`。
- **`v0.2.0`**（Tag `v0.2.0` → 提交 `2d51a10`，2027-01-02，GitHub Actions Run [`#53316815274`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53316815274) **7/7 全绿**）：https://github.com/Zhu555o/WorkshopVault/releases/tag/v0.2.0
  - 包含 `r5-review-07` 全部 5 项修复（`91ad647`）、Scheme A 历史版本原始修改时间保留（`e72cd14`）、Android `.NET 10 MAUI` Material Design 3 客户端及 7 目标 CI/Release 矩阵（`3b57c21`）、双语发布说明 [`docs/releases/v0.2.0.md`](./releases/v0.2.0.md)（`ad92a40`），以及 CI 全绿根因收口（`9302f2a`、`04e3549`、`2d51a10`）。
  - **已上线全部 14 项资产（7 份发布产物 + 7 份 `.sha256` 校验文件，均通过 `sha256sum -c`）**：
    - `WorkshopVault.exe`（`win-x64`）：`65,236,921` B + `WorkshopVault.exe.sha256`
    - `WorkshopVault-win-arm64.exe`（`win-arm64`）：`61,390,115` B + `WorkshopVault-win-arm64.exe.sha256`
    - `workshopvault-cli-linux-x64.tar.gz`：`3,424,608` B + `.sha256`
    - `workshopvault-cli-linux-arm64.tar.gz`：`3,422,339` B + `.sha256`
    - `workshopvault-cli-osx-arm64.tar.gz`：`3,426,115` B + `.sha256`
    - `workshopvault-cli-osx-x64.tar.gz`：`3,428,877` B + `.sha256`
    - `WorkshopVault-android.apk`（`net10.0-android`）：`38,560,378` B + `WorkshopVault-android.apk.sha256`

---

## 5. 已知边界与后续演进状态

### 5.1 实网端到端测试（匿名全通过 + 3 个缺陷已修复，登录态待人工实测）

2026-12-29 使用 `dist\WorkshopVault.exe`（`v0.1.0`，独立 `--data-dir %TEMP%\wv-live-e2e\data`）对真实 Steam 创意工坊完成匿名态全量 E2E 核验。实测确认一项 `WinExe` 特性：在 PowerShell 中将失败的 `WorkshopVault.exe` 管道给 `Out-String` 会把退出码折叠为 `1`，而 `Start-Process -Wait -PassThru` 可准确捕获 `0`/`3`/`4`/`5`/`6`。

| 测试项 | 目标 | 状态 | 退出码 | 耗时 | 关键指标 / 结论 |
| --- | --- | --- | ---: | ---: | --- |
| CLI 基础（本地） | `--version`、`--help`、`status --json` | PASS | 0 | <1s | `WorkshopVault 0.1.0`；`--data-dir` 正确覆盖 `dataDirectory`（`settingsPath` 仍为 `%LOCALAPPDATA%\WorkshopVault\settings.json`） |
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

### 5.2 自动化 CI/CD（已扩展至 7 目标全平台矩阵，含 Android APK）
- [`.github/workflows/ci.yml`](../.github/workflows/ci.yml) 已覆盖 Windows、Linux、macOS 与 Android 的全量 7 目标（`win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-arm64`、`osx-x64`、`android-apk`）：
  - `build-and-test`（`fail-fast: false` 矩阵：`windows-latest` `win-x64` + `windows-11-arm` `win-arm64`）：`Debug`/`Release` 构建、分别运行全部四套测试（含 `WorkshopVault.Mobile.Tests`）并汇总退出码与上传各自 TRX、发布单文件自包含 Windows 二进制、校验无多余 `.pdb` 与 PE COFF Machine 头（`0x8664` / `0xAA64`）、将 `win-arm64` 产物命名为 `WorkshopVault-win-arm64.exe`（保持 `win-x64` 为 `WorkshopVault.exe` 兼容既有发版命名）、冒烟测试 `--version`/`--licenses`（含全部合规标记）、生成 `.sha256` 并上传 artifact。
  - `build-and-test-cli`（`fail-fast: false` 矩阵：`ubuntu-latest` `linux-x64`、`ubuntu-24.04-arm` `linux-arm64`、`macos-latest` 原生 `osx-arm64` + 交叉发布 `osx-x64`）：还原/构建/测试跨平台项目（`WorkshopVault.Cli`、`WorkshopVault.Tests`、`WorkshopVault.Cli.Tests`、`WorkshopVault.Mobile.Tests`）、汇总退出码并上传 TRX、在各原生平台冒烟测试 `--version`、`--licenses` 与 `status --json`（校验各自原生 `credentialBackend`）、发布并校验无 `.pdb`、`+x` 与 ELF（`0x3E`/`0xB7`）或 Mach-O（`0x0100000C`/`0x01000007`）二进制架构头，打包 `.tar.gz` + `.sha256` 并上传 artifact（`osx-x64` 在 ARM64 `macos-latest` 上交叉发布，校验 Mach-O `0x01000007` 架构头、关键产物完整性与 `WorkshopVault.Cli.deps.json` 目标/版本元数据，不直接用本机 ARM64 `dotnet` 执行 x64 程序集，规避即将退役的 Intel macOS runner）。
  - `build-android`（独立作业，`runs-on: ubuntu-latest`）：配置预装 JDK 21（`JAVA_HOME_21_X64`）、安装 `maui-android` 工作负载与 Android SDK 依赖，构建 `src/WorkshopVault.Mobile/WorkshopVault.Mobile.csproj -c Release -f net10.0-android -p:AndroidPackageFormat=apk -p:TreatWarningsAsErrors=true`，确定性提取并校验 APK 归档结构（`AndroidManifest.xml` + `.dex`）复制至 `dist/WorkshopVault-android.apk`、生成 `.sha256` 并上传 `workshopvault-android-apk` artifact。
  - `release`（仅 tag `v*.*.*`，依赖 `build-and-test`、`build-and-test-cli` 与 `build-android` 均通过）：校验 tag 版本等于 `Directory.Build.props` `<Version>`、下载并核验全部 7 组共 14 个文件及全部 7 个 `sha256sum -c`，并经 `--notes-file docs/releases/<tag>.md` 载入中英双语发布说明，使用 `gh` CLI 创建/幂等更新 GitHub Release。
  - 最小权限（顶层 `permissions: {}`）、全部 `checkout` 设置 `persist-credentials: false`、`run:` 块内零 `${{ ... }}` 插值。

### 5.3 跨平台扩展（已完成代码与构建；真实 Linux/macOS 守护进程实测待 CI/真机）
- 已新增 `src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs`（Linux `secret-tool` / macOS `/usr/bin/security` / `IPlatformCredentialStore` 平台钩子 / `UnsupportedCredentialStore` + `CredentialStoreFactory`）、`WorkshopOptions.ResolveDefaultDataDirectory(...)` 与无 WPF 独立项目 `src/WorkshopVault.Cli/`（提交 `4c4d5f6` 及后续 `beb7cf3` / `91ad647` / `3b57c21` 加固）。
- 已通过 `ISecretProcessRunner` 替身测试及 `linux-x64` / `linux-arm64` / `osx-arm64` / `osx-x64` CI 构建与 `--no-self-contained` 发布配置验证；真实 Linux Secret Service (`secret-tool`) 与 macOS APFS/HFS+ Keychain 守护进程交互尚待真机实测。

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
- [ ] [`notices/sources.txt`](../notices/sources.txt) 保留 Unicode 大小写折叠数据来源与 Unicode License v3，以及 `.NET MAUI`（`Microsoft.Maui.Controls`）上游许可归属。
- [ ] 新打包的 `WorkshopVault.exe --licenses`、`WorkshopVault.Cli --licenses`、桌面设置页「许可证」标签及移动端 `WorkshopVault.Mobile.Core`（`LicenseTextProvider` / 设置页「许可证」）均完整输出上述全部声明。

---

## 7. 2027-01-02 加固里程碑与新一轮交接指南

Round 5 和 Review Rounds 1–4 的全部确认问题均已修复（阶段基线 Windows Release **446 / 446**，Ubuntu 24.04 WSL Linux `.NET 10.0.16` Core **362 / 362**）。随后 2027-01-02 最终只读审查（`r5-review-07`）新检出的 5 项边缘边界问题也已全部收口修复并归档至 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md)（详见下方第 7.7 节），当前本机 Windows Release 全套门禁达到 **687 / 687**（`568 Core + 79 App + 7 CLI + 33 Mobile`，Debug/Release 均 0 警告 0 错误）。

### 7.1 已完成的审计、修复与架构减法（历史阶段 `49acec8` → `beb7cf3`..`00b4f7f`）
针对 `origin/main..49acec8`（2026-12-29 的 6 个提交）已完成 1 轮多代理全量审计（4 × Helium XHigh + 1 × Neon XHigh 复核，检出 29 项缺陷）及 5 轮独立只读审查与修复迭代。该阶段在 `49acec8` 基线上合入的 35 个已修改跟踪文件及新增的 `AGENTS.md`、`src/WorkshopVault.Core/UnicodeCaseFolding.cs` 随后已提交并推送为 `beb7cf3`（后续再经 `98659b1`、`e468b87` [`v0.1.1`]、`00b4f7f`、`91ad647`、`e72cd14`、`3b57c21`、`ad92a40`、`9302f2a`、`04e3549`、`2d51a10` [`v0.2.0`] 及收尾/脱敏/溯源治理 `d2acd01`、`4b990f4`、`4a0b162` 演进）：

- **项目工程规范沉淀**：在 `beb7cf3` 新增 [`AGENTS.md`](../AGENTS.md)，在 `00b4f7f` 重构为路由地图 + 3 条 Shift Left 工程原则 + 5 条高危红线 + [`scripts/verify.ps1`](../scripts/verify.ps1) 一键验收门禁，并在 `d2acd01`、`4b990f4`、`4a0b162` 及本轮补齐 6 项收尾门禁（含脱敏拦截、Codex 署名与模型溯源登记）。
- **Shift Left 架构减法**：`src/WorkshopVault.Core/Engine/LegacyDownloader.cs` 在 Round 5 时从 `2,043` 行精简至 `725` 行，彻底移除 glibc ≥2.33 直接 `fstat`/`lstat`/`fstatat` 导入与硬编码 `struct stat` 偏移，统一为共享传输/句柄发布、v3 摘要绑定元数据与单一 RFC 9110 校验器策略（随后在 `91ad647`/`e72cd14`/`3b57c21` 增补 UTF-8 255 B 控制名、修改时间保留与 Android Bionic `O_PATH` 支持）。
- **该阶段（`beb7cf3` 基线）回归测试与验证记录**：
  - Debug / Release 构建均为 **0 警告、0 错误**；
  - Windows Release 无代理全套测试 **446/446** 通过（Core 362，其中 `PlatformCredentialStoreTests` 135 项，另有 App 77 和 CLI 7，较 2026-12-29 基线 118 项净增 328 项）。Ubuntu 24.04 WSL 使用 Linux x64 .NET 10.0.16 运行时复测 Release Core 程序集，**362/362** 通过。两端均无失败、无跳过，平台专属用例有条件分支。
  - Round 5 收口前，**Ubuntu 24.04 WSL** 真实 Linux x64 `.NET 10` 运行时 Core 全套通过；`PublicCache` 压测（已根治 `EngineTests.cs` 并发竞态）连跑 `10/10` + `8/8` 零挂起；
  - 该基线（`v0.1.0` 时）`WorkshopVault.Cli --version` 精确输出 `WorkshopVault 0.1.0`（当前 `Directory.Build.props` 已升级至 `0.2.0`），`--licenses` 全部合规标记且 `stderr` 为空、`--gui` 退出码 `2`、`.github/workflows/ci.yml` PyYAML 6.0.5 严格解析（拒绝重复键）全部通过。

### 7.2 Round 5

第 5 轮独立审查（发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作，汇总于 `beb7cf3`）列出的 **7 项均已修复**。本轮新增 47 项回归用例，Windows Release 全套通过。原生 macOS 卷检测及 Keychain 交互仍需在 macOS 上验证。

| ID | 级别 | 已完成的修复 | 回归验证 |
| --- | --- | --- | --- |
| **R5-H01** | HIGH | `LegacyDownloader` 从 `Content.Headers.NonValidated` 读取唯一的 `Content-Range`，按状态码严格解析字节范围及总长。 | 环回 HTTP 覆盖重复头、内部空白、符号、溢出及未知总长。保留缺头重试和合法大小写变体。 |
| **R5-H02** | HIGH | Windows 以 `0x81` 逐级打开目录，锁文件和暂存文件创建前即阻止目录改名。 | C:、D: 的 NTFS 路径均通过。目标和父目录改名返回 `0x80070020`，释放后可改名。 |
| **R5-H03** | HIGH | DPAPI 预检和锁内比较保存均使用 `LoadStrict()`，普通 `Load()` 保持容错。 | 空文件、过大文件、解密失败、损坏或不完整的 JSON、拒读锁和目录占位均阻止覆盖。 |
| **R5-M01** | MEDIUM | macOS 用 `pathconf(_PC_CASE_SENSITIVE)` 查询最近存在的目录，仅在不区分大小写的卷上折叠大小写。无法确定时停用该存储范围。 | 注入两种卷模式、缺失目录、访问被拒和未知返回值，核对键与锁范围。另有原生 macOS 临时卷测试。 |
| **R5-L01** | LOW | 辅助进程持续排空管道并分别标记截断。拒绝不完整诊断及读取凭据时截断的标准输出。 | 真实进程输出 132,096 个空格后追加错误，另覆盖退出码 0、44 与截断的查询结果。 |
| **R5-L02** | LOW | 锁文件打开操作可在测试中注入。NTFS 集成测试先确认有权限设置 ACL 且拒绝规则生效。 | 连续拒绝 3 次后第 4 次成功，连续拒绝 4 次返回 `IoError` 且无网络请求。 |
| **R5-L03** | LOW | CLI 登录结果读取本代已提交的 `SessionStatus`，普通 `status` 仍查询凭据存储。 | QR 与密码登录分别覆盖有无 `--remember`，核对四项 JSON 字段及存储读取次数。 |

### 7.3 Review Round 1

本次独立审查（发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作，汇总于 `beb7cf3`）的 7 项问题已修复，新增 29 项回归用例。Windows 和 WSL 使用替身验证 Keychain 交互与卷大小写组合。WSL 另测真实 Unix 目录链接和标记权限。原生 macOS 及真实密钥环仍待实机验证。

| ID | 修复与回归验证 |
| --- | --- |
| R1-H01 | 两种 Unix 存储均区分条目缺失与解码失败。损坏记录会阻止预检及锁内比较保存，写入调用为零。 |
| R1-H02 | Keychain 迁移标记在重开存储后仍生效。旧键清理失败时，撤销新记录保留不同的旧记录并禁止回读。 |
| R1-M01 | 常规文件占用祖先目录或盘符不可用时，DPAPI 在密码回调前报错。 |
| R1-M02 | 以已解析的物理目录确定键与锁，逐段按父目录卷折叠大小写。覆盖跨卷链接、混合大小写规则及无效祖先。 |
| R1-M03 | 后端控制预检和密码回调，显示实际存储名称，名称缺失时省略保存提示。 |
| R1-L01 | 登录完成后若已断线或变为匿名状态，CLI 输出失败结果并返回 6。 |
| R1-L02 | Windows 双模式程序在重定向恢复失败时返回 1，不绑定或刷新失效的控制台流。 |

### 7.4 Review Round 2

6 项确认缺陷已修复（发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作，汇总于 `beb7cf3`），测试总数净增 16 项。Windows 使用真实 NTFS 目录联接。Windows 和 WSL 均使用真实子进程管道，WSL 另测真实目录链接及标记权限。macOS 卷行为和 Keychain 使用注入的探测结果及辅助程序替身验证，原生 macOS 和真实密钥环仍需实机验证。

| ID | 修复与回归验证 |
| --- | --- |
| D01 | `Work` / `work`、两个目录别名和规范化拼写共享永久迁移标记。覆盖拒删、部分清理、确认缺失、损坏标记和重开后的防回退。 |
| D02 | 管道输入含原始 `0xFF` 的 JSON 或 65,536 字节后追加换行时，普通读取返回空，预检和锁内比较保存报 `IoError`，写入次数为零。 |
| D03 | 140,000 字节搜索输出截断后仍可显式清除，错误流异常、搜索或清除失败均报错。比较删除拒绝损坏条目。 |
| D04 | 验证正常目录联接后删除目标。严格 DPAPI 读取和交互预检均报 `IoError`，密码提示和连接次数为零。 |
| D05 | 两种卷大小写模式下，NFC 与 NFD 共用规范化键和锁，保留原始拼写的迁移键。Linux 两种拼写的键仍不同。 |
| D06 | 安装 3 个替代句柄后注入绑定失败。CLI 返回 1，恢复成功时关闭 3 个句柄、解绑一次、零刷新。部分恢复失败时保留仍绑定的句柄和控制台。 |

### 7.5 Review Round 3

7 项确认缺陷均已修复（发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作，汇总于 `beb7cf3`），净增 31 项回归测试。Windows 与 WSL 的测试计数包含平台条件分支。WSL 使用真实 Unix 目录链接和文件锁。Keychain、卷规则及 Secret Service 的测试使用替身，原生 macOS 和真实密钥环交互仍待实机验证。

| ID | 修复与回归验证 |
| --- | --- |
| F01 | 目录链接 L → T 迁移后旧键拒删。L 改为独立目录并保存新登录后，T 登出重试只清理旧版 L 键，保留 L 的 v2 登录。损坏或越界的标记禁止删除。 |
| F02 | 别名下撤销匹配登录时，测试在删除调用前读取标记，确认旧键已登记。拒删后按规范化路径重开并登出可清理。 |
| F03 | 两个已解锁集合中只有首项匹配凭据时，`ForgetMatching` 报 `IoError`，`clear` 调用为零。唯一匹配时可删除。后台任务在 `WorkshopVaultClient` 捕获清理异常，保留原 Steam 错误。 |
| F04 | 140 KiB 凭据使标准输出截断时，完整元数据仍允许显式登出。标准错误流含诊断或截断时禁止清除。覆盖完整元数据、仅属性和仅标准输出三种布局。 |
| F05 | 绑定失败后，回滚首次读取或恢复后复核失败均保留输入句柄及控制台。原句柄与替代句柄同值时也保留。退出码 1，无流刷新。 |
| F06 | DPAPI 显式登出覆盖目录占位、普通文件祖先、锁目录、被占用文件和已确认缺失。 |
| F07 | 实际下载验证保留名改写，覆盖混合大小写、清理后冲突及 URL 解码。原侧车仍可读取，已打开的锁及暂存文件内容和排他性不变。 |

### 7.6 Review Round 4

本轮 7 项确认问题均已修复（发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作，汇总于 `beb7cf3`），较上一轮净增 41 项测试。Windows 与 WSL 使用可控替身模拟卷规则和密钥环，SteamKit 出站计数使用离线连接。原生 macOS、真实密钥守护进程和 Steam 登录态实网验证仍待实机执行。第 5.1 节的匿名实网结果来自此前的验证。

| ID | 修复与回归验证 |
| --- | --- |
| R4-H01 | 控制台统一核对替代句柄及标准表的三个槽。覆盖六种跨槽复用、安装或关闭失败、读取失败与未替换槽。绑定失败时退出 1，无流刷新，仍被引用的句柄和控制台保留。 |
| R4-H02 | 建议名和 URL 尾段均在清理后检查 Unicode 等价的保留名。覆盖 K、ſ、全角前缀、截断代理项和正常 Unicode 拼写，验证侧车内容及活动控制文件不变。 |
| R4-H03 | 忽略大小写时，Straße、STRAẞE 和 STRASSE 共用 v2 键、锁和永久迁移标记。旧键拒删后改用另一拼写重开、撤销并重试清理，旧登录不会复活。保留区分大小写卷的 NFC、原拼写 v1 和 Linux 键。 |
| R4-M01 | 条件删除拒绝孤立路径头、孤立标签、仅账号、跨块拼接及冲突属性，报 `IoError` 且不调用 `clear`。显式登出仍能清理过大凭据。 |
| R4-M02 | 同一租约读取两份清单，在两次读取间断线或切换连接。旧清单和 403 令牌请求均在本地失败，两代均无越期发包。正向对照确认监听器可以观测到新连接自己的请求。 |
| R4-M03 | 真实环回 HTTP 返回含 Latin-1 字节的 ETag 并中断响应。新断点不保存该标签，预置旧记录也会从零重下，无 `Range` 或 `If-Range`。 |
| R4-L01 | `git diff --check` 通过。逐字节检查 35 个修改过的跟踪文件、`AGENTS.md` 和新增的 Unicode 源文件，37/37 均为 CRLF，无混合行尾。 |

### 7.7 `r5-review-07` 收口、`v0.2.0` 正式发版（7/7 CI 全绿）与下阶段待办（2027-01-03 更新）

2027-01-02 最终只读审查（`r5-review-07`，发现：`Codex / GPT-6.3-Astra xhigh`，记录于 `00b4f7f`）检出的 **5 项边界问题现已全部完成 Shift Left 修复并归档**（修复与双轮独立复审：`Antigravity / Gemini Neon (High)` Swarm，同步修复首轮独立复审检出的 2 项 LOW，提交 `91ad647`，完整根因与回归细节见 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md) §2.8 与 [`docs/INVARIANTS.md`](./INVARIANTS.md)）。随后 `e72cd14`（历史版本原始修改时间保留 Scheme A，实现/复审：`Antigravity / Gemini Neon (High)` Swarm，测试达 `611 / 611`）、`3b57c21`（Android `.NET 10 MAUI` Material Design 3 客户端及 7 目标 CI 矩阵，架构/实现与复审：`Antigravity / Gemini Neon (High)` Swarm，集成联调及 `AndroidPlatformBootstrap` 契约修复：`Antigravity / Claude Opus 5.5 (High)`，测试达 `687 / 687`）、`ad92a40`（`v0.2.0` 版本号与双语发布说明）以及 3 项 CI 根因修复（`9302f2a`、`04e3549`、`2d51a10`，排查与修复：`Antigravity / Gemini Neon (High)`，Swarm 停滞监控：`Gemini Helium (Low)`）均已合并至 `main`，并已正式打标发布 **`v0.2.0`**（Tag `v0.2.0` → `2d51a10`，GitHub Actions Run [`#53316815274`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53316815274) **7/7 全绿**，全部 14 项资产与双语说明上线；本机 Windows Release 全套门禁 **687 / 687 通过**，`568 Core + 79 App + 7 CLI + 33 Mobile`，Debug/Release 均 0 警告 0 错误）：

| ID | 级别 | 位置 | 状态 | 已完成修复与验证摘要 |
| --- | --- | --- | --- | --- |
| **R5F-H01** | HIGH | `WorkshopVaultClient.cs`、`VersionResolver.cs` | **已修复** | `EnsureLoggedInAndAcquireSessionAsync` 前置 `SessionLease` 至 `GetDetails` 之前并贯穿所有公开操作与 `VersionResolver`；新增 `SessionLeaseRegressionTests.cs`（20 项回归，断言代次 B 零发包）。 |
| **R5F-H02** | HIGH | `UnicodeCaseFolding.cs`、`OutputNaming.cs`、`LegacyDownloader.cs` | **已修复** | `FoldForReservedNameComparison` / `IsReservedInternalFileName` 剔除 HFS+/C0/C1/`Default_Ignorable_Code_Point`/`Format`/`Control` 码位，阻断 `.workshopvault-meta.json`/`.wv-` 别名。 |
| **R5F-H03** | HIGH | `PlatformCredentialStores.cs` | **已修复** | 新增 Darwin 64 位 `statfs`（`statfs`/`statfs$INODE64`）卷类型探测：区分大小写 APFS/HFS+ 仅 NFC、不区分大小写 APFS 完整折叠、不区分大小写 HFS+ 及未知 FS 一律 Fail-Closed（`PlatformCredentialStoreTests.cs` +19 项达 154 项）。 |
| **R5F-M01** | MEDIUM | `PlatformCredentialStores.cs` | **已修复** | Linux `ForgetMatching` 要求显式匹配 `attribute.service` 与 `attribute.account`，禁止用 `attribute.application` 替代。 |
| **R5F-M02** | MEDIUM | `OutputNaming.cs`、`LegacyDownloader.cs` | **已修复** | `SanitizeSegment` 按 `Rune` 边界限制 `<= 255` UTF-8 字节且 `maxLength` 切片不切裂 UTF-16 代理对；`BuildPartialFileName` 超限时切换 `.wv-legacy-h-{id}-{sha256}.partial`（`<= 111` B）；`LegacyHardeningRegressionTests.cs`（112 项回归覆盖 H02/M02）。 |

#### 下阶段建议优先顺序
1. **推进 `v0.3.0` 后续计划（4 项核心需求，详见第 8.4 节）**：
   - 允许清除历史记录（查询历史与本地历史缓存）；
   - 细分 Android 发布架构包（`arm64-v8a`、`armeabi-v7a`、`x86_64`）；
   - 为 Linux 和 macOS 实现跨平台图形化界面（保持 Material Design 3 风格）；
   - 添加脱敏调试日志，便于用户与开发者排错。
2. **实机 / 实网手工验证**：`v0.2.0` 7 目标 CI 与全部历史 CI 失败原因已闭环归档（详见 [`docs/KNOWN_ISSUES.md`](./KNOWN_ISSUES.md)）。剩余手工边界为：按第 5.1 节清单使用真实 Steam 账号验证登录态（QR / Guard / DPAPI / 私有物品），并在真机验证原生 macOS APFS/HFS+ Keychain（`security -i`）、Linux `secret-tool`（`linux-x64`/`linux-arm64`）、Windows ARM64 WPF 桌面渲染以及 Android 11+ 真机（安装 `WorkshopVault-android.apk`，验证 AndroidKeyStore、SAF 导出、原始修改时间保留与 Material Design 3 渲染）。
3. **后续迭代与发版规范**：任何新功能或修复收口时严格执行 [`AGENTS.md`](../AGENTS.md) 的「收尾门禁（Closeout Gate）」与 `scripts/verify.ps1` 全 7 步门禁；发版遵循「先推 `main` 确认全绿 → 再单推 `v*.*.*` 标签」并编写双语 `docs/releases/<tag>.md`。

#### 新对话快速接续提示（可直接复制使用）
> 请先阅读 `AGENTS.md`、`docs/HANDOVER.md`（第 4、7、8.3、8.4 节）与 `docs/KNOWN_ISSUES.md`。当前 `origin/main` 已正式发布 **`v0.2.0`**（Tag `v0.2.0` → `2d51a10`，GitHub Actions Run `#53316815274` 7/7 全绿、14 项资产与双语发布说明 `docs/releases/v0.2.0.md` 全部上线），完整包含 Round 5、Review Rounds 1–4（`beb7cf3`）、`r5-review-07` 全部 5 项修复（`91ad647`）、历史版本原始修改时间保留（`e72cd14`）、Android `.NET 10 MAUI` Material Design 3 客户端及 7 目标 CI 矩阵（`3b57c21`）、3 项 CI 根因收口（`9302f2a`、`04e3549`、`2d51a10`）以及后续收尾门禁、历史脱敏与模型溯源治理（`d2acd01`、`4b990f4`、`4a0b162` 等），本机 Windows Release 测试 **687/687** 全绿（568 Core + 79 App + 7 CLI + 33 Mobile），当前零未决代码或 CI 缺陷。请按 `docs/HANDOVER.md` 第 8.4 节推进 `v0.3.0` 后续计划（1. 允许清除历史记录；2. 细分 Android `arm64-v8a`/`armeabi-v7a`/`x86_64` 平台包；3. 为 Linux 与 macOS 实现 M3 风格图形化界面；4. 添加脱敏调试日志），收口时严格遵守 `AGENTS.md` 全部 6 项收尾门禁与 `scripts/verify.ps1` 全 7 步检查，并务必将本次审查/缺陷发现模型与修复/实现模型显式登记至 `docs/AUDIT_LOG.md`。

#### Windows 提交前行尾复核命令
```powershell
git diff --check
if ($LASTEXITCODE -ne 0) { throw "git diff --check failed" }
@'
from pathlib import Path
import subprocess
status = subprocess.check_output(["git", "status", "--porcelain"], text=True).splitlines()
files = [line[3:] for line in status if line.strip()]
for name in sorted(files):
    data = Path(name).read_bytes()
    rest = data.replace(b"\r\n", b"")
    if b"\r" in rest or b"\n" in rest:
        raise SystemExit(f"Non-CRLF line ending in {name}")
print(f"CRLF OK ({len(files)} files)")
'@ | python -
if ($LASTEXITCODE -ne 0) { throw "CRLF check failed" }
git status --short
```

---

## 8. 后续平台演进计划（ARM64、macOS 架构与 Android）

### 8.1 当前 macOS 编译架构现状（`osx-arm64` 与 `osx-x64` 已双覆盖）
- **托管字节码架构无关**：`WorkshopVault.Core` 与 `WorkshopVault.Cli` 均为纯 `net10.0` 托管 IL，不锁死 CPU 架构。
- **CI 与自动 Release 同时产出 Apple Silicon 与 Intel 产物**：
  - `.github/workflows/ci.yml` 的 `build-and-test-cli` 在 `macos-latest`（Apple Silicon ARM64）上原生构建、测试并发布 `workshopvault-cli-osx-arm64.tar.gz`（校验 Mach-O `0x0100000C`），同时在同一作业内交叉发布 `workshopvault-cli-osx-x64.tar.gz`（校验 Mach-O `0x01000007`、关键产物完整性与 `WorkshopVault.Cli.deps.json` 目标/版本元数据，不在 ARM64 runner 上直接运行 x64 程序集），避免依赖即将退役的 Intel macOS runner；
  - `src/WorkshopVault.Core/Engine/LegacyDownloader.cs` 与 `src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs` 均已同时实现 Darwin ARM64（`openat`/`fcntl`/`statfs`）与 Intel x64（`openat`/`fcntl`/`statfs$INODE64`）两套 ABI 分派。
- **自动 Release 7 目标全齐备**：Tag 发版作业现已同步下载、校验 `sha256sum -c` 并上传全部 7 目标共 14 个资产（`WorkshopVault.exe`、`WorkshopVault-win-arm64.exe`、`workshopvault-cli-{linux-x64,linux-arm64,osx-arm64,osx-x64}.tar.gz`、`WorkshopVault-android.apk` 及各自 `.sha256`）。

### 8.2 ARM64 全平台扩展状态
| 目标 RID | 现状与底层前提 | 剩余验证项 |
| --- | --- | --- |
| **`osx-arm64` / `osx-x64`** | `v0.2.0` Run `#53316815274` 已绿灯通过并上线发布；CI 在 `macos-latest` 原生测试并发布 `osx-arm64`、交叉发布 `osx-x64`（含 Mach-O 与 `deps.json` 校验）；Darwin ARM64/x64 `openat`/`fcntl`/`statfs` ABI 分派已就绪。 | 真机原生 APFS/HFS+ 卷探测与 Keychain（`security -i`）实测。 |
| **`linux-arm64`** | `v0.2.0` Run `#53316815274` 已绿灯通过并上线发布；`LegacyDownloader.cs` 已区分 Linux ARM/ARM64 与 x86_64 的 `O_NOFOLLOW`/`O_DIRECTORY` 并在 `renameat` 后显式 `flock(LOCK_UN)`；`ubuntu-24.04-arm` 原生测试与 ELF `0xB7` 校验均通过。 | 真机 Linux Secret Service（`secret-tool`）守护进程实测。 |
| **`win-arm64`** | `v0.2.0` Run `#53316815274` 已绿灯通过并上线发布（`WorkshopVault-win-arm64.exe` `61,390,115` B）；`windows-11-arm` 原生四套全量测试、单文件发布、PE `0xAA64` 校验与 CLI 冒烟均通过。 | Windows ARM64 真机 WPF 桌面渲染核验。 |

### 8.3 Android 平台演进（`.NET 10 MAUI` Material Design 3 已随 `v0.2.0` 正式打包上线）

已完成全部 4 项 Android 架构落地、集成联调契约修复、Review Round 1 全部 6 项复审修复、历史版本原始修改时间保留以及 Android `NU1608` 零外部 AndroidX 改造（`e72cd14`、`3b57c21`、`9302f2a`；架构调研与三路并行实现：`Antigravity / Gemini Neon (High)` Swarm；集成联调及 `AndroidPlatformBootstrap` 契约缺陷发现与修复：`Antigravity / Claude Opus 5.5 (High)`；Review Round 1 发现与修复、第 2–3 轮复审及 `NU1608` 根因修复：`Antigravity / Gemini Neon (High)` Swarm），并在本机 Windows Release 全套门禁通过 **687 / 687** 测试（`568 Core + 79 App + 7 CLI + 33 Mobile`），且 `build-android` CI 作业已于 `v0.2.0` Run `#53316815274` 绿灯产出并发布 `WorkshopVault-android.apk`（`38,560,378` B）：

1. **Android `.NET 10 MAUI` Material Design 3 客户端与纯 `net10.0` 移动端核心**：
   - 新增 `src/WorkshopVault.Mobile.Core/`（纯 `net10.0`：`AndroidKeystoreCredentialStore`、`SafExportService`、异步 ViewModels 与内置许可证）与 `tests/WorkshopVault.Mobile.Tests/`（**33 项单测**：17 项 Keystore + 5 项 SAF + 11 项 ViewModels 与许可证），均已纳入主 `WorkshopVault.sln`、`scripts/verify.ps1` 及 Windows/Linux/macOS CI 门禁；
   - 新增 `src/WorkshopVault.Mobile/`（`net10.0-android`、`UseMaui=true`、`UseMaterial3=true`、`ApplicationId=io.github.zhu555o.workshopvault`，5 页签 M3 底部导航 + 6 页面 + Deep Cobalt Dark/Light 主题）与独立解决方案 `WorkshopVault.Mobile.sln`（避免未安装 `maui-android` 工作负载的桌面/Unix 环境构建失败）。
2. **Android Keystore 硬件凭据存储（`IPlatformCredentialStore` + Fail-Closed）**：
   - `WorkshopVault.Core` 新增 `IPlatformCredentialStore` 与线程安全 `CredentialStoreFactory.RegisterPlatformStoreProvider`（未注册或返回 `null` 时一律 Fail-Closed 为 `UnsupportedCredentialStore`）；
   - `AndroidKeystoreCredentialStore` 与 `AndroidKeystoreCipher` 实现硬件 AES-256-GCM（`[0x01 | iv12 | ct+tag16]`）、AAD 绑定、兄弟锁 `.wv-login.lock`、`LoadStrict()`/CAS、目录与重解析点拒绝及内存清零；`AndroidManifest.xml` 强制禁备份与禁明文流量。
3. **Android Bionic `libc` 与沙箱路径加固**：
   - `WorkshopOptions.RegisterAndroidDefaultDataDirectoryProvider` 接入 `Context.FilesDir/WorkshopVault`；
   - `LegacyDownloader.cs` 修复 32 位 x86/ARM `O_LARGEFILE` 差异，为 Linux/Android 中间祖先引入 `O_PATH`（不泄漏至 macOS）、Android SELinux 锚点回退、`/data/data`→`/data/user/0` 与 `/sdcard`→`/storage/emulated/0` 系统符号链接规范化以及 FUSE 安全 `/proc/self/fd` 双端校验（新增 43 项 `AndroidCoreCompatibilityTests`）。
4. **Android 11+ Scoped Storage 与 SAF 流式导出**：
   - 下载先落盘至应用私有目录（`Context.GetExternalFilesDir(DirectoryDownloads)/WorkshopVault`，零外部存储权限），通过 `MainActivity` `ACTION_OPEN_DOCUMENT_TREE` + `AndroidSafDocumentTree` + `SafExportService`（80 KiB 流式复制、逐级拒绝符号链接）导出至共享目录。
5. **下一步验证项**：
   - `build-android`（`ubuntu-latest` + JDK 21 + `maui-android`）Release APK 编译打包与归档结构校验**已于 `v0.2.0` Run `#53316815274` 绿灯通过并上线发布**（`WorkshopVault-android.apk` `38,560,378` B）；
   - 仅余在真实 Android 11+ 设备上安装 APK 完成端到端实机验证（AndroidKeyStore 登录持久化、Bionic 断点续传、私有目录原始修改时间保留、SAF 共享目录导出、深/浅色 M3 渲染）。

### 8.4 下一阶段功能演进路线图（`v0.3.0` 后续计划）

以下 4 项为用户明确的下一阶段演进需求，供后续迭代按优先级推进：

1. **允许清除历史记录**：
   - 在 Windows WPF GUI、Android `.NET 10 MAUI` 移动端及跨平台桌面端/CLI 中提供显式的**清除历史记录**入口：支持清除最近查询/输入历史（`RecentQueries`）以及按单个物品或全量清理本地历史索引缓存（`HistoryCache`），操作前须二次确认并遵守无符号链接路径安全边界。
2. **细分 Android ABI 平台包（`arm64-v8a`、`armeabi-v7a`、`x86_64`）**：
   - 将当前单一多 ABI 胖 APK 拆分为按架构独立构建与发布的精简 APK：`arm64-v8a`（`android-arm64`）、`armeabi-v7a`（`android-arm`）、`x86_64`（`android-x64`），命名清晰（如 `WorkshopVault-android-{arm64-v8a,armeabi-v7a,x86_64}.apk` 并配各自 `.sha256`），接入 `build-android` CI 与自动 Release，核验每个 APK 内仅含目标 `lib/<abi>/` 原生库并控制单包体积。
3. **为 Linux 和 macOS 实现图形化界面**：
   - 保持纯 `net10.0` `WorkshopVault.Core`、`WorkshopVault.Cli` 与 Windows WPF 兼容不变，引入跨平台桌面图形前端（优先评估 **Avalonia UI**，1:1 延续 Deep Cobalt / Ice-Blue Material Design 3 视觉语言与 5 页签/登录/设置体验），复用现有核心服务、设置存储与跨平台密钥环（Linux `secret-tool` / macOS Keychain），并纳入 CI 跨平台构建与发布矩阵。
4. **添加调试日志，方便排错**：
   - 新增可开关的结构化诊断/调试日志系统（CLI 支持 `--debug` / `--log-file`，桌面端与 Android 端提供设置页开关及日志查看/导出入口，支持日志文件大小轮转与目录隔离）；
   - **严格遵守 [`AGENTS.md`](../AGENTS.md) 凭据零暴露红线**：日志管线必须内置强制脱敏，绝不记录密码、Refresh Token、加密密钥、Cookie、带鉴权参数的 URL 或 `secret-tool`/`security` 辅助进程原始输出。
