# 持久工作记录

## 2026-12-06 启动盘点

- 用户授权以 `docs/prompt.md` 作为完整任务要求，无人值守推进 SeaShelf。
- 已完整读取 `proposal.md`、`high-design.md`、`detial-design.md` 与 `docs/tasks/` 任务清单；详细设计第 9、10 章作为优先修订。
- 初始工作区只有文档，不是 Git 仓库、没有产品代码。
- 初始工具链：仅 .NET 8.0.3 运行时；无 SDK、FFmpeg、Inno Setup。
- 已初始化 Git `main` 分支；已安装 .NET SDK 8.0.428。
- FFmpeg 与 Inno Setup 正通过 winget 准备。Gyan full FFmpeg 仅作为开发验证工具；交付包必须另行核验并采用 LGPL 构建。
- foundation 已分配给子 Agent `/root/foundation`；允许范围为解决方案、项目骨架、共享契约和契约测试。主 Agent 独占总体进度、工作记录和后续集成协调。
- 恢复步骤：先检查 `git status`、本文件、`docs/tasks/progress.md`，再运行 `dotnet restore/build/test`；foundation 评审通过后冻结契约并按依赖分派 IN/DB/引擎。

## 当前风险与外部验收限制

- 尚无真实 3TB 媒体库、100 条经用户确认的真实文件名集合、TMDB/SteamGridDB API Key、干净 Windows 11 测试机或指定真实播放样本。
- 这些条件不阻塞纯逻辑、服务编排、临时 SQLite 和可生成媒体样本的自动验证；对应真实验收在具备条件前必须标记“未验证”，不能写成通过。

## 2026-12-07 foundation 冻结

- 9 个产品工程与 8 个 xUnit 工程已建立，依赖方向经主 Agent 审查符合设计。
- 已冻结共享契约：显式 `PlaybackChannel` 和 `StopAsync`、元数据 `OperationResult<T>`、`SearchPage`/`RebuildAsync`、识别计划与扫描原子工作单元、游戏会话心跳观察接口。
- 主 Agent 复验：`dotnet build` 0 警告/0 错误；10 个契约测试通过；`dotnet format --verify-no-changes` 通过。5 个预留测试工程当前无测试，不能计为已验证模块。
- foundation 清单与总体模块已据实勾选。下游按互不冲突路径并行：Infrastructure、Data、引擎实现；共享契约如需变更必须由主 Agent 评审协调。
- winget 的 FFmpeg 下载长时间无输出后已中止；后续外部组件集成时单独准备开发工具，并在交付前核验 LGPL 构建。Inno Setup 尚未安装。

## 2026-12-07 IN/DB/独立引擎集成

- IN-01～05、DB-01～03、ME-05～09、MD-02～04、GE-01～05 已实现并据实勾选；IN-06 组合根仍待全模块装配。
- 主 Agent 复验全量构建 0 警告/0 错误。最终全量测试为 88 项通过，默认跳过 1 项需交互桌面的窗口激活测试；Agent 另以显式环境变量验证该真实 WPF 窗口激活通过。
- 真实开发集成：Gyan FFmpeg/ffprobe 9.1 对生成媒体完成探测和 JPEG 抽帧；TagLib# 对生成 WAV 完成标签、歌词和封面读取。Gyan full 构建不得作为最终 LGPL 交付物。
- Data 在 10,000 条临时 SQLite 数据上记录：初始化 6ms、两次预热分页 44ms、FTS 与短词 LIKE 两次预热查询合计 33ms。首次并行执行曾出现 3.2s 性能失败，复查后优化/稳定并通过；保留后续集成性能复测。
- 未验证：真实 TMDB/SteamGridDB/CDN、有 Steam 协议的启动、完整应用第二实例与异常退出、缺少 FTS 编译选项的替代 SQLite 二进制。
- 新发现契约缺口：影视手动设置并锁定封面缺少数据写入接口；字段、自动保护和恢复自动封面已存在，需在应用层开始前由主 Agent补充共享契约。

## 2026-12-07 Data 最终一致性修复

- 剧集识别计划的 Series → Season → Episode 父子链改为同一事务原子创建/更新；失败整批回滚。
- 刮削队列增加代际/重跑保护：运行中条目收到新请求时，旧 worker 不能把新请求错误标成完成。
- 刮削元数据可更新标题，但 `ManualMatched` 手工标题受保护；影视手动封面写入并锁定，自动刮削不覆盖。
- `files.path_key` 保持全局唯一。若两个媒体库根目录重叠并扫描到同一绝对文件，后加入库的该批事务回滚，先前库记录不受影响。后续 AS/UI 添加库校验应拒绝相同或父子包含的重叠根路径，并显示明确错误。
