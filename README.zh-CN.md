# WorkshopVault

[英文版](README.md) | [简体中文](README.zh-CN.md) | [工程交接文档](docs/HANDOVER.md) | [已知问题](docs/KNOWN_ISSUES.md) | [审计台账](docs/AUDIT_LOG.md)

WorkshopVault（`v0.2.0`）是一款基于 `.NET 10` 的独立 Steam 创意工坊历史版本浏览、差异对比与高速下载工具。项目提供 Windows 单文件双模式可执行程序（`WorkshopVault.exe`，纯 WPF **M3 设计规范**桌面界面 + CLI）、跨平台无头 CLI（`WorkshopVault.Cli`）以及 Android **`.NET 10 MAUI` M3 设计规范**客户端（`WorkshopVault.Mobile`），核心下载引擎抽离并通用化自 RimArcho 的 Steam 连接器引擎（RSC）。

> [!WARNING]
> **AI 辅助创作提醒**
>
> 本仓库的大部分内容——包括通用化 SteamKit2 下载引擎、鉴权与会话状态机、WPF M3 桌面界面、跨平台 CLI、Android MAUI 客户端、自动化测试套件及文档——均由 AI 助手（**Antigravity** 与 **Codex**）在人类指导下协作编写并经过多轮独立审查完成。
>
> - [第 5 轮修复](docs/HANDOVER.md#72-round-5)的全部 7 项问题、[第 1–4 轮独立审查](docs/HANDOVER.md#73-review-round-1)检出的全部确认问题，以及 5 项边界问题（`R5F-H01`～`R5F-M02`）均已修复并归档于[审计台账](docs/AUDIT_LOG.md)。
> - 本机 Windows 发布版离线测试 **687/687** 全部零警告通过（核心库 568 项 + 桌面应用 79 项 + CLI 7 项 + 移动端核心 33 项）。此前已完成桌面布局的合成数据实拍视觉核验，以及针对真实 Steam 创意工坊的**匿名态实网端到端测试**（覆盖历史拉取、日志搜索、版本对比、增量复用下载、本地校验、百项以上大型合集、批量并发下载及旧版 `file_url` UGC 下载）。
> - **以下场景仍需在真实主机与设备上人工验证：登录态端到端流程（真实 Steam 账号、邮箱/手机动态令牌、DPAPI 凭据持久化以及私有或好友可见物品）、原生 macOS APFS/HFS+ 钥匙串与 Linux 密钥服务守护进程，以及 Android 11+ 真机验证（Android 密钥库、SAF 导出与 M3 界面渲染）。**
> - 使用前请自行审阅源码、核对发布包 SHA-256 校验值，并自行评估 Steam 账号凭据与下载产物的安全风险。

## 核心特性

- **全 Steam 创意工坊通用**：通过 `GetDetails` 自动识别任意创意工坊游戏的 `consumer_appid` 与对应工坊分卷，支持合集批量下载，并兼容旧版非分卷 `file_url` UGC 物品（支持绑定原始与最终 URL 摘要的 `If-Range` 断点续传、分片完整性校验与防止 HTTPS 降级重定向）。
- **高速 RSC 下载引擎**：内置 CM 节点缓存（`DirectoryCache`）、仅限 HTTPS 的 CDN 延迟评分节点池（`CdnPool`）、按需获取的 CDN 认证令牌（`ServerAccess`）、4–24 自适应分片并发窗口（`TransferWindow`）、匿名态单飞 LRU 缓存（`PublicCache`）、独占锁隔离的 `.partial` 断点续传（`PartialStore`）、本地目录增量分片复用，以及 SHA-1 完整性校验与路径穿越/符号链接防护（`FileMaterializer`）。
- **完整更新历史与严格清单钉死**：全量分页拉取 `GetChangeHistory`，内置 SHA-256 封装校验的本地历史缓存（`<数据目录>/history`）、BBCode 剥离、本地全文检索与 JSON 导出；下载与校验严格钉死指定 `manifest_id`，绝不静默回退到最新版。
- **双版本差异对比**：对比任意两个历史清单的新增、修改、删除文件数量与预计增量下载体积，支持按路径筛选。
- **默认保留历史版本原始修改时间**：下载文件、`.workshopvault-meta.json` 侧车元数据文件与物品子目录默认保留创意工坊历史版本的原始修改时间（工坊分卷优先使用版本 `UpdatedAt`，回退至 UTC 的 `DepotManifest.CreationTime`；旧版 `file_url` 优先使用 HTTP `Last-Modified`，回退至 `TimeUpdated`），全程采用基于文件句柄且拒绝符号链接的安全写入。可在设置中开关，或通过 CLI `--preserve-timestamps` / `--no-preserve-timestamps` 覆盖。在 Android 端，应用私有目录内的下载文件会保留原始修改时间；经 SAF 导出至共享目录的文件因系统只读限制（`COLUMN_LAST_MODIFIED`）采用导出时间。
- **Windows WPF M3 桌面界面**：单文件双模式 `WorkshopVault.exe`（无参数启动或传入 `--gui` / `-g`）提供 Windows 11 原生深色标题栏、左侧 M3 导航栏、顶部胶囊搜索框、主从分栏历史与更新日志阅读器、版本对比视图、合集批量视图、色调卡片式下载队列以及设置与关于窗口。
- **跨平台无头 CLI**：除 Windows 双模式 `WorkshopVault.exe`（`win-x64` / `win-arm64`）外，无 WPF 依赖的 `WorkshopVault.Cli`（`.NET 10`）支持 Windows、Linux（`linux-x64` / `linux-arm64`）与 macOS（`osx-arm64` / `osx-x64`），并提供面向脚本自动化的 `--json` 与 `--ndjson` 输出模式。
- **Android `.NET 10 MAUI` M3 客户端**：`src/WorkshopVault.Mobile/`（`WorkshopVault.Mobile.sln`、`net10.0-android`、`UseMaterial3=true`）与纯 `.NET 10` 共享核心 `src/WorkshopVault.Mobile.Core/` 提供 5 页签 M3 底部导航、深钴蓝深色/浅色主题、硬件级 Android 密钥库（AES-256-GCM）凭据存储、Android 11+ 分区存储应用私有目录下载，以及免外部存储权限的 SAF 共享目录流式导出。
- **匿名优先与完整 Steam 登录态**：默认匿名访问；可选手机扫码（QR）或账号密码配合 Steam 安全验证（邮箱验证码、TOTP 动态口令、手机端确认），凭据持久化交由各平台原生密钥存储托管（不可用时默认安全失败，绝不落盘明文）。登录态覆盖全部命令（`details`、`collection`、`history`、`compare`、`download`、`verify`），掉线后绝不静默降级为匿名。

## 下载安装

全部 7 个目标平台的预编译构建产物与 `.sha256` 校验文件均发布于 [**GitHub 发布页**](https://github.com/Zhu555o/WorkshopVault/releases)：

| 平台 | 目标架构 | 构建产物 | 说明 |
| --- | --- | --- | --- |
| Windows | `win-x64` | `WorkshopVault.exe` | 单文件自包含桌面界面 + CLI |
| Windows | `win-arm64` | `WorkshopVault-win-arm64.exe` | 单文件自包含桌面界面 + CLI |
| Linux | `linux-x64` / `linux-arm64` | `workshopvault-cli-linux-{x64,arm64}.tar.gz` | 无头 CLI（需安装 `.NET 10` 运行时） |
| macOS | `osx-arm64` / `osx-x64` | `workshopvault-cli-osx-{arm64,x64}.tar.gz` | 无头 CLI（需安装 `.NET 10` 运行时） |
| Android | `net10.0-android` | `WorkshopVault-android.apk` | `.NET 10 MAUI` M3 客户端 APK |

## 桌面端与移动端界面

### Windows 桌面端

双击运行 `WorkshopVault.exe`（或执行 `WorkshopVault.exe --gui`）：

1. **历史版本**：粘贴任意创意工坊链接、数字 ID 或合集链接即可查询；支持搜索本地缓存历史、拉取完整更新历史、阅读去除 BBCode 后的更新说明、多选批量下载、对比选中的两个版本以及校验本地目录。
2. **版本对比**：选择或粘贴任意两个清单 ID（支持一键交换），查看新增、修改、删除文件清单与预计增量体积。
3. **合集批量**：粘贴合集链接或 ID，浏览全部子项、一键跳转至单品历史版本，或批量下载选中项。
4. **下载队列**：通过独立 M3 色调卡片实时展示任务阶段、进度条、下载速度与增量复用节省的字节数；支持打开输出目录、失败重试与取消任务。
5. **设置与关于**：配置默认输出目录、支持实时预览的文件夹命名模板（`{id}`、`{title}`、`{manifest}`、`{date}`、`{appid}` 及 `/` 子目录）、并发数与安全上限、增量复用基准目录、网络代理、`.workshopvault-meta.json` 侧车元数据文件开关、修改时间保留开关、缓存清理、内置许可证声明及仓库链接。

### Android 移动端

`.NET 10 MAUI` 客户端（`WorkshopVault.Mobile`）采用一致的 5 页签底部导航（**历史版本**、**版本对比**、**合集批量**、**下载队列**、**设置与关于**）与深钴蓝深色/浅色 M3 主题。下载文件先写入应用私有目录（保留历史版本原始修改时间），随后可通过 Android 存储访问框架（SAF）流式导出到用户选定的任意共享目录。

## 快速开始与 CLI 参考

> **提示（Windows `WinExe` 子系统特性）**：为避免双击时弹出黑色控制台窗口，`WorkshopVault.exe` 采用 Windows 图形界面子系统。在 `cmd.exe` 或 `PowerShell` 中直接调用时，若未重定向/管道捕获输出或显式等待进程结束，终端会立即返回且不更新 `%ERRORLEVEL%`/`$LASTEXITCODE`：
> - `PowerShell`：`WorkshopVault.exe status --json | Out-String` 或 `$p = Start-Process .\WorkshopVault.exe -ArgumentList 'verify ...' -Wait -PassThru; $p.ExitCode`
> - `cmd.exe`：`start /wait "" WorkshopVault.exe status --json > status.json`（随后检查 `%ERRORLEVEL%`）
>
> 若希望脚本直接捕获精确退出码，可直接调用 `WorkshopVault.Cli`（`WorkshopVault.Cli` 拒绝 `--gui` 并返回退出码 `2`）。

```powershell
# 查看本地状态、版本、帮助与许可证声明（无需联网）
WorkshopVault.exe status
WorkshopVault.exe status --json
WorkshopVault.exe --version
WorkshopVault.exe --licenses
WorkshopVault.exe --help download

# 登录 Steam（可选；允许匿名访问的公开工坊物品无需登录）
WorkshopVault.exe login --qr --remember
WorkshopVault.exe login --username <user> --remember
WorkshopVault.exe logout

# 查询详情、拉取完整历史与检索本地缓存日志
WorkshopVault.exe details 2009463077
WorkshopVault.exe history 2009463077 --all --json > history.json
WorkshopVault.exe search 2009463077 "1.6" --from 2025-01-01

# 下载最新版或指定历史清单
WorkshopVault.exe download 2009463077 --latest --out D:\Mods
WorkshopVault.exe download 2009463077 --manifest 1234567890123456789 --template "{appid}/{id}-{title}-{manifest}" --basis D:\ExistingMod
WorkshopVault.exe download 2009463077 --index 2 --no-preserve-timestamps --ndjson

# 版本差异对比、本地目录校验与合集批量下载
WorkshopVault.exe compare 2009463077 --base 1111111111111111111 --target 2222222222222222222 --max-paths 200
WorkshopVault.exe verify 2009463077 --manifest 2222222222222222222 --dir D:\Mods\2009463077-2222222222222222222 --check-extra
WorkshopVault.exe collection https://steamcommunity.com/sharedfiles/filedetails/?id=123456789 --download --out D:\Collection
```

### 全局选项

`--json`、`--ndjson`、`--account`、`--anonymous`、`--proxy <url>`、`--data-dir <dir>`、`--max-gb <n>`（默认 `64`）、`--licenses`、`--version`、`--help`。

### 退出码

| 退出码 | 含义 |
| ---: | --- |
| `0` | 成功 |
| `1` | 未预期错误 |
| `2` | 参数或用法错误 |
| `3` | 需要登录、凭据过期或无权访问 |
| `4` | 物品或清单不存在 / 已被清理 |
| `5` | 校验不匹配或完整性失败 |
| `6` | 网络错误、超时或触发限流 |
| `130` | 已取消 |

### 数据与设置目录

| 平台 | 默认目录 |
| --- | --- |
| Windows | `%LOCALAPPDATA%\WorkshopVault` |
| Linux | `$XDG_DATA_HOME/WorkshopVault`（须为绝对路径），否则回退至 `~/.local/share/WorkshopVault` |
| macOS | `~/Library/Application Support/WorkshopVault` |
| Android | 应用私有目录 `Context.FilesDir/WorkshopVault`（下载产物位于应用私有下载目录） |

`settings.json` 始终保存在各平台默认数据目录中。`--data-dir` 仅隔离本次命令的缓存、历史与已保存登录凭据作用域。运行 `WorkshopVault.Cli status --json` 可查看当前生效的 `dataDirectory` 与 `settingsPath`。

## 构建、测试与发布

### 环境要求

- **`.NET 10` SDK**：可在 Windows、Linux 与 macOS 上构建 `WorkshopVault.Core`、`WorkshopVault.Cli` 并运行跨平台测试套件。
- **Windows**：用于构建 WPF 桌面应用（`WorkshopVault.App`）、运行桌面端测试以及编译完整 `WorkshopVault.sln`。
- **`maui-android` 工作负载 + JDK 21**：用于通过独立的 `WorkshopVault.Mobile.sln` 构建 Android APK（与主解决方案分离，避免未安装移动端工作负载的桌面或 Linux/macOS 环境构建失败）。

### 一键全量验收

运行 [`scripts/verify.ps1`](scripts/verify.ps1) 可自动清除当前会话的代理环境变量、执行调试版与发布版零警告构建、运行全量测试套件、执行 CLI 合规冒烟测试（`--version`、`--licenses`、`--gui`）、校验 [`.github/workflows/ci.yml`](.github/workflows/ci.yml) 是否存在重复键、执行 `git diff --check`，并核查仓内 Markdown 相对链接与英文文档纯度：

```powershell
pwsh -NoProfile -File scripts/verify.ps1
```

### 手动构建、测试与发布

运行测试前请先清除 `http_proxy` / `https_proxy` 环境变量，避免干扰本地环回 HTTP 测试。Windows 平台全套门禁共 **687/687** 项测试（4 个测试套件：核心库 **568** 项 + 桌面应用 **79** 项 + CLI **7** 项 + 移动端核心 **33** 项）：

```powershell
# Windows：调试版与发布版零警告构建 + 全部 687 项测试
dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false -p:TreatWarningsAsErrors=true
Remove-Item Env:http_proxy, Env:https_proxy, Env:HTTP_PROXY, Env:HTTPS_PROXY -ErrorAction SilentlyContinue
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.App.Tests/WorkshopVault.App.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release --no-build
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release --no-build
```

```sh
# Linux / macOS：构建无头 CLI 并运行核心库、CLI 与移动端核心测试
dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
dotnet test tests/WorkshopVault.Tests/WorkshopVault.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Cli.Tests/WorkshopVault.Cli.Tests.csproj -c Release
dotnet test tests/WorkshopVault.Mobile.Tests/WorkshopVault.Mobile.Tests.csproj -c Release
```

```powershell
# 发布 Windows 单文件自包含可执行程序 -> dist\WorkshopVault.exe（亦支持 -r win-arm64）
dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist

# 发布跨平台无头 CLI（框架依赖型；亦支持 linux-arm64 / osx-x64）
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r linux-x64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false -o dist-cli
dotnet publish src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release -r osx-arm64 --no-self-contained -p:DebugType=none -p:DebugSymbols=false -o dist-cli

# 构建 Android .NET 10 MAUI 发布版 APK（需安装 maui-android 工作负载与 JDK 21；见 WorkshopVault.Mobile.sln）
dotnet build src/WorkshopVault.Mobile/WorkshopVault.Mobile.csproj -c Release -f net10.0-android -p:AndroidPackageFormat=apk -p:TreatWarningsAsErrors=true
```

## 架构概览

| 路径 | 职责 |
| --- | --- |
| `src/WorkshopVault.Core/` | 纯 `.NET 10` 核心库：Steam 会话管理、CM/CDN 下载引擎、旧版 UGC 下载器、本地历史缓存、字符大小写折叠规范化与跨平台 `Auth/` 凭据存储 |
| `src/WorkshopVault.App/` | `net10.0-windows` 单文件桌面宿主：WPF M3 界面 + CLI 入口（其中的 `Cli/`、`Services/` 与 `Settings/` 保持纯 `.NET 10` 兼容，并由 `WorkshopVault.Cli` 与 `WorkshopVault.Mobile.Core` 共享链接） |
| `src/WorkshopVault.Cli/` | 面向 Windows、Linux 与 macOS 的跨平台无头 `.NET 10` CLI 入口 |
| `src/WorkshopVault.Mobile.Core/` | 纯 `.NET 10` 移动端共享核心（Android 密钥库凭据封装、SAF 流式导出服务、异步视图模型与内置许可证提供器），收录于 `WorkshopVault.sln` |
| `src/WorkshopVault.Mobile/` | Android `.NET 10 MAUI`（`net10.0-android`、`UseMaterial3=true`）客户端及平台桥接实现，独立收录于 `WorkshopVault.Mobile.sln` |
| `tests/` | 四套测试项目：`WorkshopVault.Tests`（568 项）、`WorkshopVault.App.Tests`（79 项）、`WorkshopVault.Cli.Tests`（7 项）与 `WorkshopVault.Mobile.Tests`（33 项） |
| `docs/` | 工程文档：[架构不变量](docs/INVARIANTS.md)、[工程交接文档](docs/HANDOVER.md)、[已知问题](docs/KNOWN_ISSUES.md)与[审计台账](docs/AUDIT_LOG.md) |

## 平台支持与安全说明

- **会话代次绑定**：清单请求、工坊分卷解密密钥、CDN 认证令牌与分片下载共享同一条 Steam 连接租约；已退役会话无法借用新连接发包，断线后也不会将已登录会话静默降级为匿名。
- **默认安全失败的凭据存储**：密码、令牌与密钥绝不经由命令行参数传递，也不写入日志。执行 `login --remember` 时，后端会在请求密码或扫码前预检存储；遇到不可读记录时阻止覆盖，需由用户执行 `logout` 显式清理。
  - **Windows（DPAPI 当前用户作用域）**：校验路径中的目录链接是否指向可访问目录；登出时若路径不可访问、目标为目录或重解析点则直接报错，仅在确认文件不存在时视为空存储。
  - **Linux（密钥服务 `secret-tool`）**：严格保留路径原始拼写；查询结果须为合法 UTF-8 且含尾部空白不超过 65,536 字节；自动清理须核对凭据并匹配唯一完整属性块（同时匹配服务与账号）；显式登出可在标准输出截断时清除超大条目，前提是搜索已确认匹配且标准错误流在 132,096 字节捕获上限内仅包含完整元数据。
  - **macOS（钥匙串 `/usr/bin/security`）**：解析目录链接后经 `statfs` 与 `pathconf` 检测卷规则——区分大小写的卷仅做 NFC 规范化，不区分大小写的 APFS 使用完整大小写折叠与 NFC，不区分大小写的 HFS+ 与未知文件系统一律默认安全失败。等价拼写共享 `steam-login-v2-*` 键、锁与单向迁移标记，迁移完成后永久禁止回读旧版 `steam-login-v1-*` 键。
  - **Android（Android 密钥库）**：采用硬件级 AES-256-GCM 加密与关联数据绑定、兄弟锁文件互斥、默认安全失败的 `IPlatformCredentialStore` 工厂注册，并禁用系统备份与明文网络流量。
- **旧版 UGC 文件名与强标签校验**：清理后的文件名在检查保留内部名时会执行兼容分解与完整大小写折叠（同时剔除可忽略与控制字符）；与 `.workshopvault-meta.json` 或 `.wv-` 前缀冲突时统一改写为 `item-{publishedFileId}.bin`。仅 ASCII 强 `ETag` 可用于 `If-Range` 续传，非 ASCII 标签强制全量重下。
- **Windows 控制台句柄清理**：双模式宿主在关闭任何替代句柄前会核对全部三个标准流，仅在全部替代句柄安全关闭后才释放附加控制台。

完整并发、文件系统与安全不变量请参阅[架构不变量文档](docs/INVARIANTS.md)。

## 贡献者与致谢

- **[Zhu555o](https://github.com/Zhu555o)** — 项目负责人、产品方向、许可协议与版本发布。
- **Antigravity** — AI 联合创作者与多智能体工程协作（RSC 下载引擎抽离与通用化重构、鉴权与会话状态机、跨平台凭据存储与无头 CLI、WPF M3 桌面界面重绘、Android MAUI 架构、CI/CD 矩阵、自动化测试套件、匿名态实网端到端验证及文档编写）。
- **Codex** — AI 贡献者与独立对抗代码审查（多轮独立只读审计、根因前移加固修复、跨平台凭据存储与字符大小写折叠隔离、控制台句柄与会话代次绑定修复及回归测试扩展）。
- **上游与第三方致谢**：
  - **Touman Lin** — 原 [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector) Steam 连接器（`connector/`，MIT 许可证），原声明完整保留于 [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt)。
  - **SteamKit2 贡献者** — [SteamKit2 3.5.0](https://github.com/SteamRE/SteamKit)（LGPL 2.1）。
  - **`QRCoder`**、**`protobuf-net`**、**`ZstdSharp.Port`** 及 **`.NET` / WPF / `.NET MAUI`** 社区贡献者。

## 许可证与合规说明（含 LGPL 2.1 重链接）

WorkshopVault 采用 **`MITNC-1.1`** 许可证（附带防捕获条款的 MIT 源码可用协议，标识符 `SPDX-License-Identifier: LicenseRef-MITNC-1.1`，全文见 [`LICENSE`](LICENSE)）。该协议不属于开源促进会定义的开源许可证：除 `LICENSE` 第 2 节定义的受限方外，向所有个人与组织授予类 MIT 使用权限，并保留文本与数据挖掘权利（含欧盟指令 2019/790 第 4(3) 条）。

派生自 [RimArcho](https://github.com/ToumanLin/RimArcho/tree/master/connector)（`connector/`）的部分继续保留上游 **MIT 许可证**与版权声明（版权所有 2026 Touman Lin），详见 [`notices/rimarcho-mit.txt`](notices/rimarcho-mit.txt)。全部内置第三方许可声明见 [`notices/sources.txt`](notices/sources.txt)，或运行 `WorkshopVault.exe --licenses` 查看。

### LGPL 2.1 重链接说明

**SteamKit2 3.5.0** 采用 **LGPL 2.1** 协议，在 `src/WorkshopVault.Core/WorkshopVault.Core.csproj` 中以未修改依赖包形式引用。依据 LGPL 2.1，你可以自行将 WorkshopVault 重新构建或重链接到修改版或替代版 `SteamKit2` 库：

1. 编译面向 `net10.0` 且兼容公开 API 的替代 `SteamKit2` 程序集。
2. 在 `src/WorkshopVault.Core/WorkshopVault.Core.csproj` 中，将 `<PackageReference Include="SteamKit2" Version="3.5.0" />` 替换为 `<Reference Include="SteamKit2"><HintPath>path\to\SteamKit2.dll</HintPath></Reference>`（或指向包含替代版本的本地包源）。
3. 按需重新构建或发布目标入口：
   - Windows 单文件可执行程序内置 `SteamKit2`，修改引用后需重新发布：
     ```powershell
     dotnet publish src/WorkshopVault.App/WorkshopVault.App.csproj -c Release -r win-x64 -o dist
     ```
   - 框架依赖型构建将 `SteamKit2` 保留为独立程序集，按需重新构建对应入口即可：
     ```powershell
     dotnet build src/WorkshopVault.App/WorkshopVault.App.csproj -c Release
     dotnet build src/WorkshopVault.Cli/WorkshopVault.Cli.csproj -c Release
     ```
