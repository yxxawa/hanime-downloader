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

### 改版界面（视频工作台）

| 搜索结果与密度滑条（浅色） | 作者作品（深色） |
| :---: | :---: |
| ![改版主界面 · 相关视频 · 浅色](docs/images/ui-redesign-related-light.png) | ![改版主界面 · 作者作品 · 深色](docs/images/ui-redesign-author-dark.png) |

> 上图为改版后的结构示意，封面使用了离线测试生成的占位图。默认窗口为 1480×1240。

---

## 核心功能

### 搜索与浏览
- 关键词搜索、视频 ID / watch 链接直达、搜索历史下拉（支持右键删除单项）
- 搜索框下方的快捷标签与详情标签可点击直达搜索，结果统一回填到「搜索结果」
- 分类、排序、日期、时长、多标签分组筛选与广泛配对
- 左侧栏集中承载「搜索结果 / 相关视频 / 作者作品 / 收藏夹 / 下载历史 / 下载队列」六类子页
- 搜索结果、相关视频与作者作品共用左侧可调封面网格：默认一行四张、整行左右满宽；拖动底部「显示大小」滑条可用鼠标在每行 2–6 个之间调节卡片大小
- 三个视频网格均支持全选本页、取消选择、连续点击右上角复选框多选、Ctrl/Shift 多选及鼠标拖动矩形框选；已选卡片右上角显示勾选标记和已选数量
- 右侧上方：全宽 16:9 封面/内嵌视频共用舞台，紧接作者、标题、元数据与可点击标签
- 右侧下方：视频源横向选择与播放/队列/下载操作、链接复制与打开；与上方区域独立滚动
- 左右栏之间以及右栏上下区之间都有鼠标可拖动分隔条，松开后比例自动写入 `settings.json`，下次启动恢复
- 封面缩略图缓存与「已下载」状态标记

### 下载与队列
- 自动解析多清晰度 MP4 / HLS（m3u8）视频源，支持 AES-128 解密与流式合并
- 并发下载队列（1–3 路）、暂停 / 恢复、自动重试（0–8 次）、失败项重新解析与按需加载
- 下载队列位于左栏「下载队列」子页，入队后自动切到队列页
- 「下载所选」把当前网格所有已选视频批量入队并启动，每个任务固定采用该视频可用源中的最高清晰度（不受普通默认画质偏好影响）；队列卡片标题下方明确显示「清晰度：1080p」等所用参数
- MP4 断点续传（基于强 ETag 与源文件校验）、磁盘剩余空间预检、同名自动编号防覆盖
- 5.1.6 下载连接增强：媒体请求优先 HTTP/2，TLS 握手被重置时自动切换 HTTP/1.1；MP4 会尝试同画质的其他 HTTPS 节点，HLS 分片各自重试并保留已下载进度
- 启动恢复期间搜索、详情与队列先等待上次站点会话恢复，避免重启后过早弹出 Cloudflare 验证
- 自定义文件命名模板（支持作者子目录、字段自由排序与队列单项/批量修改）

如果只有部分影片显示 **TLS 握手被重置 (10054)**，把鼠标停在队列状态上可查看出错的域名。媒体请求优先协商 HTTP/2，握手被重置后可在重试时改用 HTTP/1.1。MP4 还会查找同画质的其他 HTTPS 节点，必要时刷新站点的下载页。以上操作使用设置中的重试次数，设为 0 时不会自动重试。若仍失败，可对照该域名检查系统代理分流，或换一个代理节点后再重试失败项。

### 收藏与账号
- 本地多收藏夹管理：新建、重命名、删除、导入 / 导出
- 账号同步模式：支持绑定账号，直接同步并操作远端收藏列表

### 播放器与体验
- 右侧顶部内置 WebView2 播放：点击封面播放按钮后直接从封面切换为视频并自动隐藏封面，支持续播、倍速、音量与画中画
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
