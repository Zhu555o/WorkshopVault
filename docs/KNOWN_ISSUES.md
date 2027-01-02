# WorkshopVault 遗留问题台账与待验证边界（`docs/KNOWN_ISSUES.md`）

> **更新日期**：2027-01-02 | **状态**：`r5-review-07` 全部 5 项代码审查遗留问题均已修复并归档；当前仅保留待实机/实网手工验证边界与 2 项待确认的 CI 日志观测记录。
>
> 历次审计中**已修复并配回归测试**的完整技术细节归档在 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md)。

---

## 1. `r5-review-07` 遗留问题收口状态（5 / 5 已修复并归档）

此前记录的 5 项 `r5-review-07` 边界问题均已于提交 `3e72af2` 完成 Shift Left 根因修复并补充回归测试（详见 [`docs/AUDIT_LOG.md`](./AUDIT_LOG.md) §2.8 与 [`docs/INVARIANTS.md`](./INVARIANTS.md)）：

| ID | 级别 | 位置 | 状态 | 修复摘要与回归测试 |
| :--- | :--- | :--- | :--- | :--- |
| **R5F-H01** | HIGH | `WorkshopVaultClient.cs`、`Engine/VersionResolver.cs` | **已修复（已归档）** | `EnsureLoggedInAndAcquireSessionAsync` 将 `SessionLease` 前置至 `GetDetails` 之前并贯穿全部公开 Steam 操作与 `VersionResolver`；新增 `SessionLeaseRegressionTests.cs`（20 项回归，断言代次 B 零发包）。 |
| **R5F-H02** | HIGH | `UnicodeCaseFolding.cs`、`OutputNaming.cs`、`Engine/LegacyDownloader.cs` | **已修复（已归档）** | `FoldForReservedNameComparison` / `IsReservedInternalFileName` 剔除 HFS+/C0/C1/`Default_Ignorable_Code_Point`/`Format`/`Control` 码位并拦截 `.workshopvault-meta.json`、`.wv-` 及空/`.`/`..` 别名。 |
| **R5F-H03** | HIGH | `Auth/PlatformCredentialStores.cs` | **已修复（已归档）** | 新增 Darwin 64 位 `statfs`（`statfs` / `statfs$INODE64`）卷类型探测：区分大小写 APFS/HFS+ 仅 NFC、不区分大小写 APFS 完整折叠、不区分大小写 HFS+ 与未知文件系统一律 Fail-Closed。 |
| **R5F-M01** | MEDIUM | `Auth/PlatformCredentialStores.cs` | **已修复（已归档）** | Linux `ForgetMatching`（`requireUnique`）强制要求显式匹配的 `attribute.service` 与 `attribute.account`，禁止以 `attribute.application` 替代。 |
| **R5F-M02** | MEDIUM | `OutputNaming.cs`、`Engine/LegacyDownloader.cs` | **已修复（已归档）** | `SanitizeSegment` 按 `Rune` 边界限制 `<= 255` UTF-8 字节且 `maxLength` 切片不切裂 UTF-16 代理对；`BuildPartialFileName` 在自然控制名将超 255 字节时切换至 `.wv-legacy-h-{id}-{sha256}.partial`（`<= 111` B）；`LegacyHardeningRegressionTests.cs`（112 项回归覆盖 H02/M02）。 |

当前**无未修复的代码审查已知缺陷**。

---

## 2. CI 观测附注（待认证 `gh` 核查日志）

- **观测到的 `3e72af2` 6 目标 CI Run #6 部分失败（待查日志）**：
  - **Run**：GitHub Actions Run #6（[`53254728589`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53254728589)，提交 `3e72af2`，分支 `main`）：
    - `Build, Test & Publish (win-x64)`（`windows-latest`，Job `164919863163`）：**SUCCESS**
    - `Build, Test & Publish (win-arm64)`（`windows-11-arm`，Job `164919862981`）：**SUCCESS**
    - `Build, Test & Publish CLI (linux-arm64)`（`ubuntu-24.04-arm`，Job `164919863250`）：**SUCCESS**
    - `Build, Test & Publish CLI (linux-x64)`（`ubuntu-latest`，Job `164919863318`）：**FAILURE**（Step 6 `Run cross-platform tests (Release)` 退出码 `1`）
    - `Build, Test & Publish CLI (osx-arm64)`（`macos-latest`，Job `164919863213`）：**FAILURE**（Step 6 `Run cross-platform tests (Release)` 退出码 `1`）
    - `Create GitHub Release`（Job `164920587146`）：`skipped`（非 Tag 触发）
  - **待办核查**：公开 REST API 无法下载原始步骤日志或 TRX 工件（HTTP `403`）。在认证 `gh` 后执行以下命令确认具体失败用例：
    ```powershell
    gh run view 53254728589 --job 164919863318 --log-failed
    gh run view 53254728589 --job 164919863213 --log-failed
    ```
- **观测到的 `015cc82` macOS CI Run #5 偶发失败（待查日志）**：
  - **Run / Job**：GitHub Actions Run #5（[`53173919575`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53173919575)，提交 `015cc82`，分支 `main`）中 `Build, Test & Publish CLI (osx-arm64)`（`macos-latest`，Job [`164662046968`](https://github.com/Zhu555o/WorkshopVault/actions/runs/53173919575/job/164662046968)）在 Step 6 `Run cross-platform tests (Release)` 以退出码 `1` 失败（同次运行中 `windows-latest` 与 `ubuntu-latest` 均成功）。
  - **上下文判断**：`015cc82` 仅修改文档、`.gitattributes` 与 `scripts/verify.ps1`（零 `src/` 与 `tests/` 源码改动），而前序提交 `b4978ec` 在 20 分钟前的 Run #3（`main`）与 Run #4（`v0.1.1`）两次均在 `macos-latest` 上全量通过，大概率为 macOS runner 上的偶发测试抖动（flake）。
  - **待办核查**：未认证 GitHub REST API 无法下载原始日志或 TRX 压缩包（返回 HTTP `403`）。在重新登录 GitHub CLI（`gh auth login` 或重连插件认证）后执行以下命令核查具体失败用例，并结合最新 `main`（`fce3b34`）7 目标 CI 矩阵的运行结果复验：
    ```powershell
    gh run view 53173919575 --job 164662046968 --log-failed
    ```

---

## 3. 待实机 / 实网验证边界

- 原生 macOS（APFS / HFS+）卷 `statfs` + `pathconf` 探测与真实 macOS Keychain（`security -i`）交互；
- 真实 Linux Secret Service 守护进程（`secret-tool`）与 ext4 文件系统实测（x64 与 `linux-arm64`）；
- 原生 Windows ARM64（`win-arm64`）WPF 桌面渲染与单文件启动核验（除 `windows-11-arm` CI 冒烟外）；
- Android `.NET 10 MAUI`（`net10.0-android`）CI `build-android` APK 打包与真实 Android 11+ 真机端到端验证（AndroidKeyStore AES-256-GCM 凭据保存/恢复/清除、Bionic `LegacyDownloader` 断点续传、应用私有目录原始修改时间保留与 SAF `ACTION_OPEN_DOCUMENT_TREE` 共享目录导出、M3 深色/浅色视觉布局）；
- 真实 Steam 账号登录态（QR / Steam Guard / DPAPI / 私有物品 / 跨账号切换）端到端实网验证（手工验证命令见 [`docs/HANDOVER.md`](./HANDOVER.md) 第 5.1 节）。
