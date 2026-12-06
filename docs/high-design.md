# SeaShelf · 概要设计

| 项目 | 内容 |
|---|---|
| 文档 | `docs/high-design.md` |
| 版本 | v0.1 |
| 日期 | 2026-12-05 |
| 输入 | [需求文档 `docs/proposal.md`](proposal.md) v0.1 |
| 状态 | 待评审 |
| 读者 | 产品负责人 + 后续参与开发的 AI agent |
| 范围 | 模块划分、模块关系、接口契约、关键流程、数据与配置设计 |

---

## 0. 文档说明

### 0.1 本文回答什么

1. 系统由哪些模块组成，每个模块负责什么、不负责什么。
2. 模块之间是什么关系：谁依赖谁、谁调用谁、谁拥有哪份数据、谁通过事件通知谁。
3. 模块对外的接口长什么样（C# 接口签名级），供后续开发按契约并行实现。
4. 关键流程如何跨模块协作（启动、扫描识别、刮削、播放、游戏、搜索、首页）。
5. 需求文档中的非功能目标如何落到具体设计措施上。
6. 需求文档未覆盖或前后不一致的地方，本文如何补齐（第 13 章逐条列出）。

### 0.2 写作约定

- 需求编号（R1～R22）、验收编号（AC1～AC10）、非功能编号（N1～N12）沿用需求文档，不重新编号。
- 模块编号格式为 `层前缀-序号`：`UI`（界面层）、`AS`（应用服务层）、`ME`（媒体引擎）、`MD`（元数据引擎）、`GE`（游戏引擎）、`DB`（数据层）、`IN`（基础设施）。
- 接口签名使用 C# 12 / .NET 8 语法；`CancellationToken` 一律可选。
- 时间为 UTC 存储，界面按本地时区显示；长度单位毫秒，体积单位字节。
- 软件名沿用需求文档代号 **SeaShelf**（Q1 尚未最终定名，定名后仅影响产品名与安装包名，不影响本文结构）。

### 0.3 与需求文档的关系

需求文档定义"做什么"，本文定义"拆成哪几块、各块怎么接"。本文不重复需求文档中的界面草图与排期细节，只在必要时引用其章节号。凡本文新增或修正的内容，均在 [第 13 章](#13-与需求文档的差异与假设) 登记。

---

## 1. 设计概要

### 1.1 设计原则

| 原则 | 含义 | 落到设计上 |
|---|---|---|
| P1 分层单向依赖 | 上层依赖下层，下层不认识上层 | 界面层 → 应用服务层 → 引擎层 / 数据层；引擎与数据层之间不互相依赖 |
| P2 契约先行 | 模块间只通过接口通信 | 所有跨模块调用走 `SeaShelf.Application.Abstractions` 或各引擎的 `Abstractions` 命名空间 |
| P3 离线为常态 | 无网是正常状态，不是异常 | 网络访问集中在 `MD` 与 `GE` 的 HTTP 客户端，统一经 `INetworkMonitor` 判定；离线返回"跳过"而不是抛错 |
| P4 数据单一所有权 | 每张表只有一个写入方 | 写入权限按模块分配（见 3.4），其他模块只读或走服务接口 |
| P5 引擎可替换 | TMDB、LibVLC 等外部依赖不渗透到业务层 | 元数据走 `IMetadataProvider` 抽象；播放走 `IMediaEngine` 抽象 |
| P6 渐进交付 | 6 周内按里程碑可运行 | 工程结构与接口在第一周就位，模块按 M0～M5 增量填充 |

### 1.2 关键设计决策一览

| 编号 | 决策 | 选择 | 主要影响 |
|---|---|---|---|
| D-01 | 架构风格 | 单进程、分层 + 模块化单体 | 满足 R19，模块边界靠工程与接口约束 |
| D-02 | 界面技术 | WPF + MVVM（CommunityToolkit.Mvvm） | 全部自绘（R10），LibVLC 渲染面集成最稳 |
| D-03 | 播放内核 | 单例 LibVLC，视频/音频两条会话通道 | 视频与音乐互斥策略见 5.4 |
| D-04 | 数据库 | SQLite + EF Core 8，WAL，短生命周期上下文 | 单文件、零部署（R19） |
| D-05 | 搜索 | FTS5 trigram 为主，短词 LIKE 兜底 | 中文子串搜索（R16、AC6） |
| D-06 | 配置 | `settings.json` 为唯一权威，DPAPI 加密密钥 | 消除"双份配置"歧义（见 13-D3） |
| D-07 | 识别策略 | 本地证据优先，联网仅做确认；置信度分档 | 离线可扫描，联网自动入库（R17、9.2） |
| D-08 | 元数据提供方 | `IMetadataProvider` 抽象，第一版仅 TMDB | 为 Bangumi（Q2，P1）预留 |
| D-09 | 游戏时长 | 启动后按安装目录匹配进程并轮询 | Steam 游戏不是本软件直接子进程（见 5.6） |
| D-10 | 模块通信 | 同步接口调用 + `WeakReferenceMessenger` 事件 | 界面刷新解耦，后台任务不直接碰 UI |

---

## 2. 总体架构

### 2.1 分层视图

沿用需求文档 7.4 的五层结构，并在层内按业务细分。箭头表示编译期依赖方向，不允许反向。

```mermaid
flowchart TB
    subgraph UI["L1 界面层 SeaShelf.App (WPF)"]
        UI1["Shell 外壳 / 导航 / 快捷键"]
        UI2["首页 · 影视 · 音乐 · 游戏 · 搜索 · 设置"]
        UI3["播放器浮层 / 常驻播放条 / 歌词面板"]
        UI4["共用控件：海报卡片 / 虚拟化面板 / 对话框"]
    end

    subgraph AS["L2 应用服务层 SeaShelf.Application"]
        AS1["库管理 · 扫描调度 · 识别匹配"]
        AS2["刮削队列 · 播放会话 · 搜索 · 首页聚合"]
        AS3["游戏服务 · 设置 · 备份"]
    end

    subgraph ENG["L3 引擎层"]
        ME["媒体引擎 SeaShelf.Media<br/>LibVLC / FFmpeg / TagLib#"]
        MD["元数据引擎 SeaShelf.Metadata<br/>TMDB / NFO / 图片缓存"]
        GE["游戏引擎 SeaShelf.Games<br/>Steam VDF·ACF / 进程监控 / 封面"]
    end

    subgraph DATA["L4 数据层 SeaShelf.Data"]
        DB1["SQLite library.db<br/>EF Core + 迁移 + FTS5"]
    end

    subgraph INF["L0 基础设施 SeaShelf.Infrastructure"]
        IN1["路径 · 配置 · 日志 · 网络监测 · 缓存目录"]
    end

    UI --> AS
    AS --> ME
    AS --> MD
    AS --> GE
    AS --> DATA
    ME --> INF
    MD --> INF
    GE --> INF
    DATA --> INF
```

**依赖规则的三个例外，需明确：**

1. 界面层引用 `SeaShelf.Media.Wpf` 中的 `VideoSurface` 控件来承载 LibVLC 渲染面。该控件只做 HWND 承载，不含业务逻辑；界面层不直接调用 libVLC API。
2. 界面层引用 `SeaShelf.Application.Abstractions` 中的 DTO 与接口，不引用任何引擎或数据实现程序集。
3. 应用服务层可以引用 `SeaShelf.Domain`（实体、枚举、值对象），引擎层同样可以引用；`Domain` 不引用任何其他项目。

### 2.2 工程结构

```text
SeaShelf.sln
├─ src/
│  ├─ SeaShelf.Domain/            实体、枚举、值对象、文件名解析规则常量
│  ├─ SeaShelf.Application/       应用服务实现 + Abstractions（接口与 DTO）
│  ├─ SeaShelf.Media/             LibVLC 封装、ffprobe/ffmpeg 调用、TagLib# 读取、LRC 解析
│  ├─ SeaShelf.Media.Wpf/         VideoSurface 控件（唯一的 WPF 依赖）
│  ├─ SeaShelf.Metadata/          TMDB Provider、NFO 读取、图片下载与缓存
│  ├─ SeaShelf.Games/             Steam 解析、exe 扫描、进程跟踪、封面 Provider
│  ├─ SeaShelf.Data/              DbContext、迁移、仓储、FTS 索引
│  ├─ SeaShelf.Infrastructure/    路径、配置存储、日志、网络监测、DPAPI
│  └─ SeaShelf.App/               WPF 宿主、视图、ViewModel、DI 组合根
├─ tests/
│  ├─ SeaShelf.Domain.Tests/      文件名解析、置信度、歌词解析等纯逻辑
│  ├─ SeaShelf.Data.Tests/        迁移、查询、FTS、进度写入
│  ├─ SeaShelf.Application.Tests/ 扫描/刮削编排（用假引擎）
│  └─ SeaShelf.Games.Tests/       VDF/ACF 解析（样例文件）
└─ installer/                      Inno Setup 脚本、许可证文本
```

`SeaShelf.App` 是唯一的可执行工程，其余均为类库，保证"单进程、单 exe"（R19、AC9）。

### 2.3 进程、线程与单实例

| 关注点 | 设计 |
|---|---|
| 单实例 | 启动时用命名 Mutex（`Global\SeaShelf.SingleInstance`）检测；已存在则激活已有窗口并退出 |
| UI 线程 | WPF Dispatcher；所有 ViewModel 属性变更、集合更新只在 UI 线程 |
| 后台任务 | 扫描、刮削、探测、图片下载全部 `Task` + `CancellationToken`，不创建独立线程池 |
| 写库串行化 | `LibraryDbContext` 由 `IDbContextFactory` 创建短生命周期实例；写操作经 `DbWriteGate`（`SemaphoreSlim(1,1)`）串行，读操作可并发 |
| 播放线程 | libVLC 内部线程；事件经 `SynchronizationContext` 回到 UI |
| 进程退出 | 拦截 `SessionEnding` / 主窗口关闭：停止扫描与刮削、保存播放进度、`VACUUM` 不执行（避免拖慢关闭）、释放 LibVLC |

### 2.4 安装与运行形态

- **自包含发布**：`dotnet publish -r win-x64 --self-contained`，目标机无需 .NET 运行时。
- **安装包**：Inno Setup 生成 `SeaShelf-Setup-x.y.z.exe`，按用户安装到 `%LOCALAPPDATA%\Programs\SeaShelf`，不请求管理员权限。
- **安装内容**：主程序、`libvlc/` 原生库、`ffmpeg/ffprobe`、许可证文本、图标。
- **不注册**：Windows 服务、开机启动项、文件关联、协议处理。
- **卸载**：删除程序目录与开始菜单/桌面快捷方式；用户数据目录默认保留，卸载页提供"同时删除数据"选项。
- **体积预算**：程序 + 运行时约 90MB，libVLC 约 120MB，FFmpeg 约 60MB，合计 270～330MB，满足 N8。

### 2.5 本地目录布局

```text
%LOCALAPPDATA%\SeaShelf\
├─ data\
│  ├─ library.db              # 主库（WAL：library.db-wal / -shm）
│  └─ backups\                # 手动/自动备份产物
├─ cache\
│  ├─ artwork\{hash前2位}\     # 海报、背景图、剧集图（按 providerId 命名）
│  ├─ thumbs\{itemId}\        # 视频缩略图（按需生成）
│  ├─ steam\{appid}.jpg       # Steam 竖版封面
│  └─ covers\                 # 独立游戏封面
├─ logs\
│  └─ seashelf-YYYYMMDD.log   # Serilog 按天滚动，保留 30 天
└─ config\
   ├─ settings.json           # 权威配置（API Key 为 DPAPI 密文）
   └─ settings.backup.json    # 上次成功加载的副本
```

媒体文件所在目录**只读**：不移动、不改名、不删除（需求 7.6）。

---

## 3. 模块划分

### 3.1 模块清单

#### L0 基础设施（`IN`）

| 编号 | 模块 | 职责 | 不负责 |
|---|---|---|---|
| IN-01 | 路径服务 `AppPaths` | 计算数据/缓存/日志/配置目录；启动时确保目录存在 | 不决定缓存淘汰策略 |
| IN-02 | 配置存储 `ConfigStore` | `settings.json` 读写、版本迁移、DPAPI 加解密、损坏时回退备份 | 不理解配置项语义 |
| IN-03 | 日志 `Logging` | Serilog 初始化、滚动文件、日志导出打包 | 不做崩溃上报（无遥测） |
| IN-04 | 网络监测 `NetworkMonitor` | 周期性检测网络可达性（含代理可用性），发布在线/离线事件 | 不发起业务请求 |
| IN-05 | 单实例与生命周期 | Mutex、启动/关闭协调、未处理异常捕获 | 不承载业务 |
| IN-06 | DI 组合根 `AppBootstrap` | 注册接口与实现、加载配置、初始化数据库、启动后台队列 | 不写业务逻辑 |

#### L1 界面层（`UI`）

| 编号 | 模块 | 职责 | 不负责 |
|---|---|---|---|
| UI-01 | 外壳 `Shell` | 主窗口、侧边栏导航、路由栈、`Ctrl+K` 全局搜索聚焦、深色主题资源 | 不直接访问数据库 |
| UI-02 | 首页 `HomeView` | 继续观看、最近播放、分类入口、最近入库、空库引导 | 不计算聚合，只绑定 `HomeDashboard` |
| UI-03 | 影视模块 `VideoModule` | 海报墙（筛选/排序/虚拟化）、详情页、季集选择、待识别页 | 不解析文件名、不调 TMDB |
| UI-04 | 音乐模块 `MusicModule` | 专辑墙、专辑详情、底部常驻播放条、歌词面板 | 不读标签、不解析 LRC |
| UI-05 | 游戏模块 `GameModule` | 封面墙、详情侧滑、添加游戏向导、换封面 | 不解析 VDF、不监控进程 |
| UI-06 | 搜索页 `SearchView` | 分组结果、查看全部、空结果引导待识别 | 不实现检索 |
| UI-07 | 设置页 `SettingsView` | 媒体库、刮削、播放、游戏、关于与备份 | 不直接改文件 |
| UI-08 | 播放器浮层 `PlayerOverlay` | 视频渲染面、自绘控制条、字幕/音轨菜单、快捷键、自动隐藏 | 不做解码 |
| UI-09 | 共用控件库 | `PosterCard`、`VirtualizingWrapPanel` 封装、占位图、对话框、进度条 | — |
| UI-10 | 首次引导 `OnboardingView` | 选择影视/音乐/游戏目录、触发首次扫描、刮削提示 | 不写识别与刮削逻辑 |

#### L2 应用服务层（`AS`）

| 编号 | 模块 | 职责 | 不负责 |
|---|---|---|---|
| AS-01 | 库管理 `LibraryService` | 媒体库增删查、条目树查询、分页、待识别列表 | 不扫描文件系统 |
| AS-02 | 扫描调度 `ScanService` | 遍历目录、增量判断、扩展名分流、调用探测、汇总进度 | 不做文件名语义识别 |
| AS-03 | 识别匹配 `RecognitionService` | 文件名清洗、目录结构解析、置信度计算、候选查询、确认/手工建条目、写映射 | 不下载图片 |
| AS-04 | 刮削协调 `ScrapeService` | 刮削队列消费、离线暂停、重试退避、状态上报、图片落盘 | 不直接拼 HTTP 请求 |
| AS-05 | 播放服务 `PlaybackService` | 视频/音乐会话生命周期、字幕与音轨切换、进度节流保存、续播、播放策略 | 不实现解码 |
| AS-06 | 搜索服务 `SearchService` | 关键词归一化、FTS/LIKE 选择、跨类型分组、结果截断 | 不做 SQL 执行细节 |
| AS-07 | 首页聚合 `HomeService` | 继续观看、最近播放、分类计数、最近入库 | 不缓存跨会话数据 |
| AS-08 | 游戏服务 `GameService` | Steam 导入、独立游戏添加、启动、会话计时、时长落库、封面任务 | 不解析二进制格式细节 |
| AS-09 | 设置服务 `SettingsService` | 配置读写、变更广播、密钥加密、校验 | 不做界面 |
| AS-10 | 备份服务 `BackupService` | 数据库一致性备份、缓存与配置打包、恢复前安全副本 | — |
| AS-11 | 事件总线 `AppMessenger` | 强类型消息定义与包装 `WeakReferenceMessenger` | 不做业务判断 |

#### L3a 媒体引擎（`ME`）

| 编号 | 模块 | 职责 |
|---|---|---|
| ME-01 | `VlcHost` | 单例 `LibVLC` 创建与释放；硬解模式、日志级别、插件路径 |
| ME-02 | `VideoSession` | 视频 `MediaPlayer`、渲染面绑定、时长/位置/状态事件 |
| ME-03 | `AudioSession` | 音频 `MediaPlayer`（无视频输出）、队列、循环模式 |
| ME-04 | `TrackController` | 枚举/切换内嵌字幕轨、音轨；关闭字幕 |
| ME-05 | `SubtitleLoader` | 同名外挂字幕发现、语言后缀识别、编码探测与转码缓存 |
| ME-06 | `MediaProbe` | 调 ffprobe 读取时长、分辨率、编码、音轨/字幕轨 JSON |
| ME-07 | `ThumbnailExtractor` | 调 ffmpeg 抽帧到缓存，失败返回空 |
| ME-08 | `TagReader` | TagLib# 读取标题/艺术家/专辑/年份/曲号/内嵌封面/内嵌歌词 |
| ME-09 | `LyricsParser` | `.lrc` 读取、时间戳解析、编码探测（UTF-8/BOM/GBK） |

#### L3b 元数据引擎（`MD`）

| 编号 | 模块 | 职责 |
|---|---|---|
| MD-01 | `TmdbProvider` | `IMetadataProvider` 的 TMDB 实现：搜索、详情、季集、图片路径 |
| MD-02 | `NfoReader` | 读取同目录 `.nfo` 作为识别辅助证据（第一版只读） |
| MD-03 | `ArtworkCache` | 图片下载（限并发）、按 hash 命名、占位图、失败重试 |
| MD-04 | `ProviderHttp` | 统一 HTTP 客户端：代理、超时、重试、限速、User-Agent |

#### L3c 游戏引擎（`GE`）

| 编号 | 模块 | 职责 |
|---|---|---|
| GE-01 | `SteamLibraryReader` | 检测 Steam 根目录、解析 `libraryfolders.vdf` 与 `appmanifest_*.acf` |
| GE-02 | `ExeScanner` | 目录内 exe 发现与噪声过滤（卸载器、运行库、启动器） |
| GE-03 | `GameLauncher` | `steam://rungameid` 或直接 `Process.Start`，工作目录设置 |
| GE-04 | `ProcessSessionTracker` | 按安装目录匹配进程、轮询存活、返回会话时长 |
| GE-05 | `SteamGridDbProvider` | 独立游戏封面候选搜索；Steam CDN 封面路径拼接 |

#### L4 数据层（`DB`）

| 编号 | 模块 | 职责 |
|---|---|---|
| DB-01 | `LibraryDbContext` + 迁移 | 实体映射、外键、索引、迁移执行 |
| DB-02 | 仓储与查询 | 条目树、分页、进度、队列、游戏等查询；写入门闩 |
| DB-03 | `SearchIndex` | FTS5 表维护（插入/更新/删除同步）、trigram 查询、LIKE 兜底 |

### 3.2 业务模块 → 分层映射

需求文档按"影视/音乐/游戏/首页/搜索/设置"描述功能，本文按"层"组织工程。两者对应关系如下，避免后续开发找不到落点。

| 业务能力 | 界面层 | 应用服务层 | 引擎层 | 数据 |
|---|---|---|---|---|
| 首次配置 | UI-10 | AS-01 / AS-02 / AS-04 | ME-06 | libraries / settings.json |
| 影视浏览 | UI-03 | AS-01 | — | items / files |
| 影视播放 | UI-08 | AS-05 | ME-01～07 | progress |
| 影视识别 | UI-03（待识别页） | AS-02 / AS-03 | MD-01 / MD-02 | items / match_bindings |
| 影视刮削 | UI-07（状态） | AS-04 | MD-01 / MD-03 / MD-04 | scrape_queue / items |
| 音乐浏览 | UI-04 | AS-01 | — | items / files |
| 音乐播放与歌词 | UI-04 | AS-05 | ME-01/03/08/09 | progress |
| 游戏库 | UI-05 | AS-08 | GE-01/02 | games / items |
| 游戏启动与计时 | UI-05 | AS-08 | GE-03/04 | games |
| 游戏封面 | UI-05 | AS-08 | GE-05 / MD-03 | items.poster_path |
| 首页 | UI-02 | AS-07 | — | 多表只读 |
| 全局搜索 | UI-01 / UI-06 | AS-06 | — | DB-03 |
| 设置 | UI-07 | AS-09 | — | settings.json |
| 备份/日志导出 | UI-07 | AS-10 / IN-03 | — | data / cache / config |

### 3.3 模块依赖关系

```mermaid
flowchart LR
    subgraph UI
        Shell
        Views["Home / Video / Music / Game / Search / Settings"]
        Overlay["PlayerOverlay"]
    end

    subgraph Application
        Lib["LibraryService"]
        Scan["ScanService"]
        Rec["RecognitionService"]
        Scrape["ScrapeService"]
        Play["PlaybackService"]
        Search["SearchService"]
        Home["HomeService"]
        Game["GameService"]
        Set["SettingsService"]
        Backup["BackupService"]
    end

    subgraph Engines
        Probe["MediaProbe / Thumbnail"]
        Vlc["VLC Sessions"]
        Tags["TagReader / Lyrics"]
        Tmdb["MetadataProvider"]
        Steam["Steam/Process/Cover"]
    end

    subgraph Data
        Store["Repositories / FTS"]
        Cfg["ConfigStore"]
    end

    Shell --> Views
    Shell --> Overlay
    Views --> Lib
    Views --> Home
    Views --> Search
    Views --> Game
    Views --> Set
    Views --> Scrape
    Views --> Rec
    Overlay --> Play

    Scan --> Lib
    Scan --> Probe
    Scan --> Rec
    Rec --> Tmdb
    Rec --> Lib
    Scrape --> Tmdb
    Scrape --> Lib
    Play --> Vlc
    Play --> Tags
    Play --> Lib
    Home --> Lib
    Home --> Game
    Search --> Lib
    Game --> Steam
    Game --> Lib
    Set --> Cfg
    Backup --> Lib
    Backup --> Cfg
    Lib --> Store
    Game --> Store
    Scrape --> Store
    Play --> Store
    Scan --> Store
```

关键关系说明：

| 关系 | 类型 | 说明 |
|---|---|---|
| Shell → 各页面 ViewModel | 导航调用 | 通过 `INavigationService`，页面之间不互相引用 |
| ViewModel → 应用服务 | 同步/异步调用 | 只依赖接口；不感知引擎 |
| ScanService → RecognitionService | 编排调用 | 扫描识别每个文件后交给识别模块打分 |
| RecognitionService → IMetadataProvider | 可选调用 | 离线时跳过，直接产出"待确认" |
| ScrapeService → IMetadataProvider / IArtworkCache | 队列消费 | 串行/低并发，不阻塞界面 |
| PlaybackService → `VideoSession` / `AudioSession` | 组合 | 一个门面管理两条通道，负责互斥策略 |
| GameService → `ProcessSessionTracker` | 异步长任务 | 启动后不阻塞 UI，结束时写库并广播 |
| 所有写库模块 → `LibraryDbContext` | 共享数据层 | 写入经 `DbWriteGate` 串行 |
| 应用服务 → `AppMessenger` | 单向事件 | 只发布"已发生的事实"，不发布命令 |

### 3.4 数据所有权

每张表只有一个写入方。其他模块通过服务接口读取，不直接写。

| 数据 | 写入方 | 读取方 | 说明 |
|---|---|---|---|
| `libraries` | AS-01 | AS-02、UI-07 | 扫描前读取启用目录 |
| `items` | AS-01 / AS-03 | AS-04、AS-06、AS-07、UI 全部 | 识别模块负责标题、匹配字段；刮削只更新元数据字段 |
| `files` | AS-02 | AS-01、AS-05 | 探测结果由扫描写入 |
| `progress` | AS-05 | AS-07、UI-03 | 视频每 5 秒节流写；音乐播放时写一条 |
| `games` | AS-08 | AS-07、UI-05 | 含时长与最近游玩 |
| `scrape_queue` | AS-04 | AS-03、UI-07 | 识别成功即入队 |
| `match_bindings` | AS-03 | AS-03 | 路径 → 条目的已确认映射（自动或人工），重扫复用 |
| `settings.json` | AS-09（经 IN-02） | 全部模块 | 敏感值加密 |

**并发约定**：`items` 的元数据字段（title/overview/poster 等）可能被 AS-03 与 AS-04 先后写入。约定 AS-04 只更新 `original_title / year / overview / poster_path / backdrop_path / provider_id / match_state` 中的元数据部分，且以 `item.updated_at` 做乐观并发检查；冲突时重读后合并。

### 3.5 模块通信机制

| 机制 | 适用 | 例子 |
|---|---|---|
| 接口调用 | 请求-响应、需要结果 | UI 请求首页数据、播放服务请求探针 |
| `IProgress<T>` | 长任务进度 | 扫描进度、刮削进度、图片下载计数 |
| Messenger 事件 | 后台任务通知界面刷新 | `LibraryChangedMessage`、`ScrapeProgressMessage`、`PlaybackStateChangedMessage`、`GameSessionEndedMessage`、`SettingsChangedMessage` |
| 共享只读 DTO | 跨层传数据 | `MediaItemSummary`、`HomeDashboard` |

事件只用于"通知状态已变化"，不携带可变实体，避免界面与数据库对象耦合。

---

## 4. 接口设计

### 4.1 通用约定

- 所有异步方法接受可选 `CancellationToken`。
- 预期内的失败（离线、未配置、未找到、Steam 未安装）返回 `OperationResult<T>`，不抛异常；只有编程错误、IO 损坏、数据库异常才抛出。
- 查询返回只读集合（`IReadOnlyList<T>`），不向界面暴露 EF 实体。
- 所有服务注册为单例（应用服务无状态，状态在数据库与引擎会话中）。

```csharp
public enum OperationStatus
{
    Success,
    Offline,          // 当前无网，操作已跳过
    NotConfigured,    // 缺少 API Key / 路径等
    NotFound,
    Failed
}

public sealed record OperationResult<T>(OperationStatus Status, T? Value, string? Error = null)
{
    public bool IsSuccess => Status == OperationStatus.Success;
}
```

### 4.2 领域类型（节选）

```csharp
public enum LibraryType { Video, Music, Game }

public enum ItemType { Movie, Series, Season, Episode, Album, Track, Game }

public enum MatchState { Unmatched, Suggested, AutoMatched, ManualMatched, Failed }

public enum GameSource { Steam, Manual }

public sealed record Library(long Id, LibraryType Type, string RootPath, bool Enabled);

public sealed record MediaItemSummary(
    long Id, ItemType Type, string Title, string? OriginalTitle,
    int? Year, string? PosterPath, MatchState MatchState);

public sealed record MediaItemDetail(
    long Id, ItemType Type, string Title, string? OriginalTitle,
    int? Year, string? Overview, string? Genres, string? PosterPath, string? BackdropPath,
    int? SeasonNumber, int? EpisodeNumber, string? Artist,
    MatchState MatchState, IReadOnlyList<MediaFileInfo> Files,
    IReadOnlyList<SeasonInfo> Seasons);

public sealed record MediaFileInfo(
    long Id, string Path, long SizeBytes, long? DurationMs,
    int? Width, int? Height, string? VideoCodec);

public sealed record SeasonInfo(long Id, int Number, string? Title, int EpisodeCount);

public sealed record EpisodeInfo(
    long Id, int Number, string Title, long DurationMs,
    bool Watched, string? ThumbnailPath, long PositionMs);

public sealed record ContinueWatchingItem(MediaItemSummary Item, long PositionMs, long DurationMs);

// 查询与聚合 DTO
public enum ItemSort { Title, Year, AddedAt, LastPlayed }
public sealed record ItemQuery(
    IReadOnlyList<ItemType> Types,
    string? Keyword = null,
    int Page = 1,
    int PageSize = 60,
    ItemSort Sort = ItemSort.AddedAt,
    bool Descending = true);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

public sealed record ScanProgress(
    int Discovered, int Parsed, int Matched, int Pending, int Failed, string? CurrentPath);
public sealed record ScanSummary(
    int Added, int Updated, int Skipped, int Pending, int Failed, TimeSpan Elapsed);

public sealed record RecognitionCandidate(
    string Provider, string ProviderId, string Title, string? OriginalTitle,
    int? Year, double Confidence, string? PosterRemotePath);

public sealed record SearchResult(
    IReadOnlyList<MediaItemSummary> Video,
    IReadOnlyList<MediaItemSummary> Music,
    IReadOnlyList<MediaItemSummary> Games,
    int VideoTotal, int MusicTotal, int GameTotal);

public sealed record HomeDashboard(
    IReadOnlyList<ContinueWatchingItem> ContinueWatching,
    IReadOnlyList<MediaItemSummary> RecentMusic,
    IReadOnlyList<GameCard> RecentGames,
    IReadOnlyDictionary<LibraryType, int> Counts,
    IReadOnlyList<MediaItemSummary> RecentlyAdded);

public sealed record ScrapeQueueStatus(
    int Pending, int Running, int Done, int Failed,
    bool IsPaused, bool IsOnline, string? LastError);

public enum PlaybackChannel { Video, Audio }
public sealed record PlaybackSnapshot(
    PlaybackChannel Channel, long? ItemId, string? Title,
    bool IsPlaying, long PositionMs, long DurationMs, int Volume, double Rate,
    string? SubtitleTrackId, string? AudioTrackId);

public sealed record GameCard(
    long Id, string Title, string? CoverPath, GameSource Source,
    long PlaytimeSeconds, DateTimeOffset? LastPlayedAt, bool IsRunning);
```

### 4.3 应用服务接口

```csharp
namespace SeaShelf.Application.Abstractions;

// ---------- 库管理 ----------
public interface ILibraryService
{
    Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default);
    Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default);
    Task RemoveLibraryAsync(long libraryId, CancellationToken ct = default);

    Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default);
    Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default);
    Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default);
    Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default);
    Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default);

    Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default);

    event EventHandler<LibraryChangedEventArgs>? Changed;
}

// ---------- 扫描 ----------
public interface IScanService
{
    bool IsRunning { get; }
    Task<ScanSummary> ScanAsync(ScanScope scope, IProgress<ScanProgress>? progress = null, CancellationToken ct = default);
    event EventHandler<ScanCompletedEventArgs>? Completed;
}

// ---------- 识别 ----------
public interface IRecognitionService
{
    Task<IReadOnlyList<RecognitionCandidate>> SearchCandidatesAsync(
        ItemType type, string query, int? year, CancellationToken ct = default);

    Task AcceptCandidateAsync(long itemId, RecognitionCandidate candidate, CancellationToken ct = default);
    Task<long> CreateManualItemAsync(ManualItemInput input, CancellationToken ct = default);
    Task DismissPendingAsync(long itemId, CancellationToken ct = default);
}

// ---------- 刮削 ----------
public interface IScrapeService
{
    Task EnqueueAsync(IReadOnlyCollection<long> itemIds, ScrapeReason reason, CancellationToken ct = default);
    Task<ScrapeQueueStatus> GetStatusAsync(CancellationToken ct = default);
    Task<ScrapeRunSummary> RunNowAsync(CancellationToken ct = default);
    void Pause();
    void Resume();
    Task RetryFailedAsync(CancellationToken ct = default);
    event EventHandler<ScrapeProgressEventArgs>? ProgressChanged;
}

// ---------- 播放 ----------
public interface IPlaybackService
{
    Task PlayVideoAsync(long itemId, long? fileId = null, CancellationToken ct = default);
    Task PlayAlbumAsync(long albumId, int startTrackIndex = 0, CancellationToken ct = default);
    Task PlayTrackAsync(long trackId, CancellationToken ct = default);

    Task PauseAsync();
    Task ResumeAsync();
    Task SeekAsync(long positionMs);
    Task SetVolumeAsync(int volume0To100);
    Task SetRateAsync(double rate);

    Task<VideoPlaybackState?> GetVideoStateAsync();
    Task<AudioPlaybackState?> GetAudioStateAsync();

    Task<IReadOnlyList<TrackOption>> GetSubtitleTracksAsync();
    Task<IReadOnlyList<TrackOption>> GetAudioTracksAsync();
    Task<IReadOnlyList<ExternalSubtitle>> GetExternalSubtitlesAsync();
    Task SelectSubtitleAsync(string? trackId);
    Task SelectAudioTrackAsync(string trackId);

    event EventHandler<PlaybackStateChangedEventArgs>? StateChanged;
    event EventHandler<PlaybackProgressEventArgs>? ProgressTick;
}

// ---------- 搜索 ----------
public interface ISearchService
{
    Task<SearchResult> SearchAsync(string keyword, int limitPerGroup = 8, CancellationToken ct = default);
}

// ---------- 首页 ----------
public interface IHomeService
{
    Task<HomeDashboard> GetDashboardAsync(CancellationToken ct = default);
}

// ---------- 游戏 ----------
public interface IGameService
{
    Task<IReadOnlyList<GameCard>> GetGamesAsync(GameQuery query, CancellationToken ct = default);
    Task<GameDetail?> GetGameAsync(long itemId, CancellationToken ct = default);
    Task<SteamImportSummary> ImportFromSteamAsync(CancellationToken ct = default);
    Task<OperationResult<GameDetail>> AddManualGameAsync(string exePath, string? displayName, CancellationToken ct = default);
    Task<LaunchResult> LaunchAsync(long itemId, CancellationToken ct = default);
    Task<GameSession?> GetRunningSessionAsync(long itemId);
    Task SetPlaytimeAsync(long itemId, TimeSpan total, CancellationToken ct = default);   // P1 手动修正
    Task SetCoverAsync(long itemId, string? localImagePath, CancellationToken ct = default);
    event EventHandler<GameSessionEndedEventArgs>? SessionEnded;
}

// ---------- 设置 ----------
public interface ISettingsService
{
    AppSettings Current { get; }
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
    Task ReloadAsync(CancellationToken ct = default);
    event EventHandler<SettingsChangedEventArgs>? Changed;
}

// ---------- 备份 ----------
public interface IBackupService
{
    Task<BackupResult> CreateAsync(string targetDirectory, CancellationToken ct = default);
    Task<OperationResult<string>> RestoreAsync(string backupFilePath, CancellationToken ct = default);
}
```

### 4.4 引擎接口

```csharp
namespace SeaShelf.Media.Abstractions;

public interface IMediaProbe
{
    Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken ct = default);
}

public interface IThumbnailExtractor
{
    Task<string?> ExtractAsync(string filePath, long atMilliseconds, CancellationToken ct = default);
}

public interface IMusicTagReader
{
    Task<MusicTag?> ReadAsync(string filePath, CancellationToken ct = default);
}

public interface ILyricsParser
{
    /// <summary>优先同名 .lrc；否则返回内嵌歌词；都没有返回 null。</summary>
    Task<Lyrics?> LoadAsync(string audioFilePath, CancellationToken ct = default);
}

namespace SeaShelf.Metadata.Abstractions;

public interface IMetadataProvider
{
    string Name { get; }   // "tmdb"
    bool RequiresNetwork { get; }

    Task<IReadOnlyList<MetadataCandidate>> SearchMovieAsync(
        string title, int? year, string language, CancellationToken ct = default);
    Task<IReadOnlyList<MetadataCandidate>> SearchSeriesAsync(
        string title, int? year, string language, CancellationToken ct = default);
    Task<MovieMetadata?> GetMovieAsync(string providerId, string language, CancellationToken ct = default);
    Task<SeriesMetadata?> GetSeriesAsync(string providerId, string language, CancellationToken ct = default);
    Task<EpisodeMetadata?> GetEpisodeAsync(
        string providerId, int season, int episode, string language, CancellationToken ct = default);
}

public interface IArtworkCache
{
    Task<string?> DownloadAsync(string remotePath, ArtworkKind kind, CancellationToken ct = default);
    string? ResolveLocal(string relativePath);
}

public interface INfoReader
{
    Task<NfoMetadata?> TryReadAsync(string mediaFilePath, CancellationToken ct = default);
}

namespace SeaShelf.Games.Abstractions;

public interface ISteamLibraryReader
{
    Task<string?> DetectSteamRootAsync();
    Task<IReadOnlyList<SteamApp>> ReadInstalledAppsAsync(string steamRoot, CancellationToken ct = default);
}

public interface IExeScanner
{
    Task<IReadOnlyList<string>> FindExecutablesAsync(string directory, CancellationToken ct = default);
}

public interface IGameProcessTracker
{
    Task<GameSessionResult> TrackAsync(
        GameLaunchHandle handle, TimeSpan pollInterval, CancellationToken ct = default);
}

public interface ICoverProvider
{
    Task<IReadOnlyList<CoverCandidate>> SearchAsync(string gameName, CancellationToken ct = default);
}
```

### 4.5 数据与基础设施接口

```csharp
namespace SeaShelf.Data.Abstractions;

public interface ISearchIndex
{
    Task<IReadOnlyList<SearchHit>> QueryAsync(
        string keyword, ItemTypeMask types, int limit, CancellationToken ct = default);
    Task IndexItemAsync(long itemId, CancellationToken ct = default);
    Task RemoveItemAsync(long itemId, CancellationToken ct = default);
}

public interface IDbWriteGate
{
    Task<IDisposable> EnterAsync(CancellationToken ct = default);
}

namespace SeaShelf.Infrastructure.Abstractions;

public interface IConfigStore
{
    AppSettings Load();                       // 损坏时自动回退 backup 并记录日志
    void Save(AppSettings settings);          // 先写临时文件再原子替换
}

public interface INetworkMonitor
{
    bool IsOnline { get; }
    Task RefreshAsync(CancellationToken ct = default);
    event EventHandler<bool>? OnlineChanged;
}

public interface IAppLogger
{
    void Info(string template, params object?[] args);
    void Warn(string template, params object?[] args);
    void Error(Exception ex, string template, params object?[] args);
}
```

### 4.6 界面层契约

```csharp
public interface INavigationService
{
    void NavigateTo(PageKey key, object? parameter = null);
    void GoBack();
    bool CanGoBack { get; }
}

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message);
    Task<string?> PickFileAsync(string filter);
    Task<string?> PickFolderAsync();
    Task ShowErrorAsync(string title, string message);
}

// Messenger 消息（readonly record struct / sealed record）
public sealed record LibraryChangedMessage(LibraryChangeKind Kind, long? ItemId);
public sealed record ScanProgressMessage(ScanProgress Progress);
public sealed record ScrapeProgressMessage(ScrapeQueueStatus Status);
public sealed record PlaybackStateChangedMessage(PlaybackChannel Channel, PlaybackSnapshot Snapshot);
public sealed record GameSessionEndedMessage(long ItemId, TimeSpan Duration);
public sealed record SettingsChangedMessage(AppSettings Settings);
```

---

## 5. 关键流程设计

### 5.1 启动流程

```mermaid
sequenceDiagram
    participant Entry as App Entry
    participant Boot as AppBootstrap
    participant Cfg as ConfigStore
    participant Db as LibraryDbContext
    participant Shell as Shell
    participant Home as HomeService
    participant Net as NetworkMonitor
    participant Scan as ScanService
    participant Scrape as ScrapeService

    Entry->>Boot: 启动
    Boot->>Boot: 单实例 Mutex 检查
    Boot->>Cfg: 加载 settings.json（失败回退备份）
    Boot->>Db: 打开 library.db（WAL）+ 执行迁移
    Boot->>Shell: 构建主窗口并显示骨架
    par 异步加载
        Boot->>Home: GetDashboardAsync()
        Home-->>Shell: 首页数据 → 刷新
    and
        Boot->>Net: 检测网络
        Net-->>Scrape: 在线/离线
    and
        Boot->>Scan: 若开启自动增量扫描则后台执行
        Scan-->>Shell: 进度消息
    end
```

**首次运行**：数据库中没有任何媒体库时，主窗口首帧后直接进入 `OnboardingView`（UI-10），按需求 9.1 的步骤收集目录、执行首次扫描、询问是否刮削；每步可跳过，完成后回到首页。

**3 秒冷启动的时间预算**（N2，1 万条目）：

| 步骤 | 预算 |
|---|---|
| 进程启动 + WPF 初始化 | ≤ 900ms |
| 配置加载 + DPAPI 解密 | ≤ 100ms |
| 数据库打开 + 迁移检查 | ≤ 300ms |
| 主窗口首帧 | ≤ 800ms |
| 首页首屏查询（4 组 LIMIT 查询） | ≤ 500ms |
| 其余（图标、图片异步解码） | 不阻塞首帧 |

关键约束：启动阶段**不**做全量扫描、不等待图片下载、不检查刮削队列完成；首页图片走异步解码与占位图。

### 5.2 扫描与识别

```mermaid
sequenceDiagram
    participant UI as ScanPage
    participant Scan as ScanService
    participant Lib as LibraryService
    participant Probe as MediaProbe
    participant Rec as RecognitionService
    participant Nfo as NfoReader
    participant Md as MetadataProvider
    participant Scrape as ScrapeService
    participant Db as Data

    UI->>Scan: ScanAsync(scope)
    Scan->>Lib: GetLibrariesAsync()
    loop 每个启用目录
        Scan->>Scan: 遍历文件，扩展名分流
        Scan->>Db: 读取已存在 files(path_key)
        alt 路径/大小/mtime 未变
            Scan->>Scan: 跳过（增量）
        else 新文件或已变更
            Scan->>Probe: ProbeAsync(path)
            Probe-->>Scan: 时长/编码/轨道
            Scan->>Rec: 分析文件（目录结构 + 文件名 + nfo）
            Rec->>Nfo: TryReadAsync(path)
            Nfo-->>Rec: 标题/年份/ID（可能为空）
            Rec->>Rec: 清洗名称、提取标题/年份/季集
            alt 在线且候选可信
                Rec->>Md: SearchMovie/Series
                Md-->>Rec: 候选列表
                Rec->>Rec: 置信度打分
            else 离线
                Rec->>Rec: 仅本地证据，标记 Suggested
            end
            Rec->>Db: 写 items / files / match_bindings
            alt 自动匹配成功
                Rec->>Scrape: EnqueueAsync(itemId)
            else 低置信度
                Rec->>Db: 写 items.match_state = Suggested/Unmatched
            end
        end
        Scan-->>UI: IProgress<ScanProgress>
    end
    Scan-->>UI: ScanSummary（新增/更新/待识别/失败）
```

**增量判定键**：`files.path_key = 规范化绝对路径`；比较 `size_bytes` 与 `mtime_utc`。三者一致即跳过探测。

**识别分支的输入**（按优先级）：

| 证据 | 用途 | 权重 |
|---|---|---|
| 同名 `.nfo`（`<movie>`/`<tvshow>`） | 标题、年份、TMDB id | 最高，命中即直采 |
| 目录结构（剧名 / Season xx / 第xx集） | 剧集类型与季集号 | 高 |
| 文件名清洗结果 | 标题、年份、季集、版本 | 主证据 |
| 同目录 `poster.jpg` / `folder.jpg` | 仅作存在性辅助 | 低 |

**剧集目录识别规则**：季目录名匹配 `Season \d+`、`S\d{2}`、`第[一二三四五六七八九十\d]+季`、`Specials`；集号匹配 `E\d+`、`EP?\d+`、`第\d+[集话]`、`\d{2,3}`。

**写库策略**：同一影片的多个文件（不同版本）合并到同一个 `item`；`files` 多条，详情页提供"选择文件播放"。判重键为 `(provider_id, 类型)`（已匹配）或规范化标题+年份（未匹配）。

### 5.3 刮削

```mermaid
sequenceDiagram
    participant Rec as RecognitionService
    participant Scrape as ScrapeService
    participant Q as scrape_queue
    participant Net as NetworkMonitor
    participant Md as MetadataProvider
    participant Art as ArtworkCache
    participant Db as items

    Rec->>Scrape: Enqueue(itemId, NewItem)
    loop 队列消费（单消费者）
        Scrape->>Q: 取下一条（state=Pending, next_attempt ≤ now）
        alt 离线或已暂停
            Scrape->>Scrape: 等待 OnlineChanged / Resume
        else 在线
            Scrape->>Md: 查询详情（语言：zh-CN → en-US 回退）
            alt 命中
                Scrape->>Art: 下载 poster / backdrop
                Art-->>Scrape: 本地相对路径
                Scrape->>Db: 更新元数据 + match_state
                Scrape->>Q: state=Done
            else 未命中/失败
                Scrape->>Q: attempts+1, 指数退避, last_error
            end
        end
        Scrape-->>Scrape: 发布 ScrapeProgressMessage
    end
```

- 并发度默认 2（设置项），队列按 `priority`（新条目 > 重试）与 `id` 排序。
- 退避：`min(2^attempts × 30s, 6h)`；`attempts ≥ 5` 标记 `Failed`，等待手动重试。
- 剧集：先刮剧级，再按季集补分集；分集缺图回退剧级图。
- 任何失败不阻塞播放，条目显示"未刮削"占位。

### 5.4 视频播放与续播

```mermaid
sequenceDiagram
    participant Det as DetailPage
    participant Play as PlaybackService
    participant Lib as LibraryService
    participant Vlc as VideoSession
    participant Sub as SubtitleLoader
    participant Db as progress

    Det->>Play: PlayVideoAsync(itemId, fileId?)
    Play->>Lib: GetFilesAsync(itemId)
    Play->>Db: 读取 progress
    Play->>Vlc: 创建/复用 MediaPlayer 并 SetMedia
    Play->>Sub: 发现同名外挂字幕并挂载
    Play->>Vlc: 枚举内嵌字幕/音轨
    alt progress 存在且 5%–95% 且自动续播开启
        Play->>Vlc: Seek(positionMs)
    end
    loop 播放中每 5 秒
        Play->>Db: 写 position_ms（节流）
    end
    Play->>Play: 暂停/关闭/切集时强制写一次
    Play-->>Det: StateChanged / ProgressTick 事件
```

**播放策略**（模块级约定）：

| 场景 | 行为 |
|---|---|
| 音乐播放中打开视频 | 自动暂停音乐；视频结束后不自动恢复（避免意外出声） |
| 视频播放中切到音乐页 | 视频继续（窗口模式）；全屏时需先退出全屏 |
| 关闭视频 | 写进度、释放媒体、保留 LibVLC 实例 |
| 切集 | 先写当前集进度，再加载下一集 |
| 断网 | 无影响，播放器不发起网络请求 |

**外挂字幕发现**：与视频同目录、同主文件名、扩展名 `.srt/.ass/.ssa/.vtt`；带语言后缀（`.zh`、`.chs`、`.cht`、`.en`）时作为标签；设置中可指定优先语言。

**字幕编码**：读取前 4KB 做 BOM 与 UTF-8 合法性检测，疑为 GBK 时用 `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)` 解码并转存 UTF-8 临时字幕给 libVLC；原文件不改动。

### 5.5 音乐播放与歌词

```mermaid
sequenceDiagram
    participant Alb as AlbumDetail
    participant Play as PlaybackService
    participant Lib as LibraryService
    participant Audio as AudioSession
    participant Tag as TagReader
    participant Lyr as LyricsParser
    participant Db as progress

    Alb->>Play: PlayAlbumAsync(albumId, startIndex)
    Play->>Lib: 读取曲目列表（按 disc/track 排序）
    loop 每首
        Play->>Audio: 播放文件
        Play->>Db: upsert progress（position=0, play_count+1, updated_at=now）
        Play->>Tag: 读取内嵌封面/歌词（缓存）
        Play->>Lyr: LoadAsync(path)
        Lyr-->>Play: 逐行时间戳
        Play-->>Alb: ProgressTick（含当前行索引）
    end
```

- 播放队列即专辑曲目顺序；`下一首/上一首` 在队列内移动；播完停止。
- 歌词面板默认读取同名 `.lrc`；无则读内嵌歌词；都没有显示"暂无歌词"。
- `.lrc` 编码：UTF-8（含 BOM）优先，失败回退 GBK。
- 底部播放条跨页面常驻由 `Shell` 承载，`PlaybackService` 的音频通道与页面生命周期无关。

### 5.6 游戏添加、启动与计时

```mermaid
sequenceDiagram
    participant UI as GameModule
    participant Game as GameService
    participant Steam as SteamLibraryReader
    participant Track as ProcessTracker
    participant Db as games
    participant Msg as Messenger

    UI->>Game: ImportFromSteamAsync()
    Game->>Steam: ReadInstalledAppsAsync()
    Steam-->>Game: appid/name/installdir
    Game->>Db: upsert games（source=steam）
    Game->>Game: 异步下载官方竖版封面

    UI->>Game: LaunchAsync(itemId)
    Game->>Db: 读取 launch_target
    alt Steam 游戏
        Game->>Game: Process.Start("steam://rungameid/<appid>")
    else 独立游戏
        Game->>Game: Process.Start(exe, workingDir=exe 所在目录)
    end
    Game->>Db: running_since_utc = now
    Game->>Track: TrackAsync(handle, 3s)
    Track->>Track: 每 3s 扫描进程，匹配安装目录
    Track-->>Game: 会话结束（时长）
    Game->>Db: playtime_seconds += 时长；last_played_at = now
    Game->>Msg: GameSessionEndedMessage
```

**Steam 游戏计时细则**（需求 7.7 只写了"监控进程树"，这里细化）：

1. `steam://rungameid` 拉起的进程是 Steam 的子进程，不是本软件的子进程，无法用 `Process.WaitForExit`。
2. 启动后 60 秒内，每 3 秒枚举进程，匹配规则：进程可执行文件路径位于该游戏的安装目录（`installdir`）之下，且进程名不在排除表（`steam.exe`、`steamwebhelper.exe`、`gameoverlayui.exe`、`crashpad_handler.exe` 等）。
3. 找到匹配进程后，继续轮询其存活；进程退出即会话结束，时长 = 实际匹配持续时间（不含启动前的等待）。
4. 60 秒内未匹配到进程：记录 0 时长并写日志，界面提示"未能确认游戏进程，时长未记录"，不影响启动。
5. 独立游戏若由第三方启动器再拉起，采用同样的目录匹配逻辑（工作目录与安装目录一致）。
6. 异常退出（本软件被杀）：`running_since_utc` 留在库中，下次启动时若该时间超过 24 小时则丢弃并记日志，避免累计错误时长。

### 5.7 全局搜索

```text
Ctrl+K / 点击搜索框
  → 输入防抖 250ms
  → SearchService.Search(keyword)
      → 归一化：去首尾空白、全角转半角、大小写折叠
      → 若长度 ≥ 3：FTS5 trigram MATCH（title, original_title, artist）
      → 若长度 ≤ 2：LIKE '%kw%'（标题、原名、艺术家），限 200 行内扫描
      → 按类型分组：影视（Movie/Series）、音乐（Album/Track）、游戏
      → 每组取 8 条，返回总数
  → 结果页展示；"查看全部"带 query 跳转到对应模块列表
```

- 搜索只查本地数据库，离线完全可用（AC6、AC8）。
- 空结果时，若存在待识别条目，显示"去待识别队列看看"。

### 5.8 首页聚合

`HomeService.GetDashboardAsync` 一次并发执行四组只读查询：

| 区块 | 查询 | 规则 |
|---|---|---|
| 继续观看 | `progress` join `items` | 仅视频类；`position/duration` 在 5%～95%；按 `updated_at` 倒序取 12 |
| 最近播放 | `progress`（音乐）+ `games` | 音乐按专辑去重取 8；游戏按 `last_played_at` 倒序取 8 |
| 分类入口 | `items` 计数 | 影视（Movie+Series）、音乐（Album）、游戏（Game）三组计数 |
| 最近入库 | `items` | 按 `created_at` 倒序取 12，排除 Season/Episode |

聚合结果 30 秒内存缓存；`LibraryChangedMessage` / `GameSessionEndedMessage` 到达时失效。

---

## 6. 数据设计

### 6.1 表结构

在需求文档 7.5 的基础上补全（新增字段与表在第 13 章登记）。

```sql
-- 媒体库根目录
CREATE TABLE libraries (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    type        TEXT    NOT NULL CHECK (type IN ('video','music','game')),
    root_path   TEXT    NOT NULL,
    enabled     INTEGER NOT NULL DEFAULT 1,
    created_at  TEXT    NOT NULL,
    UNIQUE (type, root_path)
);

-- 统一条目表（树形）
CREATE TABLE items (
    id               INTEGER PRIMARY KEY AUTOINCREMENT,
    type             TEXT    NOT NULL CHECK (type IN
                       ('movie','series','season','episode','album','track','game')),
    library_id       INTEGER REFERENCES libraries(id) ON DELETE SET NULL,
    parent_id        INTEGER REFERENCES items(id) ON DELETE CASCADE,
    title            TEXT    NOT NULL,
    original_title   TEXT,
    sort_title       TEXT,
    artist           TEXT,                 -- 音乐：艺术家 / 专辑艺术家
    year             INTEGER,
    overview         TEXT,
    genres           TEXT,                 -- 逗号分隔，如 "科幻,冒险"
    poster_path      TEXT,                 -- 相对 cache 目录
    backdrop_path    TEXT,
    season_number    INTEGER,
    episode_number   INTEGER,
    match_state      TEXT    NOT NULL DEFAULT 'unmatched',
    match_confidence REAL,
    provider         TEXT,                 -- 'tmdb'
    provider_id      TEXT,                 -- TMDB id
    created_at       TEXT    NOT NULL,
    updated_at       TEXT    NOT NULL
);

-- 文件（一个条目可对应多个版本）
CREATE TABLE files (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id         INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
    path            TEXT    NOT NULL,
    path_key        TEXT    NOT NULL UNIQUE,   -- 规范化绝对路径
    size_bytes      INTEGER NOT NULL,
    mtime_utc       TEXT    NOT NULL,
    duration_ms     INTEGER,
    width           INTEGER,
    height          INTEGER,
    video_codec     TEXT,
    audio_codec     TEXT,
    container       TEXT,
    audio_tracks    TEXT,                      -- JSON 数组
    subtitle_tracks TEXT,                      -- JSON 数组
    last_probed_at  TEXT
);

-- 播放进度（视频与音乐共用；音乐用于最近播放与计数）
CREATE TABLE progress (
    item_id       INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
    position_ms   INTEGER NOT NULL DEFAULT 0,
    duration_ms   INTEGER,
    play_count    INTEGER NOT NULL DEFAULT 0,
    completed     INTEGER NOT NULL DEFAULT 0,  -- 1 = 已看完（≥95%），用于集列表已看标记
    updated_at    TEXT    NOT NULL
);

-- 游戏专属信息
CREATE TABLE games (
    item_id          INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
    source           TEXT    NOT NULL CHECK (source IN ('steam','manual')),
    steam_appid      TEXT,
    launch_target    TEXT    NOT NULL,
    working_dir      TEXT,
    cover_remote     TEXT,
    playtime_seconds INTEGER NOT NULL DEFAULT 0,
    last_played_at   TEXT,
    running_since_utc TEXT,                   -- 会话中非空；崩溃恢复用
    installed_dir    TEXT                     -- 进程匹配用
);

-- 刮削队列
CREATE TABLE scrape_queue (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id         INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
    provider        TEXT    NOT NULL,
    state           TEXT    NOT NULL DEFAULT 'pending',
    priority        INTEGER NOT NULL DEFAULT 100,
    attempts        INTEGER NOT NULL DEFAULT 0,
    last_error      TEXT,
    next_attempt_at TEXT,
    created_at      TEXT    NOT NULL,
    updated_at      TEXT    NOT NULL
);

-- 路径 → 条目的已确认映射（自动或人工），重扫复用
CREATE TABLE match_bindings (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    library_id    INTEGER NOT NULL REFERENCES libraries(id) ON DELETE CASCADE,
    relative_path TEXT    NOT NULL,           -- 相对库根目录
    size_bytes    INTEGER NOT NULL,           -- 防同名换文件
    item_id       INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
    confidence    REAL    NOT NULL,
    bound_by      TEXT    NOT NULL CHECK (bound_by IN ('auto','manual')),
    created_at    TEXT    NOT NULL,
    UNIQUE (library_id, relative_path, size_bytes)
);
```

**为什么用 `items.match_state='suggested'/'unmatched'` 表示待识别，而不单设队列表**：待识别条目本身已经是 `items` 中的一行（有标题占位、有文件、能在待识别页展示）；单设队列表会导致同一实体两处存储、状态同步复杂。`match_bindings` 只记录"路径 → 条目"的已确认结果。

### 6.2 索引

```sql
CREATE INDEX ix_items_type            ON items(type);
CREATE INDEX ix_items_parent          ON items(parent_id);
CREATE INDEX ix_items_match_state     ON items(match_state);
CREATE INDEX ix_items_library         ON items(library_id);
CREATE INDEX ix_items_created         ON items(created_at DESC);
CREATE INDEX ix_files_item            ON files(item_id);
CREATE INDEX ix_files_mtime           ON files(mtime_utc);
CREATE INDEX ix_progress_updated      ON progress(updated_at DESC);
CREATE INDEX ix_games_last_played     ON games(last_played_at DESC);
CREATE INDEX ix_scrape_state_next     ON scrape_queue(state, next_attempt_at);
CREATE INDEX ux_scrape_item           ON scrape_queue(item_id, provider);
```

### 6.3 全文检索

```sql
CREATE VIRTUAL TABLE items_fts USING fts5(
    title, original_title, artist,
    content='items', content_rowid='id',
    tokenize='trigram'
);

-- 触发器保持同步（INSERT / UPDATE / DELETE）
CREATE TRIGGER items_ai AFTER INSERT ON items BEGIN
  INSERT INTO items_fts(rowid, title, original_title, artist)
  VALUES (new.id, new.title, new.original_title, new.artist);
END;
CREATE TRIGGER items_ad AFTER DELETE ON items BEGIN
  INSERT INTO items_fts(items_fts, rowid, title, original_title, artist)
  VALUES ('delete', old.id, old.title, old.original_title, old.artist);
END;
CREATE TRIGGER items_au AFTER UPDATE OF title, original_title, artist ON items BEGIN
  INSERT INTO items_fts(items_fts, rowid, title, original_title, artist)
  VALUES ('delete', old.id, old.title, old.original_title, old.artist);
  INSERT INTO items_fts(rowid, title, original_title, artist)
  VALUES (new.id, new.title, new.original_title, new.artist);
END;
```

- trigram 对中文子串有效，但要求查询串长度 ≥ 3；1～2 字走 `LIKE`。
- `LIKE` 查询加 `LIMIT`，并对 `items.type` 做过滤，避免全表扫描拖慢输入。
- 数据库初始化时校验 `PRAGMA compile_options` 含 `ENABLE_FTS5`；不含则降级为纯 `LIKE` 并记日志（Microsoft.Data.Sqlite 自带 SQLite 默认包含 FTS5，此项为兜底）。

### 6.4 连接与事务

| 项 | 设置 |
|---|---|
| 日志模式 | `PRAGMA journal_mode=WAL` |
| 同步级别 | `PRAGMA synchronous=NORMAL`（N7 容错：最多丢最后一次进度写入） |
| 外键 | `PRAGMA foreign_keys=ON` |
| 忙等待 | `PRAGMA busy_timeout=5000` |
| 读并发 | 多个只读连接 |
| 写并发 | `DbWriteGate` 串行；批量写（扫描）使用单事务分批提交（每 500 行） |
| 备份 | `VACUUM INTO '<target>'` 获得一致性快照；恢复前先复制当前库为 `.bak` |

### 6.5 迁移与版本

- 使用 EF Core Migrations，迁移在启动时执行；`PRAGMA user_version` 记录架构版本。
- 迁移前自动执行一次 `VACUUM INTO data\backups\pre-migrate-{version}.db`。
- 迁移失败：不启动主界面，显示错误页与日志路径，提供"用备份恢复"按钮。
- 配置版本单独由 `settings.json.version` 管理，与数据库版本无关。

### 6.6 缓存设计

| 缓存 | 内容 | 命名 | 失效 |
|---|---|---|---|
| 图片 | 海报/背景/剧集图 | `artwork/{providerId前2位}/{providerId}-{kind}.jpg` | 刮削更新时覆盖；不主动清理 |
| 缩略图 | 视频抽帧 | `thumbs/{fileId}.jpg` | 文件 mtime 变化时重生成 |
| Steam 封面 | 竖版封面 | `steam/{appid}.jpg` | 导入时下载一次 |
| 播放器字幕 | 转码后的 UTF-8 字幕 | `cache/subtitles/{fileHash}.ass` | 源字幕 mtime 变化时重生成 |

图片加载：`BitmapImage` 设置 `DecodePixelWidth`（按卡片宽度 2 倍），配合 `VirtualizingWrapPanel` 只解码可见项（N3、N6）。

---

## 7. 配置设计

`settings.json` 为唯一权威配置（用户已确认），数据库不设 `settings` 表。

```jsonc
{
  "version": 1,
  "playback": {
    "defaultVolume": 80,
    "autoResume": true,
    "hardwareDecoding": true,          // 花屏时可关
    "subtitle": { "preferredLanguage": "zh", "fontSize": 36, "color": "White" }
  },
  "metadata": {
    "tmdbApiKeyEnc": "<DPAPI 密文 Base64>",
    "language": "zh-CN",
    "fallbackLanguage": "en-US",
    "proxy": { "enabled": false, "url": "http://127.0.0.1:7890" },
    "concurrency": 2
  },
  "scan": {
    "autoIncrementalOnStartup": true,
    "probeConcurrency": 4,
    "videoExtensions": [".mkv", ".mp4", ".avi", ".mov", ".ts", ".m2ts", ".wmv"],
    "audioExtensions": [".flac", ".ape", ".m4a", ".wav", ".mp3", ".aac", ".ogg"]
  },
  "games": {
    "steamRoot": null,                 // null = 自动检测
    "steamGridDbKeyEnc": "<DPAPI 密文 Base64>",
    "pollIntervalSeconds": 3
  },
  "ui": { "theme": "dark", "sidebarCollapsed": false },
  "logging": { "minimumLevel": "Information", "retainDays": 30 }
}
```

- 密钥写入前用 `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)`；读取失败（换用户/换机）时清空并提示重新填写。
- 保存流程：写 `settings.tmp` → 校验反序列化 → 原子替换 `settings.json` → 备份为 `settings.backup.json`。
- 变更后由 `SettingsService` 发布 `SettingsChangedMessage`；网络监测、播放默认值、扫描并发在内存中即时生效，Steam 路径变更需重新导入。

---

## 8. 关键算法与策略

### 8.1 文件名清洗

输入：去掉扩展名后的文件名与所在目录链。处理顺序：

1. 全角转半角、统一分隔符（`_`、`.`、`-` → 空格，多空格合并）。
2. 去除方括号/圆括号内的发布组、字幕组、语言标记（`[VCB-Studio]`、`[简繁]`、`(BDrip)`）。
3. 去除噪声词：分辨率（`1080p/2160p/4K`）、片源（`WEB-DL/BluRay/HDTV`）、编码（`x264/x265/HEVC/H.264`）、音频（`DDP5.1/AAC/FLAC`）、`10bit`、`REMUX`、`PROPER`、`REPACK`。
4. 提取年份：末尾 4 位且 1900～2100，提取后从标题中移除。
5. 提取季集：`SxxExx`、`Season x`、`第x季`、`第x集`；提取后从标题中移除。
6. 剩余部分作为候选标题，保留原样作为 `original_title` 备选。

规则表放在 `SeaShelf.Domain.Recognition.NameCleaner`，用 `tests/SeaShelf.Domain.Tests` 的样例集回归（覆盖中英混合、动漫命名、多版本后缀）。

### 8.2 置信度与阈值

| 情形 | 分值 |
|---|---|
| NFO 直接给出 provider id | 0.99 |
| 清洗标题与候选标题完全一致 + 年份一致 | 0.95 |
| 标题一致 + 年份相差 ±1 | 0.85 |
| 标题模糊相似度 ≥ 0.90（Jaro-Winkler） | 0.75 |
| 剧集目录结构完整（季 + 集）且剧名匹配 | +0.05 |
| 同目录存在海报/背景图 | +0.02 |

- `≥ 0.85`：自动入库并发起刮削。
- `0.60 ～ 0.85`：`match_state=suggested`，进入待识别页并带候选。
- `< 0.60`：`unmatched`，待识别页只给手工搜索。
- 阈值存为常量，后续可根据实际命中率调整；验收以 AC1 的"≥90% 自动识别"为准。

### 8.3 多版本合并

同一部影片的多个文件不丢弃：按 `(provider_id)` 或 `(清洗标题, 年份)` 找到已有 `item` 后，仅新增 `files` 记录。详情页主按钮播放最近一次播放的文件，其余版本在"文件"菜单中列出（文件名 + 分辨率 + 大小）。

### 8.4 离线判定

`INetworkMonitor` 每 30 秒检测一次，并在每次刮削请求失败（超时/DNS）时立即置为离线：

- 检测方式：对 TMDB 域名发 HEAD 请求（经代理配置），超时 5 秒；失败再测一次。
- 离线时：刮削队列暂停但不失败（`state` 保持 `pending`，不累加 `attempts`）；搜索、浏览、播放、游戏启动完全不感知。
- 恢复在线：发布事件，队列自动继续；界面提示"网络已恢复，继续刮削"。

### 8.5 续播写入节流

- 视频：`PositionChanged` 事件每 250ms 一次，但只在距上次写库 ≥ 5 秒且位置变化 ≥ 1 秒时写；暂停、停止、切集、关窗强制写。
- 音乐：播放开始时写一次（`play_count+1`）；暂停/切歌时写位置；不要求续播（需求未要求），`position_ms` 仅用于最近播放展示。
- 异常退出最多丢 5 秒进度，满足 N7 的 10 秒要求。

### 8.6 封面获取

| 来源 | 规则 |
|---|---|
| Steam 游戏 | `https://cdn.akamai.steamstatic.com/steam/apps/{appid}/library_600x900.jpg`；失败回退 `header.jpg` |
| 独立游戏 | SteamGridDB 按名称搜索，取第一候选的 600×900 图；可手动换图（本地文件） |
| 无封面 | 显示名称首字占位卡，颜色由标题 hash 决定 |

手动换图时，图片复制进 `cache/covers/{itemId}.{ext}`，`items.poster_path` 指向它；重新刮削不覆盖手动封面（以 `match_state=manual` 区分）。

---

## 9. 非功能设计落点

| 编号 | 要求 | 设计措施 | 验证方式 |
|---|---|---|---|
| N1 离线可用 | 断网全部可用 | 网络访问仅存在于 `MD-01`、`MD-03`、`GE-05`；失败不抛到界面；搜索/播放/启动均不依赖网络 | 手工断网走查 AC1～AC7 |
| N2 启动 ≤3s | 见 5.1 时间预算 | 首屏异步、懒加载、无启动全量扫描 | 1 万条目样本计时 |
| N3 滚动 ≥50fps | 虚拟化 + 图片按需解码 + `DecodePixelWidth` | 性能计数器 / 手工滚动观察 |
| N4 增量扫描 ≤2min / 3TB | 按 `(path_key, size, mtime)` 跳过；探测并发 4；分批事务 | 3TB 实测（AC1） |
| N5 播放流畅 | libVLC 硬解默认开；解码模式可切 | 1080p H.264/HEVC 测试矩阵 |
| N6 内存 ≤800MB / ≤1.5GB | 虚拟化、图片 LRU、无全库对象缓存 | 任务管理器采样 |
| N7 丢数据 ≤10s | 5 秒节流写 + 强制写点；WAL + NORMAL | 强杀进程测试 |
| N8 体积 ≤350MB | 自包含 + 精简 libVLC 插件集（保留 video/audio/demux/codec 必需项） | 安装包大小 |
| N9 隐私 | 无遥测；仅 TMDB/SteamGridDB；DPAPI 加密；日志不记录密钥与完整路径（可配置脱敏） | 抓包 + 代码审查 |
| N10 可维护性 | Serilog 滚动日志；数据库备份/恢复；全局异常捕获写日志 | 导出日志、恢复演练 |
| N11 中文 | 界面资源全中文；FTS trigram；字幕 GBK/UTF-8 探测；LRC 编码探测 | AC4、AC6 |
| N12 可访问性 | 全键盘操作路径：Tab 顺序、Enter 确认、Esc 返回、播放快捷键 | 手工走查（字号可调 P1） |

---

## 10. 错误处理、日志与诊断

### 10.1 错误分类与呈现

| 类别 | 例子 | 呈现 |
|---|---|---|
| 预期内不可用 | 离线、未配 Key、Steam 未安装 | 页面内提示条 + 操作入口，不弹窗 |
| 单条目失败 | 某文件探测失败、某条刮削失败 | 条目上标记，队列中可重试 |
| 全局失败 | 数据库打不开、迁移失败、配置损坏 | 阻断式错误页，提供"查看日志 / 从备份恢复 / 退出" |
| 未处理异常 | 编程错误 | 记录完整堆栈，提示"已记录错误"，尝试继续运行 |

### 10.2 日志

- Serilog：按天滚动，保留 30 天，模板含 `SourceContext` 与关键 ID（itemId、appid、fileId）。
- 级别：Information（启动、扫描摘要、刮削摘要、游戏会话）、Warning（离线、重试、未匹配）、Error（异常）。
- 脱敏：不记录 API Key；文件路径默认完整记录（本机单用户），导出日志时提供"隐藏用户名"选项。
- 崩溃：`AppDomain.UnhandledException` + `DispatcherUnhandledException` + `TaskScheduler.UnobservedTaskException` 三处兜底。

### 10.3 备份

`BackupService.CreateAsync` 产出 `SeaShelf-backup-{yyyyMMdd-HHmm}.zip`：

```text
manifest.json          # 版本、时间、条目数、数据库 user_version
library.db             # VACUUM INTO 的一致性快照
config/settings.json   # 原样（密钥密文在本机可解；换机需重填）
artwork/               # 图片缓存（可选，默认包含）
```

恢复：校验 manifest 版本 → 复制当前库为 `.bak` → 解压覆盖 → 提示重启。运行中不允许恢复。

---

## 11. 测试设计

| 层级 | 范围 | 工具 | 必测项 |
|---|---|---|---|
| 单元 | 文件名清洗、季集解析、置信度、LRC 解析、VDF/ACF 解析、搜索归一化 | xUnit | 样例集 ≥ 100 条真实风格文件名；VDF 用多库样例 |
| 集成 | 数据库迁移、条目树查询、FTS 中文检索、进度写入与读取、队列退避 | xUnit + 临时 SQLite 文件 | 1 万条目插入与查询耗时 |
| 契约 | 应用服务接口在假引擎下的编排 | xUnit + 手写 Fake | 离线扫描、刮削暂停/恢复、播放进度节流 |
| 手工 | 播放矩阵、安装、离线走查、性能 | 检查表 | AC1～AC10 |

播放测试矩阵（需求 13 章风险对策）：容器（MKV/MP4/TS）× 编码（H.264/HEVC）× 音频（AAC/AC3/DTS）× 字幕（SRT/ASS/PGS）× 内嵌/外挂。

---

## 12. 里程碑与模块交付顺序

| 里程碑 | 交付模块 | 可验证结果 |
|---|---|---|
| M0 骨架 | IN-01～06、DB-01～03、AS-01/02/03（基础）、UI-01/03（海报墙）、ME-06 | 扫描 3TB 并显示条目网格 |
| M1 影视核心 | ME-01～05、UI-08、AS-05（视频）、progress | 1080p MKV 播放、字幕/音轨切换、续播 |
| M2 音乐 | ME-03/08/09、UI-04、AS-05（音频） | 专辑墙、播放条、歌词滚动 |
| M3 游戏 | GE-01～05、AS-08、UI-05 | Steam/独立游戏导入、启动、计时、封面 |
| M4 整合 | AS-04/06/07、MD-01～04、UI-02/06/10、待识别页 | 首页三栏、全局搜索、首次引导、刮削可恢复 |
| M5 交付 | AS-10、IN-03、安装脚本、性能与错误处理 | 干净机安装即用（AC9） |

模块间接口在 M0 期间全部冻结（本文第 4 章），后续里程碑只填实现，不改契约；确需变更时同步更新本文并记录版本。

---

## 13. 与需求文档的差异与假设

> 本章逐条列出本文相对 `proposal.md` 的补全、修正与假设，评审时请重点确认。

| 编号 | 项 | 需求文档 | 本文处理 | 理由 |
|---|---|---|---|---|
| D1 | 待识别映射表 | 9.2 提到"写入映射表"，7.5 未列出 | 新增 `match_bindings` 表（6.1） | 使"确认一次、重扫不再问"可落地 |
| D2 | 待识别队列存储 | 提到"待识别队列"，未定义表 | 用 `items.match_state` 表示，不单设表 | 避免同一实体两处存储 |
| D3 | 配置存储 | 7.5 有 `settings` 表，7.6 有 `settings.json` | 以 `settings.json` 为唯一权威，删除 `settings` 表（用户已确认） | 单一来源，密钥加密就地实现 |
| D4 | `items` 字段 | 7.5 字段不足以支持排序与季集 | 增加 `sort_title / artist / genres / season_number / episode_number / match_confidence / provider / provider_id / library_id` | 首页排序、音乐歌手、详情页类型、季集导航、重扫复用 |
| D5 | `progress` 字段 | `updated_at` 兼作最近播放时间；无计数 | 增加 `play_count`；`updated_at` 兼作 `last_played_at` | 支撑"最近播放"与后续统计 |
| D6 | NFO | 7.4 写"TMDB/NFO"，8.6 将导出列为 P1 | 第一版**只读**同目录 NFO 作为识别证据，不导出 | 9.2 已将其作为辅助证据；导出无离线价值，留 P1 |
| D7 | 元数据提供方 | 直接写 TMDB | 抽象 `IMetadataProvider`，第一版仅 TMDB | 为 Q2 的 Bangumi（P1）预留，不增加第一版工作量 |
| D8 | Steam 时长统计 | 7.7 写"监控本软件拉起的进程树" | 改为按安装目录匹配进程 + 轮询（见 5.6） | Steam 游戏不是本软件子进程，原描述不可实现 |
| D9 | 视频/音乐播放关系 | 未定义 | 新增互斥策略：开视频暂停音乐，视频结束不自动恢复 | 避免意外出声，行为可预期 |
| D10 | 音乐续播 | 需求只要求影视续播 | 音乐不续播，只记录最近播放 | 严格按 R12/R13，不扩大范围 |
| D11 | 缩略图生成时机 | 8.2 剧集列表需缩略图 | 按需生成（首次显示时），不在扫描时批量抽帧 | 避免扫描变慢，满足 N4 |
| D12 | 分类计数口径 | 未定义 | 影视=Movie+Series，音乐=Album，游戏=Game；不含季/集/曲目 | 与用户心智一致 |
| D13 | 映射失效 | 未定义 | `match_bindings` 以 `(库, 相对路径, 大小)` 为键；文件改名或替换后失效，回落自动识别 | 平衡稳定性与改名场景 |
| D14 | 游戏进程未匹配 | 未定义 | 60 秒内未匹配则记 0 时长并提示，不阻断启动 | 避免错误数据与体验中断 |
| D15 | 备份内容 | 8.7 写"数据库备份" | 备份含数据库、配置、图片缓存；恢复前自动留 `.bak` | 换机/重装可完整还原 |
| D16 | 软件名 | Q1 未定 | 全文沿用代号 SeaShelf | 仅命名，不影响设计 |
| D17 | 首页"最近入库" | 8.1 有该区块，7.5 无时间字段 | `items.created_at` 支撑 | 最小改动 |
| D18 | 视频多版本 | 9.2 要求保留多版本 | 合并到同一 item，多条 files；详情页选文件 | 与 7.5"一个条目可对应多个文件"一致 |

**仍待你确认、但不阻塞开工的事项**（沿用需求文档 Q1～Q6）：

1. 软件最终名称（Q1）——影响安装包名、窗口标题、默认数据目录名；建议在 M5 前定。
2. 动漫是否接 Bangumi（Q2）——本文已用 `IMetadataProvider` 抽象预留，接入时只需新增 Provider 与设置项。
3. NFO 导出（Q3）——P1；本文只读。
4. Steam 客户端随游戏启动（Q4）——本文按"接受"设计。
5. 开机自启（Q5）——本文按"不做"设计。
6. 6 周排期（Q6）——本文第 12 章按 6 周编排。

---

## 附录 A · 需求与设计对照

| 需求 | 设计落点 |
|---|---|
| R1 运行设备 | 2.4 自包含 win-x64 |
| R2 单用户 | 无账号体系；单实例 Mutex |
| R3 离线 + 靠岸 | 8.4 离线判定；MD-04 代理 |
| R4 电影/剧集/动漫 | items 树形模型；AS-03 季集解析 |
| R5 本地原始文件 | 只读媒体目录；扫描+刮削 |
| R6 音乐标签/封面/歌词 | ME-08/09；UI-04 |
| R7 Steam + 独立 | GE-01/02/03；AS-08 |
| R8 3TB+ | 增量扫描；索引；虚拟化 |
| R9 文件名乱 | 8.1 清洗；8.2 置信度；待识别页 |
| R10 一个入口/全自绘 | 单进程 WPF；UI-01～09 |
| R11 首页三要素 | 5.8 聚合；UI-02 |
| R12 播放/字幕/音轨/续播 | 5.4；ME-02/04/05；AS-05 |
| R13 专辑/封面/歌词 | 5.5；ME-08/09 |
| R14 列表/启动/时长 | 5.6；GE-03/04 |
| R15 不做收藏等 | 数据模型无对应字段 |
| R16 中文 + 原名 | `title` / `original_title`；FTS |
| R17 刮削缓存 | 5.3；MD-03；6.6 |
| R18 手动拷盘 + 扫描 | AS-02 增量扫描 |
| R19 单体 | 2.4；单 exe |
| R20 组件复用 | 2.1 引擎层 |
| R21 宁可延期 | 12 章里程碑 |
| R22 游戏封面 | GE-05；8.6 |

---

## 附录 B · 验收标准与设计对照

| 验收项 | 设计落点 | 主要模块 |
|---|---|---|
| AC1 扫描 | 5.2、8.1、8.2、8.3 | AS-02、AS-03、ME-06 |
| AC2 影视播放 | 5.4、4.4 | ME-01～05、UI-08 |
| AC3 续播 | 5.4、8.5 | AS-05、`progress` |
| AC4 音乐 | 5.5、8.6（封面回退） | ME-03/08/09、UI-04 |
| AC5 游戏 | 5.6、8.6 | GE-01～05、AS-08 |
| AC6 搜索 | 5.7、6.3 | AS-06、DB-03 |
| AC7 首页 | 5.8 | AS-07、UI-02 |
| AC8 离线 | 8.4、9（N1） | IN-04、AS-04、MD-04 |
| AC9 单体交付 | 2.2、2.4 | 全部（单可执行工程） |
| AC10 稳定性 | 6.4、10 | DB-01、IN-03、全局异常处理 |

---

### 版本记录

| 版本 | 日期 | 变更 |
|---|---|---|
| v0.1 | 2026-12-05 | 首版：模块划分、模块关系、接口契约、关键流程、数据与配置设计、差异清单 |
