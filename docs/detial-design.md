# SeaShelf 详细设计

| 项目 | 内容 |
|---|---|
| 文档 | `docs/detial-design.md` |
| 输入 | [概要设计 v0.1](high-design.md)，[需求文档](proposal.md) |
| 状态 | 待评审：已采用推荐方案 |
| 日期 | 2026-12-06 |
| 目的 | 细化模块实现边界、协作流程与独立验证方式 |

## 1. 阅读与设计约束

概要设计第 3 章是模块范围和编号基线，第 4 章是现有对外接口基线，第 6、7 章分别是数据和配置基线。本文细化实现；已采用的差异列入第 9 章，原待确认事项的推荐方案列入第 10 章。第 9、10 章明确的修订优先于概要设计，其余以概要设计为准；共享契约补充见第 10.9 节，仍须经实现评审后冻结。

- 依赖方向：UI → 应用服务 → 引擎和数据；引擎和数据不互相依赖，Domain 不依赖其他工程。组合根是唯一装配具体实现的位置；`Media.Wpf` 是 UI 使用视频承载控件的例外。
- 每个模块对调用方提供接口，接收仓储、文件系统、进程、HTTP、时间、播放器和消息等依赖的抽象；测试时替换为 Fake。组件内部不向其他模块暴露 EF 实体或 libVLC 原生对象。
- 跨边界传递不可变 DTO 和稳定标识。业务更新成功后发布通知，消息不作为唯一持久化记录。UI 线程更新 ViewModel，后台结果经调度器派发。
- 文件路径、时钟、外部进程和 HTTP 可替换；无网络、无库和无媒体时仍可测试纯逻辑。取消操作传播 `OperationCanceledException`，不报告为业务失败。
- 数据写入使用短生命周期 `DbContext` 和 `DbWriteGate`。每个批次事务提交后才向外通知；取消或异常使当前事务回滚，已提交批次保留。
- 概要设计中的 `OperationResult<T>` 区分 Success、Offline、NotConfigured、NotFound、Failed；但并非所有既有签名都能返回它，需按第 9 章解决，不能静默更改调用契约。

## 2. 跨模块协作与测试边界

| 边界 | 输入、输出与所有权 | 隔离测试替身 |
|---|---|---|
| UI → AS | DTO、命令及消息；不直接读库或业务文件 | 应用服务 Fake、同步调度器、消息记录器 |
| AS → 引擎 | 稳定 ID、路径、查询参数；返回值或进度；无 EF 对象 | 探测、播放、元数据、游戏引擎 Fake |
| AS → 数据 | 按表及用途拆分的查询/命令接口；写入方见第 9 章 | 内存仓储、可控提交失败 |
| 引擎 → 外部资源 | 通过抽象访问文件、进程、HTTP、系统时间 | 内存文件系统、虚拟进程、HTTP 响应、可控时钟 |
| 所有后台模块 → UI | `LibraryChangedMessage` 等不可变通知；不跨线程修改 UI | 消息记录器、UI 调度器 Fake |

建议接口分别放入所属工程的 `Abstractions`，组合根注入实现。仓储应提供基于 ID 的查询、分页、带条件更新和批处理操作，而不是暴露 `DbContext`；事务边界由协调同一原子操作的应用服务定义。涉及跨服务原子性或恢复流程的具体接口须按第 9、10 章补齐。

### 2.1 生命周期与共享状态

启动顺序：单实例检查 → 创建目录/日志 → 加载配置 → 初始化或迁移数据库 → 建立依赖 → 显示主窗体 → 后台扫描和队列；迁移失败走阻断错误页。退出时取消扫描和队列、保存播放进度、释放播放会话和 LibVLC；不执行 VACUUM。各可取消任务必须在所属模块停止后完成或明确报告停止失败。

测试时使用临时 SQLite、虚拟文件树和受控时钟，不依赖用户的媒体库、Steam 安装或真实 API key。外部组件真实集成测试单独标记，不能作为业务单元测试的前置条件。

### 2.2 事件与并发

概要设计同时声明服务 C# `event` 和 Messenger 消息。实现适配时必须保证一个状态变化对订阅者只产生一次可观察通知；适配方案见第 9 章。订阅者不依赖通知顺序构造权威状态，收到通知后可重新查询。刮削并发取 `metadata.concurrency`，写库仍串行；媒体探测按 `scan.probeConcurrency` 限流。时间戳为 UTC，界面显示本地时间。

## 3. 基础设施模块

### IN-01 路径服务

**接口与依赖**：向调用方提供数据、备份、缓存、日志、配置路径及初始化入口；依赖系统目录和文件系统抽象。目录结构以概要设计 2.5、6.6 为准。

**处理**：启动时解析 `%LOCALAPPDATA%/SeaShelf`，创建必需目录；缓存位置只由本模块计算，调用方不能写入媒体源目录。目录创建失败向启动协调器传播，不能假报成功。**独立测试**：虚拟目录验证子目录、重复初始化和无权限错误。

### IN-02 配置存储

**接口与依赖**：概要设计 4.5 `IConfigStore.Load/Save`；文件系统、序列化器、DPAPI 抽象和日志。配置语义校验归 AS-09。

**处理**：读取 `settings.json`，反序列化与版本迁移；损坏时尝试 `settings.backup.json`。保存时写临时文件、重新读取校验，再原子替换并维护备份。密钥使用 CurrentUser DPAPI，解密失败清空该密钥并让上层提示重填；不记录明文。首次运行创建默认配置；主配置及备份均损坏时保留原文件，提供恢复、重置或退出，见第 10.8 节。

**独立测试**：临时文件系统模拟正常读写、损坏回退、写入中断和解密失败；验证可恢复配置与秘密不出现在日志中。

### IN-03 日志

**接口与依赖**：`IAppLogger`、导出入口；注入日志 sink 与时钟。初始化 Serilog，每日滚动并保留配置天数。记录事件、稳定 ID、错误与调用栈，绝不记录密钥；路径脱敏策略见第 9 章。导出打包不改变原日志。**独立测试**：内存 sink 验证级别、滚动配置、密钥过滤和导出失败。

### IN-04 网络监测

**接口与依赖**：`INetworkMonitor.IsOnline/RefreshAsync/OnlineChanged`；注入 HTTP、代理配置和计时器。每 30 秒对 TMDB 域名发送 HEAD，超时 5 秒，失败再测一次；业务请求的 DNS/超时失败可促使重新判定。状态变化时通知，不把连接性检测当作业务成功保证。**独立测试**：模拟两次失败、代理、恢复、重复状态及取消。

### IN-05 单实例与生命周期

**接口与依赖**：进程互斥、主窗口激活、停止参与者抽象。启动持有命名 Mutex；第二实例激活现有窗口后退出。关闭时协调停止并记录未处理异常；不实现业务判断。**独立测试**：Fake Mutex 验证第二实例、激活失败、关闭顺序及参与者失败；实际 Windows 互斥与窗口激活另做集成测试。

### IN-06 组合根

**接口与依赖**：宿主内部装配接口与实现，不提供业务入口。配置单例服务、短生命周期 DbContext、引擎客户端、消息和生命周期；迁移完成后才启动队列。启动失败清理已创建资源。**独立测试**：容器构建及各服务可解析；故障注入验证失败时不启动后台任务。这里的集成测试不替代各模块单测。

## 4. 数据层模块

### DB-01 数据库与迁移

**接口与依赖**：数据库初始化、迁移、连接工厂；注入数据库路径和写入门闩。表、约束与索引采用概要设计 6.1～6.2，配置仅存在 JSON。每个连接开启外键、busy timeout；数据库启用 WAL 和 `synchronous=NORMAL`。

**处理**：迁移前以 `VACUUM INTO` 创建一致性快照，执行 EF Core Migrations 并管理 `user_version`；失败阻止打开主界面。首次新建数据库无需备份旧库；备份目标已存在时应生成不同名称，避免覆盖。**独立测试**：临时 SQLite 验证迁移、外键、索引、失败后快照可读；FTS 缺失降级另见 DB-03。

### DB-02 仓储与查询

**接口与依赖**：按库、条目、文件、进度、游戏、队列和绑定提供查询/写入抽象；注入 `IDbContextFactory` 和 `IDbWriteGate`。仓储不决定识别、刮削或 UI 行为。

**处理**：读操作独立上下文；写入先取得 gate 再创建事务，成功提交并释放，异常/取消回滚；扫描批次最多 500 行。`items.updated_at` 乐观并发检查用于字段合并，避免旧刮削结果覆盖新识别结果；冲突必须返回调用方处理。数据删除、跨模块写入见第 9 章；缺失文件策略见第 10 章。

**独立测试**：临时数据库验证并发写串行、回滚、外键、分页、绑定唯一性、字段更新冲突及 500 行批次边界；服务单测以仓储 Fake 代替 SQLite。

### DB-03 搜索索引

**接口与依赖**：概要设计 4.5 `ISearchIndex`；依赖 SQLite 查询能力。通过 FTS5 external-content 表及 insert/update/delete 触发器同步 `title/original_title/artist`。查询长度至少 3 时使用 trigram，小于 3 或 FTS 不可用时 LIKE；对查询参数转义，按类型限制并返回 ID 与必要的排序信息。LIKE 的上限与总数口径见第 9 章。

**独立测试**：临时 SQLite 覆盖中文子串、短词、特殊字符、更新及删除后索引同步、FTS 不可用；确认触发器与 `IndexItemAsync/RemoveItemAsync` 不产生重复副作用。

## 5. 媒体引擎模块

### ME-01 `VlcHost`

**依赖与处理**：注入 libVLC 工厂、插件路径和播放配置；统一创建并释放单例 LibVLC，两个会话复用。创建失败报告播放器不可用；资源只能由宿主关闭。**测试**：Fake 工厂核对创建次数、参数、释放及初始化失败；真实插件加载另做 Windows 集成测试。

### ME-02 `VideoSession`

**依赖与处理**：依赖宿主及视频输出抽象，提供打开、播放、暂停、定位、状态/位置回调；渲染面只负责 HWND 承载。事件从 libVLC 回调线程转交消费者，播放器不写库。**测试**：Fake 播放器验证打开、回调、释放和打开失败；实际画面另做集成测试。

### ME-03 `AudioSession`

**依赖与处理**：依赖宿主，独立无视频输出播放器，提供音频控制与状态；专辑播放队列由 AS-05 协调；首版不提供循环，专辑播完停止。**测试**：Fake 播放器验证音频会话独立、状态事件和资源释放。

### ME-04 `TrackController`

**依赖与处理**：注入会话轨道适配器，提供字幕/音轨枚举、选择和字幕关闭。轨道 ID 仅在当前会话有效，不暴露原生对象；轨道不存在时向调用方报告失败。**测试**：模拟无轨、动态变化、选择和关闭。

### ME-05 `SubtitleLoader`

**依赖与处理**：注入文件系统、编码探测和缓存。枚举与视频同主名的 `.srt/.ass/.ssa/.vtt`，识别 `.zh/.chs/.cht/.en` 后缀；前 4KB 检查 BOM/UTF-8，疑似 GBK 则转换为缓存中的 UTF-8 文件，原文件只读。返回轨道候选及可播放路径；源 mtime 变化时失效。**测试**：同名与非同名、UTF-8、GBK、语言后缀、修改后缓存失效和读取失败。

### ME-06 `MediaProbe`

**接口与处理**：`IMediaProbe.ProbeAsync`；注入进程执行器、ffprobe 路径。使用参数列表启动，解析 JSON 中时长、分辨率、容器、音视频及字幕轨；非零退出、非法 JSON、超时或取消均能区分并释放进程。**测试**：进程 Fake 返回完整/缺字段/坏 JSON 及失败；真实 ffprobe 用小样本单独测试。

### ME-07 `ThumbnailExtractor`

**接口与处理**：`IThumbnailExtractor.ExtractAsync`；调用 ffmpeg 在指定毫秒处抽帧，保存缓存，失败返回空，不阻断列表。写临时文件成功后再发布缓存路径，避免半成品。**测试**：成功、无帧、进程失败、取消及缓存失效；真实转码单独测试。

### ME-08 `TagReader`

**接口与处理**：`IMusicTagReader.ReadAsync`；用 TagLib# 只读标题、艺术家、专辑、年份、曲号、内嵌封面及歌词。缺失标签可为空，不改原文件；上层决定分组。**测试**：样例标签、空标签、损坏文件和内嵌图；无需真实音频设备。

### ME-09 `LyricsParser`

**接口与处理**：`ILyricsParser.LoadAsync`；优先同名 LRC，其次内嵌歌词；UTF-8/BOM 优先、失败按 GBK。解析多时间戳行、按时间排序，提供随位置查询的只读行列表；无歌词返回空。**测试**：空、乱码、多时间戳、无时间戳与当前位置边界。

## 6. 元数据和游戏引擎

### MD-01 `TmdbProvider`

**接口与处理**：实现概要设计 `IMetadataProvider`；通过 MD-04 提供电影/剧集搜索、详情和单集详情，转换远端结构为内部 DTO，不访问数据库。无密钥、离线、无结果与网络错误不能混为成功空值，其契约矛盾见第 9 章。**测试**：HTTP 假响应覆盖电影/剧集、空字段、认证失败、超时和语言参数。

### MD-02 `NfoReader`

**接口与处理**：`INfoReader.TryReadAsync`，只读同目录 NFO，提取标题、年份和提供方 ID 作为识别证据；禁止修改或导出 NFO。禁用 XML 外部实体；缺失/损坏不阻止扫描。**测试**：电影/剧集、缺字段、损坏 XML 与外部实体样例。

### MD-03 `ArtworkCache`

**接口与处理**：`IArtworkCache`；注入 HTTP、缓存路径和并发限制。下载成功后保存本地相对路径，解析时检查缓存；失败返回空或按最终错误契约报告，调用方使用占位图。缓存命名冲突和手动封面保护见第 9 章。**测试**：并发上限、成功、失败、取消、损坏文件及本地命中。

### MD-04 `ProviderHttp`

**依赖与处理**：注入 HTTP 客户端工厂、代理配置和时钟；集中配置代理、超时、限速、User-Agent 与可重试错误；不记录 API key。重试与 AS-04 队列重试应避免重复放大，HTTP 补试次数采用第 9 章的方案。**测试**：Fake HTTP 验证代理参数、取消、限速、错误分类与脱敏。

### GE-01 `SteamLibraryReader`

**接口与处理**：`ISteamLibraryReader`；注入注册表和文件系统读取 Steam 根、`libraryfolders.vdf` 和各库 `appmanifest_*.acf`，输出 appid、名称和安装目录；不写库。解析单个损坏清单不应影响其他清单。**测试**：无 Steam、多库、路径转义、缺失和坏清单。

### GE-02 `ExeScanner`

**接口与处理**：`IExeScanner.FindExecutablesAsync`；枚举目录 exe 并过滤卸载器、运行库、启动器噪声，输出候选，不自动启动。过滤规则见第 10.4 节；多个候选由用户确认。**测试**：目录、噪声、多个候选和无权限。

### GE-03 `GameLauncher`

**依赖与处理**：注入进程启动抽象。Steam 使用 `steam://rungameid/{appid}`；独立游戏使用 exe 和工作目录。返回启动结果而不是假定游戏进程一定出现，不在此累计时长。**测试**：两类启动参数、目标缺失、启动失败；Windows 协议启动单独测试。

### GE-04 `ProcessSessionTracker`

**接口与处理**：`IGameProcessTracker.TrackAsync`；注入进程枚举和时钟。启动后 60 秒内每 3 秒匹配安装目录下进程并排除 Steam 辅助程序；匹配后轮询存活，计时从匹配开始，超时返回零并提示。进程不可读时不参与匹配；多进程及崩溃恢复按第 10.7 节执行。**测试**：模拟延迟出现、超时、退出、不可读路径、取消和时间推进。

### GE-05 封面提供方

**接口与处理**：`ICoverProvider.SearchAsync`；Steam 封面按概要设计 CDN 规则先取竖图后取 header；独立游戏调用 SteamGridDB 搜索，缺 Key 或失败返回可识别状态。下载与替换由调用方协调，不读游戏数据库。**测试**：候选、无结果、无 Key、CDN 回退及取消。

## 7. 应用服务模块

### AS-01 库管理 `LibraryService`

**契约**：概要设计 4.3 `ILibraryService`，依赖库/条目/文件/进度查询仓储和消息接口。提供媒体库增删查、分页、树、待识别与最近入库查询，不遍历磁盘。查询返回 DTO；不存在的条目返回 null 或空集合。

**实现**：添加时规范化并校验根路径，写入 `libraries`。移除时，在同一事务内删除该库条目及其文件、进度、绑定和队列等关联记录，再删除库；媒体源文件不动。各库条目相互独立，不跨库共享。提交后发 `LibraryChangedMessage`。分页采用稳定排序及 ID 作为次排序键。

**独立测试**：内存仓储验证增删、空结果、分页、级联范围、事务失败无通知；真实 SQLite 测试外键和删除事务。

### AS-02 扫描调度 `ScanService`

**契约**：`IScanService.ScanAsync(scope, progress, ct)`、`IsRunning`，注入库查询、文件枚举、探测、识别、文件仓储、配置及事件发布；对 `files` 是唯一业务写入方。

**处理**：读取启用库 → 递归枚举并按配置扩展名分流 → 比较规范化路径、大小和 mtime → 不变则跳过 → 新增或变化文件交探测和 AS-03 → 根据识别结果写 `files` → 分批提交并报告新增、更新、待识别和失败。单文件失败计入失败并继续；根目录不可访问时跳过该库，不把未访问文件当作删除。扫描可取消；已提交结果保留。

识别返回 item ID 后，文件写入必须以该 ID 关联；为避免条目先提交而文件批次失败导致残留，仓储需提供同事务提交条目与文件的工作单元，协调写入所有权：AS-03 生成识别变更，AS-02 按授权提交 `files`，各模块不直接操作彼此仓储。并发扫描同一库禁止；相关状态不能仅靠 UI 控制。

**独立测试**：虚拟树和探测/识别 Fake 验证新增、未变跳过、文件变化、访问失败、取消、并发互斥、事务回滚；不要求真实媒体文件。

### AS-03 识别匹配 `RecognitionService`

**契约**：`IRecognitionService` 的搜索、确认、手工建条目及忽略；另需供 AS-02 调用的识别命令/结果抽象，输入文件事实、目录证据和可选探测信息，输出条目变更与绑定计划。依赖 NFO、元数据 Provider、条目/绑定仓储与可注入纯算法。

**处理**：先查 `(library_id, relative_path, size)` 绑定；未命中时按概要设计 8.1 清洗、抽取年份和季集，结合 NFO、目录及同目录图片生成证据。联网可取候选；按概要设计 8.2 打分：≥0.85 自动，0.60≤分数<0.85 建议，其余待手工。自动匹配生成刮削入队请求；离线不把请求当作网络错误，保留待识别结果。电影多文件按提供方 ID 或标题和年份归并，仅在同一库归并；缺少年份时不自动按标题合并。

确认候选时核验 item 及候选并写识别字段与 `match_bindings`，提交后入队并通知；入队与识别提交的可靠衔接见 AS-04。不得下载图片或写 `files`。算法细节：先识别季集和年份后移除发布标签，保留识别前原始文件名供诊断；各证据分数之和截断至 1。无法安全确定年份或集号时保留原值供人工确认。

**独立测试**：纯样本覆盖中英标题、动漫、特殊季、年份和 0.60/0.85 边界；Fake Provider 覆盖离线、误匹配、手动确认及绑定重用。自动识别率用真实风格样本评估，不以几个单测替代 AC1。

### AS-04 刮削协调 `ScrapeService`

**契约**：`IScrapeService`，注入队列仓储、Provider、图片缓存、网络与时间；不拼接 HTTP。队列按 `(item_id, provider)` 唯一，重复入队更新既有记录；数据库索引需显式 `UNIQUE`。

**状态与处理**：`pending → running → done`；失败递增 attempts 后回 `pending` 并计算 `min(2^attempts × 30s, 6h)`，第 5 次置 `failed`；人工重试可恢复 pending。离线、未配置或用户暂停时不消耗 attempts；应用重启时恢复遗留 running 为 pending。单调度循环最多 `metadata.concurrency` 个任务并发；先取优先级，再取 ID。剧级元数据先于季集；图片失败不阻塞播放。

识别变更与入队采用同库事务内写入待投递记录或直接调用同一工作单元的队列命令，提交后再唤醒消费者，不能只依赖进程内事件。元数据字段写入携带版本，冲突重读；若 provider ID 已变则放弃旧结果。图片命名与手动封面保护见第 9 章的实现方案。

**独立测试**：Fake 时钟、队列和 Provider 验证并发上限、幂等入队、在线恢复、暂停、首失败 60 秒、第五次失败、重启恢复及冲突保护。

### AS-05 播放服务 `PlaybackService`

**契约修订**：概要设计 4.3 原有 `PauseAsync/ResumeAsync/SeekAsync/SetVolumeAsync/SetRateAsync` 增加 `PlaybackChannel channel`；增加 `StopAsync(PlaybackChannel channel)` 以供明确关闭通道。保留 `PlayVideoAsync`、`PlayAlbumAsync`、`PlayTrackAsync` 及轨道接口。依赖两个播放会话、文件/进度仓储、字幕及歌词接口。

**视频流程**：取文件 → 选择用户指定或最近播放版本（最近版本需要 `progress.last_file_id`，见第 9 章）→ 暂停音乐 → 打开视频和外挂字幕 → 自动续播开启且进度在 5%～95% 时定位 → 播放过程中每距上次写入至少 5 秒且位置变化至少 1 秒保存；暂停、停止、切集和关窗强制写。位置达到 95% 将 `completed` 标记为 1；完成时位置清零，重播成功后重置完成状态，见第 10.5 节。不存在文件或解码失败时报告失败，不写成成功播放。

**音频流程**：开始音乐时暂停视频并保存视频进度；专辑曲目按碟号、曲号排列，顺序播放，播完停止。开始每首时 `play_count+1`，暂停/切歌保存位置，仅用于最近播放，不自动续播。歌词按播放器位置定位当前行；切换页面不释放音频会话。每通道控制明确指定目标；事件经消息派发 UI。

**独立测试**：Fake 会话手动触发位置和结束，Fake 时钟验证节流及强制点、续播边界、两方向互斥、轨道选择、歌词切换和无文件失败。

### AS-06 搜索服务 `SearchService`

**契约与处理**：`ISearchService.SearchAsync`，注入 `ISearchIndex`。去除首尾空白、全角转半角及大小写折叠；空关键词返回空分组。调用数据层按 Movie/Series、Album/Track、Game 分类，分别返回最多 `limitPerGroup` 项；总数对完整匹配集计数，与展示上限分离。至少 3 字 trigram，否则 LIKE；所有参数化，FTS 特殊字符按字面处理。

**独立测试**：Fake 索引验证归一化、分组、空词、截断和全集总数；真实 SQLite 集成测试中文短词、特殊字符及 FTS 降级。

### AS-07 首页聚合 `HomeService`

**契约与处理**：`IHomeService.GetDashboardAsync`，并发只读查询，组装继续观看、音乐和游戏最近播放、分类数及最近入库。继续观看按更新时间倒序取 12，仅视频 5%～95%；最近音乐按专辑去重取 8、游戏取 8；分类为 Movie+Series、Album、Game；最近入库取 12 排除 Season/Episode。30 秒内存缓存，库变化及游戏会话结束失效；播放进度更新也使相关聚合失效，避免过期展示。

**独立测试**：固定时间和内存查询验证空库、阈值、去重、数量和缓存失效。同一剧按剧归并，显示最近播放的一集。

### AS-08 游戏服务 `GameService`

**契约与处理**：`IGameService`；依赖 Steam 读取、exe 发现、启动、进程跟踪、封面提供方、游戏/条目仓储。Steam 导入按 appid 幂等更新；手动添加以用户指定 exe 建立条目。启动成功后写会话开始状态，跟踪结束时累计实际匹配时长并清除 running 标记，发布会话结束消息。60 秒未匹配记录 0 并提示；不可读进程不能推断正在运行。封面按用户选择保存并防止自动刮削覆盖。

**独立测试**：Fake Steam 和进程验证重复导入、工作目录、跟踪时长、超时、启动失败、取消及封面保护；真实 Steam 另作手工测试。

### AS-09 设置服务 `SettingsService`

**契约与处理**：`ISettingsService.Current/SaveAsync/ReloadAsync`，注入 IN-02；校验并提交完整配置，保存成功后替换当前快照并发布设置变化。`metadata.concurrency`、探测并发和轮询间隔必须为正；代理开启时校验 URL；音量 0～100。密钥加密归 IN-02。客户端订阅变化并更新，Steam 路径变化需重新导入。

**独立测试**：Fake 存储验证无效输入不保存、不广播、成功后广播、解密失败提示和并发读取快照。

### AS-10 备份 `BackupService`

**契约与处理**：`IBackupService.CreateAsync/RestoreAsync`；注入一致性快照、配置/缓存文件系统、压缩与生命周期服务。创建 `manifest.json`、数据库快照、配置，按选择加入 artwork；临时文件验证后发布 zip。恢复先校验版本、路径和备份完整性，阻止压缩包路径穿越；登记恢复任务，退出后下次启动、打开数据库前创建当前库安全副本并执行替换，避免运行中覆盖打开的 SQLite。失败保留原库或恢复安全副本并进入错误页。

**独立测试**：临时数据库和文件验证 WAL 一致性、损坏压缩包、非法路径、恢复失败回滚、密钥跨用户不可解提示。自动备份每日最多一次，保留最近 7 份，详见第 10.7 节。

### AS-11 事件总线 `AppMessenger`

**契约与处理**：集中定义概要设计 4.6 中的强类型不可变消息，包装 `WeakReferenceMessenger`；服务内部状态变化只发布一次，C# event 通过同一消息适配器桥接，避免双重业务发布。发布在调用线程；UI 订阅者使用 Dispatcher 切回 UI，取消订阅或弱引用防止页面泄漏。消息只通知变化，不承诺持久或跨进程投递。

**独立测试**：内存消息记录器验证消息内容、一次发布和已释放订阅者；UI Fake Dispatcher 验证跨线程调度。

## 8. 界面模块

所有 UI 模块均采用 View + ViewModel；构造函数注入应用服务、导航、对话框、Dispatcher 和消息接口，不直接引用数据库、引擎实现或外部 HTTP。异步命令处理取消与错误；页面离开后停止页面级操作，播放会话除外。以下分别列出可绑定状态、操作及独立测试，具体视觉细节由需求文档约束。

### UI-01 外壳 `Shell`

状态：当前页面、导航栈、侧栏展开状态、全局搜索与主题。操作：导航、返回、Ctrl+K 聚焦搜索，承载常驻音乐条及视频浮层。导航只传页面键与 ID。测试：Fake 导航验证返回、快捷键、页面切换保留音频及事件派发。

### UI-02 首页 `HomeView`

状态：`HomeDashboard`、加载中、空库和错误提示。操作：进入继续观看、最近播放及分类。首次进入和相关消息到达后请求 AS-07；忽略过期请求的响应。测试：Fake 首页服务返回空库、数据、错误及乱序响应。

### UI-03 影视 `VideoModule`

状态：分页海报、筛选排序、详情、季集、待识别、候选和文件版本。操作：加载下一页、打开详情、选集、播放、搜索候选、确认及手工创建。只使用 AS-01/03/05；请求中取消旧筛选，虚拟化显示。测试：Fake 服务验证筛选、分页、待识别确认、文件版本和错误呈现。

### UI-04 音乐 `MusicModule`

状态：专辑、曲目列表、音频快照、歌词和当前行。操作：选择专辑/曲目、播放暂停、上一首下一首、调整音量。音频状态从 AS-05 获取，歌词不在界面解析；播放条跨页面常驻。测试：Fake 播放服务验证页面切换、歌曲及歌词行更新、无歌词。

### UI-05 游戏 `GameModule`

状态：游戏卡片、详情、导入结果、添加向导、封面候选及会话状态。操作：导入 Steam、选 exe、启动、换本地图。交由 AS-08；进程跟踪失败显示提示但不把启动改为失败。测试：Fake 游戏服务验证无 Steam、候选、启动、封面和时长更新。

### UI-06 搜索 `SearchView`

状态：关键词、三组结果、各组总数、加载/空结果。输入防抖 250ms，取消或丢弃旧查询；“查看全部”传原关键词与类型，空结果可导航到待识别。测试：虚拟时钟验证防抖、乱序、分组上限和总数。

### UI-07 设置 `SettingsView`

状态：配置副本、媒体库、扫描/刮削状态、备份结果与错误。操作：添加移除库、保存设置、扫描、暂停/恢复和重试刮削、创建备份与恢复。编辑副本经 AS-09 校验后提交，不直接写配置；危险操作使用对话框明确显示影响。测试：Fake 服务验证校验失败、库删除确认、状态变化和备份结果。

### UI-08 播放器浮层 `PlayerOverlay`

状态：视频快照、进度、轨道菜单、全屏/控制条显隐。操作：播放暂停、定位、音量、倍速、字幕/音轨及关闭；控制条自动隐藏，键盘可恢复显示。`VideoSurface` 仅负责渲染承载。测试：Fake 播放服务和虚拟计时器验证快捷键、轨道选择、自动隐藏及关闭保存调用；真实视频窗口单独手工测试。

### UI-09 共用控件

提供海报卡片、占位图、虚拟化面板、对话框及进度控件；图片解码按卡片宽度的 2 倍请求，虚拟化只加载可见项。控件只接收数据与命令，不访问服务。测试：控件绑定、键盘焦点、虚拟化回收和无图片；帧率/内存另做性能验证。

### UI-10 首次引导 `OnboardingView`

状态：所选影视/音乐/游戏目录、扫描进度、刮削提示和步骤。操作：选择目录、确认创建库、开始扫描、结束引导；不重复实现扫描与识别。离线时仍可完成本地步骤。测试：Fake 对话框/服务验证跳过、无目录、扫描取消、离线和重新进入。

## 9. 已采用的契约细化与概要设计差异

本节记录实现方案；第 10 章记录经用户授权采用的推荐行为。

| 项 | 详细设计方案和理由 |
|---|---|
| 库删除 | 用户确认删除该库数据库记录，媒体文件保留。将 `items.library_id` 由 `ON DELETE SET NULL` 改为级联语义，并在仓储事务内处理关联；不跨库合并条目，见第 10.3 节。 |
| 文件所有权 | 用户确认 `files` 由 AS-02 写，AS-03 负责识别和映射；扫描和识别变更经共同工作单元原子提交。游戏类 `items` 由 AS-08 创建和更新；刮削仅写元数据字段。 |
| 播放控制 | 用户确认控制方法增加 `PlaybackChannel` 参数；播放音乐时暂停视频。进度表增加 `last_file_id`，实现概要设计“播放最近版本”；引用无效时回退文件选择，回退顺序见第 10.5 节。 |
| 搜索总数 | 用户确认按所有匹配项计算分组总数，结果集再截断；短词 LIMIT 只作用结果，不作用 COUNT。LIKE 转义 `%`、`_`、转义字符。 |
| 事件双轨 | Messenger 为内部唯一发布源，现有 C# event 用适配器桥接；保证每次变更只发布一次。保留现有接口，除明确修改处外不随意删除。 |
| 预期失败 | 新增引擎调用适配器以 `OperationResult<T>` 承载网络、未配置、未找到和失败，调用方能区分；概要设计原有非结果类型接口需要同步修订后实现，不能用空数组掩盖离线。元数据接口签名变更见第 10.9 节，需与调用方同步版本。 |
| 索引 | `scrape_queue(item_id,provider)` 使用唯一索引；FTS 更新以触发器为权威，`IndexItemAsync/RemoveItemAsync` 改为幂等一致性检查/重建入口，避免双重写入。 |
| 图片缓存 | 远程图使用 URL 的 SHA-256 散列和格式扩展名；不同 provider、资源和类型不会因为相同数字 ID 覆盖。Steam 图及手动游戏图仍遵守概要设计独立目录。更新先写临时文件再原子替换。 |
| 手动封面 | 新增 `items.poster_locked INTEGER NOT NULL DEFAULT 0`；手动换图置 1，自动刮削不覆盖。锁标识不与 `match_state` 混用。 |
| 音乐字段 | `items` 增加可空 `disc_number`、`track_number`，支持概要设计的专辑播放排序；无法读取时保留空值。 |
| 日志脱敏 | 默认不记录密钥；文件路径本机日志默认完整，导出时按用户选择隐藏用户名，遵照概要设计 10.2；概要设计 N9 的不同表述需同步修订。 |
| 配置备份 | 原子替换时保留替换前成功版本为 backup，避免先覆盖主文件又把坏文件备份；首次创建无旧备份。 |
| 网络探测 | IN-04 检测只表明 TMDB 连通状态，不代表 SteamGridDB 可达；具体业务请求仍处理自身错误。 |
| 图片和进度缓存 | 临时文件写完再替换；视频进度通过单通道顺序化写入，强制写不能被较旧的异步节流写覆盖。 |
| AS-04 重试 | attempts 首次失败后为 1，首个延迟按概要设计公式是 60 秒；第 5 次失败直接进入 failed。HTTP 层只对瞬时连接错误最多补试一次，取消与认证失败不补试，队列负责长期退避。 |
| 仓储与外部系统接口 | 增加文件系统、进程、时钟、仓储和工作单元抽象，仅跨模块传不可变输入和结果；关键契约补充及数据字段见第 10.9 节。 |

## 10. 原待确认事项的推荐方案

以下方案由用户授权采用，产品名及排期是当前方案，可随项目调整。

### 10.1 产品范围与排期

- 当前使用 SeaShelf（海上书架）作为产品名和数据目录名；后续更名时实施数据目录迁移。
- 首版只接 TMDB；Bangumi 和 NFO 导出列入 P1。首版只读 NFO，不写媒体目录。
- 接受启动 Steam 游戏时拉起 Steam 客户端；不提供开机自启。
- 以六周为计划，按概要设计 M0～M5 实施，第四周末提供可试用版本；实际日期随进度调整。

### 10.2 缺失文件与重扫

`files` 增加 `missing INTEGER NOT NULL DEFAULT 0`。仅在根目录和文件所属子目录均成功完整枚举后，将本次未见文件标记缺失；不可访问的子树不判断缺失。缺失时保留条目、进度和绑定，界面置灰并禁止播放；同路径重新出现时清除 missing，按大小和 mtime 判断是否重探测。取消扫描不批量标记缺失。测试覆盖根目录断开、子目录拒绝访问、单文件消失、重新出现和中途取消。

### 10.3 跨库、去重与删除

条目归属于一个媒体库；同一影片位于不同库时保留独立条目与进度，不跨库合并。同库内按 `(type, provider, provider_id)` 合并；未匹配时仅在标题规范化和年份均一致且候选唯一时合并。缺少年份或多个候选时不自动归并，转人工确认。删除库时单事务级联删除本库 `items` 及其文件、进度、游戏、绑定和队列；其他库及磁盘文件不变。测试跨库相同电影删除一个库后另一库仍可播放。

### 10.4 音乐及游戏入库

音乐按同一库内规范化专辑名与专辑艺术家分组；专辑艺术家缺失时取曲目艺术家，仍缺失用“未知艺术家”。专辑名缺失时以所在目录隔离，显示“未知专辑”，不合并不同目录。每个文件一个 Track；标题缺失用文件名，碟号或曲号缺失排在已知编号之后，同序按标题和文件 ID 排序。扫描优先同目录 `cover.jpg`、`folder.jpg`，其次内嵌封面；音乐不联网识别。

游戏库根目录每个一级子目录视为一个候选游戏。忽略常见卸载程序（`unins*`、`uninstall*`）、安装程序及运行库目录（如 `_CommonRedist`、`Redist`）；唯一 exe 候选可自动添加，多候选由用户确认，零候选展示无法启动提示。Steam 清单按 appid 导入，不受此规则影响。

### 10.5 视频完成与首页

已知时长且播放到 95% 时标记 completed 并将 position 置零，结束事件不得重新写回旧位置；未知时长仅在正常结束事件时标记完成。再次打开已完成视频从头开始，成功开始后清除 completed；取消或打开失败保留原完成状态。版本选择依次为用户指定且存在、最近播放且存在、最高分辨率、最大体积、最小文件 ID。指定文件不可用则报告失败，不静默换版本。同一剧继续观看按 Series 归并，选更新时间最新且进度在 5%～95% 的一集，展示剧名及季集标签；电影独立显示。

### 10.6 手工处理与封面

新增 `items.recognition_dismissed INTEGER NOT NULL DEFAULT 0`；忽略后条目从待识别页隐藏，仍可浏览播放，普通增量及全量扫描不重置。详情页“重新识别”清除标记并重新识别。手动封面设置 `poster_locked=1`；“恢复自动封面”清除锁并入队重新刮削，新图下载成功前保留旧图。

### 10.7 游戏会话与备份

会话从首个可确认的安装目录内进程出现开始。每次轮询维护所有匹配进程；连续两次轮询均无匹配才结束，以容忍启动器交接。不可读路径的进程不计入；时长截至最后一次确认匹配，不计空轮询等待。同一游戏禁止重复会话。每次有效轮询更新 `games.session_heartbeat_utc`；异常退出后仅结算 `running_since_utc` 至最后心跳，最多 24 小时，无心跳不增加时长，然后清除会话标记。

每日首次启动且距上次成功自动备份至少 24 小时时，后台备份数据库和配置，默认不含图片；保留最近 7 份自动备份。手动备份默认含 artwork，不由自动清理删除。迁移前保留专用快照；失败记录并提示，不删除已有备份。恢复在下次启动且打开数据库之前执行。

### 10.8 配置故障与启动

首次无配置时写入概要设计第 7 章默认配置并进入首次引导。已有主配置损坏时读取备份；两者均不可用时保留损坏文件，显示错误页，提供查看日志、选择外部备份恢复、明确重置和退出。用户选重置时先留存损坏文件再创建默认配置。首次新建数据库无旧库，跳过迁移前快照；后续快照使用不覆盖的唯一文件名。

### 10.9 契约与数据补充

概要设计中未定义的 DTO 采用以下内容；同名类型由对应共享 Abstractions 工程定义，基础枚举及已定义 DTO 沿用概要设计。以下签名调整应同步实现和调用方。

```csharp
public sealed record ScanScope(IReadOnlyList<long>? LibraryIds = null, bool Full = false);
public sealed record ManualItemInput(long LibraryId, ItemType Type, string Title,
    int? Year, string? OriginalTitle, long? ParentId);
public enum ScrapeReason { NewItem, Manual, Retry, Recheck }
public sealed record ScrapeRunSummary(int Succeeded, int Failed, int Pending, bool StoppedOffline);
public sealed record GameQuery(string? Keyword = null, int Page = 1, int PageSize = 60);
public sealed record GameDetail(long ItemId, string Title, GameSource Source,
    string LaunchTarget, string? InstalledDirectory, long PlaytimeSeconds,
    DateTimeOffset? LastPlayedAt, bool IsRunning, string? CoverPath);
public sealed record LaunchResult(bool Started, string? Error);
public sealed record GameSession(long ItemId, DateTimeOffset StartedAtUtc);
public sealed record GameSessionResult(TimeSpan Duration, bool Matched, string? Error);
public sealed record GameLaunchHandle(long ItemId, string InstallDirectory, DateTimeOffset LaunchedAtUtc);
public sealed record SteamApp(string AppId, string Name, string InstallDirectory);
public sealed record CoverCandidate(string Id, string PreviewUrl, string ImageUrl);
public sealed record ExternalSubtitle(string Path, string? Language);
public sealed record TrackOption(string Id, string Name, string? Language);
public sealed record LyricsLine(TimeSpan At, string Text);
public sealed record Lyrics(IReadOnlyList<LyricsLine> Lines);
public sealed record MusicTag(string? Title, string? Artist, string? Album,
    string? AlbumArtist, int? Year, int? Disc, int? Track, long? DurationMs,
    byte[]? EmbeddedCover, string? EmbeddedLyrics);
public sealed record MediaProbeResult(long? DurationMs, int? Width, int? Height,
    string? Container, string? VideoCodec, string? AudioCodec,
    IReadOnlyList<string> AudioTracks, IReadOnlyList<string> SubtitleTracks);
public sealed record MetadataCandidate(string ProviderId, string Title,
    string? OriginalTitle, int? Year, string? PosterPath);
public sealed record MovieMetadata(string ProviderId, string Title, string? OriginalTitle,
    int? Year, string? Overview, string? Genres, string? PosterPath, string? BackdropPath);
public sealed record SeriesMetadata(string ProviderId, string Title, string? OriginalTitle,
    int? Year, string? Overview, string? Genres, string? PosterPath, string? BackdropPath);
public sealed record EpisodeMetadata(int Season, int Episode, string Title,
    string? Overview, string? StillPath);
public sealed record NfoMetadata(string? Title, int? Year, string? Provider, string? ProviderId);
public enum ArtworkKind { Poster, Backdrop, Still, AlbumCover, GameCover }
[Flags] public enum ItemTypeMask { None=0, Movie=1, Series=2, Season=4, Episode=8,
    Album=16, Track=32, Game=64, All=127 }
public sealed record SearchHit(long ItemId, ItemType Type);
public sealed record SearchPage(IReadOnlyList<SearchHit> Hits, int Total);
public sealed record BackupResult(bool Success, string? Path, string? Error);
public sealed record VideoPlaybackState(PlaybackSnapshot Snapshot);
public sealed record AudioPlaybackState(PlaybackSnapshot Snapshot, Lyrics? Lyrics, int? CurrentLine);
```

`AppSettings` 与其子配置对应概要设计第 7 章 JSON 结构，敏感字段在内存中为明文，序列化仅允许经过 IN-02 映射为 `tmdbApiKeyEnc` 和 `steamGridDbKeyEnc` 并使用 CurrentUser DPAPI 加密。配置对象禁止直接写盘或作为日志参数。

`IMetadataProvider` 的 SearchMovie、SearchSeries、GetMovie、GetSeries、GetEpisode 五个方法分别将返回类型改为 `OperationResult<IReadOnlyList<MetadataCandidate>>`、`OperationResult<IReadOnlyList<MetadataCandidate>>`、`OperationResult<MovieMetadata>`、`OperationResult<SeriesMetadata>`、`OperationResult<EpisodeMetadata>`；入参与取消令牌沿用概要设计。`IPlaybackService` 的 Pause、Resume、Seek、SetVolume、SetRate 均增加 `PlaybackChannel` 首参数，另增加 `StopAsync(PlaybackChannel)`。`ISearchIndex.QueryAsync` 返回 `SearchPage`，分别提供完整匹配总数和最多 limit 个结果；触发器维护索引，显式索引方法改为 `RebuildAsync`。原服务事件使用包含对应消息 DTO 的 EventArgs，桥接 Messenger，避免重复发布。

AS-03 向 AS-02 提供只读识别计划（既有条目 ID、类型、标题、年份、provider、provider ID、置信度与匹配状态）；AS-02 通过工作单元一次事务写入识别计划、文件、绑定及必要刮削队列，返回实际条目 ID。事务适配器对外接收不可变文件观察值（路径、相对路径、大小、UTC mtime、探测结果），不赋予 AS-03 写 `files` 的权限。

EF 迁移增加 `files.missing`、`items.recognition_dismissed`、`items.poster_locked`、`items.disc_number`、`items.track_number`、`progress.last_file_id`、`games.session_heartbeat_utc`；`last_file_id` 对应文件删除时置空。扫描临时记录成功遍历的目录与已见文件，不作为跨会话权威数据。进度强制写与节流写按通道串行，避免旧结果覆盖新结果。
## 11. 独立测试与系统验收

| 范围 | 组件隔离 | 核心验证 |
|---|---|---|
| 纯逻辑 | 虚拟时钟、内存输入 | 清洗、置信度、LRC、VDF/ACF、搜索归一化；至少 100 条真实风格文件名样例 |
| 服务编排 | 内存仓储、Fake 引擎、消息记录器 | 离线扫描、事务回滚、刮削暂停/退避、播放节流、游戏计时、UI 状态 |
| 数据集成 | 临时 SQLite 文件 | 迁移、备份、外键、触发器、中文检索、并发写、进度恢复、1 万条性能 |
| 外部集成 | 独立标记的真实组件 | libVLC、ffprobe、ffmpeg、TagLib#、Windows 路径/互斥、HTTP 契约样例 |
| 系统验收 | 测试媒体库、断网与干净 Windows | 概要设计 AC1～AC10，安装包体积、启动/扫描/滚动/内存、强杀恢复 |

播放矩阵按概要设计覆盖 MKV/MP4/TS × H.264/HEVC × AAC/AC3/DTS × SRT/ASS/PGS 及内嵌/外挂；不以 Fake 播放通过代替真实解码。性能目标需记录设备、数据规模、测量方法和结果。模块可分别运行测试，跨模块协作另有集成测试。




