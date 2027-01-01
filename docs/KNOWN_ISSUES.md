# WorkshopVault 未修复遗留问题与待验证边界（`docs/KNOWN_ISSUES.md`）

> **更新日期**：2027-01-02 | **来源**：最终只读审查（`r5-review-07`，`GPT-6.3-Astra xhigh`）及跨平台实机验证盘点
>
> 本文档**仅追踪尚未修复的已知遗留问题与待实机验证项**。历次审计中**已修复并配回归测试**的问题归档在 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md)。

---

## 1. 未修复遗留问题总览（`r5-review-07`，共 5 项）

以下 5 项均由无上下文只读审查代理基于源码、上游规范或离线内存复现独立确认，按计划延后至后续迭代处理：

| ID | 级别 | 位置 | 摘要 | 建议优先顺序 |
| :--- | :--- | :--- | :--- | :--- |
| **R5F-H01** | HIGH | `WorkshopVaultClient.cs:435-454,584-600,...` | 公开操作在获取 `SessionLease` 前先请求 `GetDetails`（且 `ResolveManifestAsync` 读全局客户端），挂起续体后切换新账号代次 B 会让原操作流入代次 B。 | P1 |
| **R5F-M01** | MEDIUM | `PlatformCredentialStores.cs:587-623` | Linux `ForgetMatching` 在默认服务名与 `application` 属性同名时，将 `attribute.application` 视作缺失 `attribute.service` 的替代而放行 `clear`。 | P1 |
| **R5F-M02** | MEDIUM | `LegacyDownloader.cs:63-95,413,479-488` | 多字节 UTF-8（如 76 个中文字符 + `.zip` = 232 B）派生的 `.partial.lock`/`.partial.meta` 达 260 字节，超过 Linux **ext4** 255 字节单段上限。 | P1 |
| **R5F-H02** | HIGH | `LegacyDownloader.cs:399-420`、`OutputNaming.cs:47-88` | 大小写不敏感 **HFS+** 可忽略字符（如 `U+200C`）别名 `.workshopvault-meta.j\u200Cson` / `.w\u200Cv-legacy-42` 可绕过保留文件名检查。 | P2（HFS+ 专项） |
| **R5F-H03** | HIGH | `PlatformCredentialStores.cs:1282-1357` | macOS `pathconf(_PC_CASE_SENSITIVE)` 未区分 APFS 与传统 **HFS+**（HFS+ 区分 `Straße`/`STRASSE`、忽略 `U+200C`），可能导致 HFS+ 卷作用域合并不同目录或分裂等价目录。 | P2（HFS+ 专项） |

---

## 2. 遗留问题详情与建议修法

### 2.1 `[HIGH] R5F-H01` — 公开 Steam 操作在获取 `SessionLease` 前可跨认证代次切换会话

- **状态**：未修复（Deferred）
- **位置**：`src/WorkshopVault.Core/WorkshopVaultClient.cs:435-454,584-600,617-629,677-685,751-776,1327-1338,2083-2084`
- **根因与复现证据**：
  - 多个公开操作先请求物品详情（`GetDetails`），之后再获取传输租约（`SessionLease`）；此外 `ResolveManifestAsync` 直接从可变全局客户端获取历史服务。
  - 审查使用现有离线传输、内存同步上下文与 SteamKit 出站计数器复现：在代次 A 完成私有物品 `GetDetails` 后挂起续体，切换登录为另一账号的代次 B，再恢复原操作，结果代次 B 均收到了 1 条属于原操作的出站请求（覆盖 `Verify historical revision`、`Verify current revision`、`Compare manifests`、`Resolve manifest`、`Download historical revision` 全部 5 条路径，调用栈落到 `VersionResolver.cs:38` 或 `WorkshopVaultClient.cs:1244`）。
- **建议 Shift Left 修法**：
  - 在请求 `GetDetails` 之前即获取操作级 `SessionLease`，并将该租约贯穿详情查询、权限校验、历史解析（`VersionResolver`）与 Depot 下载/对比全链路；补充“挂起 `GetDetails` 续体后切换代次 B”回归测试，断言代次 B 后续出站计数为 0。

### 2.2 `[HIGH] R5F-H02` — 大小写不敏感 HFS+ 可忽略字符别名可绕过旧版保留文件名检查

- **状态**：未修复（Deferred）
- **位置**：`src/WorkshopVault.Core/Engine/LegacyDownloader.cs:399-420,562-574`、`src/WorkshopVault.Core/OutputNaming.cs:47-88`
- **根因与复现证据**：
  - 当前保留文件名检查使用 NFKD + Unicode 17.0 C+F 折叠，已覆盖 Kelvin `K`（`U+212A`）、长 `ſ`（`U+017F`）与全角前缀，但未覆盖 Apple 大小写不敏感 **HFS+** 比较表中的可忽略字符（例如零宽非连接符 `U+200C`）。
  - 直接探针确认 `.workshopvault-meta.j\u200Cson` 与 `.w\u200Cv-legacy-42` 在建议名与 URL 尾段解析中均原样保留；按 Apple 公开的 HFS+ `UCStringCompareData.h` / `FastUnicodeCompare` 规则，`U+200C` 映射为 0 并被跳过，在上述文件系统上等价于 `.workshopvault-meta.json` 和 `.wv-legacy-42`，非续传发布时的 `renameat` 可能覆盖现有侧车文件。
- **建议 Shift Left 修法**：
  - 在保留名比较键中纳入 HFS+ 可忽略字符（格式控制字符/默认可忽略字符）剔除策略，继续保持普通文件名输出原拼写不变，并补齐侧车与活动控制文件保护回归测试。

### 2.3 `[HIGH] R5F-H03` — macOS HFS+ 与 APFS 比较规则差异可导致凭据作用域误合并或分裂

- **状态**：未修复（Deferred）
- **位置**：`src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs:1282-1287,1313-1323,1355-1357,736-738,782-785`
- **根因与复现证据**：
  - `pathconf(_PC_CASE_SENSITIVE)` 仅区分大小写敏感与不敏感，无法区分具体卷文件系统是 APFS 还是传统 HFS+（大小写不敏感 HFS+ 同样返回 `0`）。
  - 对照 Apple TN1150 与 `hfs_vnops.c` 规范存在两处规则分歧：
    1. HFS+ 区分 `Straße` 与 `STRASSE`，但当前 APFS 规则将二者折叠为相同的 `v2` 键与标记（两个不同目录可能共享凭据）；
    2. HFS+ 将 `Ab` 与 `A\u200Cb` 视作等价，但当前规则生成不同 `v2` 键与迁移标记（同一目录不同拼写可能看到不同迁移状态）。
- **建议 Shift Left 修法**：
  - 在 macOS 物理路径探测中识别文件系统类型（例如 `statfs.f_fstypename` 区分 `apfs` 与 `hfs`），保留 APFS 的完整 Unicode 折叠策略，并对尚未实现精确等价规则的文件系统采取 Fail-Closed 或专用 HFS+ 折叠表。

### 2.4 `[MEDIUM] R5F-M01` — Linux `ForgetMatching` 在默认服务名下可接受缺失 `attribute.service` 的元数据块

- **状态**：未修复（Deferred）
- **位置**：`src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs:587-602,616-623,644-651`、`tests/WorkshopVault.Tests/PlatformCredentialStoreTests.cs:1082-1098`
- **根因与复现证据**：
  - 默认服务名与 `ApplicationAttribute` 同为 `WorkshopVault`，`PlatformCredentialStores.cs:600-601` 将 `attribute.application = WorkshopVault` 作为缺失 `attribute.service` 时的替代依据；现有正例单测（`1083` 行）亦放行了仅含 `attribute.application` 与 `attribute.account` 的元数据块。
  - 独立调用已编译实现复现：仅提供 `attribute.application = WorkshopVault` 和 `attribute.account = test-account`（缺失 `attribute.service`）时，`ForgetMatching` 返回 `true` 并执行了 `lookup → search → clear`（无论元数据位于 `stderr` 还是 `stdout`）。
- **建议 Shift Left 修法**：
  - 要求 `ForgetMatching` 的唯一性元数据块显式同时包含匹配的 `attribute.service` 与 `attribute.account`（将当前默认服务仅含 `application` 的正例测试转为拒绝回归），同时保留显式 `Forget()` 的超大密文清理路径。

### 2.5 `[MEDIUM] R5F-M02` — 旧版下载派生控制文件名在多字节 UTF-8 下可能超过 ext4 255 字节单段上限

- **状态**：未修复（Deferred）
- **位置**：`src/WorkshopVault.Core/Engine/LegacyDownloader.cs:63-66,88-95,413,479-488`
- **根因与复现证据**：
  - `OutputNaming.SanitizeSegment` 按字符数（`maxLength = 100`）而非 UTF-8 字节数截断。对于物品 `945`，76 个中文字符加 `.zip` 经清理后原样保留：
    - 最终文件名：`232` UTF-8 字节
    - `.partial`：`255` UTF-8 字节
    - `.partial.lock` / `.partial.meta`：**`260` UTF-8 字节**
  - Linux ext4 单个文件名组件上限为 `255` 字节（超出返回 `ENAMETOOLONG` → .NET `PathTooLongException`），且新增的锁路径检查在禁用续传时也会触发。
- **建议 Shift Left 修法**：
  - 对派生的 `.partial` / `.partial.meta` / `.partial.lock` / `.tmp` 控制文件名按 UTF-8 字节上限有界化（超长时采用确定性摘要命名，避免截断碰撞），保持合法最终文件名不变，并补充边界字节数双模式（续传/非续传）回归测试。

---

## 3. 待实机 / 实网验证边界

- 原生 macOS（APFS / HFS+）卷探测与真实 macOS Keychain（`security -i`）交互；
- 真实 Linux Secret Service 守护进程（`secret-tool`）与 ext4 文件系统实测；
- 真实 Steam 账号登录态（QR / Steam Guard / DPAPI / 私有物品 / 跨账号切换）端到端实网验证（手工验证命令见 [`docs/HANDOVER.md`](./HANDOVER.md) 第 5.1 节）。
