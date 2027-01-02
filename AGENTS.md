# WorkshopVault 项目导航（AGENTS.md）

面向全 Steam 创意工坊的历史版本浏览、差异对比与高速下载工具（`.NET 10` / `SteamKit2 3.5.0`），同时提供 Windows WPF 桌面端、跨平台无头 CLI 与 Android `.NET 10 MAUI` Material Design 3 移动端。本文件独立自包含，中文工作流优先使用中文沟通与编写规则。

## 目录导航

| 路径 | 职责 |
| :--- | :--- |
| `src/WorkshopVault.Core/` | 纯 `net10.0` 核心库：Steam 会话、CM/CDN 调度、历史索引、`Auth/`（跨平台凭据与 `IPlatformCredentialStore` 钩子）、`Engine/`（Depot 与旧版 UGC 下载） |
| `src/WorkshopVault.App/` | `net10.0-windows` 单文件 `WinExe`：WPF（Material Design 3）+ CLI 双模式宿主 |
| `src/WorkshopVault.Cli/` | 跨平台无头 `net10.0` CLI 入口（Linux / macOS / Windows，拒绝 `--gui` 并返回退出码 `2`） |
| `src/WorkshopVault.Mobile.Core/` | 纯 `net10.0` 移动端共享核心：`AndroidKeystoreCredentialStore`、`SafExportService`、异步 ViewModels 与内置许可证提供器 |
| `src/WorkshopVault.Mobile/` | Android `.NET 10 MAUI`（`net10.0-android`、`UseMaterial3=true`）客户端与 AndroidKeyStore/SAF 平台桥接（独立于 `WorkshopVault.Mobile.sln`） |
| `tests/` | 四个测试套件：`WorkshopVault.Tests`（Core）、`WorkshopVault.App.Tests`、`WorkshopVault.Cli.Tests`、`WorkshopVault.Mobile.Tests` |
| `notices/` & `LICENSE` | `MITNC-1.1` 与上游许可声明，编译期作为 `EmbeddedResource` 嵌入产物供 `--licenses` 及移动端许可证页输出 |
| `scripts/verify.ps1` | 仓内一键验收脚本（清代理、Debug/Release 零警告构建、全量测试、CLI 合规冒烟、YAML 重复键、`git diff --check` 与 Markdown 文档链接/语种校验） |
| `docs/` | 架构不变量、工程交接与审计台账（按需阅读，见下方路由表） |

## 隐性架构边界（源码浏览不易发现）

- **跨项目源码共享**：`WorkshopVault.Cli.csproj` 通过 `<Compile Include>` 链接 `WorkshopVault.App` 下的纯 `net10.0` 源码（`Cli/`、`Services/`、`Settings/`），`WorkshopVault.Mobile.Core.csproj` 链接其中的 `Services/` 与 `Settings/`。这三个目录保持纯 `net10.0` 兼容，引入 WPF 或 Windows 专属 API 会破坏跨平台 CLI 与移动端核心构建。
- **主/移动端解决方案分离**：`WorkshopVault.Mobile.Core` 与 `WorkshopVault.Mobile.Tests` 收录于 `WorkshopVault.sln`（共 8 个项目）随全平台门禁一起构建测试；`WorkshopVault.Mobile.csproj`（`net10.0-android`）仅收录于 `WorkshopVault.Mobile.sln`（共 4 个项目），避免未安装 `maui-android` 工作负载的桌面/Linux/macOS 构建失败。
- **WinExe 退出码行为**：`WorkshopVault.exe` 是 Windows GUI 子系统程序，在 PowerShell 管道中会折叠非零退出码为 `1`；冒烟校验使用 `Start-Process -Wait -PassThru` 或直接测 `WorkshopVault.Cli`。
- **数据目录与设置分离**：`settings.json` 固定位于各平台默认数据目录；`--data-dir` 仅隔离缓存、历史与凭据作用域。
- **历史版本修改时间保留**：`PreserveTimestamps` 默认开启（CLI 支持 `--preserve-timestamps` / `--no-preserve-timestamps` 按次覆盖），经已打开 `SafeFileHandle` 与自底向上无符号链接目录遍历写入，受限文件系统降级不中断下载；Android 仅应用私有目录保留原始时间，SAF 共享目录导出受只读 `COLUMN_LAST_MODIFIED` 限制使用导出时间。
- **行尾与环回测试环境**：文本行尾由 `.gitattributes` 自动规范；本地环回 HTTP 测试受代理环境变量影响，运行测试前先清除当前会话的 `http_proxy`/`https_proxy`/`HTTP_PROXY`/`HTTPS_PROXY`。
- **许可嵌入同步**：修改依赖或上游声明时，保持 `LICENSE`、`notices/*.txt` 与 `--licenses` 全部合规标记一致。

## 工程工作原则（Shift Left）

- **根因前移**：修复问题时先定位根因，优先通过架构、类型、静态检查或回归测试防止复发，仅在无法机器约束时补充简短规则。
- **假设证伪**：同一假设下连续两次修复失败时，先写明共同假设并用可区分原因的观测或测试验证，再继续修改。
- **最小自洽改动**：改动前先查现有复用实现；保持变更聚焦、缩小可变状态范围、减少无意义转发层，避免为假想需求过度抽象。

## 高危红线（机器拦不住的判断边界）

1. **凭据与隐私零暴露**：密码、Token、密钥与辅助进程原始输出绝不写入 `argv`、日志、报错或仓库，`secret-tool` / `security -i` 仅经 `stdin` 传密并映射受控错误类，因为命令历史、进程参数与诊断原文极易泄露密文且难以撤回。
2. **安全与鉴权边界一律 Fail-Closed**：登录态掉线、系统密钥环不可用、不匹配的历史 `manifest_id` 或未知错误码直接失败，因为静默降级为匿名、明文落盘或回退版本会绕过用户授权并破坏数据完整性。
3. **不可逆破坏与高危并发边界先守后动**：删除未备份数据或改写共享历史前先确认；SteamKit2 登录/登出回调的密钥环与进程清理交后台线程、释放内部锁后再取消令牌；文件系统操作拒绝符号链接/重解析点且先失效旧断点再写入，因为越界会导致无法恢复的数据覆盖、死锁或会话僵死。
4. **无实证不宣称通过**：任何修复、构建、测试或审查结论都必须基于本次实际运行结果或源码证据，因为推测性放行会掩盖真实回归。
5. **修根因不绕过门禁**：遇到测试或静态门禁失败时修复根因而非禁用检查或放宽断言，因为削弱校验会把故障推迟到发布后。

## 收尾门禁（Closeout Gate）

每次任务收口或版本发布前**必须**完成以下收尾检查（由 `scripts/verify.ps1` 第 7 步与人工复核共同把关）：

1. **全量文档整理与一致性核查**：核查仓内全部 Markdown 文档（`AGENTS.md`、`README.md`、`README.zh-CN.md`、`docs/*.md`、`docs/releases/*.md`），消除过时提交号、旧测试计数、滞后路由描述、失效相对链接与失效锚点。
2. **双语说明严格语种纯度**：`README.md` 与 `docs/releases/*.md` 英文半段必须保持 **0 中文/全角字符**；`README.zh-CN.md` 保持纯简体中文（仅允许通用技术简写如 `AI`/`CLI`/`APK`、必要专有名词及代码块内容，禁止残留英文散文词）。
3. **两段式发版与双语更新日志**：发版严格遵循「先推 `main` 确认全绿 → 再单推 `v*.*.*` 标签」避免触发重复双工作流，且必须在 `docs/releases/<tag>.md` 编写中英双语更新日志供 `.github/workflows/ci.yml` `--notes-file` 自动载入（禁止退化为自动 `Full Changelog`）。
4. **隐私与本机信息脱敏清单**：每次提交与发版前核查文档、源码、测试及提交信息，确保**零泄露**以下敏感项（严禁把真实字面量写入仓内）：
   - 本机用户目录绝对路径（统一改写为 `<user-home>` 等占位符）与 AI 工具临时工作树路径（统一改写为 `<isolated-worktree>`）；
   - 本机开发盘/工作区绝对路径（统一改写为 `<workspace>` 或仓内相对路径）；
   - 真实 Token / API Key / 私钥 / 凭据密文、真实 Steam 账号或真实 SteamID（仅允许合成测试 ID）、真实本机私有代理端口与内网 IP（仅允许通用占位示例）。
   - `scripts/verify.ps1` 第 7 步自动拦截全仓 Markdown 中的本机用户路径与 AI 临时目录路径泄露；公开仓库名与开源许可署名保留不变。
5. **Codex 协作提交署名**：凡有 OpenAI Codex 参与编写或审查的提交，在提交信息末尾附带 `Co-authored-by: Codex <267193182+codex@users.noreply.github.com>`，确保 GitHub 自动关联 `@codex` 贡献者。
6. **模型发现与修复溯源登记（Model Provenance）**：此后每次代码审查、漏洞/缺陷发现、根因修复、CI 故障排查或重要特性落地，收尾时必须在 `docs/AUDIT_LOG.md`（及对应跟踪/交接文档）中显式标注**发现模型**与**修复/实现模型**（如 `Codex / GPT-6.3-Astra xhigh`、`Antigravity / Gemini Neon (High)`、`Antigravity / Claude Opus 5.5 (High)` 等），严禁缺省或臆造，方便后续溯源。

## 历史踩坑与工程经验

1. **Android 依赖最小化防 `NU1608`**：优先用 `Mono.Android` 内置框架 API（如 `Android.Provider.DocumentsContract`），避免引入额外 `Xamarin.AndroidX.*` NuGet 破坏 `.NET MAUI` 锁定的 AndroidX 版本约束。
2. **Unix `fork()` + `flock` 竞态**：持有 `flock(LOCK_EX)` 的发布文件在 `renameat` 成功后必须立即显式 `flock(fd, LOCK_UN)`（`operation = 8`），防止同进程并行 `Process.Start()`/`fork()` 在 `execve()` 前短暂继承内核文件锁导致调用方立即读取时报 `being used by another process`。
3. **macOS `/var` → `/private/var` 真实符号链接**：macOS 临时目录位于 `/var/folders/...`，测试自定义路径前缀探针须双向规范化 `/var`、`/tmp`、`/etc` 与 `/private/...` 别名。
4. **跨架构交叉发布校验边界**：在 ARM64 runner 上交叉发布 `osx-x64` 时不可直接用本机 ARM64 `dotnet` 运行 x64 程序集，应校验 Mach-O 架构头、产物完整性与 `deps.json` 目标/版本元数据。
5. **CI 低配并发超时**：在 4 核 CI runner 并发跑数百项测试时，本地环回 socket 测试须预留充足超时（如 `30s`），避免 JIT/调度抢占误判取消。
6. **移动与安全细节边界**：Keystore 加密必须置入文件锁与 CAS 校验之后（防与 `Forget` 竞态）；Android SAF 写文件固定传 `"application/octet-stream"` 防 `ExternalStorageProvider` 追加 `.txt` 破坏 Mod 文件名；时间比较前先转 UTC 且文件/目录 `mtime` 写入须 fail-safe；UI 匿名态仍需保留显式凭据清除入口（防密文损坏死锁）；`Picker` 不可与 `Entry` 共享非空双向绑定。
7. **沙箱内 `gh` 日志拉取技巧**：Windows 沙箱内用 `gh run view --log-failed` 时将 `LOCALAPPDATA` 指向可写暂存目录即可通过内置插件鉴权直接下载日志，无需绕过沙箱。

## 精确构建、测试与验证命令

```powershell
# 一键全量验收（推荐；清代理、Debug/Release 零警告构建、全量测试、CLI 合规冒烟、YAML 重复键、git diff --check、Markdown 文档卫生校验）
pwsh -NoProfile -File scripts/verify.ps1

# 手动分步命令（Windows 全套；Linux/macOS 将目标替换为 WorkshopVault.Cli 与 Core/Cli/Mobile 测试项目）
dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true

Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release --no-build

# 发布 Windows 单文件自包含产物（dist/WorkshopVault.exe，无 .pdb；亦支持 -r win-arm64）
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist

# 发布跨平台无头 CLI（框架依赖；RID 可选 linux-x64 / linux-arm64 / osx-arm64 / osx-x64）
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-x64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false -o dist-cli

# 构建 Android .NET 10 MAUI Release APK（需已安装 maui-android 工作负载与 JDK 21；若默认 JDK 为更高版本如 JDK 25，请追加 -p:JavaSdkDirectory="<JDK 21 路径>"）
dotnet build src/WorkshopVault.Mobile/WorkshopVault.Mobile.csproj -c Release -f net10.0-android -p:AndroidPackageFormat=apk -p:TreatWarningsAsErrors=true
```

## 按需文档路由（修改对应模块前先读）

| 修改范围 | 先读文档 |
| :--- | :--- |
| Steam 会话代次、`PublicCache`、`LegacyDownloader`、时间戳保留、跨平台凭据、WPF/控制台句柄、Android Bionic/Keystore/SAF/MAUI 及 CI/文档门禁细则 | `docs/INVARIANTS.md` |
| 项目背景、已发布版本（含 `v0.2.0`）、实网 E2E 清单、跨平台演进计划与交接上下文 | `docs/HANDOVER.md` |
| `r5-review-07` 与历史 CI 失败已闭环归档索引（零未决代码/CI 缺陷）及待实机/实网手工验证项 | `docs/KNOWN_ISSUES.md` |
| 历次审计、CI 根因修复、模型溯源与演进里程碑的完整历史台账（含 `v0.2.0` / `2d51a10` 与复盘摘要） | `docs/AUDIT_LOG.md` |
| 各版本中英双语发布说明（如 `docs/releases/v0.2.0.md`，供 `ci.yml` `--notes-file` 自动载入 GitHub Release） | `docs/releases/` |
| CI 矩阵、交叉发布校验、许可标记断言与 Tag 自动发版逻辑 | `.github/workflows/ci.yml` |
