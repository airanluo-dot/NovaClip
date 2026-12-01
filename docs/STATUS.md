# NovaClip 1.0.1 项目状态

当前版本面向 Windows x64，提供安装包与便携包。[1.0.1 发布说明](RELEASE_1.0.1.md) · [已发布的稳定版](https://github.com/airanluo-dot/NovaClip/releases/latest)

## 验证范围

- 修复提交 `6fe3db5` 通过 418 项自动化测试。本地 HTTP 对照测试复现了旧播放地址覆盖新地址造成的 403，并验证修复后下载文件的 SHA-256 与原文件一致。[修复和测试记录](https://github.com/airanluo-dot/NovaClip/pull/5)
- 同一提交完成了 Windows 安装包构建和验证。单独的 Windows 实机验收通过了九项播放和导航检查。浏览器成功接收 AV1 视频，下载队列选择同清晰度的 AVC 视频后收到 HTTP 403，写入 0 字节，此项下载验收失败。[安装包验证](https://github.com/airanluo-dot/NovaClip/actions/runs/46661633153) · [实机复测](https://github.com/airanluo-dot/NovaClip/actions/runs/46661615269)
- Windows 10 1809 x64 是最低技术目标。现有 Windows 播放样本覆盖公开 DASH 视频，已登录账号的番剧和 Windows 上的 DURL 下载仍需独立的实机样本。[支持矩阵](SUPPORT_MATRIX.md) · [测试说明](TESTING.md)

早期 beta.9 候选构建另有播放、运行时间和内存测量记录。[历史发布说明](RELEASE_BETA9.md)
