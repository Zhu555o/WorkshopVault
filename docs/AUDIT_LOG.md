# WorkshopVault 历次审计、缺陷修复与遗留记录（Audit & Remediation Log）

> **更新日期**：2027-01-02 | **基线提交**：`HEAD = 49acec8`（未暂存 35 个跟踪文件 + 新增 `AGENTS.md`、`src/WorkshopVault.Core/UnicodeCaseFolding.cs`、`docs/AUDIT_LOG.md`）
>
> **文档说明**：本文档汇总 `WorkshopVault` 自 `v0.1.0` 发布与 `origin/main..49acec8` 以来历次实网测试、全量多代理审计及多轮独立只读审查（`GPT-6.3-Astra xhigh` 等）中**所有已解决的问题**，并完整记录 **2027-01-02 最终只读审查（`r5-review-07`）新检出但按计划仅记录、暂不修复的 5 项遗留问题**，供后续迭代与实机验证跟踪。

---

## 1. 审计演进总览

| 阶段 | 时间 / 基线 | 审查 / 测试范围 | 检出与处置 | 测试总数（Windows Release） |
| --- | --- | --- | --- | ---: |
| 实网匿名 E2E | 2026-12-29（提交 `741526f`） | 真实 Steam 创意工坊全链路 E2E | 发现并修复 **3 项**实网缺陷 | 118 |
| 全量多代理审计 + 前 5 轮审查收口 | 2026-12-29～2026-12-31（`origin/main..49acec8`） | 4 × Helium XHigh + 1 × Neon XHigh 全量审计 + 5 轮独立审查与架构减法 | 检出 **29 项**缺陷并完成主体收口；`LegacyDownloader.cs` 从 `2,043` 行精简至 `725` 行；沉淀 `AGENTS.md` | 282（225 Core + 50 App + 7 CLI） |
| Round 5 收口修复（`r5-fix-01`） | 2026-12-31 | 第 5 轮独立审查剩余 7 项（`R5-H01`～`R5-L03`） | 全部修复（+47 回归用例） | 329（268 Core + 54 App + 7 CLI） |
| Review Round 1 + 修复（`r5-review-01` → `r5-fix-02`） | 2026-12-31 | 独立只读复审 + 7 项确认缺陷（`R1-H01`～`R1-L02`） | 全部修复（+29 回归用例；WSL Core 290/290） | 358（290 Core + 61 App + 7 CLI） |
| Review Round 2 + 修复（`r5-review-03` → `r5-fix-03`） | 2026-12-31 | 独立只读复审 + 6 项确认缺陷（`D01`～`D06`）+ 沙箱符号链接兼容 | 全部修复（+16 回归用例；WSL Core 304/304） | 374（304 Core + 63 App + 7 CLI） |
| Review Round 3 + 修复（`r5-review-05` → `r5-fix-04`） | 2027-01-01 | 独立只读复审 + 7 项确认缺陷（`F01`～`F07`） | 全部修复（+31 回归用例；WSL Core 332/332） | 405（332 Core + 66 App + 7 CLI） |
| Review Round 4 + 修复（`r5-review-06` → `r5-fix-06`） | 2027-01-01～2027-01-02 | 独立只读复审 + 7 项确认缺陷（`R4-H01`～`R4-L01`） | 全部修复（+41 回归用例；WSL Core 362/362；37/37 CRLF） | **446**（362 Core + 77 App + 7 CLI） |
| **最终只读审查（`r5-review-07`，仅记录）** | **2027-01-02** | **全量未提交工作区最终独立核验** | **记录 5 项新确认边界问题（3 HIGH / 2 MEDIUM），按计划延后处理，不改代码** | **446**（零修改） |

---

## 2. 最终只读审查新检出问题（2027-01-02 `r5-review-07` — 仅记录 / Deferred）

> 以下 5 项均由全新无上下文的只读 Codex 审查代理（`GPT-6.3-Astra xhigh`）基于源码、上游规范或离线内存复现独立确认。按用户要求**仅作记录归档，本次提交前暂不修改代码**。
>
> 同时确认本轮通过项：`R4-H01`（已分配控制台替代句柄跨槽归属与回滚，21/21 无落盘测试通过）、`R4-M03`（强 ETag 93 个合法 ASCII 字符穷举校验通过）、`R4-L01`（37/37 文件纯 CRLF 与 `git diff --check` 通过）、Unicode 17.0 1,585 条 C+F 映射 0 差异及 `notices/sources.txt` 归属正确、Release PDB 76 份源码哈希 0 偏差、CLI `--version`/`--licenses`（13/13）/`--gui`（退出码 2）与 `ci.yml` 严格 YAML 解析通过。

### 2.1 `[HIGH] R5F-H01` — 公开 Steam 操作在获取 `SessionLease` 前可跨认证代次切换会话

- **状态**：Deferred（仅记录）
- **位置**：`src/WorkshopVault.Core/WorkshopVaultClient.cs:435-454,584-600,617-629,677-685,751-776,1327-1338,2083-2084`
- **根因与复现证据**：
  - 多个公开操作先请求物品详情（`GetDetails`），之后再获取传输租约（`SessionLease`）；此外 `ResolveManifestAsync` 直接从可变全局客户端获取历史服务。
  - 审查使用现有离线传输、内存同步上下文与 SteamKit 出站计数器复现：在代次 A 完成私有物品 `GetDetails` 后挂起续体，切换登录为另一账号的代次 B，再恢复原操作，结果代次 B 均收到了 1 条属于原操作的出站请求（覆盖 `Verify historical revision`、`Verify current revision`、`Compare manifests`、`Resolve manifest`、`Download historical revision` 全部 5 条路径，调用栈落到 `VersionResolver.cs:38` 或 `WorkshopVaultClient.cs:1244`）。
- **建议后续 Shift Left 修法**：
  - 在请求 `GetDetails` 之前即获取操作级 `SessionLease`，并将该租约贯穿详情查询、权限校验、历史解析（`VersionResolver`）与 Depot 下载/对比全链路；补充“挂起 `GetDetails` 续体后切换代次 B”回归测试，断言代次 B 后续出站计数为 0。

### 2.2 `[HIGH] R5F-H02` — 大小写不敏感 HFS+ 可忽略字符别名可绕过旧版保留文件名检查

- **状态**：Deferred（仅记录）
- **位置**：`src/WorkshopVault.Core/Engine/LegacyDownloader.cs:399-420,562-574`、`src/WorkshopVault.Core/OutputNaming.cs:47-88`
- **根因与复现证据**：
  - 当前保留文件名检查使用 NFKD + Unicode 17.0 C+F 折叠，已覆盖 Kelvin `K`（`U+212A`）、长 `ſ`（`U+017F`）与全角前缀，但未覆盖 Apple 大小写不敏感 **HFS+** 比较表中的可忽略字符（例如零宽非连接符 `U+200C`）。
  - 直接探针确认 `.workshopvault-meta.j\u200Cson` 与 `.w\u200Cv-legacy-42` 在建议名与 URL 尾段解析中均原样保留；按 Apple 公开的 HFS+ `UCStringCompareData.h` / `FastUnicodeCompare` 规则，`U+200C` 映射为 0 并被跳过，在上述文件系统上等价于 `.workshopvault-meta.json` 和 `.wv-legacy-42`，非续传发布时的 `renameat` 可能覆盖现有侧车文件。
- **建议后续 Shift Left 修法**：
  - 在保留名比较键中纳入 HFS+ 可忽略字符（格式控制字符/默认可忽略字符）剔除策略，继续保持普通文件名输出原拼写不变，并补齐侧车与活动控制文件保护回归测试。

### 2.3 `[HIGH] R5F-H03` — macOS HFS+ 与 APFS 比较规则差异可导致凭据作用域误合并或分裂

- **状态**：Deferred（仅记录）
- **位置**：`src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs:1282-1287,1313-1323,1355-1357,736-738,782-785`
- **根因与复现证据**：
  - `pathconf(_PC_CASE_SENSITIVE)` 仅区分大小写敏感与不敏感，无法区分具体卷文件系统是 APFS 还是传统 HFS+（大小写不敏感 HFS+ 同样返回 `0`）。
  - 对照 Apple TN1150 与 `hfs_vnops.c` 规范存在两处规则分歧：
    1. HFS+ 区分 `Straße` 与 `STRASSE`，但当前 APFS 规则将二者折叠为相同的 `v2` 键与标记（两个不同目录可能共享凭据）；
    2. HFS+ 将 `Ab` 与 `A\u200Cb` 视作等价，但当前规则生成不同 `v2` 键与迁移标记（同一目录不同拼写可能看到不同迁移状态）。
- **建议后续 Shift Left 修法**：
  - 在 macOS 物理路径探测中识别文件系统类型（例如 `statfs.f_fstypename` 区分 `apfs` 与 `hfs`），保留 APFS 的完整 Unicode 折叠策略，并对尚未实现精确等价规则的文件系统采取 Fail-Closed 或专用 HFS+ 折叠表。

### 2.4 `[MEDIUM] R5F-M01` — Linux `ForgetMatching` 在默认服务名下可接受缺失 `attribute.service` 的元数据块

- **状态**：Deferred（仅记录）
- **位置**：`src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs:587-602,616-623,644-651`、`tests/WorkshopVault.Tests/PlatformCredentialStoreTests.cs:1082-1098`
- **根因与复现证据**：
  - 默认服务名与 `ApplicationAttribute` 同为 `WorkshopVault`，`PlatformCredentialStores.cs:600-601` 将 `attribute.application = WorkshopVault` 作为缺失 `attribute.service` 时的替代依据；现有正例单测（`1083` 行）亦放行了仅含 `attribute.application` 与 `attribute.account` 的元数据块。
  - 独立调用已编译实现复现：仅提供 `attribute.application = WorkshopVault` 和 `attribute.account = test-account`（缺失 `attribute.service`）时，`ForgetMatching` 返回 `true` 并执行了 `lookup → search → clear`（无论元数据位于 `stderr` 还是 `stdout`）。
- **建议后续 Shift Left 修法**：
  - 要求 `ForgetMatching` 的唯一性元数据块显式同时包含匹配的 `attribute.service` 与 `attribute.account`（将当前默认服务仅含 `application` 的正例测试转为拒绝回归），同时保留显式 `Forget()` 的超大密文清理路径。

### 2.5 `[MEDIUM] R5F-M02` — 旧版下载派生控制文件名在多字节 UTF-8 下可能超过 ext4 255 字节单段上限

- **状态**：Deferred（仅记录）
- **位置**：`src/WorkshopVault.Core/Engine/LegacyDownloader.cs:63-66,88-95,413,479-488`
- **根因与复现证据**：
  - `OutputNaming.SanitizeSegment` 按字符数（`maxLength = 100`）而非 UTF-8 字节数截断。对于物品 `945`，76 个中文字符加 `.zip` 经清理后原样保留：
    - 最终文件名：`232` UTF-8 字节
    - `.partial`：`255` UTF-8 字节
    - `.partial.lock` / `.partial.meta`：**`260` UTF-8 字节**
  - Linux ext4 单个文件名组件上限为 `255` 字节（超出返回 `ENAMETOOLONG` → .NET `PathTooLongException`），且新增的锁路径检查在禁用续传时也会触发。
- **建议后续 Shift Left 修法**：
  - 对派生的 `.partial` / `.partial.meta` / `.partial.lock` / `.tmp` 控制文件名按 UTF-8 字节上限有界化（超长时采用确定性摘要命名，避免截断碰撞），保持合法最终文件名不变，并补充边界字节数双模式（续传/非续传）回归测试。

### 2.6 本轮附注（非缺陷说明）
- **控制台初始化前置失败**：在尚未分配任何替代句柄前若首次恢复重定向流失败，仍会调用一次 `FreeConsole()`（`CliRunnerTests.cs:700-730` 显式断言）；该分支不存在自建替代句柄，已验证的替代句柄保留不变量适用于已分配的替代句柄集合。

---

## 3. 历次已解决问题完整台账（全部已修复并配回归测试）

### 3.1 2026-12-29 实网 E2E 发现并修复的 3 项缺陷（提交 `741526f`）

| 编号 | 级别 | 问题描述与根因 | 修复方案与验证 |
| --- | --- | --- | --- |
| **E2E-01** | HIGH | 真实旧版 `file_url` UGC 物品（如 Portal 2 `68459208`、Skyrim `7375`）同时带非零 `hcontent_file` 与 `file_url`，导致绕过 `LegacyDownloader`。 | `IsLegacyUgc` 改为校验 `!IsCollection && !string.IsNullOrWhiteSpace(FileUrl) && (!HasDepotManifest || FileUrlMatchesHandle(HContentFile))`（精确匹配 HTTPS `/ugc/{handle}/` 路径段），并增加 `TryValidateLegacyDownload` 严格钉死；实网复测 `68459208`/`7375` 成功，不匹配旧 handle 返回退出码 `4`。 |
| **E2E-02** | MEDIUM | `--basis` 增量复用期间 `onBytesReused` 先于写入递增，导致进度事件出现负 `bytesDownloaded` 与负速率。 | 新增 `ChunkProgressTracker` 保证 `BytesDownloaded` 与 `BytesReused` 均非负且单调不减，二者之和等于已落盘字节数；实网复测 `negCount=0`、`nonMonoCount=0`。 |
| **E2E-03** | MEDIUM | 初始 CM 建连遇瞬态 `Disconnected from Steam.` 未重试。 | 新增 `ConnectCmWithRetryLockedAsync` / `ExecuteWithCmRetryAsync` 跨最多 4 个不同 `(ProtocolTypes, Host, Port)` 候选重试，严禁重试 `LogOn`/鉴权/已取消操作且不静默降级匿名。 |

### 3.2 `origin/main..49acec8` 多代理全量审计与前 5 轮审查收口（29 项缺陷 + 架构减法，2026-12-29～2026-12-31）

本阶段涵盖 4 × Helium XHigh + 1 × Neon XHigh 全量审计与 5 轮独立审查修复（测试从 118 增至 282），核心收口项均已固化到 [`AGENTS.md`](../AGENTS.md) 与 [`HANDOVER.md`](./HANDOVER.md) 第 3 节不变量中，主要包括：

- **会话与并发生命周期**：引入 `ConnectionPhase`、单向不可变 `_sessionGeneration`、独占 `SteamClient`/`CallbackManager`/回调泵、延迟凭据保存与同代次撤销（`Revoked`）隔离、`HandleLoggedOn`/`HandleLoggedOff` 异步密钥环清理（严禁阻塞 SteamKit2 回调泵）、严禁持锁调用 `CancellationTokenSource.Cancel()`、幂等串行 `DisposeAsync`、登录态掉线置 `_authenticatedSessionLost` 绝不静默降级匿名、`SessionHandle`/`SessionLease` 引用计数保活 `CdnClient`。
- **缓存与取消隔离**：`PublicCache` 登录态禁用、单飞 waiter 异常时锁内 `ReferenceEquals` 驱逐死 flight 再重试；跨下载取消边界统一要求 `when (ct.IsCancellationRequested)`；`GetOrFetchCachedAsync` / `ServerAccess` 透传单次 `ct` 并驱逐失败 `Lazy`；`CreateIndexedLookahead` 按任务索引建键防止同物品多版本串版。
- **非 OK 详情与旧版 UGC 边界**：`GetCollectionDetailsAsync`、`CliRunner.RunDetailsAsync`、`MainViewModel.QueryAsync` 严格校核 `PublishedFileDetails.ResultCode == OK`；`CompareManifestsAsync` 与 `VerifyRevisionAsync` 明确拒绝旧版 UGC；GUI 历史选行严禁无句柄回退最新版。
- **`LegacyDownloader` 架构减法（`2,043 → 725` 行）与安全边界**：彻底移除 glibc ≥2.33 直接 `fstat`/`lstat`/`fstatat` 导入与硬编码 `struct stat` 偏移；启用 v3 摘要绑定断点元数据（禁存明文 URL/签名参数）；先失效再写入；强 ETag 优先、无 ETag 才允许严格 HTTP-date 且 `Date - Last-Modified >= 1s`；有界 `206` 分段与 `416 bytes */N`；同句柄复核最终长度后发布；非续传独占随机 `.tmp`、续传常驻 `.partial.lock`；逐级拒绝符号链接与重解析点（macOS 仅规范化 `/var`/`/tmp`/`/etc` 系统别名；Unix 逐段 `openat` + `O_NOFOLLOW` + `flock` + Linux `/proc/self/fd` / macOS `F_GETPATH` 复核）。
- **跨平台凭据隐私与 Fail-Closed**：Linux `secret-tool` 与 macOS `security -i` 严禁将密文或动态账号写入 `argv`（仅走 `stdin` 并清零缓冲区）；`CredentialPayloadCodec` 64 KiB 限制、受控诊断类别（禁透传原始 stderr/stdout）、Unix `0600` 兄弟锁；严格限制 `secret-tool store` `<= 8191` B 与 `security -i` 单行 `< 4095` B；macOS 退出码 44 仅精确匹配已知本地化“未找到”文本才判缺失；守护进程不可用时 Fail-Closed 绝不明文落盘。
- **WPF M3 UI / App / CI 合规**：`_connectGate` 并发连接合并；`AsyncRelayCommand` 与全局未捕获异常兜底；`OnExit` 后台释放防死锁；M3 焦点环、滚动条最小滑块高度、外部 HTTPS URL 安全打开校验、`SettingsDialog` 4 页签与 `1024×680` 0px 溢出；`WorkshopVault.Cli` 独立无 WPF 项目与 `.github/workflows/ci.yml` 多平台 CI/Release 流水线及 13 项许可证合规标记校验。

### 3.3 Round 5 收口 7 项（`r5-fix-01`，测试 `282 → 329`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **R5-H01** | HIGH | `headers.ContentRange` 合并重复头并放行非法内部空白（如 `bytes */3` + `bytes */9` 或 `bytes * / 3`）。 | 改用 `Content.Headers.NonValidated` 强制要求恰好 1 条原始值并按 RFC 9110 §14.4 严格解析字节范围与总长；补环回 HTTP 重复头、内部空白、符号、溢出、缺头重试回归。 |
| **R5-H02** | HIGH | Windows `OpenDirectory` 仅用 `0x80`（`FILE_READ_ATTRIBUTES`），未阻断打开目录后、建暂存文件前的目录改名。 | 升级为 `0x81`（`FILE_LIST_DIRECTORY \| FILE_READ_ATTRIBUTES`）并保持 `FileShare.ReadWrite`；C:/D: NTFS 实测目标与父目录改名均报 `0x80070020`，释放后可改名。 |
| **R5-H03** | HIGH | Windows DPAPI `LoadWindows()` 将权限/IO/解密/JSON 故障折叠为 `null`，导致 `--remember` 预检和锁内 CAS 误判不存在并覆盖已有凭据。 | 引入严格读取路径 `LoadStrict()`（仅确认不存在返回 `null`，其余故障抛 `WorkshopException`）供预检与锁内 CAS 使用，保留普通 `Load()` 容错语义；补空/超限/损坏/锁占用/目录占位回归。 |
| **R5-M01** | MEDIUM | macOS 无条件大写归一化在大小写敏感 APFS 卷上令 `Profiles/Work` 与 `Profiles/work` 共享同一键却用不同锁文件。 | 通过 Darwin `pathconf(_PC_CASE_SENSITIVE = 11)` 查询最近存在祖先目录，无法确定时 Fail-Closed；提供可注入测试缝覆盖敏感/不敏感双路径与原生 macOS 集成测试。 |
| **R5-L01** | LOW | `ReadBoundedAsync` 超过 132,096 B 截断时无溢出标记，前导空格可冲掉 `stderr` 错误诊断。 | 在 `ProcessCommandResult` 新增 `StandardOutputTruncated` / `StandardErrorTruncated` 标志，凡需完整诊断或解析输出的 exit-0 / exit-44 路径遇截断即 Fail-Closed；补真实管道 132,096 空格前缀回归。 |
| **R5-L02** | LOW | 原生 NTFS ACL `AccessDenied` 测试依赖 `WRITE_DAC` 且在受限 AppContainer 沙箱下可能不生效。 | 增加内部锁打开注入缝确定性验证连续 3 次拒绝成功、4 次失败报 `IoError` 且零网络请求；保留原生 NTFS ACL 集成测试并探测环境拒绝能力。 |
| **R5-L03** | LOW | CLI 交互登录后再次读取 `backend.AuthStatus` 触发冗余 `CredentialStore.Load()`（未传 `--remember` 也可能唤起 macOS Keychain）。 | 新增内存态 `SessionStatus` 快照供 `CliRunner.RunLoginAsync` 直接读取已提交会话与持久化结果；补 QR/账密有无 `--remember` 下的存储读取次数回归。 |

### 3.4 Review Round 1 检出并修复 7 项（`r5-review-01` → `r5-fix-02`，测试 `329 → 358`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **R1-H01** | HIGH | Linux/macOS 严格查询在解码损坏记录（空输出、`{bad`、`{}`、70,000 B）失败时返回 `null`，导致锁内 CAS 误覆盖已有凭据。 | 在查询/解码边界区分确认缺失、有效凭据与损坏记录；严格路径对损坏记录抛受控异常（写入调用为 0），保留公开 `Load()` 容错与显式删除。 |
| **R1-H02** | HIGH | macOS 规范化保存后若旧键删除失败，后续 `ForgetMatching` 删除新凭据会让旧版 `prior` 凭据复活。 | 在兄弟锁内持久化私有（Unix `0600`）迁移标记，阻止撤销后回退旧键，同时 `ForgetMatching` 保留不相关旧凭据；补清理失败后撤销再读取的完整序列回归。 |
| **R1-M01** | MEDIUM | DPAPI `LoadStrict()` 对所有 `DirectoryNotFoundException` 返回 `null`，常规文件（如 `README.md`）或不存在盘符（如 `Z:`）仍放行至密码提示。 | 缩小不存在判定范围并向上核验最近存在祖先，拒绝非目录祖先和不可用盘符，普通缺失子目录仍视为首次使用；补双场景回归。 |
| **R1-M02** | MEDIUM | macOS 仅对最近目录调用 `pathconf`（跟随符号链接）却对整条词法路径大写，跨卷符号链接或混合大小写敏感父子目录会导致键冲突与锁错位。 | 由同一已解析物理目录推导键与锁，逐段按各自父目录卷大小写敏感性折叠，拒绝悬空链接与无效祖先；补跨卷链接、悬空链接与混合敏感度回归。 |
| **R1-M03** | MEDIUM | 非 `WorkshopClientBackend` 的自定义 `IWorkshopBackend` 在 `CliRunner` 中误预检默认存储并硬编码默认后端名称。 | 将延迟密码回调登录（`LoginWithPasswordPromptAsync`）与 `CredentialBackendName` 上移至 `IWorkshopBackend` 接口，移除类型特判分支；名称缺失时省略保存提示并补回归。 |
| **R1-L01** | LOW | 登录完成后若会话已断线或退回匿名，CLI 仍输出 `ok: true` 并返回退出码 `0`。 | `CliRunner.RunLoginAsync` 校验已提交 `SessionStatus`，掉线或匿名时抛受控 `NetworkError`（失败信封 + 退出码 `6`）；补断线快照回归。 |
| **R1-L02** | LOW | `ConsoleHost.Acquire()` 位于 `RunCli` 异常边界之外，重定向恢复失败的 `IOException` 逸出退出码约定。 | 将控制台获取纳入 CLI 顶层异常边界，失败时返回退出码 `1` 且不向不可信流写入；补入口点回归。 |

### 3.5 Review Round 2 检出并修复 6 项（`r5-review-03` → `r5-fix-03` + 沙箱兼容，测试 `358 → 374`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **D01** | HIGH | macOS 迁移标记按规范化键共享，而 `Forget()` 仅处理当前词法拼写的旧键便删除共享标记，导致 `Work`/`work` 异拼写重开后复活旧登录。 | 将迁移标记升级为不可逆单向闩锁 + 逐键待清理集合；`Forget()` 重试全部待清理键并仅在确认删除/缺失后移出集合，但永久保留已退休状态；补异拼写与符号链接别名回归。 |
| **D02** | HIGH | Linux `ReadBoundedAsync` 默认替换解码非法 UTF-8 字节 `0xFF`，且裁剪尾 `\n` 后才检验 `65,536` 字节上限，放行含非法字节及 `65,536 + \n` 载荷。 | 在管道层使用 `UTF8Encoding(..., throwOnInvalidBytes: true)` 校验原始字节有效性，并在裁剪前强制检查 `<= 65,536` 字节上限；补两种畸形输入回归（公开读返回 `null`，严格路径抛 `IoError` 且 0 写入）。 |
| **D03** | MEDIUM | `libsecret` `secret-tool search` 输出密文本身，导致超过 132 KiB 截断上限的损坏条目卡死 `Forget()`。 | 将显式 `Forget()` 与完整密文捕获解耦：退出码 `0`、错误流完整无误且搜索确认命中时允许调用 `secret-tool clear`；补 140,000 B 截断搜索回归。 |
| **D04** | MEDIUM | Windows DPAPI `IsConfirmedAbsent()` 仅用 `Directory.Exists()` / `Directory` 属性，对悬空目录联接点/符号链接误判祖先可达。 | 遇到重解析点祖先时改用不带 `FILE_FLAG_OPEN_REPARSE_POINT` 的 `CreateFileW`（带 `FILE_FLAG_BACKUP_SEMANTICS`）打开目标并校验目录属性；补真实 Windows 悬空目录链接回归（并兼容 `Directory.CreateSymbolicLink` 与 `mklink /J` 回退）。 |
| **D05** | MEDIUM | macOS APFS 为 Unicode 规范化不敏感，仅做大小写折叠导致 NFC `café` 与 NFD `café` 生成不同 Keychain 键。 | macOS 作用域增加 NFC 规范化（覆盖大小写敏感与不敏感双模式），保留旧版精确词法迁移键及 Linux 字节精确键；补双模式 NFC/NFD 回归。 |
| **D06** | LOW | `ConsoleHost.Acquire()` 在安装 3 个替代句柄后若 `RedirectStdStreams()` 抛异常，调用方 `using` 未取得所有权导致句柄与控制台泄漏。 | 在 `Acquire()` 内增加异常安全回滚，复用恢复核验逻辑关闭安全解绑的句柄且零流刷新；补注入失败回归。 |

### 3.6 Review Round 3 检出并修复 7 项（`r5-review-05` → `r5-fix-04`，测试 `374 → 405`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **F01** | HIGH | macOS 规范化键与旧版词法键共用 `steam-login-v1-` 命名空间，符号链接 `L → T` 改为独立实目录 `L` 后，`T.Forget()` 重试待清理旧键可能误删 `L` 的新登录。 | 将 macOS 规范化键独立至 `steam-login-v2-` 命名空间，旧版迁移键限定 `steam-login-v1-`，标记仅接受合法 `v1` 待清理键；补符号链接改为独立实目录的跨作用域回归。 |
| **F02** | MEDIUM | `MacKeychainCredentialStore.ForgetMatching` 确认旧键匹配后未先写入标记便尝试删除，删除失败后换拼写 `Forget()` 无法发现。 | 确认旧键匹配后先将待清理键原子写入迁移标记再尝试 `DeleteLocked`，仅在确认删除/缺失后移出；补 4 步失败后重试清理回归。 |
| **F03** | HIGH | Linux `ForgetMatching` 凭 `lookup` 单条比对后执行作用于全部已解锁集合的 `secret-tool clear`，多集合同属性时会误删无关/损坏条目。 | `ForgetMatching` 在 `clear` 前改用 `secret-tool search --all` 校验严格唯一匹配，多条目或无法确认时抛 `IoError` 且零 `clear` 调用；确认后台清理异常被 `WorkshopVaultClient` 安全隔离。 |
| **F04** | MEDIUM | 上游 `libsecret 0.21.7` 将 `secret = ...` 写 `stdout`、将 `[path]`/`attribute.*` 元数据写 `stderr`，要求 `stderr` 空白会阻断真实超限清理。 | 实现共享的严格 `libsecret` 元数据解析器，允许 `stdout` 截断而 `stderr` 完整且仅含合法元数据时执行 `Forget()`，遇运维错误或 `stderr` 截断仍 Fail-Closed；补真实 140 KiB 布局回归。 |
| **F05** | HIGH | `ConsoleHost` 回滚时将 `GetStdHandle` 返回 `INVALID_HANDLE_VALUE` 误判为已解绑并继续关闭句柄及调用 `FreeConsole()`。 | 将 `INVALID_HANDLE_VALUE` 与未证实的恢复一律视为未解绑，保留替代句柄并禁止 `FreeConsole()`；覆盖数值句柄复用与回滚读取失败回归。 |
| **F06** | MEDIUM | `DpapiCredentialStore.Forget()` 依赖 `File.Exists()` 返回 `false`，静默吞掉目录占位、常规文件祖先和权限失败。 | 锁内复用确认不存在分类逻辑，目录占位、重解析点、不可访问祖先或删除失败一律抛受控 `IoError`；补全场景登出回归。 |
| **F07** | HIGH | `LegacyDownloader.ResolveFileName` 允许远程文件名落成 `.workshopvault-meta.json` 或 `.wv-*`（含 `.partial.lock`），可覆盖侧车或替换并发锁。 | 清理后集中不区分大小写拦截 `.workshopvault-meta.json` 与 `.wv-*` 前缀并统一重映射为 `item-{publishedFileId}.bin`；补侧车与活动锁保护回归。 |

### 3.7 Review Round 4 检出并修复 7 项（`r5-review-06` → `r5-fix-06`，测试 `405 → 446`）

| ID | 级别 | 根因 | Shift Left 修复与回归覆盖 |
| --- | --- | --- | --- |
| **R4-H01** | HIGH | `ConsoleHost.TryDetachReplacement` 仅比对当前槽位，未校验待恢复原句柄是否等于其他槽位的自建替代句柄（跨槽复用导致关闭已恢复句柄）。 | 将 3 个替代句柄作为单一归属集合，先恢复再复核全部 3 个标准句柄槽，任何槽仍引用或读取返回 `INVALID_HANDLE_VALUE` 或恢复失败均保留并禁止 `FreeConsole()`；覆盖全部 6 种跨槽排列回归。 |
| **R4-H02** | HIGH | 保留文件名仅用 `OrdinalIgnoreCase`，大小写不敏感 APFS 上 `U+212A`（`K`）与 `U+017F`（`ſ`）等 Unicode 等价名可绕过检查。 | 引入共享 [`UnicodeCaseFolding.cs`](../src/WorkshopVault.Core/UnicodeCaseFolding.cs)（Unicode 17.0 完整 C+F 折叠）+ NFKD + NFC 比较键校验 `.workshopvault-meta.json` 与 `.wv-*`，普通文件名原样保留；补 `K`/`ſ`/全角/代理项回归。 |
| **R4-H03** | HIGH | macOS 大小写不敏感卷使用 `ToUpperInvariant()`，使 `Straße`、`STRAẞE`、`STRASSE` 生成 3 个不同 `v2` 键与迁移标记。 | 改用完整 Unicode 17.0 C+F 折叠 + NFC（1,585 条上游映射在 Windows 与 WSL 均验证 0 差异），统一三者 `v2` 键、锁与永久标记；保留大小写敏感卷 NFC、旧版 `v1` 及 Linux 键，并在 [`notices/sources.txt`](../notices/sources.txt) 登记 Unicode 17.0 数据源与许可。 |
| **R4-M01** | MEDIUM | Linux `ForgetMatching` 放行裸路径头 `[/42]`、裸标签 `label = only` 及残缺属性块授权 `clear`。 | 要求 `search --all` 返回恰好 1 个完整且一致的匹配属性块，拒绝孤立路径头、孤立标签、仅账号、跨块拼接与冲突属性（抛 `IoError`、0 次 `clear`）；保留显式 `Forget()` 超限恢复。 |
| **R4-M02** | MEDIUM | `SessionLease` 仅绑定旧 `CdnClient`/缓存，而 `LoadManifestAsync` 直接读取可变全局 `_steamClient`，重连后可混用新旧连接代次。 | 将 `SteamClient`、Depot 缓存、Manifest 请求与 CDN 认证统一绑定到所属代次租约，发起请求前校验当前代次；补双清单加载间断线/切换代次回归，断言零越期发包。 |
| **R4-M03** | MEDIUM | `StrongTag` 放行 Latin-1（`0x80..0xFF`，如 `"é"`），.NET `SocketsHttpHandler` 在后续 `If-Range` 序列化时抛 `HttpRequestException` 永久卡死续传。 | 在共享 `StrongTag` 校验中将强标签限制为可序列化 ASCII（`0x21..0x7E` 且排除 `"`）；补真实环回 HTTP 中断与预置旧断点干净重启回归。 |
| **R4-L01** | LOW | 新增 `AGENTS.md` 为 LF，与其余 35 个跟踪文件的 CRLF 行尾不一致。 | 统一转为 CRLF，逐字节复核全部 37 个修改/新增文件均为纯 CRLF 且 `git diff --check` 为空。 |

---

## 4. 当前已验证门禁与待实机验证边界

### 已通过门禁（2027-01-02 本机独立实测）
- **构建**：`dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false` 与 `-c Release` 均为 **0 警告、0 错误**。
- **Windows Release 全套测试（无代理）**：**446 / 446 通过**（`WorkshopVault.Tests` **362** + `WorkshopVault.App.Tests` **77** + `WorkshopVault.Cli.Tests` **7**，0 失败、0 跳过）。
- **Ubuntu 24.04 WSL Core（Linux x64 `.NET 10.0.16`）**：**362 / 362 通过**。
- **CLI 合规与入口**：`--version` 返回 `WorkshopVault 0.1.0`（exit `0`）；`--licenses` 含全部 **13 / 13** 合规标记（含 Unicode 17.0 声明）且 `stderr` 为空；`--gui` 返回退出码 `2`。
- **CI 配置与行尾**：[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) 通过 PyYAML 严格解析（含重复键拒绝）；`git diff --check` 退出码 `0`；全部改动与新增文本文件均为纯 CRLF。

### 待实机 / 实网验证边界
- 原生 macOS（APFS / HFS+）卷探测与真实 macOS Keychain（`security -i`）交互；
- 真实 Linux Secret Service 守护进程（`secret-tool`）与 ext4 文件系统实测；
- 真实 Steam 账号登录态（QR / Steam Guard / DPAPI / 私有物品 / 跨账号切换）端到端实网验证（详见 [`HANDOVER.md`](./HANDOVER.md) 第 5.1 节手工清单）。
