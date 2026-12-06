# 海上书架

SeaShelf 是面向 Windows 11 的本地影视、音乐和游戏库。项目采用 .NET 8、WPF 和 SQLite。

## 开发验证

在 Windows PowerShell 7 中，从仓库根目录执行。

```powershell
pwsh -File scripts/Verify.ps1
pwsh -File scripts/Publish.ps1 -PublishOnly
```

开发发布输出在 `artifacts/publish/`，包含自带的 Windows x64 .NET 运行时和由 NuGet 提供的 libVLC。开发时可将 `SEASHELF_FFMPEG_DIR` 指向可用的 `ffmpeg.exe` 与 `ffprobe.exe` 所在目录，例如在同一 PowerShell 窗口设置后启动应用。

## 安装包

安装包使用经过核验的 win-x64 组件。先准备共享 LGPL 2.1 FFmpeg 及其 DLL，libVLC 的两个原生 DLL 和插件目录，以及与实际载荷匹配的许可证、第三方声明和 TMDB 官方标志。将声明、许可证和图标分别保存为 `THIRD-PARTY-NOTICES.txt`、`FFmpeg-LICENSE.txt`、`libVLC-LICENSE.txt` 和 `TMDB-LOGO.png`，其他版权或源码说明可放在同一目录。可按 `installer/Notices.example.txt` 的清单整理声明。发布脚本检查 FFmpeg 的共享编译选项和许可证版本。

```powershell
pwsh -File scripts/Publish.ps1 -Version 0.1.0 `
    -FFmpegDirectory 'C:\release-assets\ffmpeg\bin' `
    -LibVlcDirectory 'C:\release-assets\libvlc\win-x64' `
    -NoticesDirectory 'C:\release-assets\notices' `
    -ChineseLanguageFile 'C:\release-assets\ChineseSimplified.isl' `
    -IsccPath 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
```

简体中文语言文件应选用与 ISCC 版本匹配的 Inno Setup 发行文件。ISCC 已位于 PATH 或按用户安装到 Inno Setup 默认目录时，可省略 `-IsccPath`。该发行文件已随 ISCC 安装到 Languages 目录时，可省略 `-ChineseLanguageFile`。

可以从官方 FFmpeg 源码与已解压的 x64 w64devkit 编译所需的 LGPL 2.1 共享版。开发者应保存源码归档及其哈希、构建日志和许可证。

```powershell
pwsh -File scripts/Build-LgplFFmpeg.ps1 `
    -SourceDirectory 'C:\release-assets\ffmpeg-9.1' `
    -ToolchainDirectory 'C:\release-assets\w64devkit'
```

将脚本输出的 `install/bin` 传给 `-FFmpegDirectory`。将对应源码的 `COPYING.LGPLv2.1`、源码归档及实际编译说明纳入第三方声明目录。

安装包输出在 `artifacts/setup/` 下独立的版本子目录。默认按用户安装至 `%LOCALAPPDATA%\Programs\SeaShelf`，快捷方式位于桌面和开始菜单。正常卸载默认保留 `%LOCALAPPDATA%\SeaShelf`，可在交互卸载时选择清除。
