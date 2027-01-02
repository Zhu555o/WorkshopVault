# WorkshopVault 架构与实现不变量（`docs/INVARIANTS.md`）

本文档是 `WorkshopVault` 经过多轮独立代码审查与回归沉淀的模块级技术不变量权威源。修改对应子系统前先核对相关条款，变更行为时同步更新本文档与回归测试。

---

## 1. Steam 会话代次、并发与缓存隔离

涉及文件：`src/WorkshopVault.Core/WorkshopVaultClient.cs`、`Engine/CdnPool.cs`、`Engine/PublicCache.cs`、`Engine/DirectoryCache.cs`、`Engine/VersionResolver.cs`

1. **单向不可变代次与会话租约**：
   - 使用显式 `ConnectionPhase`（`Disconnected` → `Connecting` → `ConnectedAwaitingAuth` → `LoggingOn` → `LoggedOn`）、单向递增的 `_sessionGeneration` 与 `LogOnAttempt` 隔离过期回调。
   - 每次 Steam CM 建连独占 `SteamClient`、`CallbackManager` 与回调泵；四种会话回调与延迟凭据写入/撤销必须在锁内核验订阅时绑定的连接代次（`_sessionGeneration`）。同一代次在已确认凭据写入未完成前，即使发生断连也不得丢弃明确撤销（`Revoked`）。
   - `HandleLoggedOn` 收到 `EResult.OK` 时先清空 `_logOnAttempt = null`；`ConnectAndLoginLockedAsync` 在提交 `_phase = LoggedOn` / `_activeSession` 前后均核验 `_isConnected && _phase == LoggingOn && _sessionGeneration == expectedGeneration`。准备登录、`LogOn` 或延迟保存失败均须断开并重置状态；收到 OK 后在锁内保留本代次确认及待存凭据直至提交或回滚，即使等待已超时回滚也要尝试 `LogOff`。
   - 在途请求由 `SessionLease` 引用计数保活；`SessionHandle` 绑定代次、`SteamClient`、Cell ID、不可变 `IsAnonymous`、Depot 查询缓存、CDN 客户端与匿名缓存，并提供 `CreatePublishedFileService()` 与 `ReadHistoryPageAsync(...)`。
   - **租约前置至 `GetDetails` 之前**：所有公开 Steam 操作（`GetDetailsAsync`、`GetDetailsBatchAsync`、`GetCollectionDetailsAsync`、`GetChangeHistoryPageAsync`、`GetFullChangeHistoryAsync`、`ResolveManifestAsync`、`CompareManifestsAsync`、`DownloadRevisionAsync`/`DownloadBatchAsync`、`VerifyRevisionAsync`）必须在发起 `GetDetails` 前经 `EnsureLoggedInAndAcquireSessionAsync` 原子获取操作级 `SessionLease`，并将同一 `SessionHandle` 贯穿详情分块（每 100 项核验 `EnsureCurrent()`）、`EnsureItemAccessible(details, session.IsAnonymous)` 静态权限校验、历史分页与 Depot/Legacy 传输全链路。
   - `VersionResolver.ReadPageAsync(Func<PublishedFile>, ...)` 先检取消再调用租约绑定的服务工厂（每次分页前执行 `EnsureCurrent()`）；`ExecuteDepotJobsAsync`、`GetDepotContextAsync`（含缓存命中路径）与 `DownloadLegacyItemAsync` 前均核验 `session.EnsureCurrent()`；`AcquireSessionOrThrow` 在 `_sessionSync` 内快照 `_isAnonymous && !_authenticatedSessionLost`。严禁从可变全局 `_steamClient` 或 `_isAnonymous` 读取会话状态。
2. **回调泵非阻塞、锁外取消与防静默降级**：
   - `HandleLoggedOn` / `HandleLoggedOff` 先完成在途状态通知，将系统密钥环读写与外部子进程清理交给后台线程执行，避免阻塞 SteamKit2 单线程回调泵；`DisposeAsync` 必须幂等、与连接锁串行化，并对回调异常隔离（最多等待凭据清理 1.5 秒）。
   - 绝不在持有 `_sessionSync` 等内部锁时调用 `CancellationTokenSource.Cancel()`，防止外部注册回调抛错或重入导致死锁。
   - 登录态掉线/被踢（`LoggedOffCallback`）后置 `_authenticatedSessionLost`，`EnsureLoggedInAsync` 仅允许使用匹配的保存凭据重登或抛出 `RequiresLogin`，绝不静默降级为匿名。
3. **`PublicCache` 跨下载取消隔离**：
   - `PublicCache` 仅在匿名模式启用（登录态禁用）。
   - 单飞共享 chunk 时，owner 取消或抛错不得传染 waiter：waiter `await flight.Value.WaitAsync(ct)` 捕获异常且 `!ct.IsCancellationRequested` 时，先在 `lock (_pending)` 下用 `ReferenceEquals` 驱逐已死的 `flight`（`RemoveFlight`）再回退重试一次。
   - `WorkshopVaultClient.ExecuteDepotJobsAsync`、`MainViewModel.RunDownloadTaskAsync`、`CliRunner.RunAsync` 在跨下载取消隔离边界仅在 `when (ct.IsCancellationRequested)` 时将 `OperationCanceledException` 认定为本次取消；超时转换和后台故障观测保留各自处理条件。
4. **缓存/Token 失败驱逐、批量钉死预取与进度单调性**：
   - `GetOrFetchCachedAsync` 与 `ServerAccess` 透传单次请求 `CancellationToken`（不在构造期捕获首个调用方 `ct`），同步/异步异常或取消时移除失败 `Lazy`。
   - `CreateIndexedLookahead` 按任务索引 `pos` 而非 `PublishedFileId` 建键，避免 `[A@m1, B, A@m2]` 串版本。
   - `ChunkProgressTracker` 保证上报的 `BytesDownloaded` 与 `BytesReused` 均非负且单调不减，二者之和等于已落盘 `bytesWritten`，最终收敛至精确总量。
5. **非 OK `PublishedFileDetails.ResultCode` 与 CM 有限重试**：
   - 非 OK 的 `ResultCode`（如 `9 FileNotFound` / `15 AccessDenied`）按失败处理：`GetCollectionDetailsAsync` 先 `EnsureItemAccessible(details)` 再检查 `!IsCollection` 并过滤非 OK 子项；`CliRunner.RunDetailsAsync` 返回对应退出码 `4`/`3`；`MainViewModel.QueryAsync` 校核 `ResultCode == 1` 后再更新 `CurrentItem`。
   - 仅初始 CM 建连遇可重试瞬态断连/超时（`IsRetryableCmDisconnect`）时通过 `ConnectCmWithRetryLockedAsync` / `ExecuteWithCmRetryAsync` 最多尝试 `MaxCmConnectAttempts = 4` 次，切换不同 `(ProtocolTypes, Host, Port)` 候选（第 3 次优先换协议，旧缓存目录最多刷新一次）。先限时等待上一次主动断开回调再以 `_expectingDisconnect = false` 启动；不重试 `LogOn`、致命鉴权/参数错误或已取消的 `CancellationToken`，且不改动 `_isAnonymous` / `_authenticatedSessionLost`。

---

## 2. 文件系统安全、断点续传与旧版 UGC 下载

涉及文件：`src/WorkshopVault.Core/Engine/PartialStore.cs`、`Engine/FileMaterializer.cs`、`Engine/LegacyDownloader.cs`、`OutputNaming.cs`、`UnicodeCaseFolding.cs`、`WorkshopMetadataSidecar.cs`、`WorkshopModels.cs`

1. **同物品并发下载 `.partial` 独占锁（`PartialStore.cs`）**：
   - 每个进行中的 `.wv-<id>-<guid>.partial` 目录持有兄弟 `.lock`（Windows 为 `FileShare.None` + `DeleteOnClose`）；复用或清理旧 `.partial` 时跳过带锁目录，防止同物品并发下载互删在途文件。
2. **旧版 UGC 判定与严格钉死**：
   - 真实旧版 UGC（如 Portal 2 `68459208`、Skyrim `7375`）同时带非零 `hcontent_file` 与 `file_url`。`WorkshopItemDetails.IsLegacyUgc` 必须校验 `!IsCollection && !string.IsNullOrWhiteSpace(FileUrl) && (!HasDepotManifest || FileUrlMatchesHandle(HContentFile))`（有句柄时仅对 HTTPS URL 按路径段精确匹配 `/ugc/{handle}/`）。
   - `TryValidateLegacyDownload` 仅允许未钉死或匹配 `HContentFile` 的请求走 `LegacyDownloader`，不匹配的历史 `manifest_id` 抛出 `PurgedOrUnavailableManifest`；`CompareManifestsAsync` 与 `VerifyRevisionAsync` 同步拒绝 `details.IsLegacyUgc`；GUI 历史无句柄行不得回退最新版。
3. **目录归属、锁机制与路径安全**：
   - 逐级拒绝符号链接与重解析点（macOS 仅规范化指向 `/private` 的 `/var`、`/tmp`、`/etc` 系统别名；测试自定义路径前缀探针须双向规范化 `/var`、`/tmp`、`/etc` 与 `/private/...` 别名）。
   - Windows 从卷根到目标目录逐级以 `FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES`（`0x81`）、`FileShare.ReadWrite` 和 `OpenReparsePoint | BackupSemantics` 打开并保持目录句柄，阻止建锁/暂存前改名，发布时按文件句柄重命名。
   - Unix 逐段 `openat` + `O_NOFOLLOW` 和协作式 `flock`，在 `renameat` 前经 Linux `/proc/self/fd` 或 macOS `F_GETPATH` 复核路径绑定，不依赖 libc `struct stat` 布局（要求输出目录受可信用户控制）；`Publish` 在 `renameat` 成功后必须立即显式调用 `flock(fd, LOCK_UN)`（`operation = 8`）解锁共享内核打开文件描述，防止同进程并行 `Process.Start()`/`fork()` 子进程在 `execve()` 前短暂继承持有 `LOCK_EX` 导致调用方立即读取时报 `being used by another process`。
   - 非续传独占新建随机 `.wv-legacy-<id>-<guid>.tmp`，不获取共享锁或改动已有断点；续传持有常驻空文件 `.partial.lock`（共享冲突最多重试 100 次，Windows 拒绝访问最多 3 次，间隔 50 ms，支持取消）。
4. **保留内部文件名保护与 UTF-8 255 字节控制名有界化**：
   - `OutputNaming.IsReservedInternalFileName` 经 `UnicodeCaseFolding.FoldForReservedNameComparison` 仅对比较键执行 NFKD、剔除 Apple HFS+ `UCStringCompareData.h`/`FastUnicodeCompare` 可忽略码位（`U+200C..200F`、`U+202A..202E`、`U+206A..206F`、`U+FEFF`）、C0/C1 控制字符、Unicode 17.0 `Default_Ignorable_Code_Point` 及 `Format`/`Control` 类别、Unicode 17.0 C+F 完整折叠与 NFC；拦截 `.workshopvault-meta.json`、`.wv-` 前缀以及剔除后为空/`.`/`..` 的名称并改用 `item-{publishedFileId}.bin`，同时保留普通文件名原拼写。
   - `OutputNaming.SanitizeSegment` 按 `Rune` 边界将单段限制在 `MaxSegmentUtf8Bytes = 255` UTF-8 字节内（不切裂代理对）。`LegacyDownloader.BuildPartialFileName` 在自然派生的 `.partial` / `.partial.meta` / `.partial.lock` 将超过 255 UTF-8 字节（Linux ext4 单段上限）时，确定性切换至独立不碰撞命名 `.wv-legacy-h-{publishedFileId}-{sha256lower}.partial`（最大 `<= 111` ASCII 字节），保持合法 `<= 255` 字节最终文件名不变。
5. **`.partial.meta` v3、先失效再写入与 HTTP 校验器**：
   - `_legacyHttp` 禁用自动重定向，最多手动跟随 5 跳，拒绝 `https → http`。
   - `.partial.meta` v3 绑定 `publishedFileId`、规范化原始与最终 URL 的 SHA-256（去片段）、已写字节数、内容 SHA-256、已知总长及唯一校验器；拒绝旧版/畸形/不匹配记录，不保存明文 URL 或签名参数。
   - 仅 `200 OK` 可全量替换（先校验长度上限）；截断或追加前确认旧元数据已删除或不存在，超限、校验器不可用或元数据写入失败同样失效，删除失败立即报错；仅对可验证中断传输写断点。
   - 仅向已记录的最终 URL 发送 `Range` / `If-Range`。存在 ETag 时仅接受可序列化 ASCII 强标签（引号内 `0x21..0x7E` 且排除 `0x22`），无 ETag 时才允许严格原始 HTTP-date 且 `Date - Last-Modified >= 1s`。
   - `206` 与 `416` 从 `Content.Headers.NonValidated` 仅接受单条原始 `Content-Range`（重复/内部非法空白/溢出即失败）。`206` 逐段核验起点、总长与实收字节数（最多 128 次）；`416` 仅接受 `bytes */N`。所有成功路径在同一独占写入句柄上复核最终长度后再发布。
6. **历史版本原始修改时间保留（默认开启，可关闭）**：
   - `DownloadRequest.PreserveTimestamps` 与 `AppSettings.PreserveTimestamps` 默认均为 `true`（旧版缺少该键的 `settings.json` 自动默认 `true`）；CLI 通过 `--preserve-timestamps` / `--no-preserve-timestamps`（互斥）按次覆盖设置。
   - 仅当时间戳严格大于 `DateTimeOffset.UnixEpoch` 时生效（忽略 `MinValue`/`UnixEpoch`/`default`）：Depot 下载经 `WorkshopVaultClient.ResolveDepotTimestamp` 优先取 `job.Selected.UpdatedAt`，回退 `DepotManifest.CreationTime`（先规范化为 UTC 再比较 `> DateTime.UnixEpoch`）；旧版 `file_url` UGC 经 `LegacyDownloader.ResolveLegacyTimestamp` 优先取完成响应（`200`/`206`/`416`）中从 `Content.Headers.NonValidated` 严格解析的 `Last-Modified`（严禁提前读取会改写原始头的 `headers.LastModified`），回退 `details.TimeUpdated`。
   - 所有文件（含 0 字节空文件、`--basis` 复用文件、旧版 UGC 文件及经 `WorkshopMetadataSidecarStore.WriteAsync` 写入的 `.workshopvault-meta.json` 侧车）均在刷新后通过已打开的 `SafeFileHandle` 调用 `FileMaterializer.TrySetFileLastWriteTimeUtc`（`FileMaterializer` 在 `FileStream(handle, ...)` 释放关闭句柄前设置），不跟随符号链接/重解析点；对受限文件系统或超范围时间戳（`UnauthorizedAccessException` / `IOException` / `PlatformNotSupportedException` / `ArgumentOutOfRangeException`）保持降级而不中断已完成下载或破坏旧版断点，但不吞掉 `ObjectDisposedException`。
   - 目录时间戳经 `FileMaterializer.ApplyDirectoryTimestampsBottomUp` / `TrySetDirectoryLastWriteTimeUtc` 按最深子目录到输出根目录自底向上设置（并在写入 `.workshopvault-meta.json` 后恢复输出目录 mtime）；逐级跳过并拒绝符号链接/重解析点，遇受限文件系统或超范围时间戳时降级不阻断已完成下载；旧版 UGC 在 `UseExactOutputPath == true` 时不修改共享输出目录 mtime。

---

## 3. 跨平台凭据存储与隐私零泄露

涉及文件：`src/WorkshopVault.Core/Auth/CredentialStore.cs`、`Auth/PlatformCredentialStores.cs`

1. **零命令行传参、内存清零与受控诊断**：
   - 密码、Refresh Token 与动态账号标识绝不写入进程 `argv`；Linux `secret-tool` 与 macOS `security -i`（十六进制 `-X`，拒绝 `\r`/`\n`/`\0`）仅经 `stdin` 传递，缓冲区使用 `CryptographicOperations.ZeroMemory` 清零。
   - `CredentialPayloadCodec` 限制载荷 64 KiB、Unix 创建 `0600` 兄弟锁 `.wv-login.lock`，并将所有辅助进程失败（含截断、退出码 0 但带异常 `stderr`）映射到固定受控错误类别，绝不透传原始 `stderr`/`stdout`。
   - 后端守护进程或工具不可用时 Fail-Closed（`Load()` 返回 `null`，`Save()` 抛 `PlatformNotSupported`），绝不明文落盘。
2. **辅助工具字节上限与严格预检/CAS**：
   - macOS `security -i` 单行（含转义与换行）严格 `< 4095` UTF-8 字节；Linux `secret-tool store` 载荷严格 `<= 8191` UTF-8 字节；`lookup` 严格验证 UTF-8，含末尾空白最多 `65,536` 字节；管道截断上限 `132,096` 字节且标记 `StandardOutputTruncated` / `StandardErrorTruncated`。
   - `--remember` 在密码/二维码交互前由实际后端执行一次严格预检快照（`LoadStrict()`），保存时在锁内重读并 CAS 比较；只有确认不存在才允许空快照。
   - Windows DPAPI 遇路径缺失向上查找可访问目录，拒绝普通文件祖先和不可用根目录，重解析点祖先经 `CreateFileW` 跟随确认目录属性（悬空联接不视为缺失）；显式登出遇目录占位、重解析点文件、锁或访问失败均报 `IoError`。
   - CLI 登录结果读取已提交内存 `SessionStatus`，掉线或匿名返回 `NetworkError`（退出码 `6`）。
3. **macOS 卷感知规范化（APFS / HFS+ Fail-Closed）与单向迁移**：
   - 当前键固定 `steam-login-v2-`，按解析后的物理路径逐段同时用 `pathconf(_PC_CASE_SENSITIVE)` 与 Darwin 64 位 `statfs`（`osx-arm64` 调 `statfs`、`osx-x64` 调 `statfs$INODE64`；2,168 字节 `__DARWIN_STRUCT_STATFS64`，偏移 72 长度 16 读取 `f_fstypename`，有限 `EINTR` 重试，严格 NUL 终止可打印 ASCII）查询父卷：
     - 区分大小写 APFS（`apfs`, `1`）与区分大小写 HFS+（`hfs`, `1`）：仅 NFC；
     - 不区分大小写 APFS（`apfs`, `0`）：NFD → Unicode 17.0 C+F 完整折叠 → NFC；
     - 不区分大小写 HFS+（`hfs`, `0`）以及任何未知/未识别/探测失败的文件系统：一律 Fail-Closed（返回 `UnsupportedCredentialStore { ScopeUnavailable = true }`，零 Keychain 辅助进程调用），防止误合并 `Straße`/`STRASSE` 或分裂 `U+200C` 别名。
   - 等价目录共用 v2 键、锁与私有迁移标记（Unix `0600`，锁内原子更新，仅接受 16 位小写十六进制后缀的合法 v1 旧键且不等于当前键）。
   - 原始拼写旧键保留 `steam-login-v1-`。仅在退出码 44、唯一诊断匹配已知缺失文本且无迁移标记时允许回读 v1；一旦迁移生效永久禁止回退。`ForgetMatching` 逐项核对内容，匹配旧键先登记再删除；显式 `Forget` 重试全部待清理键，确认删除或不存在后移出集合并保留标记。
4. **Linux 查询与唯一性删除**：
   - 路径键保留原始拼写；`lookup`、`search --all` 与 `clear` 共用同一组属性。
   - 两种删除均要求搜索退出码 0、`stderr` 未截断且仅含已知元数据（为空时才解析 `stdout`）。显式登出在确认匹配且 `stderr <= 132,096` 字节时允许 `stdout` 因凭据过大截断。
   - `ForgetMatching` 须凭据匹配且 `search --all` 仅有唯一完整且显式包含匹配 `attribute.service` 与 `attribute.account` 的属性块（即使默认服务名为 `WorkshopVault` 也不得以 `attribute.application` 替代缺失的 `attribute.service`；拒绝孤立路径头/标签、缺失/冲突/多块）；无法确认时报 `IoError` 且不调用 `clear`。`clear` 要求退出码 0 且 `stderr` 为空、未截断。

---

## 4. WPF Material Design 3 UI 与控制台宿主

涉及文件：`src/WorkshopVault.App/ConsoleHost.cs`、`ViewModels/MainViewModel.cs`、`ViewModels/Observable.cs`、`Gui/`

1. **Windows 双模式控制台句柄归属（`ConsoleHost.cs`）**：
   - 附加后先确认重定向句柄恢复成功，再分配控制台替代句柄；初始化失败 CLI 返回退出码 `1`，不写诊断、不刷新未确认可用的流。
   - 初始化回滚与正常释放共用同一恢复逻辑：先尝试恢复，再复核 `stdin`/`stdout`/`stderr` 全部三个标准表项；仍被任何槽引用或恢复失败的句柄保留，回滚读取返回 `INVALID_HANDLE_VALUE` 时不关闭整个集合。仅当本次新附加控制台且全部替代句柄均确认解绑并关闭后才调用 `FreeConsole()`。
2. **并发重连、未捕获异常与退出防死锁**：
   - `MainViewModel.EnsureConnectedAsync` 用 `_connectGate` 串行重连并在锁内二次检查 `IsLoggedIn`；非匿名掉线不回退匿名；启动自动登录兜底仅捕获 `AuthExpired | AuthFailed | RequiresLogin`。
   - 所有 `AsyncRelayCommand` 绑定 `onError`；注册 `DispatcherUnhandledException` 与 `TaskScheduler.UnobservedTaskException`；`OnExit` 在后台线程 `Task.Run(...).Wait(5s)` 释放后端，Core 关闭链路保持 `.ConfigureAwait(false)`。
3. **Material Design 3 WPF 模板细节**：
   - `M3OutlinedTextBox` / `PasswordBox` / 可编辑 `ComboBox` 的 `PART_ContentHost` 不加 `Margin="{TemplateBinding Padding}"`（避免水平内边距翻倍）。
   - 键盘焦点环采用零布局偏移 `FocusRing` 叠加层（`M3FilledButton` 与选中态 `M3SwitchCheckBox` 使用 `M3OnPrimaryBrush`）。
   - 垂直 `ScrollBar` 保持 WPF `Track` 原生计算：许可证长文本限定 `SystemParameters.VerticalScrollBarButtonHeightKey = 64`（最小滑块 `32px`），短轨道默认 `32`（最小 `16px`），更新说明行最小高度 `120px`。
   - `SettingsViewModel.TryOpenExternalHttpsUrl` 仅允许无控制字符的 `https://` URL；`LoginDialog` 切换页签时调用 `_vm.CancelActive()`；`AvailableManifestIds.Clear()` 前后快照并恢复 `DiffBaseManifest` / `DiffTargetManifest`；空历史遮罩保留 `Margin="0,40,0,0"`；队列报错横幅采用 2 列 `Grid`（`Auto` + `*`）；左侧导航 4 个 `RadioButton` 不设全局 `GroupName`；最小窗口 `1024×680` 保持 0px 溢出。

---

## 5. Android Bionic `libc`、Android Keystore 凭据、SAF 导出与 `.NET 10 MAUI` Material Design 3

涉及文件：`src/WorkshopVault.Core/WorkshopOptions.cs`、`src/WorkshopVault.Core/Auth/PlatformCredentialStores.cs`、`src/WorkshopVault.Core/Engine/LegacyDownloader.cs`、`src/WorkshopVault.Mobile.Core/`、`src/WorkshopVault.Mobile/`

1. **Android 默认数据目录与 Bionic `libc` 路径安全**：
   - `WorkshopOptions.RegisterAndroidDefaultDataDirectoryProvider` 允许 Android 宿主在启动期注册应用私有数据目录（`Context.FilesDir/WorkshopVault`），未注册时按 `localAppData` → `userProfile` → `tempPath` → `AppContext.BaseDirectory/data` 确定性回退。
   - `LegacyDownloader` Unix 分支在 32 位架构上区分 x86 `O_LARGEFILE`（`0x8000`）与 ARM `O_LARGEFILE`（`0x20000`）；Linux/Android 中间祖先目录使用 `O_PATH`（`0x200000`，绝不泄漏至 macOS）；Android 沙箱受限祖先遇 `EACCES`/`EPERM` 时使用 SELinux 锚点回退并逐段 `openat` + `O_NOFOLLOW`；仅对 Android 系统别名 `/data/data` → `/data/user/0` 与 `/sdcard` → `/storage/emulated/0` 执行规范化；`VerifyBinding` 对父目录与文件同时复核 `/proc/self/fd` 目标并拒绝带 `" (deleted)"` 后缀的解绑句柄（FUSE 安全）。
2. **`AndroidKeystoreCredentialStore` 与 `IPlatformCredentialStore` Fail-Closed 桥接**：
   - `CredentialStoreFactory.RegisterPlatformStoreProvider(Func<string, string?, IPlatformCredentialStore?>, defaultBackendName)` 接收 `(dataDir, credentialFilePath)`；Android 宿主（`AndroidPlatformBootstrap.Initialize()`）将未显式指定文件时映射至 `{dataDir}/accounts/steam-login-v1.enc`。未注册或返回 `null` 时一律 Fail-Closed 为 `UnsupportedCredentialStore`，绝不明文落盘。
   - `AndroidKeystoreCredentialStore` 实现 `IPlatformCredentialStore`：确定性键别名 `wv-login-v1-{hex16}`（由 `serviceName` + 路径 SHA-256 派生）、硬件 AES-256-GCM 密文格式 `[0x01 | 12B IV | ciphertext+16B tag]`、AAD 绑定 `UTF8("{serviceName}|{KeyAlias}")`、64 KiB 载荷上限、兄弟独占锁 `.wv-login.lock`、`LoadStrict()` 预检与锁内 CAS、拒绝目录占位/重解析点、`0600` 原子临时文件替换、`CryptographicOperations.ZeroMemory` 清零明文，且不向异常消息泄漏原始加密细节或密文片段。`Save()` 在锁前完成参数与 64 KiB 长度预检，并在获取 `.wv-login.lock`、通过 `RejectUnsafeExistingTarget()` 与 CAS `LoadStrict()` 之后再调用 `_cipher.Encrypt(...)`（杜绝 Save-vs-Forget 删键竞态及失败保存提前在 Keystore 生成密钥）。
   - `AndroidManifest.xml` 强制 `android:allowBackup="false"`、`android:fullBackupContent="false"`、`android:dataExtractionRules="@xml/data_extraction_rules"` 与 `android:usesCleartextTraffic="false"`，阻断云端/ADB 备份与明文 HTTP 流量。
3. **Android 11+ Scoped Storage 与 `SafExportService` 流式导出**：
   - 下载与断点续传始终先落盘至应用私有目录（`Context.GetExternalFilesDir(DirectoryDownloads)/WorkshopVault`），无需申请任何外部存储权限，保留 POSIX 增量 Chunk 复用与 SHA-1 校验能力。
   - 导出至公共共享目录通过系统 SAF（`ACTION_OPEN_DOCUMENT_TREE` + `Mono.Android` 内置框架 API `Android.Provider.DocumentsContract`，严禁引入额外 `Xamarin.AndroidX.*` NuGet 破坏 `.NET MAUI` 锁定的 AndroidX 约束导致 `NU1608`）执行；`SafExportService.ExportDirectoryAsync` 使用 80 KiB 缓冲流式复制、逐级拒绝符号链接/重解析点并在打开句柄后复核属性，响应取消令牌；`AndroidSafDocumentTree.OpenWriteFile` 固定向 `DocumentsContract.CreateDocument(resolver, _documentUri, "application/octet-stream", name)` 传入通用二进制 MIME，防止 Android `ExternalStorageProvider` 为导出 Mod 文件追加 `.txt` 等额外扩展名。注：应用私有目录保留历史版本的原始修改时间，而经 SAF 导出至共享目录的文件受 Android `DocumentsContract.Document.COLUMN_LAST_MODIFIED` 只读限制使用导出时间。
4. **`.NET 10 MAUI` Material Design 3 解决方案与共享边界**：
   - `WorkshopVault.Mobile.Core` 为纯 `net10.0` 类库，链接 `WorkshopVault.App` 的 `Services/{Format,QrAndLicenses,WorkshopBackend}.cs` 与 `Settings/AppSettings.cs` 并嵌入 `LICENSE` 及 `notices/*.txt`，所有移动端 ViewModel、Keystore 契约与 SAF 导出逻辑可在桌面/Linux/macOS 直接通过 `WorkshopVault.Mobile.Tests` 回归验证。
   - `WorkshopVault.Mobile.csproj`（`net10.0-android`、`UseMaui=true`、`UseMaterial3=true`）**仅**收录于 `WorkshopVault.Mobile.sln`，不加入主 `WorkshopVault.sln`，确保未安装 `maui-android` 工作负载的桌面/Linux/macOS 构建与测试零破坏。
   - `MobileMainViewModel`、`MobileLoginViewModel`、`MobileSettingsViewModel` 保持与桌面端一致的 `_connectGate` 非匿名 Fail-Closed 重连、`DiffBaseManifest`/`DiffTargetManifest` 空值合并与跨刷新保持（`ComparePage` `Picker` 通过 `SelectedIndexChanged` 解耦避免回写 `null` 或覆盖手动输入）、`MobileAsyncCommand` 全量 `onError` 路由与严格 HTTPS-only 外部链接校验；`SettingsPage` 暴露 `PreserveTimestamps` 开关并明确提示应用私有目录保留原始修改时间、SAF 共享导出受 Android `COLUMN_LAST_MODIFIED` 只读限制使用导出时间；`LoginPage` 在非忙碌（`!IsBusy`）时始终暴露显式清理/登出入口（已登录显示“退出登录”，匿名态显示“清除已保存凭据”），允许用户在匿名或 Keystore 密文损坏（`HasSavedLogin() == false`）时仍可经确认调用 `ForgetSavedLogin()`；`AndroidMobileUiServices.CopyTextAsync` 经 `MainThread.InvokeOnMainThreadAsync` 切回主线程写入剪贴板。

---

## 6. CI/CD、交叉发布与仓内文档卫生门禁

涉及文件：`.github/workflows/ci.yml`、`scripts/verify.ps1`、`tests/WorkshopVault.Tests/EngineTests.cs`、`AGENTS.md`

1. **`scripts/verify.ps1` 第 7 步文档卫生门禁**：
   - 仓内一键验收脚本在执行构建、全量测试、CLI 合规冒烟、严格 YAML 重复键检查与 `git diff --check` 之后，必须自动校验 `AGENTS.md`、`README.md`、`README.zh-CN.md` 及 `docs/**/*.md` 中的全部相对 Markdown 链接（忽略 `http(s)://`、`mailto:`、`file://` 与页内锚点）均指向仓内真实存在目标。
   - 同时强制 `README.md` 全文以及每个 `docs/releases/*.md` 首个 `---` 分割线之前的英文半段保持 **0 中文/全角字符**（`[\u4e00-\u9fff\u3000-\u303f\uff00-\uffef]`），防止双语文档语种污染。
2. **跨架构交叉发布校验边界（`osx-x64`）**：
   - 在 ARM64 `macos-latest` runner 上交叉发布 `osx-x64` 框架依赖 CLI 时，不可直接用本机 ARM64 `dotnet` 执行 x64 程序集，必须校验 Mach-O 64 位头与 `CPU_TYPE_X86_64`（`0x01000007`）、`WorkshopVault.Cli` / `.dll` / `.deps.json` / `.runtimeconfig.json` 非空完整性，以及 `WorkshopVault.Cli.deps.json` 中 `runtimeTarget`（后缀 `/osx-x64`）与 `WorkshopVault.Cli/<version>` 元数据。
3. **CI 并发超时与两段式发版**：
   - 4 核高并发 CI runner 上运行数百项测试时，本地环回 socket 测试（如 `CdnTiming`）预留充足超时（`30s`），避免 JIT/调度抢占误判取消。
   - 发版遵循「先推 `main` 确认 7/7 全绿 → 再单推 `v*.*.*` 标签」避免触发重复双工作流，且必须在 `docs/releases/<tag>.md` 编写中英双语更新日志供 `.github/workflows/ci.yml` `--notes-file` 自动载入。
