# WorkshopVault 历次审计与已修复台账（Audit & Resolved Remediation Log）

> **更新日期**：2027-01-03 | **当前版本**：`0.2.0`（已正式发布 Tag `v0.2.0` → `2d51a10`，Run [`#53316815274`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53316815274) 7/7 全绿、14 项资产与双语发布说明 [`docs/releases/v0.2.0.md`](./releases/v0.2.0.md) 全部上线） | **归档范围**：`v0.1.0` 实网 E2E 至 Round 5、Review Rounds 1–4（`beb7cf3`）、`r5-review-07`（`00b4f7f` / `91ad647`）、历史版本原始修改时间保留（`e72cd14`）、Android `.NET 10 MAUI` Material Design 3 客户端与 7 目标 CI 矩阵（`3b57c21`）、`v0.2.0` 正式发版与 CI 全绿根因收口（`ad92a40`、`9302f2a`、`04e3549`、`2d51a10`），以及收尾门禁、历史脱敏与模型溯源治理（`d2acd01`、`4b990f4`、`4a0b162` 及本轮）
>
> **文档分工与 SHA 说明**：本文档**仅归档已解决并配有回归测试的历史审计、CI 根因修复及模型发现/修复溯源记录**。待实机/实网手工验证边界维护于 [`docs/KNOWN_ISSUES.md`](./KNOWN_ISSUES.md)。注：`49acec8` 之后的提交 SHA 已在历史脱敏与 Codex 署名规范化后同步映射至当前 `origin/main` 有效提交 SHA，对应 GitHub Actions Run 链接保持不变。

---

## 1. 审计演进总览

| 阶段 | 时间 / 基线 | 审查 / 测试范围 | 检出与处置 | 发现 / 修复模型 | 测试总数（Windows Release） |
| --- | --- | --- | --- | --- | ---: |
| 实网匿名 E2E | 2026-12-29（提交 `741526f`） | 真实 Steam 创意工坊全链路 E2E | 发现并修复 **3 项**实网缺陷（`E2E-01`–`E2E-03`） | 发现与修复：`Antigravity / Gemini 多智能体 Swarm` | 118 |
| 全量多代理审计 + 前 5 轮审查收口 | 2026-12-29～2026-12-31（`origin/main..49acec8`） | 4 × Helium XHigh + 1 × Neon XHigh 全量审计 + 5 轮独立审查与架构减法 | 检出 **29 项**缺陷并完成主体收口；`LegacyDownloader.cs` 从 `2,043` 行精简至 `725` 行；沉淀 `AGENTS.md` | 发现：`4 × Gemini Helium (XHigh) + 1 × Gemini Neon (XHigh)` 与多轮独立审查（含 `Codex / GPT-6.3-Astra xhigh`）；修复：`Antigravity / Gemini Swarm` 与 `Codex / GPT-6.3-Astra xhigh` 协作 | 282（225 Core + 50 App + 7 CLI） |
| Round 5 收口修复（`r5-fix-01`） | 2026-12-31（汇总于 `beb7cf3`，Co-authored-by `@codex`） | 第 5 轮独立审查剩余 7 项（`R5-H01`～`R5-L03`） | 全部修复（+47 回归用例） | 发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作 | 329（268 Core + 54 App + 7 CLI） |
| Review Round 1 + 修复（`r5-review-01` → `r5-fix-02`） | 2026-12-31（汇总于 `beb7cf3`，Co-authored-by `@codex`） | 独立只读复审 + 7 项确认缺陷（`R1-H01`～`R1-L02`） | 全部修复（+29 回归用例；WSL Core 290/290） | 发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作 | 358（290 Core + 61 App + 7 CLI） |
| Review Round 2 + 修复（`r5-review-03` → `r5-fix-03`） | 2026-12-31（汇总于 `beb7cf3`，Co-authored-by `@codex`） | 独立只读复审 + 6 项确认缺陷（`D01`～`D06`）+ 沙箱符号链接兼容 | 全部修复（+16 回归用例；WSL Core 304/304） | 发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作 | 374（304 Core + 63 App + 7 CLI） |
| Review Round 3 + 修复（`r5-review-05` → `r5-fix-04`） | 2027-01-01（汇总于 `beb7cf3`，Co-authored-by `@codex`） | 独立只读复审 + 7 项确认缺陷（`F01`～`F07`） | 全部修复（+31 回归用例；WSL Core 332/332） | 发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作 | 405（332 Core + 66 App + 7 CLI） |
| Review Round 4 + 修复（`r5-review-06` → `r5-fix-06`） | 2027-01-01～2027-01-02（汇总于 `beb7cf3`，Co-authored-by `@codex`） | 独立只读复审 + 7 项确认缺陷（`R4-H01`～`R4-L01`） | 全部修复（+41 回归用例；WSL Core 362/362；37/37 CRLF） | 发现：`Codex / GPT-6.3-Astra xhigh`；修复：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作 | **446**（362 Core + 77 App + 7 CLI） |
| 最终只读审查（`r5-review-07`） | 2027-01-02（提交 `00b4f7f`，Co-authored-by `@codex`） | 全量工作区独立核验 | 确认此前全部修复通过；新检出 5 项边界问题（`R5F-H01`～`R5F-M02`） | 发现：`Codex / GPT-6.3-Astra xhigh`（只读核验，零修改） | 446（零修改） |
| `r5-review-07` 收口修复 + 跨架构 CI 扩展 | 2027-01-02（提交 `91ad647`） | 5 项遗留问题全量收口 + 6 目标 CI/Release 矩阵 | 全部 5 项修复（+151 回归用例）；扩展 `win-arm64` / `linux-arm64` / `osx-x64` CI 与发版 | 发现：`Codex / GPT-6.3-Astra xhigh`（5 项主缺陷）+ `Antigravity / Gemini Neon (High)`（首轮复审 2 项 LOW）；修复与双轮独立复审：`Antigravity / Gemini Neon (High)` Swarm | 597（513 Core + 77 App + 7 CLI） |
| 历史版本原始修改时间保留（Scheme A，默认开启 + Review Round 1 收口） | 2027-01-02（提交 `e72cd14`） | Core (`FileMaterializer`/`LegacyDownloader`/`WorkshopMetadataSidecarStore`/`WorkshopVaultClient`) + CLI + WPF GUI | 按版本更新时间/HTTP `Last-Modified` 经 Fail-Safe `SafeFileHandle` 与自底向上无符号链接目录遍历保留文件、侧车及目录 mtime；支持 CLI `--preserve-timestamps` / `--no-preserve-timestamps` 与桌面设置开关，完成 Review Round 1 全部 3 项收口（+14 回归用例） | 实现、Review Round 1 发现（3 项）与修复、Final Review 复审：`Antigravity / Gemini Neon (High)` Swarm | 611（525 Core + 79 App + 7 CLI） |
| Section 8.3 Android `.NET 10 MAUI` M3 落地 + Review Round 1 收口 + 7 目标 CI | 2027-01-02（提交 `3b57c21`） | Core Android Bionic/Keystore 钩子 + `Mobile.Core` + `Mobile` MAUI M3（含 `PreserveTimestamps` 开关）+ 7 目标 CI + 独立复审 6 项修复 | 新增 `Mobile.Core` / `Mobile` / `Mobile.Tests` 与 `build-android` APK 流水线（+76 回归用例）；修复集成期 `AndroidPlatformBootstrap` 契约缺陷及 Review Round 1 全部 6 项确认发现 | 架构调研与三路并行实现：`Antigravity / Gemini Neon (High)` Swarm；集成联调及 `AndroidPlatformBootstrap` 契约缺陷发现与修复：`Antigravity / Claude Opus 5.5 (High)`；Review Round 1 发现（6 项）、修复及第 2–3 轮独立复审：`Antigravity / Gemini Neon (High)` Swarm | 687（568 Core + 79 App + 7 CLI + 33 Mobile） |
| **`v0.2.0` 正式发版 + 7 目标 CI 根因修复闭环** | **2027-01-02（`ad92a40` → `9302f2a` → `04e3549` → `2d51a10`）** | **双语发布说明、全量文档清洗、Unix `flock` / macOS `/private/var` / Android `NU1608` / `osx-x64` 交叉校验 / `CdnTiming` CI 超时** | **彻底根治历史 Linux/macOS/Android CI 失败；Run `#53316815274` 7/7 全绿，正式上线 `v0.2.0` 全部 14 项资产；沉淀收尾门禁与 `verify.ps1` 第 7 步文档卫生门禁** | **CI 根因定位、修复、双语发布说明/文档清洗与独立复审：`Antigravity / Gemini Neon (High)`（Swarm 停滞监控：`Gemini Helium (Low)`）** | **687**（568 Core + 79 App + 7 CLI + 33 Mobile） |
| 收尾门禁 / 经验固化 / 历史脱敏 / Codex 署名与模型溯源治理 | 2027-01-02～2027-01-03（`d2acd01`、`4b990f4`、`4a0b162` 及本轮） | 收尾门禁与模型溯源规则、`verify.ps1` 路径脱敏拦截、全历史脱敏重写、Codex 协作署名及全量 SHA/模型溯源同步 | 历史敏感路径复扫归零；`AGENTS.md` 补齐 6 项收尾门禁；全仓文档同步有效提交 SHA 与模型发现/修复溯源 | 实现与独立复审：`Antigravity / Gemini Neon (High)` | 687（文档与门禁治理） |

---

## 2. 历次已解决问题完整台账（全部已修复并配回归测试）

### 2.1 2026-12-29 实网 E2E 发现并修复的 3 项缺陷（提交 `741526f`）

> **溯源**：发现模型：`Antigravity / Gemini 多智能体 Swarm` ｜ 修复/实现模型：`Antigravity / Gemini 多智能体 Swarm`

| 编号 | 级别 | 问题描述与根因 | 修复方案与验证 |
| --- | --- | --- | --- |
| **E2E-01** | HIGH | 真实旧版 `file_url` UGC 物品（如 Portal 2 `68459208`、Skyrim `7375`）同时带非零 `hcontent_file` 与 `file_url`，导致绕过 `LegacyDownloader`。 | `IsLegacyUgc` 改为校验 `!IsCollection && !string.IsNullOrWhiteSpace(FileUrl) && (!HasDepotManifest || FileUrlMatchesHandle(HContentFile))`（精确匹配 HTTPS `/ugc/{handle}/` 路径段），并增加 `TryValidateLegacyDownload` 严格钉死；实网复测 `68459208`/`7375` 成功，不匹配旧 handle 返回退出码 `4`。 |
| **E2E-02** | MEDIUM | `--basis` 增量复用期间 `onBytesReused` 先于写入递增，导致进度事件出现负 `bytesDownloaded` 与负速率。 | 新增 `ChunkProgressTracker` 保证 `BytesDownloaded` 与 `BytesReused` 均非负且单调不减，二者之和等于已落盘字节数；实网复测 `negCount=0`、`nonMonoCount=0`。 |
| **E2E-03** | MEDIUM | 初始 CM 建连遇瞬态 `Disconnected from Steam.` 未重试。 | 新增 `ConnectCmWithRetryLockedAsync` / `ExecuteWithCmRetryAsync` 跨最多 4 个不同 `(ProtocolTypes, Host, Port)` 候选重试，严禁重试 `LogOn`/鉴权/已取消操作且不静默降级匿名。 |

### 2.2 `origin/main..49acec8` 多代理全量审计与前 5 轮审查收口（29 项缺陷 + 架构减法，2026-12-29～2026-12-31）

> **溯源**：发现模型：`4 × Gemini Helium (XHigh) + 1 × Gemini Neon (XHigh)` 与多轮独立审查（含 `Codex / GPT-6.3-Astra xhigh`） ｜ 修复/实现模型：`Antigravity / Gemini Swarm` 与 `Codex / GPT-6.3-Astra xhigh` 协作

本阶段涵盖 4 × Helium XHigh + 1 × Neon XHigh 全量审计与 5 轮独立审查修复（测试从 118 增至 282），核心收口项均已固化到 [`docs/INVARIANTS.md`](./INVARIANTS.md) 中，主要包括：

- **会话与并发生命周期**：引入 `ConnectionPhase`、单向不可变 `_sessionGeneration`、独占 `SteamClient`/`CallbackManager`/回调泵、延迟凭据保存与同代次撤销（`Revoked`）隔离、`HandleLoggedOn`/`HandleLoggedOff` 异步密钥环清理（严禁阻塞 SteamKit2 回调泵）、严禁持锁调用 `CancellationTokenSource.Cancel()`、幂等串行 `DisposeAsync`、登录态掉线置 `_authenticatedSessionLost` 绝不静默降级匿名、`SessionHandle`/`SessionLease` 引用计数保活 `CdnClient`。
- **缓存与取消隔离**：`PublicCache` 登录态禁用、单飞 waiter 异常时锁内 `ReferenceEquals` 驱逐死 flight 再重试；跨下载取消边界统一要求 `when (ct.IsCancellationRequested)`；`GetOrFetchCachedAsync` / `ServerAccess` 透传单次 `ct` 并驱逐失败 `Lazy`；`CreateIndexedLookahead` 按任务索引建键防止同物品多版本串版。
- **非 OK 详情与旧版 UGC 边界**：`GetCollectionDetailsAsync`、`CliRunner.RunDetailsAsync`、`MainViewModel.QueryAsync` 严格校核 `PublishedFileDetails.ResultCode == OK`；`CompareManifestsAsync` 与 `VerifyRevisionAsync` 明确拒绝旧版 UGC；GUI 历史选行严禁无句柄回退最新版。
- **`LegacyDownloader` 架构减法（`2,043 → 725` 行）与安全边界**：彻底移除 glibc ≥2.33 直接 `fstat`/`lstat`/`fstatat` 导入与硬编码 `struct stat` 偏移；启用 v3 摘要绑定断点元数据（禁存明文 URL/签名参数）；先失效再写入；强 ETag 优先、无 ETag 才允许严格 HTTP-date 且 `Date - Last-Modified >= 1s`；有界 `206` 分段与 `416 bytes */N`；同句柄复核最终长度后发布；非续传独占随机 `.tmp`、续传常驻 `.partial.lock`；逐级拒绝符号链接与重解析点（macOS 仅规范化 `/var`/`/tmp`/`/etc` 系统别名；Unix 逐段 `openat` + `O_NOFOLLOW` + `flock` + Linux `/proc/self/fd` / macOS `F_GETPATH` 复核）。
- **跨平台凭据隐私与 Fail-Closed**：Linux `secret-tool` 与 macOS `security -i` 严禁将密文或动态账号写入 `argv`（仅走 `stdin` 并清零缓冲区）；`CredentialPayloadCodec` 64 KiB 限制、受控诊断类别（禁透传原始 stderr/stdout）、Unix `0600` 兄弟锁；严格限制 `secret-tool store` `<= 8191` B 与 `security -i` 单行 `< 4095` B；macOS 退出码 44 仅精确匹配已知本地化“未找到”文本才判缺失；守护进程不可用时 Fail-Closed 绝不明文落盘。
- **WPF M3 UI / App / CI 合规**：`_connectGate` 并发连接合并；`AsyncRelayCommand` 与全局未捕获异常兜底；`OnExit` 后台释放防死锁；M3 焦点环、滚动条最小滑块高度、外部 HTTPS URL 安全打开校验、`SettingsDialog` 4 页签与 `1024×680` 0px 溢出；`WorkshopVault.Cli` 独立无 WPF 项目与 `.github/workflows/ci.yml` 多平台 CI/Release 流水线及 13 项许可证合规标记校验。

### 2.3 Round 5 收口 7 项（`r5-fix-01`，汇总于 `beb7cf3`，测试 `282 → 329`）

> **溯源**：发现模型：`Codex / GPT-6.3-Astra xhigh` ｜ 修复/实现模型：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作（Co-authored-by `@codex`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **R5-H01** | HIGH | `headers.ContentRange` 合并重复头并放行非法内部空白（如 `bytes */3` + `bytes */9` 或 `bytes * / 3`）。 | 改用 `Content.Headers.NonValidated` 强制要求恰好 1 条原始值并按 RFC 9110 §14.4 严格解析字节范围与总长；补环回 HTTP 重复头、内部空白、符号、溢出、缺头重试回归。 |
| **R5-H02** | HIGH | Windows `OpenDirectory` 仅用 `0x80`（`FILE_READ_ATTRIBUTES`），未阻断打开目录后、建暂存文件前的目录改名。 | 升级为 `0x81`（`FILE_LIST_DIRECTORY \| FILE_READ_ATTRIBUTES`）并保持 `FileShare.ReadWrite`；C:/D: NTFS 实测目标与父目录改名均报 `0x80070020`，释放后可改名。 |
| **R5-H03** | HIGH | Windows DPAPI `LoadWindows()` 将权限/IO/解密/JSON 故障折叠为 `null`，导致 `--remember` 预检和锁内 CAS 误判不存在并覆盖已有凭据。 | 引入严格读取路径 `LoadStrict()`（仅确认不存在返回 `null`，其余故障抛 `WorkshopException`）供预检与锁内 CAS 使用，保留普通 `Load()` 容错语义；补空/超限/损坏/锁占用/目录占位回归。 |
| **R5-M01** | MEDIUM | macOS 无条件大写归一化在大小写敏感 APFS 卷上令 `Profiles/Work` 与 `Profiles/work` 共享同一键却用不同锁文件。 | 通过 Darwin `pathconf(_PC_CASE_SENSITIVE = 11)` 查询最近存在祖先目录，无法确定时 Fail-Closed；提供可注入测试缝覆盖敏感/不敏感双路径与原生 macOS 集成测试。 |
| **R5-L01** | LOW | `ReadBoundedAsync` 超过 132,096 B 截断时无溢出标记，前导空格可冲掉 `stderr` 错误诊断。 | 在 `ProcessCommandResult` 新增 `StandardOutputTruncated` / `StandardErrorTruncated` 标志，凡需完整诊断或解析输出的 exit-0 / exit-44 路径遇截断即 Fail-Closed；补真实管道 132,096 空格前缀回归。 |
| **R5-L02** | LOW | 原生 NTFS ACL `AccessDenied` 测试依赖 `WRITE_DAC` 且在受限 AppContainer 沙箱下可能不生效。 | 增加内部锁打开注入缝确定性验证连续 3 次拒绝成功、4 次失败报 `IoError` 且零网络请求；保留原生 NTFS ACL 集成测试并探测环境拒绝能力。 |
| **R5-L03** | LOW | CLI 交互登录后再次读取 `backend.AuthStatus` 触发冗余 `CredentialStore.Load()`（未传 `--remember` 也可能唤起 macOS Keychain）。 | 新增内存态 `SessionStatus` 快照供 `CliRunner.RunLoginAsync` 直接读取已提交会话与持久化结果；补 QR/账密有无 `--remember` 下的存储读取次数回归。 |

### 2.4 Review Round 1 检出并修复 7 项（`r5-review-01` → `r5-fix-02`，汇总于 `beb7cf3`，测试 `329 → 358`）

> **溯源**：发现模型：`Codex / GPT-6.3-Astra xhigh` ｜ 修复/实现模型：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作（Co-authored-by `@codex`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **R1-H01** | HIGH | Linux/macOS 严格查询在解码损坏记录（空输出、`{bad`、`{}`、70,000 B）失败时返回 `null`，导致锁内 CAS 误覆盖已有凭据。 | 在查询/解码边界区分确认缺失、有效凭据与损坏记录；严格路径对损坏记录抛受控异常（写入调用为 0），保留公开 `Load()` 容错与显式删除。 |
| **R1-H02** | HIGH | macOS 规范化保存后若旧键删除失败，后续 `ForgetMatching` 删除新凭据会让旧版 `prior` 凭据复活。 | 在兄弟锁内持久化私有（Unix `0600`）迁移标记，阻止撤销后回退旧键，同时 `ForgetMatching` 保留不相关旧凭据；补清理失败后撤销再读取的完整序列回归。 |
| **R1-M01** | MEDIUM | DPAPI `LoadStrict()` 对所有 `DirectoryNotFoundException` 返回 `null`，常规文件（如 `README.md`）或不存在盘符（如 `Z:`）仍放行至密码提示。 | 缩小不存在判定范围并向上核验最近存在祖先，拒绝非目录祖先和不可用盘符，普通缺失子目录仍视为首次使用；补双场景回归。 |
| **R1-M02** | MEDIUM | macOS 仅对最近目录调用 `pathconf`（跟随符号链接）却对整条词法路径大写，跨卷符号链接或混合大小写敏感父子目录会导致键冲突与锁错位。 | 由同一已解析物理目录推导键与锁，逐段按各自父目录卷大小写敏感性折叠，拒绝悬空链接与无效祖先；补跨卷链接、悬空链接与混合敏感度回归。 |
| **R1-M03** | MEDIUM | 非 `WorkshopClientBackend` 的自定义 `IWorkshopBackend` 在 `CliRunner` 中误预检默认存储并硬编码默认后端名称。 | 将延迟密码回调登录（`LoginWithPasswordPromptAsync`）与 `CredentialBackendName` 上移至 `IWorkshopBackend` 接口，移除类型特判分支；名称缺失时省略保存提示并补回归。 |
| **R1-L01** | LOW | 登录完成后若会话已断线或退回匿名，CLI 仍输出 `ok: true` 并返回退出码 `0`。 | `CliRunner.RunLoginAsync` 校验已提交 `SessionStatus`，掉线或匿名时抛受控 `NetworkError`（失败信封 + 退出码 `6`）；补断线快照回归。 |
| **R1-L02** | LOW | `ConsoleHost.Acquire()` 位于 `RunCli` 异常边界之外，重定向恢复失败的 `IOException` 逸出退出码约定。 | 将控制台获取纳入 CLI 顶层异常边界，失败时返回退出码 `1` 且不向不可信流写入；补入口点回归。 |

### 2.5 Review Round 2 检出并修复 6 项（`r5-review-03` → `r5-fix-03` + 沙箱兼容，汇总于 `beb7cf3`，测试 `358 → 374`）

> **溯源**：发现模型：`Codex / GPT-6.3-Astra xhigh` ｜ 修复/实现模型：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作（Co-authored-by `@codex`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **D01** | HIGH | macOS 迁移标记按规范化键共享，而 `Forget()` 仅处理当前词法拼写的旧键便删除共享标记，导致 `Work`/`work` 异拼写重开后复活旧登录。 | 将迁移标记升级为不可逆单向闩锁 + 逐键待清理集合；`Forget()` 重试全部待清理键并仅在确认删除/缺失后移出集合，但永久保留已退休状态；补异拼写与符号链接别名回归。 |
| **D02** | HIGH | Linux `ReadBoundedAsync` 默认替换解码非法 UTF-8 字节 `0xFF`，且裁剪尾 `\n` 后才检验 `65,536` 字节上限，放行含非法字节及 `65,536 + \n` 载荷。 | 在管道层使用 `UTF8Encoding(..., throwOnInvalidBytes: true)` 校验原始字节有效性，并在裁剪前强制检查 `<= 65,536` 字节上限；补两种畸形输入回归（公开读返回 `null`，严格路径抛 `IoError` 且 0 写入）。 |
| **D03** | MEDIUM | `libsecret` `secret-tool search` 输出密文本身，导致超过 132 KiB 截断上限的损坏条目卡死 `Forget()`。 | 将显式 `Forget()` 与完整密文捕获解耦：退出码 `0`、错误流完整无误且搜索确认命中时允许调用 `secret-tool clear`；补 140,000 B 截断搜索回归。 |
| **D04** | MEDIUM | Windows DPAPI `IsConfirmedAbsent()` 仅用 `Directory.Exists()` / `Directory` 属性，对悬空目录联接点/符号链接误判祖先可达。 | 遇到重解析点祖先时改用不带 `FILE_FLAG_OPEN_REPARSE_POINT` 的 `CreateFileW`（带 `FILE_FLAG_BACKUP_SEMANTICS`）打开目标并校验目录属性；补真实 Windows 悬空目录链接回归（并兼容 `Directory.CreateSymbolicLink` 与 `mklink /J` 回退）。 |
| **D05** | MEDIUM | macOS APFS 为 Unicode 规范化不敏感，仅做大小写折叠导致 NFC `café` 与 NFD `café` 生成不同 Keychain 键。 | macOS 作用域增加 NFC 规范化（覆盖大小写敏感与不敏感双模式），保留旧版精确词法迁移键及 Linux 字节精确键；补双模式 NFC/NFD 回归。 |
| **D06** | LOW | `ConsoleHost.Acquire()` 在安装 3 个替代句柄后若 `RedirectStdStreams()` 抛异常，调用方 `using` 未取得所有权导致句柄与控制台泄漏。 | 在 `Acquire()` 内增加异常安全回滚，复用恢复核验逻辑关闭安全解绑的句柄且零流刷新；补注入失败回归。 |

### 2.6 Review Round 3 检出并修复 7 项（`r5-review-05` → `r5-fix-04`，汇总于 `beb7cf3`，测试 `374 → 405`）

> **溯源**：发现模型：`Codex / GPT-6.3-Astra xhigh` ｜ 修复/实现模型：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作（Co-authored-by `@codex`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **F01** | HIGH | macOS 规范化键与旧版词法键共用 `steam-login-v1-` 命名空间，符号链接 `L → T` 改为独立实目录 `L` 后，`T.Forget()` 重试待清理旧键可能误删 `L` 的新登录。 | 将 macOS 规范化键独立至 `steam-login-v2-` 命名空间，旧版迁移键限定 `steam-login-v1-`，标记仅接受合法 `v1` 待清理键；补符号链接改为独立实目录的跨作用域回归。 |
| **F02** | MEDIUM | `MacKeychainCredentialStore.ForgetMatching` 确认旧键匹配后未先写入标记便尝试删除，删除失败后换拼写 `Forget()` 无法发现。 | 确认旧键匹配后先将待清理键原子写入迁移标记再尝试 `DeleteLocked`，仅在确认删除/缺失后移出；补 4 步失败后重试清理回归。 |
| **F03** | HIGH | Linux `ForgetMatching` 凭 `lookup` 单条比对后执行作用于全部已解锁集合的 `secret-tool clear`，多集合同属性时会误删无关/损坏条目。 | `ForgetMatching` 在 `clear` 前改用 `secret-tool search --all` 校验严格唯一匹配，多条目或无法确认时抛 `IoError` 且零 `clear` 调用；确认后台清理异常被 `WorkshopVaultClient` 安全隔离。 |
| **F04** | MEDIUM | 上游 `libsecret 0.21.7` 将 `secret = ...` 写 `stdout`、将 `[path]`/`attribute.*` 元数据写 `stderr`，要求 `stderr` 空白会阻断真实超限清理。 | 实现共享的严格 `libsecret` 元数据解析器，允许 `stdout` 截断而 `stderr` 完整且仅含合法元数据时执行 `Forget()`，遇运维错误或 `stderr` 截断仍 Fail-Closed；补真实 140 KiB 布局回归。 |
| **F05** | HIGH | `ConsoleHost` 回滚时将 `GetStdHandle` 返回 `INVALID_HANDLE_VALUE` 误判为已解绑并继续关闭句柄及调用 `FreeConsole()`。 | 将 `INVALID_HANDLE_VALUE` 与未证实的恢复一律视为未解绑，保留替代句柄并禁止 `FreeConsole()`；覆盖数值句柄复用与回滚读取失败回归。 |
| **F06** | MEDIUM | `DpapiCredentialStore.Forget()` 依赖 `File.Exists()` 返回 `false`，静默吞掉目录占位、常规文件祖先和权限失败。 | 锁内复用确认不存在分类逻辑，目录占位、重解析点、不可访问祖先或删除失败一律抛受控 `IoError`；补全场景登出回归。 |
| **F07** | HIGH | `LegacyDownloader.ResolveFileName` 允许远程文件名落成 `.workshopvault-meta.json` 或 `.wv-*`（含 `.partial.lock`），可覆盖侧车或替换并发锁。 | 清理后集中不区分大小写拦截 `.workshopvault-meta.json` 与 `.wv-*` 前缀并统一重映射为 `item-{publishedFileId}.bin`；补侧车与活动锁保护回归。 |

### 2.7 Review Round 4 检出并修复 7 项（`r5-review-06` → `r5-fix-06`，汇总于 `beb7cf3`，测试 `405 → 446`）

> **溯源**：发现模型：`Codex / GPT-6.3-Astra xhigh` ｜ 修复/实现模型：`Codex / GPT-6.3-Astra xhigh` 与 `Antigravity` 协作（Co-authored-by `@codex`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **R4-H01** | HIGH | `ConsoleHost.TryDetachReplacement` 仅比对当前槽位，未校验待恢复原句柄是否等于其他槽位的自建替代句柄（跨槽复用导致关闭已恢复句柄）。 | 将 3 个替代句柄作为单一归属集合，先恢复再复核全部 3 个标准句柄槽，任何槽仍引用或读取返回 `INVALID_HANDLE_VALUE` 或恢复失败均保留并禁止 `FreeConsole()`；覆盖全部 6 种跨槽排列回归。 |
| **R4-H02** | HIGH | 保留文件名仅用 `OrdinalIgnoreCase`，大小写不敏感 APFS 上 `U+212A`（`K`）与 `U+017F`（`ſ`）等 Unicode 等价名可绕过检查。 | 引入共享 [`UnicodeCaseFolding.cs`](../src/WorkshopVault.Core/UnicodeCaseFolding.cs)（Unicode 17.0 完整 C+F 折叠）+ NFKD + NFC 比较键校验 `.workshopvault-meta.json` 与 `.wv-*`，普通文件名原样保留；补 `K`/`ſ`/全角/代理项回归。 |
| **R4-H03** | HIGH | macOS 大小写不敏感卷使用 `ToUpperInvariant()`，使 `Straße`、`STRAẞE`、`STRASSE` 生成 3 个不同 `v2` 键与迁移标记。 | 改用完整 Unicode 17.0 C+F 折叠 + NFC（1,585 条上游映射在 Windows 与 WSL 均验证 0 差异），统一三者 `v2` 键、锁与永久标记；保留大小写敏感卷 NFC、旧版 `v1` 及 Linux 键，并在 [`notices/sources.txt`](../notices/sources.txt) 登记 Unicode 17.0 数据源与许可。 |
| **R4-M01** | MEDIUM | Linux `ForgetMatching` 放行裸路径头 `[/42]`、裸标签 `label = only` 及残缺属性块授权 `clear`。 | 要求 `search --all` 返回恰好 1 个完整且一致的匹配属性块，拒绝孤立路径头、孤立标签、仅账号、跨块拼接与冲突属性（抛 `IoError`、0 次 `clear`）；保留显式 `Forget()` 超限恢复。 |
| **R4-M02** | MEDIUM | `SessionLease` 仅绑定旧 `CdnClient`/缓存，而 `LoadManifestAsync` 直接读取可变全局 `_steamClient`，重连后可混用新旧连接代次。 | 将 `SteamClient`、Depot 缓存、Manifest 请求与 CDN 认证统一绑定到所属代次租约，发起请求前校验当前代次；补双清单加载间断线/切换代次回归，断言零越期发包。 |
| **R4-M03** | MEDIUM | `StrongTag` 放行 Latin-1（`0x80..0xFF`，如 `"é"`），.NET `SocketsHttpHandler` 在后续 `If-Range` 序列化时抛 `HttpRequestException` 永久卡死续传。 | 在共享 `StrongTag` 校验中将强标签限制为可序列化 ASCII（`0x21..0x7E` 且排除 `"`）；补真实环回 HTTP 中断与预置旧断点干净重启回归。 |
| **R4-L01** | LOW | 新增 `AGENTS.md` 为 LF，与其余 35 个跟踪文件的 CRLF 行尾不一致。 | 统一转为 CRLF，逐字节复核全部 37 个修改/新增文件均为纯 CRLF 且 `git diff --check` 为空。 |

### 2.8 `r5-review-07` 全部 5 项修复与跨架构 CI 扩展（审查记录 `00b4f7f` → 修复提交 `91ad647`，测试 `446 → 597`，2027-01-02）

> **溯源**：发现模型：`Codex / GPT-6.3-Astra xhigh`（`r5-review-07` 只读审查检出 `R5F-H01`～`R5F-M02` 5 项主缺陷，记录于 `00b4f7f`，Co-authored-by `@codex`）+ `Antigravity / Gemini Neon (High)`（首轮独立复审检出 2 项 LOW 边界） ｜ 修复/实现与复审模型：`Antigravity / Gemini Neon (High)` Swarm（完成 5 项主缺陷修复、6 目标 CI 扩展、首轮 2 项 LOW 修复及双轮独立复审）

| ID | 级别 | 发现 / 修复与复审模型 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- | --- |
| **R5F-H01** | HIGH | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与复审：`Antigravity / Gemini Neon (High)` Swarm | 多个公开操作在获取 `SessionLease` 前先发 `GetDetails`，且 `ResolveManifestAsync`/历史调用读可变全局 `_steamClient` / `_isAnonymous`，挂起续体并切换代次 B 后原操作会向代次 B 发出请求。 | 新增 `EnsureLoggedInAndAcquireSessionAsync` 将操作级 `SessionLease` 前置至 `GetDetails` 之前并贯穿全部公开操作；移除全局 `CreatePublishedFileService()` 改挂 `SessionHandle`（每次调用经 `GetHandler` 核验 `EnsureCurrent()`）；`EnsureItemAccessible` 静态化绑定 `session.IsAnonymous`；`VersionResolver.ReadPageAsync(Func<PublishedFile>, ...)` 分页前检取消并解析租约绑定服务；`GetDepotContextAsync`、`ExecuteDepotJobsAsync` 与 `DownloadLegacyItemAsync` 前均核验 `EnsureCurrent()`。新增 [`SessionLeaseRegressionTests.cs`](../tests/WorkshopVault.Tests/SessionLeaseRegressionTests.cs) **20 项**离线确定性回归覆盖全部 12 条 `GetDetails` 后切代路径、>100 项批处理分块边界、多页历史第 2 页边界、匿名切登录防提权（`RequiresLogin`）、热缓存 Fail-Closed、断连无重连与同代正向对照，断言代次 B 出站发包数为 0。 |
| **R5F-H02** | HIGH | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与复审：`Antigravity / Gemini Neon (High)` Swarm | 保留文件名检查仅做 NFKD + Unicode 17.0 C+F 折叠，未剔除大小写不敏感 HFS+ `UCStringCompareData.h` / `FastUnicodeCompare` 可忽略码位（如 `U+200C`），导致 `.workshopvault-meta.j\u200Cson`、`.w\u200Cv-legacy-42` 可绕过检查。 | 在 [`UnicodeCaseFolding.cs`](../src/WorkshopVault.Core/UnicodeCaseFolding.cs) 新增 `IsIgnorable(Rune)` 与 `FoldForReservedNameComparison(string)`（NFKD + 剔除 HFS+/C0/C1/Unicode 17.0 `Default_Ignorable_Code_Point`/`Format`/`Control` + C+F 折叠 + NFC），在 [`OutputNaming.cs`](../src/WorkshopVault.Core/OutputNaming.cs) 新增 `IsReservedInternalFileName` 拦截 `.workshopvault-meta.json`、`.wv-` 前缀及剔除后为空/`.`/`..` 的名称并接入 `LegacyDownloader.ResolveFileName`，保持普通文件名原拼写不变。 |
| **R5F-H03** | HIGH | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与复审：`Antigravity / Gemini Neon (High)` Swarm | macOS `pathconf(_PC_CASE_SENSITIVE)` 无法区分 APFS 与传统 HFS+，在大小写不敏感 HFS+ 卷上将按 APFS 折叠规则处理，可能误合并 `Straße`/`STRASSE` 或分裂 `U+200C` 别名。 | 在 [`PlatformCredentialStores.cs`](../src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs) 新增 Darwin 64 位 `statfs` 探测（`osx-arm64` `statfs`、`osx-x64` `statfs$INODE64`；2,168 B `__DARWIN_STRUCT_STATFS64`，偏移 72 读取 `f_fstypename`，有限 `EINTR` 重试与严格 ASCII 校验）及可注入 `macFileSystemType` 测试缝：区分大小写 APFS/HFS+ 仅 NFC、不区分大小写 APFS 维持 NFD+C+F+NFC、不区分大小写 HFS+ 及任何未知/探测失败文件系统一律 Fail-Closed（`UnsupportedCredentialStore { ScopeUnavailable = true }`，零 Keychain 调用）。补全双敏感度、跨卷符号链接 4 方向、缓冲区校验及原生 macOS APFS 探测回归（`PlatformCredentialStoreTests.cs` 净增 **+19** 项，达 **154** 项）。 |
| **R5F-M01** | MEDIUM | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与复审：`Antigravity / Gemini Neon (High)` Swarm | Linux `ForgetMatching` 在默认服务名与 `ApplicationAttribute` 同为 `WorkshopVault` 时，将 `attribute.application` 视作缺失 `attribute.service` 的替代而放行 `clear`。 | `SecretServiceCredentialStore.CountSearchItems` 在 `requireUnique` 模式下强制要求显式同时存在匹配的 `attribute.service` 与 `attribute.account`（禁止 `attribute.application` 替代），保留显式 `Forget()` 超大密文/损坏清理路径；补全 `stderr`/`stdout`（含/不含路径头）拒绝回归，断言 `IoError` 且零 `clear` 调用。 |
| **R5F-M02** | MEDIUM | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与复审：`Antigravity / Gemini Neon (High)` Swarm | `OutputNaming.SanitizeSegment` 仅按字符数截断，多字节 UTF-8（如 76 个中文字符 + `.zip` = 232 B）派生的 `.partial.lock`/`.partial.meta` 达 260 B，超出 Linux ext4 255 字节单段上限。 | `OutputNaming.SanitizeSegment` 新增按 `Rune` 边界的 255 UTF-8 字节硬上限并在 `maxLength` 切片前避免切裂 UTF-16 代理对；`LegacyDownloader.BuildPartialFileName` 在自然控制名将超过 255 UTF-8 字节时确定性切换至 `.wv-legacy-h-{publishedFileId}-{sha256lower}.partial`（`<= 111` ASCII 字节），保持合法 `<= 255` B 最终文件名不变。[`LegacyHardeningRegressionTests.cs`](../tests/WorkshopVault.Tests/LegacyHardeningRegressionTests.cs) 新增 **112 项**回归覆盖 R5F-H02 与 R5F-M02（含 232/253/255 B 续传/非续传环回下载、中断续传确定性、前缀防碰撞与 UTF-16/UTF-8 代理对边界）。 |
| **CI-XARCH + 首轮复审 2 项 LOW** | ENH / LOW | 发现（首轮复审 2 项 LOW）、实现与复审：`Antigravity / Gemini Neon (High)` Swarm | 现有 CI 与自动 Release 仅覆盖 `win-x64`、`linux-x64`、`osx-arm64` 三个目标，缺少 ARM64 与 Intel macOS 覆盖；首轮独立复审同时收口 2 项 LOW 细节。 | 扩展 [`.github/workflows/ci.yml`](../.github/workflows/ci.yml) 为 6 目标矩阵：`windows-latest`（`win-x64`）+ `windows-11-arm`（`win-arm64`，PE Machine `0x8664`/`0xAA64` 校验）、`ubuntu-latest`（`linux-x64`）+ `ubuntu-24.04-arm`（`linux-arm64`，ELF `0x3E`/`0xB7` 校验）、`macos-latest`（原生 `osx-arm64` + 交叉发布 `osx-x64`，Mach-O `0x0100000C`/`0x01000007` 校验）；`release` 作业校验并上传全部 6 组共 12 个产物（含 `.sha256`）。保持顶层 `permissions: {}`、`persist-credentials: false` 与零 `run:` 插值，通过 PyYAML 严格重复键校验。 |

### 2.9 历史版本原始修改时间保留（Scheme A，默认开启 + Review Round 1 收口，提交 `e72cd14`，测试 `597 → 611`，2027-01-02）

> **溯源**：发现模型：`Antigravity / Gemini Neon (High)` Swarm（Review Round 1 检出 3 项） ｜ 修复/实现与复审模型：`Antigravity / Gemini Neon (High)` Swarm（全量实现、Review Round 1 修复及 Final Review 复审）

| 模块 | 级别 | 关键实现与安全边界 | 验证覆盖 |
| --- | --- | --- | --- |
| **Core 引擎（Depot & Legacy）** | ENH | `DownloadRequest.PreserveTimestamps = true`；Depot 经 `WorkshopVaultClient.ResolveDepotTimestamp` 优先取 `Selected.UpdatedAt`、回退 `DepotManifest.CreationTime`（先规范化为 UTC 再比较 `> DateTime.UnixEpoch`），在 `FileMaterializer.MaterializeAsync` 中经 Fail-Safe `TrySetFileLastWriteTimeUtc(SafeFileHandle, ...)`（`FileStream` 关闭前，覆盖 0 字节空文件与 `--basis` 复用文件；对受限文件系统/超范围时间降级但不吞 `ObjectDisposedException`）设置文件 mtime，并经 `ApplyDirectoryTimestampsBottomUp` 自底向上设置非重解析点子目录与根目录 mtime；`.workshopvault-meta.json` 经 `WorkshopMetadataSidecarStore.WriteAsync` 同步按句柄设置版本时间戳并在写入后恢复输出目录 mtime。Legacy `file_url` 从 `Content.Headers.NonValidated` 严格解析 `200`/`206`/`416` 的 `Last-Modified`（避免读取 `headers.LastModified` 改写原始头破坏校验器），回退 `details.TimeUpdated`，在 `Publish` 前对 `local.SafeFileHandle` 调用 Fail-Safe `TrySetFileLastWriteTimeUtc` 设置 mtime，且 `UseExactOutputPath == true` 时不修改共享输出目录 mtime。 | [`TimestampPreservationTests.cs`](../tests/WorkshopVault.Tests/TimestampPreservationTests.cs)（+12 项 Core 测试，覆盖 Depot 发布/侧车/verify、禁用与无效零时间、`--basis` 复用、`Local` 时区归一化、Fail-Safe 文件/目录句柄与 `ObjectDisposedException` 透传、重解析点隔离、Legacy 200/206/416 环回 HTTP、回退与关闭；Core 达 525 项）。 |
| **CLI / WPF GUI** | ENH | `AppSettings.PreserveTimestamps = true`（旧版 `settings.json` 自动默认 `true`）；CLI `download` / `collection --download` 新增互斥开关 `--preserve-timestamps` / `--no-preserve-timestamps`（缺省继承设置）并更新 `CliHelp` 与 `status`；WPF `SettingsDialog.xaml` 新增 M3 开关（移动端开关及 SAF 说明随下方 `3b57c21` 一并落地）。 | `WorkshopVault.App.Tests`（+2 项测试达 79 项，覆盖 CLI 解析/覆盖/冲突、`collection --download --no-preserve-timestamps`、`status --json`、`AppSettings` 兼容与 `SettingsViewModel`/`MainViewModel`）。 |

### 2.10 Section 8.3 Android `.NET 10 MAUI` Material Design 3 落地、集成加固与 Review Round 1 收口（提交 `3b57c21`，测试 `611 → 687`，2027-01-02）

> **溯源**：架构调研与三路并行实现：`Antigravity / Gemini Neon (High)` Swarm ｜ 集成联调及 `AndroidPlatformBootstrap` 契约缺陷发现与修复：`Antigravity / Claude Opus 5.5 (High)` ｜ Review Round 1 发现（6 项）、修复及第 2–3 轮独立复审：`Antigravity / Gemini Neon (High)` Swarm

| 模块 | 级别 | 发现 / 实现与修复模型 | 关键实现与集成/复审修复 | 验证覆盖 |
| --- | --- | --- | --- | --- |
| **Core Android 基础** | ENH | 实现与复审：`Antigravity / Gemini Neon (High)` Swarm | `WorkshopOptions.RegisterAndroidDefaultDataDirectoryProvider`、`IPlatformCredentialStore` + `CredentialStoreFactory.RegisterPlatformStoreProvider`（Fail-Closed）、`LegacyDownloader` 32 位 x86/ARM `O_LARGEFILE`、`O_PATH`、Android SELinux 锚点回退、`/data/data` & `/sdcard` 系统别名与 FUSE-safe `/proc/self/fd` 双端校验。 | [`AndroidCoreCompatibilityTests.cs`](../tests/WorkshopVault.Tests/AndroidCoreCompatibilityTests.cs)（+43 项 Core 测试，Core 达 568 项）。 |
| **`WorkshopVault.Mobile.Core`** | ENH | 实现与复审：`Antigravity / Gemini Neon (High)` Swarm | 纯 `net10.0` 移动端核心：`AndroidKeystoreCredentialStore`（实现 `IPlatformCredentialStore`，AES-256-GCM + AAD + 兄弟锁 + CAS + 内存清零）、`SafExportService`（80 KiB 流式导出、逐级拒绝符号链接）、`LicenseTextProvider`（13 项合规标记）及完整异步 ViewModels（含 `MobileSettingsViewModel.PreserveTimestamps` 开关绑定）。 | [`WorkshopVault.Mobile.Tests`](../tests/WorkshopVault.Mobile.Tests/)（**33 项测试**：17 项 `AndroidKeystoreCredentialStoreTests` + 5 项 `SafExportServiceTests` + 11 项 `MobileViewModelsAndLicensesTests`，含 `CredentialStoreFactory` Android 端到端 Fail-Closed 集成测试与 `PreserveTimestamps` 设置透传测试）。 |
| **`WorkshopVault.Mobile` + 集成契约修复** | HIGH | 架构与初版实现：`Antigravity / Gemini Neon (High)` Swarm；集成联调与 `AndroidPlatformBootstrap` 契约缺陷发现与修复：`Antigravity / Claude Opus 5.5 (High)` | 新增 `net10.0-android` MAUI M3 客户端（6 页面 + Deep Cobalt Dark/Light 主题 + `AndroidKeystoreCipher` + `AndroidSafDocumentTree` + `AndroidPlatformBootstrap` + `WorkshopVault.Mobile.sln`；`SettingsPage.xaml` 含 `PreserveTimestamps` 开关及 SAF `COLUMN_LAST_MODIFIED` 只读说明）。集成联调阶段检出并修复 `AndroidPlatformBootstrap` 将 `(dataDir, credentialFilePath)` 误作 `(filePath, serviceName)` 导致将目录路径传入 `AndroidKeystoreCredentialStore` 的契约缺陷，并加固 `AndroidKeystoreCipher` / `AndroidSafDocumentTree` 可空引用与资源释放。 | 27 个 XAML/XML/SVG/csproj 解析 + 16 个 C# 静态契约校验 + `WorkshopVault.sln` 零警告 Debug/Release 构建；真实 APK 编译交 CI `build-android` 核验。 |
| **Review Round 1 收口（6 项）** | HIGH–LOW | 发现（6 项）、修复及第 2–3 轮独立复审：`Antigravity / Gemini Neon (High)` Swarm | 1) **[HIGH]** `AndroidKeystoreCredentialStore.Save()` 将 `_cipher.Encrypt`（含 `ZeroMemory`）移入 `AcquireLock()` 内 `RejectUnsafeExistingTarget()` 与 CAS `LoadStrict()` 之后，消除 Save-vs-Forget 删键竞态及失败保存生成密钥；2) **[HIGH]** `AndroidSafDocumentTree.OpenWriteFile` 固定传入 `"application/octet-stream"` MIME（随后直接基于 Android 内置 `Android.Provider.DocumentsContract.CreateDocument` 重写并移除外部 AndroidX 依赖），杜绝 `ExternalStorageProvider` 追加 `.txt` 等扩展名；3) **[MEDIUM]** `DiffBaseManifest`/`DiffTargetManifest` setter 空值合并、`RunDiffAsync` 空值防护，并将 `ComparePage.xaml` `Picker` 改为 `SelectedIndexChanged` 解耦避免回写 `null` 或清空手动输入；4) **[MEDIUM]** `LoginPage` 在 `!IsBusy` 时持续提供“退出登录/清除已保存凭据”动作且允许匿名/密文损坏时经确认直接 `ForgetSavedLogin()`；5) **[MEDIUM]** `notices/sources.txt` 补齐 `.NET MAUI`（`Microsoft.Maui.Controls`）上游许可；6) **[LOW]** `AndroidMobileUiServices.CopyTextAsync` 经 `MainThread.InvokeOnMainThreadAsync` 切回主线程。 | 回归覆盖 `AndroidKeystoreCredentialStoreTests`（CAS/不安全目标不调 `Encrypt` 与锁内加密验证）与 `MobileViewModelsAndLicensesTests`（`Diff*Manifest` 空值合并、匿名/损坏凭据清除、MAUI 嵌入许可及 `PreserveTimestamps` 断言），`WorkshopVault.Mobile.Tests` 达 33 项。 |
| **CI / `verify.ps1` 扩展** | ENH | 实现与复审：`Antigravity / Gemini Neon (High)` Swarm | `WorkshopVault.sln`、`scripts/verify.ps1` 与 Windows/Linux/macOS CI 纳入 `WorkshopVault.Mobile.Tests`；新增独立 `build-android`（`ubuntu-latest` + JDK 21 + `maui-android`）Release APK 打包与校验作业，接入 `release` 共 7 组 14 资产。 | `scripts/verify.ps1` 全绿（含 PyYAML 严格无重复键校验与 CRLF 检查）。 |

### 2.11 `v0.2.0` 正式发版与 7 目标 CI 根因修复闭环（`ad92a40`、`9302f2a`、`04e3549`、`2d51a10`，2027-01-02）

> **溯源**：发现/定位模型：`Antigravity / Gemini Neon (High)` ｜ 修复/实现与独立复审模型：`Antigravity / Gemini Neon (High)`（Swarm 停滞监控：`Gemini Helium (Low)`）

| 提交 | 范围 / 根因 | Shift Left 修复与验证闭环 |
| --- | --- | --- |
| **`ad92a40`** | `v0.2.0` 发版准备与双语文档整理 | 将 `Directory.Build.props` `<Version>` 升至 `0.2.0`，编写中英双语 [`docs/releases/v0.2.0.md`](./releases/v0.2.0.md) 并接入 `.github/workflows/ci.yml` `--notes-file`，同步净化 `README.md` 与 `README.zh-CN.md`。 |
| **`9302f2a`** | 3 项跨平台 CI 真实失败根因（Android `NU1608`、macOS `/var`→`/private/var` 测试探针、Linux/macOS `fork()`+`flock` 竞态） | 1) 移除外部 `Xamarin.AndroidX.*` 依赖改用 `Mono.Android` 内置 `Android.Provider.DocumentsContract`（消除 `NU1608` 并同步精简 `notices/sources.txt` 与 `MobileViewModelsAndLicensesTests`）；2) `PlatformCredentialStoreTests` 自定义路径探针双向规范化 `/var`、`/tmp`、`/etc` 与 `/private/...` 别名；3) `LegacyDownloader` 在 `renameat` 成功后立即显式 `flock(fd, LOCK_UN)`（`operation = 8`），杜绝并发 `fork()` 短暂继承锁导致 `being used by another process`。 |
| **`04e3549`** | ARM64 `macos-latest` runner 上交叉发布 `osx-x64` 后直接执行 `dotnet dist-cli-cross/WorkshopVault.Cli.dll --version` 失败 | `.github/workflows/ci.yml` 改为校验 Mach-O `CPU_TYPE_X86_64`（`0x01000007`）、关键产物文件非空完整性与 `WorkshopVault.Cli.deps.json` 中的 `runtimeTarget`（`/osx-x64`）及 `WorkshopVault.Cli/<version>` 元数据。 |
| **`2d51a10`** | 4 核高并发 CI runner 上 `CdnTiming` 本地环回 socket 测试偶发超时 | 将 `tests/WorkshopVault.Tests/EngineTests.cs` 中 `CdnTiming` 环回测试超时提升至 `30s`；触发 `v0.2.0` Release 流水线（GitHub Actions Run [`#53316815274`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53316815274)）**7/7 作业全部绿灯通过**，全部 14 项资产（含 7 份 `.sha256`）及双语说明正式发布上线。 |

### 2.12 `v0.2.0` 周期复盘与工程经验摘要（已固化至 `AGENTS.md` 与 `verify.ps1`）

> **溯源**：总结、规则固化与独立复审模型：`Antigravity / Gemini Neon (High)`（提交 `d2acd01`、`4b990f4`、`4a0b162` 及本轮）

| 主题 | 踩坑根因 | 永久防复发机制（Shift Left） |
| --- | --- | --- |
| **Android 依赖约束** | 额外 `Xamarin.AndroidX.*` 触发 `.NET MAUI` `NU1608` 警告升级为错误 | 优先使用 `Mono.Android` 内置框架 API（`DocumentsContract`），写入 `AGENTS.md` 与 `INVARIANTS.md`。 |
| **Unix `fork()` + `flock` 竞态** | `renameat` 后未立即 `LOCK_UN`，并行子进程 `fork()` 短暂继承锁阻断立即读取 | `Publish` 在 `renameat` 成功后立即调用 `flock(fd, LOCK_UN)`（`operation = 8`），固化至 `INVARIANTS.md`。 |
| **macOS 系统符号链接** | macOS 临时目录 `/var/folders/...` 实为 `/private/var/folders/...` | 测试自定义路径探针双向规范化 `/var`、`/tmp`、`/etc` 与 `/private/...` 别名。 |
| **跨架构交叉发布校验** | ARM64 runner 无法直接运行 `osx-x64` 程序集 | 校验 Mach-O 头 + 产物完整性 + `deps.json` 目标/版本元数据，写入 `ci.yml` 与 `INVARIANTS.md`。 |
| **低配 CI 并发超时** | 4 核 runner 并行测试抢占触发短超时环回测试误取消 | 环回 socket 测试预留充足超时（`30s`）。 |
| **移动与安全细节边界** | Keystore 锁外加密竞态、SAF `.txt` 追加、非 UTC 时间比较、匿名态清密文死锁、`Picker` 双向绑定回写 `null` | 全部收口为代码不变量与回归测试，摘要固化至 `AGENTS.md` 与 `INVARIANTS.md`。 |
| **收尾文档卫生与发版流程** | 迭代多轮后易残留旧提交号、旧测试计数、坏链接或中英文混杂；同时推 `main` 与 tag 触发重复双工作流 | `AGENTS.md` 增设强制「收尾门禁（Closeout Gate）」（含第 6 条模型发现与修复溯源登记）；`scripts/verify.ps1` 新增第 7 步机器门禁校验全仓相对链接与英文文档 0 中文/全角纯度；沙箱拉取 CI 日志可通过临时 `LOCALAPPDATA` 复用 `gh` 插件鉴权。 |
| **仓库与历史脱敏治理** | 历史提交中的 `docs/HANDOVER.md` 曾残留本机用户临时 worktree 路径与开发盘绝对路径 | 保留完整本地备份包后，重写 `49acec8` 之后的受影响历史提交（不改写提交邮箱与 `v0.1.0`）并替换为 `<isolated-worktree>` / `<workspace>`，全历史复扫 0 命中；将脱敏清查清单写入 `AGENTS.md` 并在 `scripts/verify.ps1` 第 7 步自动拦截本机用户路径与 AI 临时目录路径。 |

### 2.13 仓库历史脱敏审计与清查清单（2027-01-02）

> **溯源**：发现/审计模型：`Antigravity / Gemini Neon (High)` ｜ 治理/实现与复审模型：`Antigravity / Gemini Neon (High)`（提交 `4b990f4`、`4a0b162`）

| 审查项 | 扫描范围 | 审计结论与处理 |
| --- | --- | --- |
| **本机用户与 AI 临时工作树路径** | 全量历史 `git log --all -p` | 检出历史 `docs/HANDOVER.md` 中 1 条本机用户临时工作树路径，已重写历史替换为 `<isolated-worktree>` 并复扫归零。 |
| **本机开发盘绝对路径** | 全量历史 `git log --all -p` | 检出历史 `docs/HANDOVER.md` 中 1 条本机开发盘工作区路径，已重写历史替换为 `<workspace>` 并复扫归零。 |
| **Token / API Key / 私钥 / 真实 SteamID / 本机私有代理** | 全量历史与当前 `HEAD` | 均 **0 命中**（仅含合成测试 SteamID 与通用占位代理示例 `127.0.0.1:7890` / `1080`）。 |
| **Git 提交邮箱与公开署名** | 全量历史 | 按用户确认保留原提交邮箱与公开仓库署名不变；`v0.1.0`（`168d260`）未受影响，仅重写 `49acec8` 之后的历史并同步更新 `main`、`v0.1.1`、`v0.2.0`。 |

---

## 3. 最新全量门禁复核通过记录（2027-01-02，基线 `2d51a10` / `v0.2.0`）

### 已通过复核项
- **GitHub Actions `v0.2.0` 7 目标全绿**：Run [`#53316815274`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53316815274)（提交 `2d51a10`，Tag `v0.2.0`）全部 **7/7** 作业绿灯通过，正式发布全部 14 项资产及双语说明 [`docs/releases/v0.2.0.md`](./releases/v0.2.0.md)。
- **构建**：`dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true` 与 `-c Release` 均为 **0 警告、0 错误**。
- **Windows Release 全套测试（无代理）**：**687 / 687 通过**（`WorkshopVault.Tests` **568** + `WorkshopVault.App.Tests` **79** + `WorkshopVault.Cli.Tests` **7** + `WorkshopVault.Mobile.Tests` **33**，0 失败、0 跳过；由 `91ad647` 597 项 → `e72cd14` 611 项 → `3b57c21` 687 项）。
- **CLI 合规、CI YAML、行尾与文档卫生门禁**：`scripts/verify.ps1` 全 7 步通过（`--version` 精确匹配 `WorkshopVault 0.2.0`、`--licenses` 含全部合规标记且 `stderr` 为空、`--gui` 返回退出码 `2`、[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) 通过 PyYAML 严格重复键校验、`git diff --check`、纯 CRLF 校验以及第 7 步全仓 Markdown 相对链接与英文文档零中文/全角纯度检查全部通过）。
- **历史专项复核保留**：`R4-H01`（控制台替代句柄跨槽归属 21/21）、`R4-M03`（强 ETag 93 个合法 ASCII 字符穷举）、Unicode 17.0 1,585 条 C+F 映射 0 差异及 `notices/sources.txt` 归属正确。

### 非缺陷附注
- **控制台初始化前置失败**：在尚未分配任何替代句柄前若首次恢复重定向流失败，仍会调用一次 `FreeConsole()`（`CliRunnerTests.cs:744-757` `ConsoleHost_FailedInitialRedirectRestoreAbortsBeforeOpeningReplacements` 显式断言）；该分支不存在自建替代句柄，已验证的替代句柄保留不变量适用于已分配的替代句柄集合。

> 当前零未解决的代码或 CI 缺陷；仅余待实机/实网手工验证边界，详见 [`docs/KNOWN_ISSUES.md`](./KNOWN_ISSUES.md)。
