# NovaClip

NovaClip 是一个面向 Windows 的 Bilibili 原生下载管理器。它使用 WinUI 3 + WebView2 打开 B 站真实页面，使用原生 C# 下载引擎将 DASH 音视频流式写入磁盘，并调用本机 FFmpeg 进行无损 remux。

**NovaClip 1.0.1** 支持 Windows x64。本版修复了旧播放地址覆盖新地址的问题，浏览器媒体卡片会显示实际选择的编码。Windows 复测中仍有 AVC 视频下载被服务器以 HTTP 403 拒绝。[查看 1.0.1 发布说明](docs/RELEASE_1.0.1.md) · [下载最新稳定版](https://github.com/airanluo-dot/NovaClip/releases/latest)

> 应用只处理用户在 B 站账号下有权正常播放的内容，不实现 DRM 解密、会员权限绕过、Cookie 窃取或访问控制规避。

## 功能

- WebView2 内登录 B 站，使用应用独立且持久的浏览器配置目录。
- 识别普通 `/video/BV...`、`/video/av...` 和 `/bangumi/play/...` 页面。
- 捕获播放器的 `/playurl` 响应，兼容 DASH、DURL、`base_url`/`baseUrl`、`backup_url`/`backupUrl`。
- 直接流式写盘、Range 断点续传、CDN 候选回退和指数重试；下载任务有可恢复的 manifest、journal 和 outbox 状态。
- 下载任务队列、暂停/继续/取消、历史记录和 SQLite 持久化。
- 使用原生 FFmpeg `-c copy` 合并音视频；合并先写入 staging，再经过验证和原子输出预留提交。
- 安装版与便携版都使用独立更新器；更新包必须通过大小、类型和 SHA-256 校验，便携包另验证内部文件清单。

## 系统要求

- Windows 10 1809（10.0.17763）或更高版本，x64。
- Microsoft Edge WebView2 Evergreen Runtime。
- DASH 音视频合并及 DURL 容器 remux 需要 FFmpeg：在设置中指定 `ffmpeg.exe`，或放入 `tools/ffmpeg/win-x64/`，也可以加入系统 PATH。NovaClip 会在开始需要合并／remux 的任务前明确提示缺失 FFmpeg，而不是下载完成后静默失败。

## 使用方式

1. 运行 `NovaClip-1.0.1-win-x64-setup.exe` 安装，或将 `NovaClip-1.0.1-win-x64-portable.zip` 完整解压到可写目录后启动 `NovaClip.exe`。[下载 Windows x64 版本](https://github.com/airanluo-dot/NovaClip/releases/tag/v1.0.1)
2. 启动 NovaClip，在浏览器页登录 B 站。
3. 打开可正常播放的 BV、AV 或番剧页面。
4. 等待“当前媒体”卡片出现轨道，选择清晰度并点击“添加到下载”。
5. 在“下载”页查看进度；合并成功后，文件会写入设置中的下载目录。

## 更新方式

“设置”页可以手动检查更新，应用启动时也会按设置自动检查。更新资产从 `airanluo-dot/NovaClip` GitHub Releases 获取：

- 安装版下载 `*-setup.exe`，退出应用后由更新器使用同一个安装目录覆盖更新。
- 便携版下载 `*-portable.zip`，由更新器等待应用退出后替换文件并自动重启。
- Release 资产必须提供有效 GitHub `sha256:` digest；更新包必须与资产声明的 SHA-256、大小、名称和类型匹配。便携包另验证内部文件清单，不使用未实现的签名清单流程。

普通更新检查不需要 GitHub 令牌。私有仓库开发测试只接受进程环境变量 `NOVACLIP_GITHUB_TOKEN`，不会写入设置或日志。

## 隐私与安全

- Cookie 仅驻留在应用专属 WebView2 profile 和下载请求的内存中，不写入 SQLite、任务 manifest、设置或日志。
- 日志会过滤 Cookie、`Set-Cookie`、`SESSDATA`、`bili_jct`、Authorization 和 URL 查询凭据。
- 新任务临时文件位于任务专属 `.novaclip` 目录；旧版本 `.bilinative` 数据只作为只读迁移输入，不再生成。
- 应用不包含参考扩展源码、远程通知 iframe 或参考扩展的 FFmpeg WASM。
- 详细说明见 [docs/PRIVACY.md](docs/PRIVACY.md) 和 [docs/SECURITY.md](docs/SECURITY.md)。

## 架构

```text
WinUI 3 / WebView2
        ↓ page + response observers / navigation generation
NovaClip.Bilibili
        ↓ normalized MediaDescriptor
NovaClip.Core
        ↓ lifecycle + durable operation/outbox contracts
NovaClip.Infrastructure (HTTP Range / SQLite / reservations / updates)
        ↓
Windows FFmpeg process + NovaClip.Updater
```

## 开发与验证

```powershell
dotnet restore NovaClip.slnx
dotnet test NovaClip.slnx -c Release
dotnet build NovaClip.slnx -c Release
```

云端 Linux／macOS 环境可以编写和测试 Core、Infrastructure、Bilibili；WinUI 3、WebView2、FFmpeg 进程和安装器通过 GitHub Actions Windows Runner 构建与验证。工作流见 [.github/workflows/windows-build.yml](.github/workflows/windows-build.yml)，支持矩阵见 [docs/SUPPORT_MATRIX.md](docs/SUPPORT_MATRIX.md)。

## 许可

NovaClip 自身使用 MIT License。FFmpeg 若随包分发，必须另外遵守实际 FFmpeg 构建的 LGPL/GPL 条款；本仓库不直接提交第三方 FFmpeg 二进制。
