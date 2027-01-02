# WorkshopVault 遗留问题台账与待验证边界（`docs/KNOWN_ISSUES.md`）

> **更新日期**：2027-01-03 | **状态**：`r5-review-07` 全部 5 项代码审查遗留问题及历史 CI 失败观测记录均已根因修复并闭环归档（`v0.2.0` 提交 `2d51a10`，GitHub Actions Run `#53316815274` 7/7 全绿、14 项资产正式发布）；当前**零未解决的代码或 CI 缺陷**，仅保留待实机/实网手工验证边界。
>
> 历次审计中**已修复并配回归测试**的完整技术细节与全量模型发现/修复溯源归档在 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md)。

---

## 1. `r5-review-07` 遗留问题收口状态（5 / 5 已修复并归档）

此前记录的 5 项 `r5-review-07` 边界问题（由 `Codex / GPT-6.3-Astra xhigh` 只读审查发现，记录于 `00b4f7f`，Co-authored-by `@codex`）均已于提交 `91ad647` 由 `Antigravity / Gemini Neon (High)` Swarm 完成 Shift Left 根因修复、双轮独立复审（含首轮复审发现并修复 2 项 LOW）并补充回归测试（详见 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md) §2.8 与 [`docs/INVARIANTS.md`](./INVARIANTS.md)）：

| ID | 级别 | 位置 | 状态 | 发现 / 修复与复审模型 | 修复摘要与回归测试 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **R5F-H01** | HIGH | `WorkshopVaultClient.cs`、`Engine/VersionResolver.cs` | **已修复（已归档）** | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与双轮复审：`Antigravity / Gemini Neon (High)` | `EnsureLoggedInAndAcquireSessionAsync` 将 `SessionLease` 前置至 `GetDetails` 之前并贯穿全部公开 Steam 操作与 `VersionResolver`；新增 `SessionLeaseRegressionTests.cs`（20 项回归，断言代次 B 零发包）。 |
| **R5F-H02** | HIGH | `UnicodeCaseFolding.cs`、`OutputNaming.cs`、`Engine/LegacyDownloader.cs` | **已修复（已归档）** | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与双轮复审：`Antigravity / Gemini Neon (High)` | `FoldForReservedNameComparison` / `IsReservedInternalFileName` 剔除 HFS+/C0/C1/`Default_Ignorable_Code_Point`/`Format`/`Control` 码位并拦截 `.workshopvault-meta.json`、`.wv-` 及空/`.`/`..` 别名。 |
| **R5F-H03** | HIGH | `Auth/PlatformCredentialStores.cs` | **已修复（已归档）** | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与双轮复审：`Antigravity / Gemini Neon (High)` | 新增 Darwin 64 位 `statfs`（`statfs` / `statfs$INODE64`）卷类型探测：区分大小写 APFS/HFS+ 仅 NFC、不区分大小写 APFS 完整折叠、不区分大小写 HFS+ 与未知文件系统一律 Fail-Closed。 |
| **R5F-M01** | MEDIUM | `Auth/PlatformCredentialStores.cs` | **已修复（已归档）** | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与双轮复审：`Antigravity / Gemini Neon (High)` | Linux `ForgetMatching`（`requireUnique`）强制要求显式匹配的 `attribute.service` 与 `attribute.account`，禁止以 `attribute.application` 替代。 |
| **R5F-M02** | MEDIUM | `OutputNaming.cs`、`Engine/LegacyDownloader.cs` | **已修复（已归档）** | 发现：`Codex / GPT-6.3-Astra xhigh`；修复与双轮复审：`Antigravity / Gemini Neon (High)` | `SanitizeSegment` 按 `Rune` 边界限制 `<= 255` UTF-8 字节且 `maxLength` 切片不切裂 UTF-16 代理对；`BuildPartialFileName` 在自然控制名将超 255 字节时切换至 `.wv-legacy-h-{id}-{sha256}.partial`（`<= 111` B）；`LegacyHardeningRegressionTests.cs`（112 项回归覆盖 H02/M02）。 |

当前**无未修复的代码审查已知缺陷**。

---

## 2. 历史 CI 观测记录（均已根因定位、修复并闭环归档）

此前记录的 2 项 CI 失败观测记录已于 `v0.2.0` 收口阶段由 `Antigravity / Gemini Neon (High)` 通过 `gh run view --log-failed` 完成完整日志核查与根因排查（Swarm 停滞监控：`Gemini Helium (Low)`），并在提交 `9302f2a`、`04e3549`、`2d51a10` 中全部根因修复（技术细节归档于 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md) §2.11）：

- **`91ad647` Run #6（[`53254728589`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53254728589)，`linux-x64` / `osx-arm64` 失败）与 `00b4f7f` Run #5（[`53173919575`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53173919575)，`osx-arm64` 失败）**：**已根因修复并关闭**（排查与修复模型：`Antigravity / Gemini Neon (High)`）。
  - **Unix `fork()` + `flock` 竞态（`9302f2a`）**：`LegacyDownloader` 发布文件在 `renameat` 成功后立即显式 `flock(fd, LOCK_UN)`（`operation = 8`），根治同进程并行 `Process.Start()`/`fork()` 短暂继承内核文件锁导致的 `being used by another process` 故障；
  - **macOS `/var` ↔ `/private/var` 符号链接别名（`9302f2a`）**：`PlatformCredentialStoreTests` 路径前缀探针双向规范化 `/var`、`/tmp`、`/etc` 与 `/private/...` 别名；
  - **Android `NU1608` 依赖冲突（`9302f2a`）**：移除外部 AndroidX NuGet，改用 `Mono.Android` 内置 `Android.Provider.DocumentsContract`；
  - **`osx-x64` 交叉发布校验边界（`04e3549`）**：在 ARM64 `macos-latest` runner 上改为校验 Mach-O 架构头、关键产物完整性与 `WorkshopVault.Cli.deps.json` 目标/版本元数据，不再直接用本机 ARM64 `dotnet` 执行 x64 程序集；
  - **CI 低配并发环回超时（`2d51a10`）**：将 `EngineTests.cs` 中 `CdnTiming` 环回 socket 测试超时提升至 `30s`，消除 4 核 CI runner 高并发抢占导致的误判取消。
- **全绿闭环验证**：`v0.2.0`（提交 `2d51a10`，GitHub Actions Run [`#53316815274`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53316815274)）**7/7 作业全部绿灯通过**（`win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-arm64` + 交叉 `osx-x64`、`build-android` APK 及 `release`），全部 14 项资产与 SHA-256 校验已正式上线发布。

当前**零未解决的 CI 或代码问题**。

---

## 3. 待实机 / 实网验证边界

以下均为需要真实物理主机、系统密钥环守护进程或真实 Steam 账号凭据的外部环境边界（CI 7 目标构建/打包与 687/687 离线自动化测试均已通过）：

- 原生 macOS（APFS / HFS+）卷 `statfs` + `pathconf` 探测与真实 macOS Keychain（`security -i`）交互；
- 真实 Linux Secret Service 守护进程（`secret-tool`）与 ext4 文件系统实测（`linux-x64` 与 `linux-arm64`）；
- 原生 Windows ARM64（`win-arm64`）WPF 桌面渲染与单文件启动核验（`windows-11-arm` CI 冒烟与全套测试已通过）；
- 真实 Android 11+ 真机端到端验证（`build-android` CI Release APK 已于 `v0.2.0` Run `#53316815274` 绿灯产出 `WorkshopVault-android.apk` 38,560,378 B；真机侧待核验 AndroidKeyStore AES-256-GCM 凭据保存/恢复/清除、Bionic `LegacyDownloader` 断点续传、应用私有目录原始修改时间保留、SAF `ACTION_OPEN_DOCUMENT_TREE` 共享目录导出及 M3 深色/浅色视觉布局）；
- 真实 Steam 账号登录态（QR / Steam Guard / DPAPI / 私有物品 / 跨账号切换）端到端实网验证（手工验证命令见 [`docs/HANDOVER.md`](./HANDOVER.md) 第 5.1 节）。
