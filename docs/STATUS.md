# NovaClip 1.0.0 项目状态

当前版本面向 Windows x64，提供安装包与便携包。[1.0.0 发布说明](RELEASE_1.0.0.md) · [下载页面](https://github.com/airanluo-dot/NovaClip/releases/tag/v1.0.0)

## 验证范围

- 本版在 Linux 上通过了 116 项 Bilibili 模块测试和 47 项浏览器桥接脚本测试，覆盖分 P 识别、异步返回的旧媒体、清晰度和编码选择，以及 DURL 分段完整性。
- Windows 发布工作流会核对安装后的文件，并通过实际 WebView2 播放两组公开视频样本，检查切换分 P 后的媒体卡片和最终下载文件。对应版本的结果及验收记录见 [Windows 构建与验收记录](https://github.com/airanluo-dot/NovaClip/actions/workflows/windows-build.yml)。
- Windows 10 1809 x64 是最低技术目标。现有 Windows 播放样本覆盖公开 DASH 视频，已登录账号的番剧和 Windows 上的 DURL 下载仍需独立的实机样本。[支持矩阵](SUPPORT_MATRIX.md) · [测试说明](TESTING.md)

早期 beta.9 候选构建另有播放、运行时间和内存测量记录。[历史发布说明](RELEASE_BETA9.md)
