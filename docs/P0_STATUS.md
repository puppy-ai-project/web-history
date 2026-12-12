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
