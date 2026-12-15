# HistoryManager

<p align="center">
  <img src="src/HistoryManager.App/Assets/app-icon.png" alt="HistoryManager Icon" width="96" height="96" />
</p>

<p align="center">
  <strong>跨平台、零后端、用户自有云端数据库的桌面浏览器历史记录管理器</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet" alt=".NET 11" />
  <img src="https://img.shields.io/badge/Avalonia%20UI-11.2-0D6EFD" alt="Avalonia UI" />
  <img src="https://img.shields.io/badge/Platform-macOS%20%7C%20Windows-2563EB" alt="macOS | Windows" />
  <img src="https://img.shields.io/badge/Cloud%20Storage-Turso%20(libSQL)%20%7C%20MySQL-14B8A6" alt="Turso | MySQL" />
  <img src="https://img.shields.io/badge/License-GPLv3-blue.svg" alt="License: GPL v3" />
</p>

---

**HistoryManager** 是一款开源的跨平台（macOS & Windows）桌面应用，用于实时采集、归档、检索与管理你多台设备、多款浏览器的历史记录。

与传统云同步工具不同，HistoryManager 采用 **端到端直连（Zero-Backend）** 架构：没有任何中间服务器，所有历史记录直接保存在**你自己拥有的云端数据库**中，数据完全归你所有。

---

## 核心特性

- **多浏览器自动发现与实时采集**：支持 **Chrome、Edge、Brave、Firefox、Safari**，自动发现本机 Profile；通过 `FileSystemWatcher` 实时监听浏览器历史库变更（配合定时轮询兜底），热备份读取不锁浏览器。
- **严格区分本机记录，避免多端重复**：自动识别并仅采集当前设备本地实际浏览产生的记录，跳过浏览器自带云同步拉取的远端记录。
- **离线加密缓冲队列**：弱网或断网时，待上传批次自动写入本地 **AES-256-GCM 加密 SQLite 队列**（上限 100 MB），网络恢复后按序补传。
- **全能时间线与精准检索**：
  - 按日期分组展示（每日显示真实总记录数，单次查询聚合优化）与滚动自动加载。
  - 支持按 **全部 / 标题 / 网址 / 域名** 检索，组合 **开始/结束日期与时分**、**设备**、**浏览器** 多维筛选。
  - 异步获取网站 Favicon（同域名单飞去重 + 内存/本地磁盘二级缓存，支持在偏好设置中一键清理）。
  - 双击行展开完整标题、换行网址与 Profile，支持单条/批量软删除（清空内容并保留防复活标记）。
- **流式全量导出**：支持按当前筛选条件流式导出全部匹配记录为 **CSV**（防电子表格公式注入）或 **JSON**。
- **原生级桌面体验**：全自绘无边框圆角窗口、浅色 / 深色 / 跟随系统三段式外观主题、系统级凭据存储（macOS 钥匙串 / Windows 凭据管理器）。

---

## 界面预览与功能介绍

### 1. 主页面（浏览历史时间线）

按日期分组展示多设备、多浏览器的历史记录，左侧支持按时间范围（全部时间 / 今天 / 昨天 / 过去 7 天）和同步设备快速切换，顶部支持按访问时间段、浏览器与关键词（全部 / 标题 / 网址 / 域名）多维筛选，并提供一键收藏、复制、打开、批量操作与 CSV / JSON 流式导出。

![主页面](docs/screenshots/01-main.jpg)

### 2. 回收站

删除的历史记录会先进入回收站，支持按访问时间、删除时间、浏览器和关键词检索，可单条或批量「恢复」与「永久删除」，也支持一键清空，避免误删。

![回收站](docs/screenshots/02-trash.png)

### 3. 收藏与分组管理

可将重要网页记录收藏并归类到自定义分组，提供「收藏列表」与「分组管理」双视图，支持按访问日期、收藏日期、收藏分组、浏览器与关键词快速筛选。

![收藏](docs/screenshots/03-favorites.png)

### 4. 浏览器扫描与采集

自动扫描本机 Chrome、Edge、Brave、Firefox、Safari 的所有 Profile，显示历史数据库路径、最近成功采集时间与本地加密队列占用，支持按 Profile 手动触发「增量采集」或「从头全量核对」。

![浏览器扫描](docs/screenshots/04-browser-scan.jpg)

### 5. 设备管理

统一管理接入同一云端数据库的多台设备，展示设备名称、系统类型、启用状态、唯一 ID 与最后在线时间，支持在线重命名、停用与删除设备（停用设备不会删除其已有历史记录）。

![设备管理](docs/screenshots/05-devices.png)

### 6. 存储设置

配置并热切换用户自有云端数据库（当前已支持 **Turso (libSQL)** 与 **MySQL**），支持测试连接、保存配置与切换数据源；Auth Token / 数据库密码仅存入系统安全钥匙串，不写入日志或明文 JSON。

![存储设置](docs/screenshots/06-storage.jpg)

### 7. 后台收集与开机自启

在「设置 → 采集与启动」中可开关 **后台实时采集** 与 **开机自动启动**，由独立后台同步服务在关闭主窗口或系统登录后静默持续采集并同步浏览记录，侧边栏左下角实时展示后台服务状态。

![后台收集](docs/screenshots/07-background-collect.jpg)

---

## 快速开始：配置云端数据源（Turso / MySQL）

当前版本已内置 **Turso (libSQL)** 与 **MySQL** 两种云端数据源，支持在「存储设置」中按需切换：

- **Turso (libSQL)**：基于 libSQL（SQLite 兼容），提供免费的云端数据库额度，通过标准 HTTPS `/v2/pipeline` 接口直连，适合零运维个人部署。
- **MySQL**：基于 `MySqlConnector` 直连，支持自建 MySQL 或主流托管云数据库（如阿里云 RDS、腾讯云 MySQL、TiDB Cloud 等 MySQL 协议兼容库）。

### 方式一：配置 Turso (libSQL)

#### 1. 创建 Turso 数据库并获取连接信息

你可以通过 **Turso Dashboard（网页）** 或 **Turso CLI** 创建数据库：

##### 方式 A：使用 Turso 网页控制台（推荐）

1. 登录 [Turso Dashboard](https://app.turso.tech/)，点击 **Create Database** 创建新数据库。
2. 在数据库详情页复制 **Database URL**（形如 `libsql://...turso.io`）。
3. 点击 **Create Token** 生成一个具有读写权限的 **Auth Token**。

##### 方式 B：使用 Turso CLI

1. 安装并登录 [Turso CLI](https://docs.turso.tech/cli/installation)：

   ```bash
   # macOS (Homebrew)
   brew install tursodatabase/tap/turso

   # 登录（会打开浏览器完成授权）
   turso auth login
   ```

2. 创建一个数据库（例如命名为 `webhistory`）：

   ```bash
   turso db create webhistory
   ```

3. 获取数据库 URL：

   ```bash
   turso db show webhistory --url
   # 示例输出：libsql://webhistory-<your-org>.aws-ap-northeast-1.turso.io
   ```

4. 生成读写 Auth Token：

   ```bash
   turso db tokens create webhistory
   ```

   > 如需长期免过期 Token，可按需设置 `--expiration none`（请妥善保管 Token，切勿泄露）。

#### 2. 在 HistoryManager 中完成 Turso 连接与初始化

1. 启动 HistoryManager，进入左侧菜单 **「存储设置」**。
2. 云端存储平台选择 **Turso (libSQL)**。
3. 填入你的 **数据库 URL / Endpoint**（支持 `libsql://` 或 `https://`）和 **Auth Token**。
4. 填写本机设备名称（例如 `MacBook Pro` 或 `家里`），点击 **「测试连接」** / **「切换」**。
5. 初始化完成后：
   - 应用会自动在你的数据库中创建核心表及索引。
   - **数据库 URL** 会保存在本地配置文件，**Auth Token** 会安全存入系统钥匙串（macOS Keychain / Windows Credential Manager），**绝不以明文写入本地文件或日志**。
   - 下次启动应用时将自动连接云端、加载历史记录并开启后台实时监听。

### 方式二：配置 MySQL

1. 准备一个可访问的 MySQL 数据库（提前创建空数据库，例如 `webhistory`），确保账号拥有建表与读写权限。
2. 启动 HistoryManager，进入左侧菜单 **「存储设置」**，云端存储平台选择 **MySQL**。
3. 填写 **主机（Host）**、**端口（默认 `3306`）**、**数据库名（Database）**、**用户名（Username）**、**密码（Password）** 及 **SSL 模式**（默认 `Preferred`）。
4. 填写本机设备名称，点击 **「测试连接」** 验证连通性后点击 **「切换」**，应用会自动初始化数据表结构并注册本机设备；MySQL 密码同样仅保存于系统安全钥匙串中。

### macOS 权限说明

在 macOS 上读取 Safari 或受系统保护目录中的浏览器历史数据库时，需要授予应用 **「完全磁盘访问权限」**：

1. 打开 **系统设置 → 隐私与安全性 → 完全磁盘访问权限**（应用内「采集与浏览器」页也提供一键直达按钮）。
2. 勾选启用 HistoryManager 后重新扫描即可。

---

## 数据模型与安全隐私

- **极简两表设计**：云端严格只维护两张表——`devices`（注册设备信息与各浏览器采集位点）和 `visits`（浏览历史记录），无多余中间表，也无本地全量历史镜像。
- **凭据隔离**：Auth Token 与本地队列加密密钥仅保存于操作系统原生安全存储（macOS Keychain / Windows Credential Manager）。
- **安全软删除**：删除历史记录时会清空 `url`、`title`、`domain`、`duration_us` 并写入 `deleted_at` 墓碑标记，防止后续增量采集将已删除的旧记录重新“复活”。
- **链接打开防护**：点击「打开」仅允许唤起 `http://` 或 `https://` 链接，拦截危险协议。

---

## 多数据源架构与路线图（Roadmap）

HistoryManager 在核心层通过接口抽象了云端存储能力，将上层业务与具体数据库解耦：

- `ICloudStorageProvider`：定义存储平台元信息、Endpoint 规范化、连通性测试与建表初始化。
- `ICloudProviderRegistry`：统一管理并注册所有可用的云端数据源驱动。
- `IHistoryRepository` / `IDeviceRepository`：封装历史记录查询、事务批量写入、软删除与设备管理。

### 数据源支持计划

| 数据源 | 状态 | 说明 |
| --- | --- | --- |
| **Turso (libSQL)** | ✅ 已支持 | HTTPS `/v2/pipeline` 原生事务与单次聚合查询 |
| **MySQL（自建 / 托管 / TiDB Cloud 等）** | ✅ 已支持 | `MySqlConnector` 直连，支持 SSL 与运行期热切换 |
| **PostgreSQL（Neon / Supabase / 自建）** | 🚧 规划中 | 计划作为下一阶段优先接入的关系型云端数据源 |
| **Cloudflare D1** | 🚧 规划中 | 轻量边缘 SQLite 方案，适配个人低成本部署 |
| **自托管 libSQL / SQLite HTTP 服务** | 📋 计划中 | 满足纯私有化/内网部署场景 |

欢迎社区开发者基于 `ICloudStorageProvider` 与仓储接口提交新的数据源驱动 PR！

---

## 从源码构建与运行

### 环境要求

- [.NET 11 SDK](https://dotnet.microsoft.com/)（可在 `Directory.Build.props` 查看目标框架配置）
- macOS 13+（Apple Silicon / Intel）或 Windows 10/11

### 构建、测试与启动

```bash
# 克隆仓库
git clone https://github.com/puppy-ai-project/web-history.git
cd web-history

# 还原依赖并构建
dotnet build HistoryManager.sln

# 运行单元测试与无头 UI 测试
dotnet test HistoryManager.sln

# 启动桌面应用
dotnet run --project src/HistoryManager.App

# 打包 macOS .app 与发布压缩包（支持 arm64 / x64）
./scripts/package-macos.sh arm64 0.1.0
```

> 推送 `v*` 标签（如 `git tag v0.1.0 && git push origin v0.1.0`）时，GitHub Actions（`.github/workflows/release.yml`）会自动构建测试并发布 macOS `arm64` / `x64` 安装包到 GitHub Releases。

---

## 项目结构

```text
history-manager/
├── src/
│   ├── HistoryManager.Core/            # 领域模型、核心业务规则、云端存储与仓储接口
│   ├── HistoryManager.Collectors/      # Chrome / Edge / Brave / Firefox / Safari 发现与采集器
│   ├── HistoryManager.Infrastructure/  # Turso / MySQL 客户端、仓储实现、加密队列、同步编排、流式导出
│   ├── HistoryManager.Platform/        # macOS / Windows 凭据存储、Dock 图标、系统权限引导
│   └── HistoryManager.App/             # Avalonia 桌面端 UI、自定义日历/偏好设置、后台实时监听
├── tests/
│   └── HistoryManager.Tests/           # 单元测试、采集器测试、导出测试与 Avalonia Headless 测试
└── docs/                               # 技术架构设计与验收文档
```

---

## 贡献与开源协议

欢迎提交 Issue 与 Pull Request，尤其是新的云端数据源适配、浏览器采集器支持与跨平台体验优化。

本项目基于 **GNU General Public License v3.0 (GPL-3.0)** 开源协议发布，详见 [LICENSE](LICENSE)。
