# 浏览历史管理器 — 技术设计与实施规格

版本：1.0 | 目标：Windows + macOS | 项目名称暂定 HistoryManager

## 1. 产品目标与边界
长期归档多个设备的浏览历史，统一搜索、筛选、统计和删除。用户自行注册 Turso 并配置数据库 URL、Token；开发者不运营服务端。在线优先，不建立本地完整历史副本，不做客户端之间的同步。断网时历史查询不可用，但已采集未上传的数据通过有限的持久化队列保护。第一版不做 iOS、Android、Linux、浏览器扩展、书签同步、网页内容采集、隐身记录或远程控制。iOS 后续仅作为在线查看客户端或经授权的 Safari 扩展采集端，不能直接读取其他 App 数据库。

## 2. 技术栈
- C#、.NET 10 LTS、Avalonia；选择与 .NET 10 兼容的稳定版本并锁定依赖，不预设未经验证的版本号。
- CommunityToolkit.Mvvm、Microsoft.Extensions.DependencyInjection、Microsoft.Extensions.Logging、System.Text.Json、HttpClient。
- Microsoft.Data.Sqlite：只读浏览器 SQLite 和可选的小型本地待上传队列；禁止建立本地历史镜像。
- Turso libSQL HTTPS v2 pipeline；封装接口，避免业务依赖 HTTP 协议细节。先验证真实账户的事务、参数、限制及错误行为。
- xUnit：单元、集成、跨平台测试。Avalonia Headless 用于组件测试，不能替代真机窗口验收。
- 不使用 WebView、Electron、HTML UI、Docker 或自建 API。

## 3. 架构与目录
```text
HistoryManager.sln
src/
  HistoryManager.App/             # Avalonia Views、ViewModels、Themes、Controls
  HistoryManager.Core/            # 实体、接口、业务规则、用例
  HistoryManager.Collectors/      # Chromium、Firefox、Safari 适配器
  HistoryManager.Infrastructure/  # Turso、队列、配置、日志
  HistoryManager.Platform/        # Windows/macOS 平台接口实现
 tests/                           # 单元、集成、UI 测试
 docs/
 .agents/skills/history-manager/SKILL.md
 AGENTS.md
```
依赖方向：App → Core；Infrastructure/Collectors/Platform 实现 Core 接口；组合根注入。Core 不依赖 Avalonia 或操作系统 API。接口：IHistoryRepository、IDeviceRepository、IBrowserDiscovery、IHistoryCollector、ICredentialStore、IPendingQueue、IWindowPlatform、IStartupService、IExternalLauncher。异步 I/O 支持 CancellationToken，禁止阻塞 UI 线程。

数据流：浏览器只读数据库 → 采集器 → 来源判断 → 待上传队列 → Turso；UI → Repository → Turso → 内存分页结果。无本地历史下载、全局版本号、同步日志、分布式锁。

## 4. 云端数据模型
仅两张核心表；SQLite 内部索引和触发器不计业务表。时间统一 Unix UTC 微秒 Int64，UI 按当地时区展示。浏览器原始时间另保留。设备 ID 为本次安装持久化 UUID，重装若无法恢复 ID 则作为新设备，不用主机名或 MAC 地址推断身份。
```sql
CREATE TABLE IF NOT EXISTS devices (
 id TEXT PRIMARY KEY,
 name TEXT NOT NULL,
 platform TEXT NOT NULL CHECK(platform IN ('windows','macos')),
 collectors TEXT NOT NULL DEFAULT '{}',
 schema_version INTEGER NOT NULL DEFAULT 1,
 created_at INTEGER NOT NULL,
 updated_at INTEGER NOT NULL,
 last_seen_at INTEGER,
 disabled_at INTEGER
);
CREATE TABLE IF NOT EXISTS visits (
 id TEXT PRIMARY KEY,
 device_id TEXT NOT NULL REFERENCES devices(id),
 browser TEXT NOT NULL,
 profile_id TEXT NOT NULL,
 database_generation TEXT NOT NULL,
 visit_id INTEGER NOT NULL,
 raw_visit_time TEXT NOT NULL,
 visited_at INTEGER NOT NULL,
 url TEXT,
 title TEXT,
 domain TEXT,
 duration_us INTEGER,
 source_type TEXT NOT NULL DEFAULT 'local',
 created_at INTEGER NOT NULL,
 deleted_at INTEGER,
 collector_version TEXT,
 UNIQUE(device_id,browser,profile_id,database_generation,visit_id)
);
CREATE INDEX IF NOT EXISTS idx_visits_device_time ON visits(device_id,visited_at DESC,id DESC) WHERE deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_visits_time ON visits(visited_at DESC,id DESC) WHERE deleted_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_visits_domain ON visits(domain,visited_at DESC) WHERE deleted_at IS NULL;
```
`device_id` 表示已确认的本机访问归属。第一版默认只归档能确认属于本机的访问；浏览器同步来的远程访问不冒充本机记录。来源无法可靠判断时，明确提示该浏览器采集覆盖范围，默认跳过不确定记录或由用户选择单独的未知来源导入模式（该模式不属于第一版）。因此不能保证收集未安装 App 的设备或手机历史。不要用 URL+时间全局唯一约束误删真实重复访问。
`profile_id` 使用稳定的本地配置实例标识，显示名另存 collectors；`database_generation` 用于数据库替换、ID 重用；`id` 可使用对联合身份进行规范化编码后 SHA-256 的十六进制字符串，重试保持一致，不将其当成加密。

设备 collectors 示例：
```json
{"chrome":{"Default":{"profile_id":"uuid","generation":"uuid","last_visit_id":15001,"last_scan_at":1797058800000000,"enabled":true,"anchor":{"id":15001,"raw_time":"13400000000000000"}}}}
```
实际键使用稳定 profile_id；上述 Default 仅示意。JSON 更新只修改当前采集器路径，避免覆盖其他配置。所有写入串行化到每设备单一采集任务；跨设备删除仍由数据库事务处理。禁止复制安装身份到其他电脑。

## 5. Turso 协议与事务
用户输入 `libsql://...` 或 HTTPS URL 和数据库 Token。验证 URI、HTTPS、禁止 URL 内嵌凭证；默认仅允许明确配置的可信主机，禁止自动跨域转发 Authorization。使用每请求 Authorization，不共享可变默认头。
`POST https://<host>/v2/pipeline`，Bearer Token，JSON。参数使用协议类型 text/integer/float/blob/null，integer 用十进制字符串，禁止拼接用户输入。响应 HTTP 200 仍须逐项检查 results 的错误。示例：
```json
{"requests":[{"type":"execute","stmt":{"sql":"SELECT id,name FROM devices WHERE id=?","args":[{"type":"text","value":"device-uuid"}]}},{"type":"close"}]}
```
事务使用经真实服务验证的 batch 条件执行或同一 stream/baton 的事务；BEGIN IMMEDIATE、插入、采集位点更新、COMMIT 必须原子化，任一步失败回滚。不能把多个 execute 当成自动事务。验证 baton/base_url 的处理、同源限制、超时后提交结果不确定的重试。初始化 DDL 幂等，迁移必须兼容旧客户端；迁移前检测 schema_version/PRAGMA user_version 支持情况，禁止自动破坏性迁移。
上传每批默认 200 条、按请求体大小再切分；429/暂时性 5xx/网络错误指数退避加抖动并尊重 Retry-After；401/403 停止自动重试并提示重新授权；SQL/schema 错误进入可诊断失败状态。并发写可能遇到 busy，有限重试。不得假定免费套餐永久存在。文档入口：https://docs.turso.tech/ 。

## 6. 采集器
### 6.1 平台与浏览器发现
Windows Chromium：%LOCALAPPDATA%/Google/Chrome/User Data、Microsoft/Edge/User Data、BraveSoftware/Brave-Browser/User Data；macOS：~/Library/Application Support/Google/Chrome、Microsoft Edge、BraveSoftware/Brave-Browser。枚举含 History 的 Profile，结合 Local State 元数据，支持手动指定目录。Firefox 通过 profiles.ini 解析相对/绝对路径，Windows %APPDATA%/Mozilla/Firefox，macOS ~/Library/Application Support/Firefox。Safari macOS ~/Library/Safari/History.db，可能需要完全磁盘访问权限；不给权限则显示不可用，不绕过系统限制。路径均为常见默认值，实际以探测为准。第一阶段 Chrome/Edge 双平台；第二阶段 Brave/Firefox 双平台、Safari macOS。
### 6.2 安全读取
只读打开 SQLite，短事务、busy timeout；正确读取 WAL 中已提交数据。必要时通过 SQLite backup API 生成一致性临时快照，禁止只复制正在写入的主文件而忽略 WAL。临时文件限制权限并及时清理。禁止修改浏览器数据库、强制关闭浏览器、采集 cookies、密码或页面内容。浏览器版本变化时 PRAGMA table_info 探测列，未知结构停止该采集器并提示。
### 6.3 查询与时间
Chromium：`visits.id, visits.visit_time, urls.url, urls.title`，关联 `visits.url=urls.id`；可选 visit_source、originator_cache_guid、originator_visit_id、visit_duration。Chromium Unix 微秒 = 原始值 - 11644473600000000。Firefox：moz_historyvisits.id/visit_date，moz_places.id/url/title，visit_date 已为 Unix 微秒。Safari：history_visits.id/visit_time 与 history_items 关联，2001 起点秒数 + 978307200 后转微秒，保留原始浮点表示；列名及关联需真实版本验证。标题通常为当前 URL 标题，不承诺每次访问当时的标题。
### 6.4 增量算法
首次发现设备/Profile/数据库代次：全量分页扫描现存记录。后续按 `id > last_visit_id` 有界分页（先获取同一读取快照的最大 ID），补充最近 24 小时回溯，默认每日近期校验、每周可配置全量轻量核对。回溯记录不推进 ID 位点。时间不是写入时间，延迟导入旧记录依赖 ID 增量。ID 不保证永不重用；检测文件身份、schema、锚点记录、最大 ID 回退等信号，必要时重建代次并执行核对。无法可靠识别重建时暂停并要求确认，避免盲目重复导入；同代次 ID 重用也需锚点/内容核对。全量校验不能恢复浏览器已经删除且未采集的记录。
采集位点记录的是已处理的扫描上界，包含明确跳过的非本机记录，不是 MAX(云端 visit_id)。每批上传与远端位点同事务；本地队列按采集器 FIFO，失败不越过未提交批次；重试使用相同 ID，`ON CONFLICT DO NOTHING` 不得复活删除记录。回溯或重扫需检查身份冲突，不覆盖旧记录。仅在确定远端提交后清除队列；本地扫描进度与队列原子保存可减少离线重复读取。
### 6.5 来源识别
Chromium visit_source、originator 字段仅作为版本相关证据；不要硬编码未经验证的枚举或把缺失元数据一律视为本机。以双设备真实同步样本验证规则。Firefox/Safari 来源字段同样需验证，不能确认时标记采集覆盖限制。默认不跨设备去重，因为不同设备同一 URL 同时访问可能是独立事件。浏览器删除不联动归档删除。
### 6.6 调度
启动后立即后台扫描；每轮采集无论成功或失败，结束后等待 3 秒再开始下一轮。文件变化或手动请求不能绕过该间隔。连接初始化失败后等待 3 秒重试。每采集器单任务，取消、暂停、退出均安全。每设备进程单实例，禁止两个进程竞争同一采集位点。

## 7. 本地存储与安全
只保存安装 UUID、连接地址、UI 设置、Profile 身份映射及有限待上传队列；没有本地历史副本。队列建议 SQLite 小库（仅 pending batches 与本地扫描状态），成功即清理，默认上限 100 MB，满时停止采集并提示，不能静默丢弃。队列内容 AES-GCM 加密，随机 nonce，密钥存系统安全存储；macOS Keychain、Windows Credential Manager 或 DPAPI CurrentUser。Token 同样存安全存储，不写日志、JSON、命令行或崩溃报告。日志只记计数、耗时、脱敏错误。断网时查询不可用，UI 明示；若 App 未运行或浏览器提前清理，无法保证完整归档。
远端 URL/title 采用可查询的明文列 + TLS，用户自行拥有数据库；不是端到端加密，服务商和持有 Token 者可读取。首次连接明确告知并征得同意。不要承诺数据库 Token 可限制每台设备只写自己的行；同一数据库读写 Token 通常有全库权限，设备隔离是应用逻辑，不是安全边界。禁止上传开发者服务器或默认遥测。支持排除域名、敏感 URL 参数策略（默认保留原始 URL 需告知风险）、暂停采集。打开 URL 仅允许 http/https，其他协议不自动执行。

## 8. 查询、删除与设备管理
列表使用游标分页：`WHERE deleted_at IS NULL AND (visited_at < ? OR (visited_at = ? AND id < ?)) ORDER BY visited_at DESC,id DESC LIMIT ?`；默认 100 条。设备、浏览器、Profile、日期、域名过滤可组合。搜索参数绑定并转义 LIKE 通配符，输入防抖 350ms，取消旧请求，避免旧响应覆盖新结果。默认限制搜索时间范围并提供扩大范围选项；包含匹配可能全表扫描，评估 Turso 行读取额度；FTS 仅在实际服务验证支持且用户接受额外索引后作为优化，不作为首版依赖。统计按日期、设备、域名聚合，限制时间范围，不每次刷新全表。设备列表从 devices 读取，重命名、停用、最后在线、采集状态；移除设备默认保留历史。跨设备停用由采集端定期检查，不能保证立即生效。
删除先将记录移入回收站，保留内容并设置 deleted_at 和 is_recoverable；普通历史查询排除已删除，回收站仅查询可恢复记录，并支持按本地日期范围筛选删除时间。回收站支持逐条和批量恢复或永久删除，永久删除需确认，并清空 URL/title/domain/duration，保留身份和 deleted_at 以防重采复活。此前已清空内容的旧删除记录不进入回收站。批量操作使用事务；服务商备份/PITR 可能仍保留旧数据。导出 CSV/JSON 使用流式分页、UTF-8，CSV 防公式注入；导出期间不承诺严格快照一致性，需明确提示。数据库迁移提供导出和导入验证，不能静默切换并丢弃队列。

历史记录与回收站使用独立页面和各自的列表、筛选、分页及加载状态；切换页面不回填另一页的数据。删除、恢复或切换连接后，使受影响页面的数据失效并在下次进入时刷新。

## 9. UI 与自绘窗口
全部应用拥有的窗口使用 Avalonia 自绘客户区及自定义标题栏，禁用原生装饰（具体 API 以锁定版本验证，例如 SystemDecorations=None）。仍必须使用 OS 提供的底层窗口句柄和窗口管理能力；禁止系统标题栏、原生消息框、原生文件选择器、原生右键菜单。自绘主窗、设置、关于、确认框、错误提示、连接向导、文件选择界面、上下文菜单、tooltip；OS 权限授权、Keychain 安全提示等强制系统界面不可能自绘，不尝试绕过。系统托盘/Dock 属系统壳层，可使用平台接口；应用弹出菜单优先自绘。
窗口支持拖动、双击最大化/还原、八方向缩放、最小化、关闭、焦点、键盘导航、DPI、跨屏移动、工作区边界；Windows Snap/最大化、macOS 全屏/Spaces/菜单栏/Dock 行为需真机验证，不承诺完全复刻系统特效。Windows 控制按钮右侧、macOS 左侧，统一组件按平台布局。自绘无边框不等于全屏覆盖系统区域。无障碍名称、焦点环、Esc、Tab、屏幕阅读器语义；主题跟随系统或手动浅/深色。使用矢量图标、设计 token、虚拟化列表，不用硬编码绝对像素布局。
主窗：左栏全部历史/设备/浏览器/统计/设置；顶部搜索与日期过滤；内容按日期分组，显示时间、标题、域名、设备、浏览器，支持复制 URL、打开、删除、批量选择；底部采集状态与网络状态。空、加载、错误、离线、无权限、额度受限均有明确状态。首次向导：隐私告知→连接测试→初始化→设备名称→选择浏览器/Profile→导入范围→进度。关闭窗口默认退出或由用户选择后台运行；后台采集状态必须可见，开机启动默认关闭。

## 10. 平台实现与发布
Windows：x64/arm64（若依赖支持），自绘窗口 hit-test、DPI、多显示器、系统凭证、开机启动用户级配置；MSIX 或签名安装包，安装/卸载不要求管理员除非明确必要。macOS：arm64/x64，.app + DMG，Info.plist、签名与 notarization、权限提示、Keychain、登录项；不能假设 Windows API 在 Mac 可用。发布采用独立 RID、自包含 .NET，先验证 native SQLite 依赖。CI Windows/macOS runner 分别 build/test/package；签名密钥仅 CI secret。自动更新不是首版必需，后续必须签名验证。系统最低版本以 Avalonia/.NET 官方支持及实测矩阵确定，不凭空承诺旧系统支持。

## 11. 测试与验收
- 单元：时间转换（含 DST 展示）、ID 规范化、分页、来源判断、队列恢复、退避、过滤、JSON 位点合并、删除防复活。
- 浏览器 fixtures：多 Profile、WAL、锁、空库、缺列、旧时间新 ID、ID 重用、数据库替换、浏览器删除、来源未知；仅使用合成或授权数据。
- Turso 集成：真实测试库验证 batch 原子性、回滚、提交后响应丢失、重复提交、并发两设备、跨设备删除、401/429/5xx、迁移、分页边界；失败不得推进位点。
- 双平台真实浏览器：A/B 分别访问相同网页、开启 Chrome 同步、验证不把远程访问归本机；不同 Profile 相同 ID；Safari 权限拒绝；断网后恢复。
- UI：Windows 100/150/200% DPI、macOS Retina、双屏、拖动缩放、最大化还原、键盘、浅深主题、所有自绘弹窗、系统授权例外。
- 性能目标（待实测）：10 万/100 万合成记录分页测试，UI 不阻塞；常规首屏在正常网络下目标 2 秒内；批量导入内存有界，记录行读取/写入及 API 请求量。不能将目标当作已测结果。
- 安全：凭证不落日志、队列加密、恶意 URL、SQL 注入、跨域重定向、导出公式注入。

## 12. 实施里程碑与阻断条件
P0：创建双平台骨架、自绘窗口 PoC、真实 Turso 事务 PoC、双机 Chrome 来源识别 PoC。任一核心能力未验证不得宣称完成或进入依赖它的正式功能。
P1：连接向导、安全凭证、两表初始化、设备管理、Repository 和事务测试。
P2：Chrome/Edge 采集、Profile、队列、位点、重试、删除防复活。
P3：历史 UI、搜索、筛选、分页、删除、导出、统计、后台采集。
P4：Brave/Firefox/Safari 适配，跨平台权限和来源测试。
P5：双平台安装包、性能与安全验收、用户手册。
每阶段提交代码、测试结果、已知限制、两平台验收清单。缺真实设备、签名账户或 Turso 测试凭证时记录阻塞，不伪造结果。首版不强制支持其他云数据库，但 Repository 接口保留扩展能力。

## 13. 待确认事项
项目正式名称、图标、最低系统版本、默认导入范围、队列容量、搜索范围和采集周期为暂定参数。远端明文可搜索是本方案明确取舍；若要求端到端加密，需要重新设计搜索。当前未实测 Turso 接口及浏览器版本兼容性，P0 必须验证。严格设备归属意味着无法确认来源的访问可能被遗漏，优先准确而非假装完整。


## 14. 后台采集变更（2026-12-13）
用户要求仅独立后台进程执行采集；窗口仅发起后台控制请求。后台连接和采集失败后持续按间隔重试，单次上传仍采用有限重试并保留未提交队列；鉴权或结构错误也需持续低频重试并显示待处理状态。退出或暂停时停止重试。此条覆盖第 5、6 节有关永久停止自动重试的表述。Windows/macOS 均使用同一后台采集逻辑，各自使用系统启动服务；进程间请求失败须明确提示。


## 15. 采集开关和失败状态（2026-12-13）
后台启动时读取本地持久化的采集开关；窗口保存开关后通知后台重新读取，后台定期重读作为通知失败的兜底。暂停不强制中断正在执行的批次。后台持久化最近一次脱敏采集／连接失败，窗口持续显示；仅一次完整采集成功后清除。配置或状态文件不存浏览历史、URL 或凭证。


## 16. 开机启动偏好（2026-12-13）
偏好设置提供开机启动开关，默认关闭。正式版按持久化选择注册或移除系统启动项，切换时不停止已运行的后台服务；无论是否启用开机启动，手动打开应用均确保后台服务运行；每次启动时重新核对所选状态，失败时提示且保留用户选择。调试版显示但禁用此开关，不改动生产系统启动项。macOS 使用用户级 LaunchAgent，Windows 使用用户级 Run 注册项；两平台真实登录与失败场景需分别验收。

## 17. 窗口打开时检查后台（2026-12-13）

正式版首次打开和再次激活窗口时均检查后台进程；已运行时复用，否则直接启动独立后台进程，不主动查询系统后台授权状态或改写系统权限。调试版仍遵守关闭窗口时结束自身调试后台的约定。


## 18. 采集版本（2026-12-13）
`visits.collector_version` 为可空文本，记录采集时的构建类型和版本，例如 `prod-v0.2.8`、`dev-v0.2.8`。采集时写入待上传批次，重试或不同版本上传不改变记录；历史记录和升级前遗留队列中的记录保持 NULL，不回填、不推断。初始化时检查列并执行非破坏性新增；并发升级后再次检查，失败时不进行采集提交。旧客户端显式列写入仍兼容。
