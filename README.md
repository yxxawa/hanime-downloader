<div align="center">

<img src="https://github.com/user-attachments/assets/9ba96833-9610-42b0-9dbf-95114fdc3be7" width="76" alt="Hanime1 Downloader"/>

# Hanime1 Downloader

适用于 Windows 的视频检索、内置播放与批量下载工具

[![Release](https://img.shields.io/github/v/release/yxxawa/hanime-downloader?style=flat-square&label=Release&color=0078d4)](https://github.com/yxxawa/hanime-downloader/releases/latest)
[![Stars](https://img.shields.io/github/stars/yxxawa/hanime-downloader?style=flat-square&color=f59e0b)](https://github.com/yxxawa/hanime-downloader/stargazers)
[![License](https://img.shields.io/github/license/yxxawa/hanime-downloader?style=flat-square&color=10b981)](https://github.com/yxxawa/hanime-downloader/blob/main/LICENSE)
![Windows](https://img.shields.io/badge/Windows-x64%20%7C%20x86%20%7C%20arm64-0078d4?style=flat-square)
![.NET 9](https://img.shields.io/badge/.NET-9.0%20WPF-512bd4?style=flat-square)

</div>

---

## 界面预览

| 浅色模式 | 深色模式 |
| :---: | :---: |
| ![主界面 · 浅色模式](docs/images/main-light.jpg) | ![主界面 · 深色模式](docs/images/main-dark.jpg) |

---

## 核心功能

### 搜索与浏览
- 关键词搜索、视频 ID / watch 链接直达、搜索历史下拉（支持右键删除单项）
- 分类、排序、日期、时长、多标签分组筛选与广泛配对
- 视频详情面板：元数据、简介、标签、高清封面预览、相关视频与可用清晰度列表
- 列表封面缩略图缓存与「已下载」状态标记，支持自定义镜像站点

### 下载与队列
- 自动解析多清晰度 MP4 / HLS（m3u8）视频源，支持 AES-128 解密与流式合并
- 并发下载队列（1–3 路）、暂停 / 恢复、自动重试（0–8 次）、失败项重新解析与按需加载
- MP4 断点续传（基于强 ETag 与源文件校验）、磁盘剩余空间预检、同名自动编号防覆盖
- 自定义文件命名模板（支持作者子目录、字段自由排序与队列单项/批量修改）

如果只有部分影片显示 **TLS 握手被重置 (10054)**，把鼠标停在队列状态上可查看出错的域名。媒体请求优先协商 HTTP/2，握手被重置后可在重试时改用 HTTP/1.1。MP4 还会查找同画质的其他 HTTPS 节点，必要时刷新站点的下载页。以上操作使用设置中的重试次数，设为 0 时不会自动重试。若仍失败，可对照该域名检查系统代理分流，或换一个代理节点后再重试失败项。

### 收藏与账号
- 本地多收藏夹管理：新建、重命名、删除、导入 / 导出
- 账号同步模式：支持绑定账号，直接同步并操作远端收藏列表

### 播放器与体验
- 内置 WebView2 视频播放器：进度记忆续播、倍速、音量、全屏与置顶
- 浅色 / 深色主题切换，分类清晰的偏好设置面板
- Cloudflare 会话自动复用与按需验证弹窗，并发请求共享验证流程
- 启动后台异步检查新版本并弹窗提醒（支持当前版本「不再提示」，仍可在设置中手动检查）

---

## 下载与运行

前往 [Releases](https://github.com/yxxawa/hanime-downloader/releases/latest) 下载与系统架构匹配的单文件可执行程序（`x64` / `x86` / `arm64`）。

| 运行环境 | 要求 |
| :--- | :--- |
| 运行发布版 | Windows、[.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)、[WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) |
| 本地开发构建 | Windows、[.NET 9 SDK](https://dotnet.microsoft.com/download)、WebView2 Runtime |

> Windows 11 通常已预装 WebView2 Runtime。

---

## 从源码构建

```bash
# 构建
dotnet build "Hanime1Downloader.CSharp.csproj"

# 运行
dotnet run --project "Hanime1Downloader.CSharp.csproj"

# 发布单文件（按需替换 win-x64 / win-x86 / win-arm64）
dotnet publish "Hanime1Downloader.CSharp.csproj" -c Release -r win-x64 -p:DebugType=None -p:DebugSymbols=false
```

---

## 数据目录

应用数据统一保存在 `%LOCALAPPDATA%\Hanime1Downloader.CSharp`，程序目录保持整洁；默认下载位置为程序所在目录下的 `Downloads\`（可在设置中修改）。

| 文件 | 说明 |
| :--- | :--- |
| `settings.json` | 偏好设置、窗口位置、搜索历史与播放器进度 |
| `favorites.json` | 本地收藏夹数据 |
| `download_history.json` | 下载历史记录 |
| `download_queue.json` | 持久化的下载队列 |
| `cookies.{host}.json` | 按站点隔离的会话缓存 |
| `app.log` / `crash.log` | 调试与异常日志（超过 5 MB 自动轮转） |

<details>
<summary>项目结构与诊断选项</summary>

```text
hanime-downloader/
├── Hanime1Downloader.CSharp.csproj   项目入口
├── App.xaml(.cs)                     应用入口与全局样式资源
├── Views/                            主窗口、播放器、设置与各类弹窗
├── Services/                         网络会话、下载引擎、命名与缓存服务
├── Models/                           设置、视频与队列数据模型
├── Themes/                           浅色 / 深色主题资源
├── Converters/                       XAML 绑定转换器
├── Assets/                           图标、筛选项数据与 hls.min.js
└── Tests/                            命名、下载与会话离线回归测试
```

Release 版如需输出 Cloudflare 验证耗时日志，可在启动前设置环境变量 `HANIME_CF_TIMING=1`，日志记录于 `app.log` 的 `[cf-timing]` 条目中。

</details>

---

## 许可证

本项目基于 [MIT License](https://github.com/yxxawa/hanime-downloader/blob/main/LICENSE) 开源。
