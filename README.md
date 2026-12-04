# FrameGIF · C# WebView2 版

基于 **.NET Framework 4.8 + WebView2** 的本地视频转 GIF 工具。后端改为 C#，直接调用工作区现有的静态 GPL `ffmpeg.exe`，不再打包 Node.js，也不再启动本地 Node 服务。

![FrameGIF 主界面](docs/screenshot.png)

![导出结果](docs/result.png)

## 主要变化

- 移除 `runtime/node.exe`，程序体积主要只剩 FFmpeg
- 后端使用 C# `HttpListener`，不再依赖 Node
- 界面继续使用 React + WebView2，功能与上一版一致
- FFmpeg 使用当前目录中的原版本，没有修改或重新编译
- 当前程序目录约 **162 MB**，其中 `ffmpeg.exe` 约 161 MB

## 快速开始

双击 `FrameGIF.exe`，或使用 `start.bat`。

依赖：

- 64 位 Windows 10/11
- .NET Framework 4.8（Windows 10 1903+ / Windows 11 通常自带）
- Microsoft Edge WebView2 Runtime（Win11 通常自带，Win10 多数已随 Edge 安装）

如果提示 WebView2 Runtime 缺失，安装 Microsoft Edge WebView2 Runtime 后重试。

启动器未签名，Windows SmartScreen 可能提示“未知发布者”；选择“更多信息 → 仍要运行”。

## 功能

- 拖放导入视频，支持 MP4 / MOV / MKV / WEBM / AVI 等 30 种 FFmpeg 格式
- 12 张缩略图时间轴、播放头、起止标记点、可编辑时间码
- 画面裁剪：自由拖动/缩放裁剪框，支持 1:1、16:9、9:16 和全图重置
- 输出帧率：10 / 30 / 60 fps 或自定义 1–60 fps
- 色彩数量、仿色比例、仿色算法、相对尺寸、循环方式
- 两遍调色板导出，支持帧差异和透明度优化
- 大小预估：裁剪、尺寸、帧率变化时先实时缩放估算，再由采样编码校准
- MKV/AVI/WMV 等浏览器不支持的容器自动生成 H.264 代理预览
- 结果弹窗预览 GIF，可另存、复制 GIF 文件、复制路径、打开暂存目录
- 退出时自动清空 `output/`、`data/uploads/`、`data/tmp/`

## 快捷键

快捷键只在已导入视频、焦点不在输入框/下拉框、且没有弹窗打开时生效。

| 快捷键 | 动作 |
| --- | --- |
| `Space` | 播放 / 暂停 |
| `I` | 当前位置设为起点 |
| `O` | 当前位置设为终点 |
| `←` / `→` | 后退 / 前进一帧（`Shift` 为 1 秒） |
| `Ctrl + Enter` | 导出 GIF |
| `Esc` | 关闭当前结果 / 帮助 / 导出进度弹窗 |

当前界面没有常驻快捷键提示；`Ctrl + O` 不作为可用快捷键。

## 架构

```text
FrameGIF.exe                  WinForms 外壳 + WebView2
launcher/Launcher.cs         原生窗口、WebView2、下载/复制/打开目录
launcher/Backend.cs          C# HttpListener、导入、FFmpeg 估算/导出、SSE
dist/                        React 构建产物
ffmpeg.exe                   静态 GPL FFmpeg（当前版本）
Microsoft.Web.WebView2.*.dll WebView2 SDK
WebView2Loader.dll           WebView2 x64 加载器
```

HTTP 服务只绑定 `127.0.0.1`，端口从 `47821` 开始自动寻找空闲端口。

## 数据目录

```text
data/uploads/       导入视频、缩略图、海报、代理预览（退出时清理）
data/tmp/           估算/导出临时文件（退出时清理）
data/clipboard/     复制 GIF 文件时的剪贴板副本
data/webview2/      WebView2 用户数据
data/launcher.log   启动与后端日志
output/             导出临时目录（退出时清空）
```

只有点击结果弹窗里的“下载 GIF”并另存到其他位置，GIF 才会长期保留；`output/` 会在退出程序时清空，下次启动也会清理残留。

## 构建

需要 Windows 自带的 .NET Framework 4.8 `csc.exe`，不需要 .NET SDK，也不需要 Node.js：

```powershell
powershell -ExecutionPolicy Bypass -File tools/build-launcher.ps1
```

前端 `dist/` 已包含在目录中；如需重新构建 React 界面，可在原工程或具备 Node 的开发环境构建后覆盖 `dist/`。

## 排错

- **双击 exe 没反应**：查看 `data/launcher.log`
- **提示 WebView2 初始化失败**：安装 Microsoft Edge WebView2 Runtime
- **SmartScreen 拦截**：选择“更多信息 → 仍要运行”
- **界面一直显示“正在准备界面”**：查看 `data/launcher.log`，程序最多重试 3 次
- **提示 FFmpeg 未找到**：确认 `ffmpeg.exe` 在程序根目录
- **保存到桌面提示没有权限**：这是 Windows 受控文件夹访问或目录权限问题，请在 Windows 安全中心允许 `FrameGIF.exe`，或改存到 `D:\` 等其他目录
- **打开文件夹报 explorer.exe 错误**：新版通过 Windows Shell COM 打开目录，不再启动新的 Explorer 进程

## 说明

FFmpeg 为 Static GPL 构建，遵循其原始 GPL 许可；本工具不修改、不重编译 FFmpeg，仅通过命令行调用。界面代码使用 React + Vite，桌面外壳为 WinForms + WebView2，后端为 C#。
