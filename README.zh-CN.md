# WorkshopVault

[English](README.md) | [简体中文](README.zh-CN.md) | [工程交接文档 (`docs/HANDOVER.md`)](docs/HANDOVER.md) | [未修复遗留问题 (`docs/KNOWN_ISSUES.md`)](docs/KNOWN_ISSUES.md) | [已修复审计台账 (`docs/AUDIT_LOG.md`)](docs/AUDIT_LOG.md)

面向全 Steam 创意工坊的独立历史版本浏览、差异对比与高速下载工具。基于 `.NET 10`，提供 Windows 单文件双模式可执行程序（`WorkshopVault.exe`，纯 WPF **Material Design 3** 桌面界面 + CLI）、跨平台无头 CLI（`WorkshopVault.Cli`）与 Android **`.NET 10 MAUI` Material Design 3** 客户端（`WorkshopVault.Mobile`）；核心引擎抽离并通用化自 RimArcho Steam Connector（RSC）。

> [!WARNING]
> **AI 创作警告（AI-Generated Content Notice）**
>
> 本项目的大部分代码与文档（包括通用化 SteamKit2 引擎重构、鉴权与会话状态机、纯 WPF Material Design 3 桌面界面、CLI、自动化测试套件及文档）由人工智能助手 **Antigravity**（Google DeepMind / Gemini 多智能体协作）与 **Codex**（OpenAI Codex / GPT-6.3-Astra）在人类指导下编写与多轮独立审查完成。
>
> - [Round 5](docs/HANDOVER.md#72-round-5) 的 7 项修复（R5-H01 至 R5-L03）、[独立审查第 1–4 轮](docs/HANDOVER.md#73-review-round-1)检出的全部确认问题及 `r5-review-07` 全部 5 项边界问题（`R5F-H01`～`R5F-M02`）均已修复并归档于 [docs/AUDIT_LOG.md](docs/AUDIT_LOG.md)。
> - Windows Release 离线测试 **687/687** 通过（Core 568 + App 79 + CLI 7 + Mobile.Core 33）。此前桌面界面已通过合成数据实拍视觉核验，且已完成真实 Steam 创意工坊的**匿名态实网端到端验证**（覆盖 Harmony 历史/搜索/对比/增量复用下载/校验、100+ 项大型合集、批量并发下载及旧版 `file_url` UGC 下载）。
> - **登录态端到端验证（真实 Steam 账号、Steam Guard、DPAPI 持久化及私有/好友可见物品）、原生 APFS 与 Linux/macOS 密钥守护进程实机验证以及 Android 11+ 真机验证（AndroidKeyStore、SAF 导出、M3 渲染）仍需使用真实账号与设备人工执行。**
> - 使用前请自行审阅源码、核对 Release 的 SHA-256 校验值，并自行评估 Steam 账号凭据与下载产物的安全风险。

## 核心特性

- **全 Steam 创意工坊通用**：通过 `GetDetails` 自动识别任意游戏的 `consumer_appid` 与对应 `workshopdepot`，解除 RimWorld 专属限制，支持合集批量解析与旧版非 Depot `file_url` 物品下载（含绑定原始与最终 URL 摘要的 `If-Range` 续传、断点内容校验与防 `https → http` 重定向降级）。旧版下载仅在检查保留名时对清理后的文件名做 Unicode 兼容分解和完整大小写折叠。命中 `.workshopvault-meta.json` 或 `.wv-` 前缀时改用 `item-{publishedFileId}.bin`，其余保留清理后的拼写。仅 ASCII 强 ETag 可用于 `If-Range`，非 ASCII 标签触发全量重下。
- **高速 RSC 下载引擎**：CM 节点缓存（`DirectoryCache`）、HTTPS-only CDN 延迟评分选路（`CdnPool`）、懒加载 CDN Auth Token（`ServerAccess`）、自适应 4–24 分片并发窗口（`TransferWindow`）、匿名态单飞 LRU 缓存（`PublicCache`）、独占锁隔离的 `.partial` 断点续传（`PartialStore`）、已有目录增量 Chunk 复用，以及 SHA-1 校验与路径穿越/符号链接防护（`FileMaterializer`）。
- **完整更新历史与严格 Manifest 钉死**：全量分页拉取 `GetChangeHistory`，内置 SHA-256 校验本地历史缓存（`<数据目录>/history`）、BBCode 剥离、即时搜索与 JSON 导出；下载与校验严格钉死指定 `manifest_id`，绝不静默回退到最新版。
- 清单请求、Depot 密钥、CDN 认证与下载绑定同一 Steam 连接。旧会话失效后，后续请求不会借用新连接。
- **双版本差异对比（Diff）**：对比任意两个历史 Manifest 的新增 / 修改 / 删除文件清单与预计增量体积，支持路径筛选。
- **跨平台纯 CLI**：除 Windows 双模式 `WorkshopVault.exe`（`win-x64` / `win-arm64`）外，无 WPF 依赖的 `net10.0` 项目 `src/WorkshopVault.Cli/`（`WorkshopVault.Cli`）支持 Windows DPAPI、Linux（`linux-x64` / `linux-arm64`，Secret Service `secret-tool`）与 macOS（`osx-arm64` / `osx-x64`，Keychain `/usr/bin/security`）。
- **默认保留历史版本原始修改时间**：下载文件、`.workshopvault-meta.json` 侧车与目录默认保留创意工坊历史版本的原始修改时间（Depot 优先使用版本 `UpdatedAt`，回退 `DepotManifest.CreationTime`；旧版 `file_url` 优先使用 HTTP `Last-Modified`，回退 `TimeUpdated`），采用基于文件句柄且拒绝符号链接/重解析点的安全写入；可在设置中开关或通过 CLI `--preserve-timestamps` / `--no-preserve-timestamps` 覆盖。Android 端应用私有目录保留原始修改时间，经 SAF 导出至共享目录的文件受系统只读限制使用导出时间。
- **Android `.NET 10 MAUI` Material Design 3 客户端**：`src/WorkshopVault.Mobile/`（`WorkshopVault.Mobile.sln`、`net10.0-android`、`UseMaterial3=true`）与纯 `net10.0` 共享核心 `src/WorkshopVault.Mobile.Core/` 提供 5 页签 Material Design 3 底部导航（历史 / 对比 / 合集 / 队列 / 设置与关于）、硬件 Android Keystore（AES-256-GCM）Fail-Closed 凭据存储、Android 11+ 分区存储应用私有目录下载以及免外部存储权限的 SAF（Storage Access Framework）共享目录流式导出。
- **匿名优先 + 完整 Steam 登录态**：默认匿名访问；可选手机扫码（QR）或账密 + Steam Guard（邮箱验证码 / 手机令牌 / 手机端确认），使用原生系统凭据存储（Windows DPAPI `CurrentUser` / Linux Secret Service / macOS Keychain，不可用时 fail-closed 绝不落盘明文）。登录态覆盖全部操作（`details` / `collection` / `history` / `compare` / `download` / `verify`），掉线后绝不静默降级为匿名。
- 使用 `login --remember` 时，当前后端会在输入密码或扫码前检查凭据存储。无法读取的记录会阻止覆盖，可用 `logout` 显式清除。
  - **Windows** 检查 DPAPI 路径中的目录链接是否指向可访问的目录。登出时仅在确认凭据不存在时报告无记录。路径不可访问、凭据位置被目录或重解析点占用时均报错。
  - **Linux** 保留路径原始拼写。查询结果必须是有效 UTF-8，含尾部空白最多 65,536 字节。自动删除须核对凭据并通过 `secret-tool search --all` 确认恰好一个完整属性块，服务与账号均须匹配。显式登出会清除所有匹配的已解锁条目。即使凭据内容过大导致标准输出截断，只要搜索确认匹配，且标准错误流在 132,096 字节的捕获上限内仅含完整元数据，仍可清除。
  - **macOS** 解析目录链接后逐段按父卷规则处理。区分大小写时仅用 NFC，忽略大小写时使用完整 Unicode 大小写折叠和 NFC。等价拼写共用 `steam-login-v2-*` 键、锁与迁移标记。迁移后私有标记永久禁止回读旧键。删除前只登记原始拼写的 `steam-login-v1-*` 旧键，清理失败可通过其他别名登出重试。
- Windows 控制台清理时先核对全部三个标准流，读取失败时保留替代句柄。只有全部替代句柄都已安全关闭，程序才会释放本次附加的控制台。
- **单文件双模式运行**：
  - **Material Design 3 桌面 GUI**（无参数双击或 `--gui` / `-g`）：Windows 11 原生深色标题栏、左侧 M3 Navigation Rail、顶部胶囊搜索栏、Hero Assist Chips 摘要卡、主从分栏历史与日志阅读器、版本对比、合集批量与卡片化下载队列。
  - **CLI 命令行**（带任意子命令）：支持 `--json` 与 `--ndjson` 机器可读输出，便于脚本自动化。

## 下载使用

前往 [**GitHub Releases**](https://github.com/Zhu555o/WorkshopVault/releases) 下载 Windows 单文件自包含可执行程序（`WorkshopVault.exe`、`WorkshopVault-win-arm64.exe` 及 `.sha256`）、跨平台框架依赖 CLI 压缩包（`workshopvault-cli-{linux-x64,linux-arm64,osx-arm64,osx-x64}.tar.gz` 及 `.sha256`，需安装 .NET 10 运行时），以及 Android Material Design 3 安装包（`WorkshopVault-android.apk` 及 `.sha256`）。

## 桌面端 GUI

直接双击运行 `WorkshopVault.exe`（或执行 `WorkshopVault.exe --gui`）：

1. **历史版本**：粘贴任意创意工坊链接、数字 ID 或合集链接即可查询；支持搜索更新日志、拉取全部历史、阅读去除 BBCode 后的完整说明、多选批量下载、对比选中的 2 个版本以及校验本地目录。
2. **版本对比**：选择或粘贴任意两个 Manifest ID（支持一键交换）查看新增/修改/删除文件与预计增量大小。
3. **合集批量**：粘贴合集链接或 ID，查看全部子项，一键跳转某项的历史版本或批量下载选中项最新版。
4. **下载队列**：独立 M3 Tonal 任务卡片实时展示阶段、进度条、下载速度与增量复用省流量；支持打开输出目录、失败重试与取消任务。
5. **设置与关于**：配置默认输出目录、文件夹命名模板（支持 `{id}`、`{title}`、`{manifest}`、`{date}`、`{appid}` 与 `/` 子目录，带实时预览）、并发数与安全上限、增量复用基准目录、网络代理、`.workshopvault-meta.json` 侧车开关、清理缓存、内置许可证查看器及含 GitHub 仓库链接的「关于」页。

## 数据与设置

两个入口使用相同的默认数据目录。

| 平台 | 默认目录 |
| --- | --- |
| Windows | `%LOCALAPPDATA%\WorkshopVault` |
| Linux | `$XDG_DATA_HOME/WorkshopVault`，变量未设置或路径非绝对路径时使用 `~/.local/share/WorkshopVault` |
| macOS | `~/Library/Application Support/WorkshopVault` |

`settings.json` 始终保存在默认目录。`--data-dir` 可为本次命令指定缓存、历史及登录凭据的作用范围。运行 `WorkshopVault.Cli status --json` 可查看 `dataDirectory` 和 `settingsPath`。

## CLI 命令行用法

> **提示（Windows `WinExe` 特性）**：为保证双击时不弹出黑框，`WorkshopVault.exe` 使用了 GUI 子系统。在 `cmd.exe` 或 PowerShell 中直接调用时，除非重定向/管道捕获输出或显式等待，否则终端会立即返回且不更新 `%ERRORLEVEL%`/`$LASTEXITCODE`：
> - PowerShell：`WorkshopVault.exe status --json | Out-String` 或 `$p = Start-Process .\WorkshopVault.exe -ArgumentList 'verify ...' -Wait -PassThru; $p.ExitCode`
> - `cmd.exe`：`start /wait "" WorkshopVault.exe status --json > status.json`（随后检查 `%ERRORLEVEL%`）

```powershell
# 查看状态、版本、帮助与许可证（无需联网）
WorkshopVault.exe status
WorkshopVault.exe status --json
WorkshopVault.exe --version
WorkshopVault.exe --licenses
WorkshopVault.exe --help download

# 登录 Steam（可选；公开允许匿名下载的工坊物品无需登录）
WorkshopVault.exe login --qr --remember
WorkshopVault.exe login --username <user> --remember
WorkshopVault.exe logout

# 查询详情、完整历史与日志检索
WorkshopVault.exe details 2009463077
WorkshopVault.exe history 2009463077 --all --json > history.json
WorkshopVault.exe search 2009463077 "1.6" --from 2025-01-01

# 下载最新版或指定历史 Manifest
WorkshopVault.exe download 2009463077 --latest --out D:\Mods
WorkshopVault.exe download 2009463077 --manifest 1234567890123456789 --template "{appid}/{id}-{title}-{manifest}" --basis D:\ExistingMod
WorkshopVault.exe download 2009463077 --index 2 --no-preserve-timestamps --ndjson

# 版本差异对比、本地校验与合集批量下载
WorkshopVault.exe compare 2009463077 --base 1111111111111111111 --target 2222222222222222222 --max-paths 200
WorkshopVault.exe verify 2009463077 --manifest 2222222222222222222 --dir D:\Mods\2009463077-2222222222222222222 --check-extra
WorkshopVault.exe collection https://steamcommunity.com/sharedfiles/filedetails/?id=123456789 --download --out D:\Collection
```

### 全局参数

`--json`、`--ndjson`、`--account`、`--anonymous`、`--proxy <url>`、`--data-dir <dir>`、`--max-gb <n>`。

### 退出码

| 退出码 | 含义 |
| ---: | --- |
| `0` | 成功 |
| `1` | 未预期错误 |
| `2` | 参数或用法错误 |
| `3` | 需要登录、凭据过期或无权访问 |
| `4` | 物品或 Manifest 不存在 / 已被清理 |
| `5` | 校验不匹配或完整性失败 |
| `6` | 网络错误、超时或触发限流 |
| `130` | 已取消 |

## 从源码构建、测试与打包

安装 **.NET 10 SDK** 后，可在 Windows、Linux 或 macOS 上构建纯 CLI 并运行 Core 和 CLI 测试。WPF 桌面应用、App 测试和完整解决方案需要 Windows。桌面单文件发布目标为 Windows x64。

```sh
dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release
```

```powershell
# 构建并运行全部 687 项测试（Core 568 + App 79 + CLI 7 + Mobile 33）
dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release --no-build

# 发布单文件自包含 Release 可执行文件 -> dist\WorkshopVault.exe（亦支持 -r win-arm64）
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist

# 发布跨平台纯 CLI（framework-dependent；亦支持 linux-arm64 / osx-x64）
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-x64 --no-self-contained
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r osx-arm64 --no-self-contained

# 构建 Android .NET 10 MAUI Material Design 3 Release APK（需安装 maui-android 工作负载与 JDK 21；见 WorkshopVault.Mobile.sln）
dotnet build src/WorkshopVault.Mobile/WorkshopVault.Mobile.csproj -c Release -f net10.0-android -p:AndroidPackageFormat=apk -p:TreatWarningsAsErrors=true
```

更多架构说明、并发不变量、离线打包技巧与维护交接信息请参阅 [docs/HANDOVER.md](docs/HANDOVER.md)。

## 贡献者与致谢

- **[Zhu555o](https://github.com/Zhu555o)** — 项目负责人、产品决策、协议选择与版本发布。
- **Antigravity（Google DeepMind AI 助手）** — AI 联合创作者与多智能体工程协作（RSC 下载引擎抽离与通用化重构、Steam 鉴权与会话状态机、跨平台凭据后端与纯 CLI、纯 WPF Material Design 3 界面重绘、CI/CD 工作流、初版测试套件、匿名态实网 E2E 与多轮独立代码及视觉审查、协同编排与文档编写）。
- **Codex（OpenAI Codex / GPT-6.3-Astra）** — AI 贡献者与独立代码审查（多轮独立只读对抗审查、Round 5 与 Review Rounds 1–4 全部 Shift Left 加固修复、跨平台凭据存储与 Unicode 17.0 大小写折叠隔离、控制台句柄与 Steam 代次绑定修复及回归测试扩展至 446 项）。
- **上游与第三方致谢**：
  - **Touman Lin** — 原 [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector) Steam Connector（`connector/`，MIT 许可证），原声明完整保留于 [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt)。
  - **SteamKit2 贡献者** — [SteamKit2 3.5.0](https://github.com/SteamRE/SteamKit)（GNU LGPL 2.1）。
  - **QRCoder**、**protobuf-net**、**ZstdSharp.Port** 及 **.NET / WPF** 社区贡献者。

## 许可证与 LGPL 2.1 重链接说明

WorkshopVault 采用 **MIT + No Capture License（`MITNC-1.1`）**（`SPDX-License-Identifier: LicenseRef-MITNC-1.1`，全文见 [`LICENSE`](LICENSE)）。该协议属于源码可用协议（非 OSI 开源许可证）：向除 `LICENSE` 第 2 节定义的 Excluded Party 以外的所有人授予类 MIT 许可，并保留文本与数据挖掘权利（含欧盟指令 2019/790 第 4(3) 条）。

派生自 [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector)（`connector/`）的部分继续保留原 **MIT 许可证** 与版权声明（`Copyright (c) 2026 Touman Lin`），详见 [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt)。全部内置许可与第三方声明见 [`notices/sources.txt`](notices/sources.txt)（或运行 `WorkshopVault.exe --licenses` 查看）。

**SteamKit2 3.5.0** 采用 **GNU LGPL 2.1** 协议，在 `src/WorkshopVault.Core/WorkshopVault.Core.csproj` 中作为未修改的 NuGet 依赖引用。根据 LGPL 2.1，你可以自行将 WorkshopVault 重新构建或重链接到修改版/替代版 SteamKit2：

1. 编译适配 `net10.0` 且兼容公开 API 的替代 `SteamKit2` 程序集。
2. 在 `src/WorkshopVault.Core/WorkshopVault.Core.csproj` 中，将 `<PackageReference Include="SteamKit2" Version="3.5.0" />` 替换为 `<Reference Include="SteamKit2"><HintPath>path\to\SteamKit2.dll</HintPath></Reference>`（或指向包含替代版本的本地 NuGet 源）。
3. Windows 单文件可执行程序内置 SteamKit2。修改引用后，请重新构建并发布。
   ```powershell
   dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist
   ```
   框架依赖构建保留独立的 SteamKit2 程序集，可按需构建对应入口。
   ```powershell
   dotnet build src/WorkshopVault.App/WorkshopVault.App.csproj -c Release
   dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
   ```
