# P0 开发与验收状态

此阶段是概念验证，不代表产品已可采集或连接真实数据库。按用户要求使用本机 .NET 11 SDK 与运行时（目标框架 `net11.0`）。Avalonia 版本和 NuGet 传递依赖由 `Directory.Packages.props` 及锁文件（`packages.lock.json`）固定。

## 自绘窗口

- 共同实现：Avalonia 无系统装饰窗口（`SystemDecorations="None"`），自定义标题栏、拖动（`BeginMoveDrag`）、双击最大化/还原、八方向缩放（`BeginResizeDrag`）与浅/深色主题切换。窗口按钮具无障碍名称（`AutomationProperties.Name`），支持键盘聚焦。
- 平台差异：通过 `IWindowPlatform` 隔离，macOS 控制按钮在左侧，Windows 在右侧；Avalonia Headless 组件测试已验证双平台按钮布局与无障碍名称。
- 失败路径：尚未证明窗口管理 API 在所有平台、缩放及多屏环境中的行为；出现问题时 P0 保持未通过，不进入依赖该能力的正式 UI。
- macOS：构建与 Headless UI 测试已通过；真机窗口交互、Retina、多屏、Spaces、Dock、键盘和屏幕阅读器尚未验收。
- Windows：构建及真实设备的拖动、缩放、Snap、最大化、DPI、多屏、键盘和屏幕阅读器尚未验收。

## 核心 PoC 与阻断

- Turso：**已通过真实服务验证**。`TursoPipelineClient` 使用 Hrana v2 `batch` 条件执行（`BEGIN IMMEDIATE` + 条件步骤 + 条件 `COMMIT` + 失败自动 `ROLLBACK`），在真实 Turso 数据库完成：HTTPS `/v2/pipeline` 连通、`devices`/`visits` 两张核心表及 3 个部分索引幂等初始化、以及约束失败后首条 `INSERT` 完整回滚（`COUNT = 0`）。连接 URL 持久化至本地配置，Auth Token 存入系统安全存储（macOS Keychain / Windows Credential Manager）。
- Chrome 来源：已完成 `ChromiumHistoryCollector`（SQLite Backup API 只读 WAL 一致性快照、`PRAGMA table_info` schema 探测、保守来源分类 `ChromiumSourceClassifier`）并通过合成 WAL SQLite fixture 测试。**阻断**：仍需两台真实设备及 Chrome 同步样本验证访问来源，未知来源不能归为本机；未验证。
- P0 进展：Turso 真实事务阻断已解除；剩余阻塞为双机 Chrome 来源真机样本及 Windows/macOS 自绘窗口真机全项验收。

## 本次验证

- `dotnet restore HistoryManager.sln --disable-build-servers -v m`：macOS arm64、.NET 11 SDK 还原成功。
- `dotnet build HistoryManager.sln --no-restore --disable-build-servers`：6 个项目全部构建成功，0 错误（存在 NuGet 传递依赖审计警告 `NU1903` 及 .NET 11 内置包提示 `NU1510`）。
- `dotnet test HistoryManager.sln --no-build --disable-build-servers`：12/12 通过（Core 规则 4、Turso 客户端 4、Chromium 采集器 fixture 2、Avalonia Headless 自绘窗口 2）。

## 后台启动故障修复（2026-12-13）

- macOS 启动项现在检查 launchd 中是否加载；配置存在但服务未加载时重新 bootstrap，并向界面报告注册失败。启动项状态表示已加载，不代表采集或云端上传成功。
- 单个 Profile 采集报错或返回警告时，前台状态不再笼统报告运行正常；日志仅记录错误类型。
- 前台和独立后台进程目前仍可能同时采集，缺少跨进程协调；真实同步一致性、后台采集端错误呈现和重新登录后的自启动尚未验收。安装包需要重新构建安装后才包含本次修复。

## 独立后台采集（2026-12-13）

窗口不再启动采集循环或直接采集；手动请求和暂停/恢复发送至独立进程。独立进程使用命名互斥体限制同一用户的新版后台实例，自动和手动请求在同一循环执行。连接初始化与采集失败在进程运行期间按轮询周期继续尝试；单批上传仍保留有界重试和原有 FIFO 规则。手动请求仅保存在后台进程内存中，进程退出会丢失；实际 UI 状态尚不能跨进程反映采集错误。Windows 后台进程异常退出后的自动恢复和两平台真实断网恢复仍待验收。已安装旧版本不能与此变更混用，需重新构建并重新启动后台服务。


## 采集配置与失败状态（2026-12-13）

采集开关持久化到独立本地配置，后台启动及定期重读，UI 修改后通知后台；通知失败保留配置，等待后台下次读取。最近一次脱敏采集/连接错误持久化到单独状态文件，并在主窗及设置页显示，完整采集成功后清除。已开始的批次可完成，暂停后不启动后续 Profile。两平台真实进程通信、断网恢复及重启验收尚未完成。

## 调试版后台生命周期（2026-12-13）

Debug 构建不注册开机启动或系统后台任务；UI 启动独立调试子进程，退出时先请求停止，再按超时终止所属子进程。子进程监听父进程退出。调试通信通道与生产隔离；检测到生产后台时不启动调试采集，以避免竞争。当前系统中已存在的生产 LaunchAgent 保留，不会被调试版删除。历史版本遗留的调试启动项不自动清理。macOS 单元测试验证进程释放；窗口关闭与父进程异常退出尚未端到端验收，Windows 真机未验收。

## 后台授权与窗口激活（2026-12-13）

正式窗口启动及再次激活时检查后台进程，不存在时直接启动，不主动读取系统后台授权状态；保留用户的系统权限设置。Windows 路径和双平台真实进程启动仍未真机验收。

## 浏览器发现和后台提示（2026-12-13）

Chromium 配置根目录无权枚举时保留不可访问项；后台会报告不可访问或未发现浏览器，不再将其当作正常采集。缺少云端地址或无法读取授权信息也会记录脱敏提示。当前仍需在生产包对应权限环境中验证实际原因及入库。直接启动的长期后台子进程可能让 macOS Dock 显示“正在后台运行”，后台启动方式尚需单独设计和真机验证。


## 采集版本字段（2026-12-13）

新增可空 `visits.collector_version`，采集时确定环境和版本并写入待上传队列；旧数据不回填。旧表新增列使用 PRAGMA 检查、可重入的非破坏性升级及并发后复查；本地 SQLite 测试不能替代真实 Turso 上的并发迁移与回滚验收。
