# WorkshopVault Engineering Guardrails (`AGENTS.md`)

## Shift Left 工程防错原则

> 遵循 Shift Left 原则，每当我纠正你的错误或你主动发现问题时，不要仅仅修复当前问题，还要分析错误产生的根本原因，将纠错机制前置到工作流程中，优先通过架构设计、数据结构和类型约束消除错误，其次通过自动化测试、静态检查和前置校验拦截错误，再考虑将经验沉淀至 AGENTS.md 或 Skill，在避免过度工程化的前提下，建立能够长期生效、重复执行且可验证的防错机制，尽可能避免同类错误再次发生。

落实顺序（由强到弱）：
1. **架构与类型约束**：让非法状态在编译期或对象边界上不可表达（如单向代次、强类型校验器、句柄归属封装、Fail-Closed 分类器）。
2. **自动化测试与静态门禁**：每个已修复根因必须配可复现的回归测试；构建与发布门禁必须保持 0 警告、0 错误。
3. **规则沉淀**：仅将跨模块反复生效、无法完全靠类型系统表达的工程约束写入本文件，避免冗长与过度工程化。

---

## 核心工程红线（来自多轮独立审计与回归）

### 1. 架构与类型防错优先（Architecture & Type Constraints）
- **单向不可变代次隔离**：每次 Steam CM 建连独占 `SteamClient`、`CallbackManager` 与回调泵。租约绑定代次、SteamClient、Depot 缓存、CDN 认证和下载客户端。发起清单请求、取密钥或刷新令牌前先确认当前代次，禁止从旧租约读取可变的全局客户端。所有会话回调与延迟凭据写入/撤销必须核验订阅时绑定的连接代次（`_sessionGeneration`），同一代次在已确认凭据写入未完成前即使发生断连也不得丢弃明确撤销（`Revoked`）。
- **结构化断点元数据**：`.partial.meta` v3 绑定 `publishedFileId`、原始与最终 URL 的 SHA-256、已写入字节数与内容 SHA-256、已知总长度及唯一校验器。拒绝旧版、畸形或不匹配的记录，禁止保存明文 URL 或签名参数。
- **Fail-Closed 分类器**：未知或本地化错误（如 macOS Keychain 退出码 44 的非已知“未找到”文本、非 OK 的 `PublishedFileDetails.ResultCode`、登录态掉线）一律按失败处理，**绝不**误判为“不存在”、跳过显式删除失败或静默降级为匿名。

### 2. 并发、生命周期与句柄安全
- **严禁阻塞 SteamKit2 单线程回调泵**：`HandleLoggedOn` / `HandleLoggedOff` 必须先完成在途状态通知，将系统密钥环读写与外部子进程清理交给后台线程执行，避免回调泵死锁或超时。
- **严禁持锁触发外部回调**：绝不在持有 `_sessionSync` 等内部锁时调用 `CancellationTokenSource.Cancel()`，防止用户注册的抛错或重入回调中断清理流程或引发死锁。
- **幂等释放与串行化**：`DisposeAsync` 必须幂等、与连接锁串行化，并对回调异常隔离以确保最终状态与底层连接彻底退休；在 `ExecuteDepotJobsAsync`、`RunDownloadTaskAsync`、`CliRunner.RunAsync` 等跨下载取消隔离边界，仅在 `when (ct.IsCancellationRequested)` 时将 `OperationCanceledException` 认定为本次取消。超时转换和后台任务故障观测保留各自的处理条件。
- **原生句柄显式归属**：`Process`、`CONIN$`/`CONOUT$` 控制台句柄与文件锁句柄必须具备唯一所有者；所有控制台替代句柄作为一个集合处理。先尝试恢复，再复核全部三个标准表项。任何槽仍引用的值或恢复失败的句柄必须保留。回滚读取返回 `INVALID_HANDLE_VALUE` 时禁止关闭整个集合。初始化失败时复用同一恢复逻辑，禁止刷新未确认可用的流。仅当本次新附加控制台且所有替代句柄均已确认解绑且成功关闭时，才调用 `FreeConsole()`。

### 3. 文件系统与断点续传原子性
- **目录与文件归属**：逐级拒绝链接和重解析点（macOS 仅规范化已知系统别名）。非续传独占新建随机 `.tmp`，续传持有常驻 `.partial.lock`，等待有界且可取消。Windows 从卷根到目标目录逐级以 `FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES`（`0x81`）和 `FileShare.ReadWrite` 打开并保持句柄，禁止重命名，最后按文件句柄发布。Unix 逐级 `openat`，使用 `O_NOFOLLOW` 和协作式 `flock`，在 `renameat` 前复核路径绑定（Linux `/proc/self/fd`、macOS `F_GETPATH`）。要求输出目录可信，Unix 路径复核与改名分属两次操作，无法阻止恶意进程在间隙改名。禁止直接依赖 libc 的 `stat` 结构布局。
- **保留内部文件名**：旧版下载从建议名称或 URL 取名后，仅对最终清理过的文件名生成 NFKD、完整 Unicode 折叠及 NFC 比较键，检查 `.workshopvault-meta.json` 和 `.wv-` 前缀。命中时统一改为 `item-{publishedFileId}.bin`。
- **先失效再写入**：仅 `200 OK` 可全量替换，先检查长度上限。截断、追加前必须确认旧记录已删除或确实不存在，超限、校验器不可用或元数据写入失败时同样须失效，删除失败立即报错。仅对可验证的中断传输保存断点。
- **统一校验与发布**：仅向已记录的最终 URL 发送 `Range`。有 ETag 时仅允许可序列化的 ASCII 强标签（引号内为 `0x21..0x7E` 且排除 `0x22`），响应与旧断点共用检查，无 ETag 才允许严格 HTTP-date 且 `Date - Last-Modified >= 1s`。续传须匹配同一校验器与总长。`206` 和 `416` 的 `Content-Range` 只接受单条原始值，重复或语法错误立即失败。`206` 逐段校验字节范围及实收长度，有界补齐。`416` 仅接受 `bytes */N`。所有路径发布前都须在同一个独占写入句柄上复核实际长度。

### 4. 凭据与隐私零泄露
- **严禁命令行传参泄露**：密码、Refresh Token 与动态账号标识绝不写入进程 `argv`；Linux `secret-tool` 与 macOS `security -i` 仅经 `stdin` 传递并在使用后清零敏感缓冲区。
- **严守辅助工具 stdin 上限**：macOS `security -i` 单行（含转义与换行）严格 `< 4095` UTF-8 字节；Linux `secret-tool store` 载荷严格 `<= 8191` UTF-8 字节；交互式 `--remember` 在提示前读取一次可用性已验证的凭据快照，保存时在锁内与该快照比较。DPAPI 严格读取和显式登出仅在确认不存在时返回空结果。目录占位、凭据路径为重解析点、锁或路径访问失败时，登出须报 `IoError`。遇到重解析点祖先须跟随链接打开目标句柄并确认是目录。后端不可用时 Fail-Closed，绝不明文落盘。
- **macOS 迁移单向生效**：当前键使用 `steam-login-v2-`，按物理路径逐段查询父卷。区分大小写时仅用 NFC，否则先 NFD，再完整折叠 Unicode C+F 并转为 NFC。等价目录共用 v2 键、锁和迁移标记。原始拼写旧键保留 `steam-login-v1-`。私有标记（Unix `0600`）在锁内原子更新，仅接受不同于当前键的合法 v1 键，损坏或不可读须报错。迁移后永久禁止回退。`ForgetMatching` 逐项核对内容，匹配旧键须先登记再删除。显式登出重试全部待清理键，仅在确认删除或不存在后移出集合，保留标记。
- **Linux 查询与删除**：路径键保留原始拼写。`lookup` 严格验证 UTF-8，含末尾空白最多 65,536 字节。两种删除均要求搜索退出码 0、`stderr` 完整且仅含已知元数据，为空时才解析 `stdout`。显式登出允许因凭据过大而截断 `stdout`，前提是仍能确认匹配且 `stderr` 未超过 132,096 字节。比较删除须凭据匹配且 `search --all` 仅有一个完整且服务与账号均匹配的属性块。路径头或标签不能证明唯一，重复、冲突、缺失或多余的块均拒绝，无法确认时报 `IoError`，禁止调用 `clear`。所有操作共用同一组属性，`clear` 必须退出码 0 且错误流为空、未截断。
- **受控异常诊断**：凭据辅助进程失败（含 `stderr` 截断、读取凭据内容时 `stdout` 截断、退出码为 0 但带异常 `stderr`）必须映射到固定受控错误类别，禁止把可能含密文或多行续行的原始 `stderr`/`stdout` 透传到异常消息。

---

## 前置验证清单（Verification Gates）

提交或宣称修复完成前，必须逐项验证通过：
1. **构建门禁**：`dotnet build WorkshopVault.sln -c Debug -m:1 -nodeReuse:false` 与 `dotnet build WorkshopVault.sln -c Release -m:1 -nodeReuse:false` 均为 **0 警告、0 错误**。
2. **全套测试门禁**：清除代理环境变量（`http_proxy`/`https_proxy`/`HTTP_PROXY`/`HTTPS_PROXY`）后逐项目运行 `dotnet test <项目> -c Release --no-build`，**100% 通过**，且每个新修根因都有对应回归用例。
3. **CLI 合规与入口校验**：`WorkshopVault.Cli --version` 返回精确版本、`--licenses` 包含全部 **13 项**许可证/声明标记且 `stderr` 为空、`--gui` 返回退出码 `2`。
4. **CI 与文档同步**：`.github/workflows/ci.yml` 通过 YAML 严格解析并拒绝重复键，`git diff --check` 无错误。Windows 工作区在 `core.autocrlf=true` 时逐字节核对改动的文本文件及新增文件均为 CRLF，无孤立 CR 或 LF。若测试数量或核心不变量变更，同步更新 `README.md`、`README.zh-CN.md`、`docs/HANDOVER.md` 与本文件。

2027-01-02，Round 5 与 Review Rounds 1–4 的修复已完成，本地门禁全部通过，可提交。Windows Release 446/446（Core 362 + App 77 + CLI 7），Ubuntu 24.04 WSL 使用 Linux .NET 10.0.16 复测 Release Core 362/362。平台专属测试有条件执行。卷探测、密钥环和 Steam 重连使用替身，原生 APFS、真实密钥环与 Steam 登录态实网验证仍待实机执行。

---

## 审查与验证准则（Reviewer / Verifier Gate）

仅适用于独立审查与验证代理——在给出 `APPROVED`、提出任何修改建议、或判定一项缺陷成立/驳回之前，必须先反问自己：

> 你对自己的建议有十足的把握吗？你愿意为这些决定冒生命危险吗？

- **零猜测结论**：每一条缺陷判定、修复建议与“通过”结论，都必须基于源码、上游规范或实际运行/复现证据，禁止凭感觉放行或编造误报。
- **不放过边界**：仅靠单元测试全绿不足以签发 `APPROVED`；对并发、文件系统、凭据安全与协议边界必须独立核验实际行为。
