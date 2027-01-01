# WorkshopVault 工程交接文档（Engineering Handover）

> **最后更新**：2027-01-02 | **仓库**：https://github.com/Zhu555o/WorkshopVault | **目标版本**：`v0.1.1`（`Directory.Build.props` 已升级至 `0.1.1`，自动 Release 同步上传 Windows `win-x64` 单文件 exe 以及 Linux `linux-x64` / macOS `osx-arm64` CLI 压缩包；历史审计台账见 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md)） | **分支**：`main`
>
> **AI 创作说明**：本项目主体代码、Material Design 3 WPF 界面、测试与文档由 **Antigravity（Google DeepMind AI 助手 / Gemini 多智能体 Swarm）** 与 **Codex（OpenAI Codex / GPT-6.3-Astra）** 在 **Zhu555o** 指导下协作完成，并经过多轮独立只读代码审查与视觉渲染核验。交接时请重点关注下文的并发不变量、[`docs/AUDIT_LOG.md`](./AUDIT_LOG.md) 中的 5 项遗留记录与待实网验证清单。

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
├── AGENTS.md                       # Shift Left 工程防错原则与核心工程红线
├── README.md / README.zh-CN.md     # 英文与简体中文说明
├── docs/
│   ├── HANDOVER.md                 # 本交接文档
│   └── AUDIT_LOG.md                # 历次审计已解决问题台账与最终只读审查 5 项遗留记录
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
│   │   ├── UnicodeCaseFolding.cs   # 保留文件名和 macOS 凭据范围共用的完整 Unicode 折叠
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
│   │   ├── Program.cs / ConsoleHost.cs # 无参/--gui 走 WPF，有参走 CLI（按需 AttachConsole，分别保留各流的重定向）
│   │   ├── Settings/AppSettings.cs # 各平台默认数据目录内的 settings.json 原子持久化
│   │   ├── Services/               # WorkshopBackend、Format/OutputPathPlanner、QrAndLicenses
│   │   ├── Cli/                    # CliParser、CliRunner、CliOutput、ConsoleIo、CliHelp（含 GitHub 仓库链接）
│   │   ├── ViewModels/             # Observable、Rows、MainViewModel、LoginAndSettingsViewModels（含关于元数据与 HTTPS 安全打开）
│   │   └── Gui/                    # Icons.xaml、Theme.xaml（含 M3 键盘焦点环与按区域设置的垂直滚动条滑块最小高度）、
│   │                               # WindowChromeHelper.cs、WpfServices.cs、GuiApp.xaml[.cs]、MainWindow.xaml[.cs]、
│   │                               # LoginDialog.xaml[.cs]、SettingsDialog.xaml[.cs]（4 页签：通用设置 / 下载与网络 / 许可证 / 关于）
│   └── WorkshopVault.Cli/          # 跨平台无 WPF CLI 入口 (net10.0, Exe；链接 App 的 Cli/Services/Settings)
│       ├── Program.cs              # 独立 CLI 宿主（拒绝 --gui，嵌入 notices/*）
│       └── WorkshopVault.Cli.csproj
└── tests/
    ├── WorkshopVault.Tests/        # 362 项 Core 单元、环回 HTTP、并发压测与回归测试
    │   ├── CoreRegressionTests.cs  # 旧版 UGC、进度单调性、CM 重试、登录回滚与异步凭据清理回归
    │   └── PlatformCredentialStoreTests.cs # 135 项跨平台凭据后端、进程、锁及路径测试
    ├── WorkshopVault.App.Tests/    # 77 项 CLI、设置、关于元数据/HTTPS 校验、ViewModel 与路由测试
    └── WorkshopVault.Cli.Tests/    # 7 项跨平台 CLI 进程测试（命令、超时清理及终端输入）
        └── CliExecutableSmokeTests.cs
```

---

## 3. 关键架构与并发不变量（切勿回退！）

以下不变量均来自 10 轮独立审查（Core/App 4 轮 Helium XHigh + 2 轮 Neon XHigh；M3 UI 3 轮 Helium XHigh + 1 轮 Neon XHigh）所暴露的真实并发或边界问题，后续修改务必保留：

### Core 引擎不变量
1. **同物品并发下载 `.partial` 独占锁（`Engine/PartialStore.cs`）**：
   - 每个进行中的 `.wv-<id>-<guid>.partial` 目录必须持有兄弟 `.lock`（Windows 上 `FileShare.None` + `DeleteOnClose`），复用或清理旧 `.partial` 时必须跳过带锁目录，防止并发下载同一 Mod 的两个历史版本互相删除在途文件。
2. **会话状态机与防静默降级（`WorkshopVaultClient.cs`）**：
   - 使用显式 `ConnectionPhase`（`Disconnected` → `Connecting` → `ConnectedAwaitingAuth` → `LoggingOn` → `LoggedOn`）、`_sessionGeneration` 与 `LogOnAttempt` 隔离过期回调。每次 CM 建连独占 `SteamClient`、`CallbackManager` 和回调泵，四种会话回调均须在锁内核对订阅时绑定的连接代次。
   - `HandleLoggedOn` 在 `EResult.OK` 时必须先清 `_logOnAttempt = null`，`ConnectAndLoginLockedAsync` 在提交 `_phase = LoggedOn` / `_activeSession` 前后必须核验 `_isConnected && _phase == LoggingOn && _sessionGeneration == expectedGeneration`。
   - `HandleLoggedOn` 与 `HandleLoggedOff` 必须先完成在途登录通知，再把失效凭据的匹配删除交给后台线程，禁止在回调泵上同步等待系统密钥环。准备登录、`LogOn` 或延迟保存失败都要断开并重置状态，收到 OK 后须在锁内保留本代次的登录确认及保存凭据，直至提交或回滚。即使等待已超时，回滚也要对已确认的登录尝试 `LogOff`。`DisposeAsync` 最多等待凭据清理 1.5 秒。
   - 登录态掉线/被踢（`LoggedOffCallback`）后置 `_authenticatedSessionLost`，`EnsureLoggedInAsync` 只允许用匹配的保存凭据重登或抛 `RequiresLogin`，**绝不静默降级为匿名**。
   - 在途请求由 `SessionLease` 引用计数保活。`SessionHandle` 绑定连接代次、SteamClient、Cell ID、Depot 查询缓存、CDN 客户端和匿名缓存。清单请求码、密钥、按需令牌和下载均使用绑定的连接。发起请求前核验会话仍有效，已发出的请求仍归原连接所有。
3. **`PublicCache` 跨下载取消隔离（`Engine/PublicCache.cs`）**：
   - `PublicCache` 仅在匿名模式启用（登录态禁用）。
   - 单飞共享 chunk 时，owner 取消或抛错不得传染搭便车的 waiter：waiter `await flight.Value.WaitAsync(ct)`，捕获异常且 `!ct.IsCancellationRequested` 时，**必须先在 `lock (_pending)` 下用 `ReferenceEquals` 驱逐已死的 `flight` (`RemoveFlight`)** 再回退重试一次（避免与 owner `finally` 竞态重新搭到死 flight）。
   - `WorkshopVaultClient.ExecuteDepotJobsAsync`、`MainViewModel.RunDownloadTaskAsync`、`CliRunner.RunAsync` 在跨下载取消隔离边界将 `OperationCanceledException` 认定为本次取消时必须带 `when (ct.IsCancellationRequested)` 守卫。超时转换与后台故障观测保留各自的处理条件。
4. **缓存与 Token 失败驱逐（`WorkshopVaultClient.cs`、`Engine/CdnPool.cs`）**：
   - `GetOrFetchCachedAsync` 与 `ServerAccess` 必须传递每次请求的 `CancellationToken`（绝不在构造期捕获首个调用方 `ct`），并在同步/异步异常或取消时移除失败 `Lazy`。
5. **批量严格钉死预取（`WorkshopVaultClient.cs`）**：
   - `CreateIndexedLookahead` 必须按任务索引 `pos` 而非 `PublishedFileId` 建键，确保 `[A@m1, B, A@m2]` 不串版本。
6. **非 OK `PublishedFileDetails.ResultCode` 校验**：
   - Steam 对不存在/无权限物品会返回 `result = 9 (FileNotFound)` / `15 (AccessDenied)` 的空白对象。`GetCollectionDetailsAsync` 必须先 `EnsureItemAccessible(details)` 再检查 `!IsCollection`，并过滤非 OK 子项；`CliRunner.RunDetailsAsync` 返回对应退出码 `4`/`3`；`MainViewModel.QueryAsync` 校验 `ResultCode == 1` 后再更新 `CurrentItem`。
7. **`LegacyDownloader` 安全边界与 `IsLegacyUgc` `/ugc/{handle}/` 精确匹配**：
   - `_legacyHttp` 禁用自动重定向，最多手动跟随 5 跳，拒绝 `https → http`。断点记录 v3 保存物品 ID、规范化原始 URL 与最终 URL 各自的 SHA-256（含查询参数、去掉片段）、已知总长、已写长度、部分内容 SHA-256 和单个校验器。缺少有效记录时从头下载。只向匹配的最终 URL 发送 `Range` 与 `If-Range`，新目标只能用 `200 OK` 从零开始。响应和已保存断点共用强 ETag 校验，引号内仅允许 `0x21..0x7E` 且排除双引号。弱、非 ASCII 或无效 ETag 均禁用续传。仅在无 ETag 时按原始 HTTP-date 语法验证两个日期，要求 `Date - Last-Modified >= 1s`。
   - 全量替换先核验大小限制。写入或截断前先删除旧元数据，只有确认不存在才可继续。超限、无可用校验器或侧车写入失败同样须失效，删除失败立即退出。可捕获的中断在已有可信字节时写入断点，重试时重算内容摘要。进程被强制终止可能缺少有效断点，此时安全重下。
   - `206`、`416` 只接受唯一原始 `Content-Range`，单位 `bytes` 按 ASCII 忽略大小写，后跟一个空格，数值仅允许十进制 ASCII 数字。重复、格式错误或溢出立即失败。`206` 须为已请求、校验器一致的 `bytes start-end/total`，起点等于现有长度，终点小于总长，实收字节数等于区间长度。最多请求 128 次，全程核对既定总长和大小上限。`416` 仅接受校验器匹配、长度一致的 `bytes */N`。缺少范围或校验器不匹配时可清空续传状态重试全量。所有成功路径在同一个独占写入句柄上核对最终长度后才发布。
   - `ResolveFileName` 在取建议名或解码 URL 尾段并清理后，仅对比较键执行 NFKD、完整大小写折叠和 NFC，检查 `WorkshopMetadataSidecarStore.FileName` 和 `.wv-` 前缀。命中时改用 `item-{publishedFileId}.bin`，避免替换侧车、活动锁或暂存文件。
   - 非续传独占创建同目录 `.wv-legacy-<id>-<guid>.tmp`，不获取共享锁或更改已有断点。续传使用常驻空文件 `.partial.lock` 串行化，避免解锁时删除锁文件导致不同进程锁住不同文件。共享冲突最多重试 100 次，Windows 拒绝访问最多重试 3 次，间隔 50 ms，支持取消。
   - 目录链和各文件拒绝链接及重解析点。Windows 从卷根到目标目录逐级以 `FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES`（`0x81`）、`FileShare.ReadWrite` 和 `OpenReparsePoint | BackupSemantics` 打开并持有目录句柄，创建锁文件或暂存文件前即阻止改名，发布时按文件句柄重命名。各级目录均需列目录权限。Unix 逐段 `openat` + `O_NOFOLLOW`，在已打开目录下创建、删除和 `renameat`，不解析 libc 的 `struct stat`。macOS 对指向 `/private` 对应目录的 `/var`、`/tmp`、`/etc` 做规范化。Unix 用 `flock` 协作互斥，发布前通过 Linux `/proc/self/fd` 或 macOS `F_GETPATH` 复核源句柄路径，无法验证时失败。要求目录由可信用户控制，路径复核与 `renameat` 有时间间隙，无法隔离忽略锁的本地写入者。
   - 真实旧版 UGC 物品（如 Portal 2 `68459208`、Skyrim `7375`）同时返回非零 `hcontent_file` 与 `file_url`。`WorkshopItemDetails.IsLegacyUgc` 必须校验 `!IsCollection && !string.IsNullOrWhiteSpace(FileUrl) && (!HasDepotManifest || FileUrlMatchesHandle(HContentFile))`（有句柄时仅对 HTTPS URL 按路径段精确匹配 `/ugc/{handle}/`），避免误路由普通 Depot 物品或合集。
   - `TryValidateLegacyDownload` 允许未钉死或匹配 `HContentFile` 的请求走 `LegacyDownloader`，对不匹配的历史 `manifest_id` 仍抛出 `PurgedOrUnavailableManifest`（严格钉死不回退）；GUI 历史单选、多选均保留有效句柄，无句柄的行不得回退到最新版。旧版 UGC 另设“下载最新版”按钮，同批相同句柄去重，启用续传时从检查断点至发布文件均独占对应的 `.partial.lock`。`CompareManifestsAsync` 与 `VerifyRevisionAsync` 同步拒绝 `details.IsLegacyUgc`。
8. **`ChunkProgressTracker` 单调非负进度不变量（`WorkshopVaultClient.cs`）**：
   - 增量 `--basis` 复用时，`onBytesReused` 可能先于 `RandomAccess.WriteAsync` 递增 `bytesWritten`。`ChunkProgressTracker` 必须确保上报的 `BytesDownloaded` 与 `BytesReused` 均非负且单调不减，二者之和等于已落盘 `bytesWritten`，最终收敛至精确总量。
9. **`ConnectCmWithRetryLockedAsync` 有限重试且不静默降级（`WorkshopVaultClient.cs`）**：
   - 仅在初始 CM 建连遇到可重试瞬态断连或超时（`IsRetryableCmDisconnect`）时，通过 `ExecuteWithCmRetryAsync` 与 `ConnectCmWithRetryLockedAsync` 最多尝试 `MaxCmConnectAttempts = 4` 次，切换不同 `(ProtocolTypes, Host, Port)` 候选端点。失效缓存目录最多刷新一次。第 3 次尝试（从零计数的 `attempt == 2`）优先选用与上次不同的可用协议。`HandleDisconnected(false)` 后维持 `_expectingDisconnect = false` 以便快速失败，并在下次连接时推进 `_sessionGeneration`/`_pendingConnectGen`。
   - 先限时等待上一个本地主动断开回调，再以 `_expectingDisconnect = false` 启动每次连接。目录仅在使用旧缓存或重试耗尽时失效。
   - **禁止**重试 `LogOn`、致命鉴权/参数错误或已取消的 `CancellationToken`，且不得改动 `_isAnonymous` / `_authenticatedSessionLost`。
10. **跨平台凭据存储零命令行泄密与 Fail-Closed（`Auth/PlatformCredentialStores.cs`）**：
    - `SecretServiceCredentialStore`（Linux `secret-tool`）与 `MacKeychainCredentialStore`（macOS `/usr/bin/security`）严禁将密码、Refresh Token 或动态账号标识写入进程 `argv`（Linux 仅走 `stdin`；macOS 使用 `security -i` + 十六进制 `-X` 经 `stdin` 传递，并转义引号/反斜杠、拒绝 `\r`/`\n`/`\0`、即使退出码为 `0` 也检查 `stderr`）。
    - `CredentialPayloadCodec` 限制载荷 64 KiB、执行 `CryptographicOperations.ZeroMemory`、将所有辅助程序失败映射到固定诊断类别，禁止转发原始输出或数字续行，并在 Unix 下以 `0600` 创建兄弟锁文件 `.wv-login.lock`。
    - `--remember` 在密码或二维码交互前由实际后端一次性读取并验证凭据快照，保存时在锁内重新读取并比较。只有确认不存在才能使用空快照。DPAPI 遇到路径缺失时向上查找可访问的目录，拒绝普通文件祖先和不可用根目录。最近的现有祖先为重解析点时，用 `CreateFileW` 跟随链接打开目标并按句柄确认目录属性，悬空联接不得视为凭据缺失。显式登出持锁读取文件属性，复用 `IsConfirmedAbsent` 确认缺失。目录占位、凭据文件为重解析点、锁或文件访问失败均报 `IoError`。Unix 辅助工具返回成功但记录为空、损坏或过大时，严格读取报错，普通 `Load()` 返回 `null`，可显式删除损坏条目。
    - Linux 路径键保留原始拼写。`secret-tool store` 的 JSON 输入最多 8191 个 UTF-8 字节。`lookup` 要求完整、严格有效的 UTF-8，原始输出（含尾部空白）最多 65,536 字节。
    - Linux 搜索必须退出码 0，`stderr` 在 132,096 字节内完整且无诊断。[libsecret 0.21.7](https://github.com/GNOME/libsecret/blob/0.21.7/tool/secret-tool.c#L370-L412) 将属性写入 `stderr`，路径头、标签与凭据内容等写入 `stdout`。也接受完整元数据位于 `stderr` 的布局。仅当 `stderr` 为空时从 `stdout` 识别匹配。显式登出允许因凭据过大而截断 `stdout`，仍须确认匹配。清除会影响全部匹配的已解锁条目，`clear` 退出码须为 0 且错误流完整、为空。
    - `ForgetMatching` 在同一锁内按相同属性执行 `lookup`、`search --all` 和 `clear`。仅凭据匹配且搜索完整、可确认唯一时才清除。搜索结果须恰好有一个完整属性块，核对服务属性和 `attribute.account`。单独的路径头或标签、缺失或冲突字段、多个块都不能证明唯一。无法确认时返回受控 `IoError`。锁只能串行化协作进程，外部密钥环操作仍可能在搜索与清除之间改变条目。
    - macOS `security -i` 整行（含转义参数和换行）必须小于 4095 个 UTF-8 字节。查询成功要求错误流至多含空白，删除允许标准输出中的属性及错误流中的 `password has been deleted.`。各平台均拒绝截断的错误流，读取凭据时拒绝截断的内容。
    - macOS 解析目录链接后逐段查询父目录所在卷。区分大小写时仅用 NFC，否则先 NFD，再按 [Unicode 17.0 C+F](https://www.unicode.org/Public/17.0.0/ucd/CaseFolding.txt) 完整折叠并转回 NFC。锁和标记使用同一折叠拼写，哈希输入沿用 v2 大写编码以保留普通路径的键。当前键固定使用 `steam-login-v2-`，原始拼写的迁移键沿用 `49acec8` 的 `steam-login-v1-`。链接悬空、循环、祖先为普通文件或无法确定卷行为时停用该范围。仅在退出码 44 且唯一诊断匹配已知缺失消息、同时没有迁移标记时，才允许回读原始拼写的旧键。
    - 在保存规范化键前，持有兄弟锁并原子写入该范围的私有标记（Unix `0600`）。旧版空文件和新版空集合均禁止回退。标记损坏或不可读时严格操作报错。只有首次写入失败且确认新键不存在，才可撤销本次临时标记。已生效的标记永久保留，仅接受带 16 位小写十六进制后缀的 v1 旧键，拒绝重复、当前键及任何 v2 键。显式 `Forget` 删除规范化键、当前拼写的旧键及全部待清理键，确认删除或不存在后逐项移出集合，部分失败须报错并保留重试信息。`ForgetMatching` 只删除逐项核对后匹配的记录。旧键一旦匹配，必须在删除前登记，失败时保留待清理项。
    - CLI 通过 `IWorkshopBackend.LoginWithPasswordPromptAsync` 延迟密码输入，存储名称来自 `CredentialBackendName`。交互登录仅查询已提交的内存 `SessionStatus`，掉线或匿名状态返回 `NetworkError`（退出码 6）。重连时仍须校验预期账号。
    - 当系统守护进程或工具不可用时必须 **Fail-Closed**：`Load()` 返回 `null`，`Save()` 抛出可操作的 `WorkshopException(PlatformNotSupported)`，**绝不将明文凭据落盘**。

### WPF M3 UI 与 App 不变量
- **控制台句柄**：附加后须先确认重定向句柄恢复成功，再分配控制台替代句柄。初始化失败时 CLI 返回退出码 1，不写诊断、不刷新未确认可用的流。初始化回滚和正常释放共用同一流程。先尝试恢复，再读取 stdin、stdout、stderr 全表，包括未替换的槽。恢复失败或任一槽仍引用的句柄必须保留。读取失败则不关闭任何替代句柄。只有本次附加且全部替代句柄均已确认解绑并关闭时才允许 `FreeConsole()`。
1. **并发连接合并与防降级（`MainViewModel.EnsureConnectedAsync`）**：
   - 使用 `_connectGate` 信号量串行重连并在锁内二次检查 `IsLoggedIn`；非匿名会话掉线不回退匿名；启动自动登录兜底仅捕获 `AuthExpired | AuthFailed | RequiresLogin`。
2. **未捕获异常与退出防死锁（`Observable.cs`、`GuiApp.xaml.cs`）**：
   - 所有 `AsyncRelayCommand` 绑定 `onError`；注册 `DispatcherUnhandledException` 与 `TaskScheduler.UnobservedTaskException`；`OnExit` 在后台线程 `Task.Run(...).Wait(5s)` 释放后端，Core 关闭链路使用 `.ConfigureAwait(false)`。
3. **Material Design 3 WPF 模板细节（`Theme.xaml`、`MainWindow.xaml`、`LoginDialog.xaml.cs`、`SettingsDialog.xaml[.cs]`）**：
   - `M3OutlinedTextBox` / `PasswordBox` / 可编辑 `ComboBox` 的 `PART_ContentHost` 禁止加 `Margin="{TemplateBinding Padding}"`（否则水平内边距翻倍）。
   - 键盘焦点环使用零布局偏移的 `FocusRing` 叠加层（主色描边；`M3FilledButton` 与选中态 `M3SwitchCheckBox` 使用高对比内嵌 `M3OnPrimaryBrush`）。
   - 垂直 `ScrollBar` 仍由 WPF `Track` 原生计算。许可证长文本样式限定 `SystemParameters.VerticalScrollBarButtonHeightKey = 64`（最小滑块 `32px`），短轨道默认值 `32`（最小滑块 `16px`），更新说明行最小高度 `120px`，避免短轨道隐藏滑块，水平滚动条保持不变。
   - `SettingsViewModel.TryOpenExternalHttpsUrl` 仅允许无控制字符的 `https://` URL，捕获启动异常并反馈到状态栏/弹窗。
   - `LoginDialog` 切换扫码/账密页签时必须调用 `_vm.CancelActive()` 释放 `IsBusy`。
   - `AvailableManifestIds.Clear()` 前必须快照并在重填后恢复 `DiffBaseManifest` / `DiffTargetManifest`。
   - 最小窗口 `1024x680`（含 6 条长 URL 最近查询、欢迎态空历史遮罩、合集 8 列、队列长报错换行）已实测 0px 溢出；空历史遮罩需保留 `Margin="0,40,0,0"` 避开 `40px` 表头；队列报错横幅使用 2 列 `Grid`（`Auto` + `*`）保证 `TextWrapping="Wrap"` 生效。
   - 左侧导航栏 4 个同级 `RadioButton` 不设全局 `GroupName`，避免跨窗口互斥污染。

---

## 4. 构建、测试与发布指南

### 环境要求
- **.NET 10 SDK**（当前开发环境为 `10.0.405`）支持 Windows、Linux、macOS 上的 Core 和纯 CLI。完整解决方案、WPF 应用及 App 测试需要 Windows，桌面发布目标为 `win-x64`。
- Windows 默认数据目录为 `%LOCALAPPDATA%\WorkshopVault`，Linux 为 `$XDG_DATA_HOME/WorkshopVault`（未设置或非绝对路径时使用 `~/.local/share/WorkshopVault`），macOS 为 `~/Library/Application Support/WorkshopVault`。`settings.json` 固定存放在默认目录，`--data-dir` 只改变缓存、历史与凭据的作用范围。
- 依赖包：`SteamKit2 3.5.0`、`System.Security.Cryptography.ProtectedData 10.0.0`、`QRCoder 1.9.0`、`xunit`（仅测试项目）。无任何第三方 WPF UI 库依赖。

### 常用命令
```powershell
# 1. 验证两种构建配置
dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false
dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false

# 2. 清除当前进程的代理变量，运行全部 446 项测试（362 Core + 77 App + 7 CLI）
Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release --no-build

# Linux / macOS 直接构建并测试跨平台项目
dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release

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

### 5.2 自动化 CI/CD（已完成）
- 已新增 [`.github/workflows/ci.yml`](../.github/workflows/ci.yml)（提交 `9cfc9e3` + 集成跨平台 CLI 矩阵）：
  - `build-and-test`（`windows-latest`）：`Debug`/`Release` 构建、分别运行三个测试项目、汇总退出码并上传各自的 TRX、发布单文件 `dist/WorkshopVault.exe`、校验无多余 `.pdb`、冒烟测试 `--version`/`--licenses`（含 13 项合规标记）、生成 `WorkshopVault.exe.sha256` 并上传 artifact。
  - `build-and-test-cli`（矩阵 `[ubuntu-latest, macos-latest]`）：仅还原/构建/测试跨平台项目（`WorkshopVault.Cli`、`WorkshopVault.Tests`、`WorkshopVault.Cli.Tests`），汇总两个测试项目的退出码并分别上传 TRX，在双平台冒烟测试 `--version`、`--licenses` 与 `status --json`（校验各自原生 `credentialBackend`）。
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
- [ ] [`notices/sources.txt`](../notices/sources.txt) 保留 Unicode 大小写折叠数据来源与 Unicode License v3。
- [ ] 新打包的 `WorkshopVault.exe --licenses` 与设置页「许可证」标签完整输出上述全部声明。

---

## 7. 2027-01-02 加固里程碑与新一轮交接指南

Round 5 和 Review Rounds 1–4 的全部确认问题均已修复并完成本机门禁复验（Windows Release **446 / 446**，Ubuntu 24.04 WSL Linux `.NET 10.0.16` Core **362 / 362**，Debug/Release 均 0 警告 0 错误）。2027-01-02 追加的最终只读审查（`r5-review-07`）新检出的 5 项边缘边界问题已完整记录于 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md) 第 2 节，按计划留待后续迭代处理。

### 7.1 已完成的审计、修复与架构减法
针对 `origin/main..49acec8`（2026-12-29 的 6 个提交）已完成 1 轮多代理全量审计（4 × Helium XHigh + 1 × Neon XHigh 复核，检出 29 项缺陷）及 5 轮独立只读审查与修复迭代，改动已完整合入主工作区 `<workspace>`（`HEAD` 仍为 `49acec8`，**35 个已修改跟踪文件及新增的 `AGENTS.md`、`src/WorkshopVault.Core/UnicodeCaseFolding.cs`**，均未暂存/未提交/未推送；原隔离 worktree `<isolated-worktree>` 未删除）：

- **项目工程规范沉淀**：新增 [`AGENTS.md`](../AGENTS.md)，写入 **Shift Left 工程防错原则**、4 类核心工程红线与 4 项前置验证门禁。
- **Shift Left 架构减法**：`src/WorkshopVault.Core/Engine/LegacyDownloader.cs` 在 Round 5 时从 `2,043` 行精简至 `725` 行，彻底移除 glibc ≥2.33 直接 `fstat`/`lstat`/`fstatat` 导入与硬编码 `struct stat` 偏移，统一为共享传输/句柄发布、v3 摘要绑定元数据与单一 RFC 9110 校验器策略。
- **回归测试与验证现状**：
  - Debug / Release 构建均为 **0 警告、0 错误**；
  - Windows Release 无代理全套测试 **446/446** 通过（Core 362，其中 `PlatformCredentialStoreTests` 135 项，另有 App 77 和 CLI 7，较 2026-12-29 基线 118 项净增 328 项）。Ubuntu 24.04 WSL 使用 Linux x64 .NET 10.0.16 运行时复测 Release Core 程序集，**362/362** 通过。两端均无失败、无跳过，平台专属用例有条件分支。
  - Round 5 收口前，**Ubuntu 24.04 WSL** 真实 Linux x64 `.NET 10` 运行时 Core 全套通过；`PublicCache` 压测（已根治 `EngineTests.cs:914` 竞态）连跑 `10/10` + `8/8` 零挂起；
  - `WorkshopVault.Cli` `--version` 精确输出 `WorkshopVault 0.1.0`，`--licenses` 13/13 合规标记且 `stderr` 为空、`--gui` 退出码 `2`、`.github/workflows/ci.yml` PyYAML 6.0.5 严格解析（拒绝重复键）与 4 份文档测试计数同步全部通过。

### 7.2 Round 5

第 5 轮独立审查（`GPT-6.3-Astra xhigh`）列出的 **7 项均已修复**。本轮新增 47 项回归用例，Windows Release 全套通过。原生 macOS 卷检测及 Keychain 交互仍需在 macOS 上验证。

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

本次独立审查的 7 项问题已修复，新增 29 项回归用例。Windows 和 WSL 使用替身验证 Keychain 交互与卷大小写组合。WSL 另测真实 Unix 目录链接和标记权限。原生 macOS 及真实密钥环仍待实机验证。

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

6 项确认缺陷已修复，测试总数净增 16 项。Windows 使用真实 NTFS 目录联接。Windows 和 WSL 均使用真实子进程管道，WSL 另测真实目录链接及标记权限。macOS 卷行为和 Keychain 使用注入的探测结果及辅助程序替身验证，原生 macOS 和真实密钥环仍需实机验证。

| ID | 修复与回归验证 |
| --- | --- |
| D01 | `Work` / `work`、两个目录别名和规范化拼写共享永久迁移标记。覆盖拒删、部分清理、确认缺失、损坏标记和重开后的防回退。 |
| D02 | 管道输入含原始 `0xFF` 的 JSON 或 65,536 字节后追加换行时，普通读取返回空，预检和锁内比较保存报 `IoError`，写入次数为零。 |
| D03 | 140,000 字节搜索输出截断后仍可显式清除，错误流异常、搜索或清除失败均报错。比较删除拒绝损坏条目。 |
| D04 | 验证正常目录联接后删除目标。严格 DPAPI 读取和交互预检均报 `IoError`，密码提示和连接次数为零。 |
| D05 | 两种卷大小写模式下，NFC 与 NFD 共用规范化键和锁，保留原始拼写的迁移键。Linux 两种拼写的键仍不同。 |
| D06 | 安装 3 个替代句柄后注入绑定失败。CLI 返回 1，恢复成功时关闭 3 个句柄、解绑一次、零刷新。部分恢复失败时保留仍绑定的句柄和控制台。 |

### 7.5 Review Round 3

7 项确认缺陷均已修复，净增 31 项回归测试。Windows 与 WSL 的测试计数包含平台条件分支。WSL 使用真实 Unix 目录链接和文件锁。Keychain、卷规则及 Secret Service 的测试使用替身，原生 macOS 和真实密钥环交互仍待实机验证。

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

本轮 7 项确认问题均已修复，较上一轮净增 41 项测试。Windows 与 WSL 使用可控替身模拟卷规则和密钥环，SteamKit 出站计数使用离线连接。原生 macOS、真实密钥守护进程和 Steam 登录态实网验证仍待实机执行。第 5.1 节的匿名实网结果来自此前的验证。

| ID | 修复与回归验证 |
| --- | --- |
| R4-H01 | 控制台统一核对替代句柄及标准表的三个槽。覆盖六种跨槽复用、安装或关闭失败、读取失败与未替换槽。绑定失败时退出 1，无流刷新，仍被引用的句柄和控制台保留。 |
| R4-H02 | 建议名和 URL 尾段均在清理后检查 Unicode 等价的保留名。覆盖 K、ſ、全角前缀、截断代理项和正常 Unicode 拼写，验证侧车内容及活动控制文件不变。 |
| R4-H03 | 忽略大小写时，Straße、STRAẞE 和 STRASSE 共用 v2 键、锁和永久迁移标记。旧键拒删后改用另一拼写重开、撤销并重试清理，旧登录不会复活。保留区分大小写卷的 NFC、原拼写 v1 和 Linux 键。 |
| R4-M01 | 条件删除拒绝孤立路径头、孤立标签、仅账号、跨块拼接及冲突属性，报 `IoError` 且不调用 `clear`。显式登出仍能清理过大凭据。 |
| R4-M02 | 同一租约读取两份清单，在两次读取间断线或切换连接。旧清单和 403 令牌请求均在本地失败，两代均无越期发包。正向对照确认监听器可以观测到新连接自己的请求。 |
| R4-M03 | 真实环回 HTTP 返回含 Latin-1 字节的 ETag 并中断响应。新断点不保存该标签，预置旧记录也会从零重下，无 `Range` 或 `If-Range`。 |
| R4-L01 | `git diff --check` 通过。逐字节检查 35 个修改过的跟踪文件、`AGENTS.md` 和新增的 Unicode 源文件，37/37 均为 CRLF，无混合行尾。 |

### 7.7 最终只读审查遗留项与下阶段待办（2027-01-02 新交接）

2027-01-02 最终只读审查（`r5-review-07`，`GPT-6.3-Astra xhigh`）未改代码，仅记录以下 **5 项遗留边界问题**（完整源码位置、离线复现数据与建议 Shift Left 修法均见 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md) 第 2 节）：

| ID | 级别 | 位置 | 摘要（仅记录 / Deferred） |
| --- | --- | --- | --- |
| **R5F-H01** | HIGH | `WorkshopVaultClient.cs:435-454,584-600,...` | 公开操作在获取 `SessionLease` 前先请求 `GetDetails`（且 `ResolveManifestAsync` 读全局客户端），挂起续体后切换新账号代次 B 会让原操作流入代次 B。 |
| **R5F-H02** | HIGH | `LegacyDownloader.cs:399-420`、`OutputNaming.cs:47-88` | 大小写不敏感 **HFS+** 可忽略字符（如 `U+200C`）别名 `.workshopvault-meta.j\u200Cson` / `.w\u200Cv-legacy-42` 可绕过保留文件名检查。 |
| **R5F-H03** | HIGH | `PlatformCredentialStores.cs:1282-1357` | macOS `pathconf(_PC_CASE_SENSITIVE)` 未区分 APFS 与传统 **HFS+**（HFS+ 区分 `Straße`/`STRASSE`、忽略 `U+200C`），可能导致 HFS+ 卷作用域合并不同目录或分裂等价目录。 |
| **R5F-M01** | MEDIUM | `PlatformCredentialStores.cs:587-623` | Linux `ForgetMatching` 在默认服务名与 `application` 属性同名时，将 `attribute.application` 视作缺失 `attribute.service` 的替代而放行 `clear`。 |
| **R5F-M02** | MEDIUM | `LegacyDownloader.cs:63-95,413,479-488` | 多字节 UTF-8（如 76 个中文字符 + `.zip` = 232 B）派生的 `.partial.lock`/`.partial.meta` 达 260 字节，超过 Linux **ext4** 255 字节单段上限。 |

#### 下阶段建议优先顺序
1. **核验 GitHub Actions CI**：推送 `main` 后检查 `build-and-test`（`windows-latest`）与 `build-and-test-cli`（`ubuntu-latest` / `macos-latest`）全量结果，重点观察原生 macOS APFS 卷检测测试与 Ubuntu 真实环境运行表现。
2. **修复 5 项遗留问题（按需迭代）**：优先处理 `R5F-H01`（`SessionLease` 前置至 `GetDetails` 之前）、`R5F-M01`（Linux `ForgetMatching` 要求显式 `attribute.service`）与 `R5F-M02`（控制文件名 UTF-8 字节有界化），再按需补齐 HFS+ 规则（`R5F-H02`、`R5F-H03`）。
3. **实机 / 实网手工验证**：按第 5.1 节清单使用真实 Steam 账号验证登录态（QR / Guard / DPAPI / 私有物品），并在真机验证 macOS Keychain（`security -i`）与 Linux `secret-tool` 守护进程。
4. **跨架构与移动端扩展（ARM64 / macOS / Android）**：详见下方第 8 节路线图（补齐 `osx-arm64`/`osx-x64`/`linux-arm64`/`win-arm64` CI 与发布产物，及后续 Android 适配）。
5. **后续发版**：上述验证完成后再打 `v0.1.1` / `v0.2.0` Tag 触发自动 Release。

#### 新对话快速接续提示（可直接复制使用）
> 请先阅读 `AGENTS.md`、`docs/HANDOVER.md`（第 7 节）与 `docs/AUDIT_LOG.md`（第 2 节）。当前 `main` 已提交并推送至 GitHub（包含 Round 5 与 Review Rounds 1–4 全部加固修复，Windows Release 446/446 + WSL Core 362/362 全绿）。如需继续加固，请优先按 `AGENTS.md` 的 Shift Left 原则处理 `docs/AUDIT_LOG.md` 第 2 节记录的 5 项遗留问题（`R5F-H01`～`R5F-M02`），或先核查最新 GitHub Actions CI 在 Windows / Ubuntu / macOS 矩阵上的运行结果。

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

### 8.1 当前 macOS 编译架构现状
- **托管字节码架构无关**：`WorkshopVault.Core` 与 `WorkshopVault.Cli` 均为纯 `net10.0` 托管 IL，不锁死 CPU 架构。
- **CI 与发布默认偏向 Apple Silicon（`osx-arm64`）**：
  - `.github/workflows/ci.yml` 的 `build-and-test-cli` 跑在 `macos-latest`（GitHub Actions 默认 **Apple Silicon ARM64**），产出框架依赖的 `WorkshopVault.Cli.dll`，在 Intel Mac 与 Apple Silicon Mac 上安装对应架构的 .NET 10 Runtime 均可原生运行；
  - 文档默认发布目标为 `-r osx-arm64`（苹果芯片）；若需为 Intel Mac 打包原生 apphost/自包含产物，改为 `-r osx-x64` 即可，无需改动业务代码；
  - `src/WorkshopVault.Core/Engine/LegacyDownloader.cs` 已同时实现 Darwin ARM64 可变参 ABI（`OpenAtArm64` / `FcntlArm64`）与 Intel x64（`OpenAtNative` / `Fcntl`）两套分派。
- **待补齐项**：自动 Release 现已同步打包并上传 Windows `win-x64`、Linux `linux-x64` 与 macOS `osx-arm64` 产物及 `.sha256`；后续可按需继续补齐 `osx-x64`、`linux-arm64` 与 `win-arm64` 资产。

### 8.2 ARM64 全平台扩展计划
| 目标 RID | 现状与底层前提 | 后续实施步骤 |
| --- | --- | --- |
| **`osx-arm64`** | 已在 `macos-latest` CI 编译、测试与冒烟通过；Darwin ARM64 可变参 P/Invoke 已就绪。 | 补充 Release 自动打包上传与真机 APFS / Keychain 实测。 |
| **`linux-arm64`** | `LegacyDownloader.cs` 已区分 Linux ARM/ARM64 与 x86_64 的 `O_NOFOLLOW`（`0x8000` vs `0x20000`）和 `O_DIRECTORY`（`0x4000` vs `0x10000`）；`ZstdSharp.Port` 为纯 C# 无原生库依赖。 | 在 CI 矩阵增补 `ubuntu-24.04-arm`（或 ARM64 容器），验证 `dotnet publish -r linux-arm64`、全套 Core/CLI 测试与真实 `secret-tool`。 |
| **`win-arm64`** | .NET 10 原生支持 WPF on ARM64；Win32 P/Invoke 均使用标准句柄/结构体，无 x64 偏移假设。 | 增加 `dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-arm64` 产物，并在 Windows ARM64 真机或 `windows-11-arm` runner 核验 WPF 渲染与单文件启动。 |

### 8.3 Android 平台演进计划
核心下载与历史引擎（`WorkshopVault.Core`，纯 `net10.0`）可直接复用，但因桌面 UI 基于 Windows 专属 WPF，完整落地 Android 需完成以下 4 项工作：

1. **新建 Android 前端壳层**：
   - 完整 App 方向：新增 `src/WorkshopVault.Mobile/`（优先 **`.NET MAUI`（`net10.0-android`）** 或 **Avalonia**），复用 `WorkshopVault.Core` 及现有 ViewModel/命令模型；
   - 轻量命令行方向：可在 Termux / ADB 环境探索 `linux-arm64` / `android-arm64` CLI 构建。
2. **新增 Android 凭据存储实现（`ICredentialStore`）**：
   - 当前在 Android 上 `CredentialStoreFactory` 会走 `UnsupportedCredentialStore`（匿名可用、`--remember` Fail-Closed 拒绝明文落盘）；
   - 新增基于 **Android Keystore**（`EncryptedSharedPreferences` 或 MAUI `SecureStorage`）的 `AndroidKeystoreCredentialStore`，保持与现有跨平台存储一致的 Fail-Closed、CAS 与内存清零约束。
3. **验证 Android Bionic `libc` 与沙箱行为**：
   - 核验 `LegacyDownloader.cs` Unix 分支在 Android ARM64 Bionic `libc` 下 `openat`、`flock`、`renameat`、`unlinkat` 及 `/proc/self/fd` 的可用性与权限边界（必要时增加 Android 专属路径与回归测试）。
4. **适配 Android 11+ Scoped Storage**：
   - 应用私有目录（`Context.GetExternalFilesDir`）可直接沿用 POSIX 文件流与断点续传；
   - 导出到公共共享目录（如 `/sdcard/Download`）需通过 SAF（`DocumentFile`）或存储权限做单独适配。
