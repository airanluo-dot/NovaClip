# NovaClip 1.0.1 稳定版

同一视频、同一分 P 多次返回播放信息时，NovaClip 会保留最近更新的媒体地址。本版也修复了下载和断点续传时改写部分 URL 百分号转义序列的问题。[修复详情与对照测试](https://github.com/airanluo-dot/NovaClip/pull/5)

浏览器的媒体卡片会显示实际选择的视频编码。下载失败时，任务诊断会记录实际出错的音频或视频轨道。下载页会显示失败原因，包括服务器明确报告的令牌无效或授权范围不足。

**已知问题**

Windows 实机复测通过了九项播放和导航检查。浏览器成功接收了 AV1 视频。下载队列选择同一清晰度的 AVC 视频后，服务器返回 HTTP 403，写入 0 字节。服务器拒绝这次下载的具体原因仍未确认。该样例的 AVC 下载仍未通过验收。[Windows 实机复测](https://github.com/airanluo-dot/NovaClip/actions/runs/46661615269)

Windows x64 用户可运行 `NovaClip-1.0.1-win-x64-setup.exe` 安装，或解压 `NovaClip-1.0.1-win-x64-portable.zip` 后启动 `NovaClip.exe`。两个文件的 SHA-256 校验值见随附的 `SHA256SUMS.txt`。
