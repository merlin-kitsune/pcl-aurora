# PCL Aurora

> **PCL Aurora** 是基于 Plain Craft Launcher 2 的第三方分叉版本。

[![Stars](https://img.shields.io/github/stars/merlin-kitsune/pcl-aurora?style=flat&logo=data:image/svg%2bxml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZlcnNpb249IjEiIHdpZHRoPSIxNiIgaGVpZ2h0PSIxNiI+PHBhdGggZD0iTTggLjI1YS43NS43NSAwIDAgMSAuNjczLjQxOGwxLjg4MiAzLjgxNSA0LjIxLjYxMmEuNzUuNzUgMCAwIDEgLjQxNiAxLjI3OWwtMy4wNDYgMi45Ny43MTkgNC4xOTJhLjc1MS43NTEgMCAwIDEtMS4wODguNzkxTDggMTIuMzQ3bC0zLjc2NiAxLjk4YS43NS43NSAwIDAgMS0xLjA4OC0uNzlsLjcyLTQuMTk0TC44MTggNi4zNzRhLjc1Ljc1IDAgMCAxIC40MTYtMS4yOGw0LjIxLS42MTFMNy4zMjcuNjY4QS43NS43NSAwIDAgMSA4IC4yNVoiIGZpbGw9IiNlYWM1NGYiLz48L3N2Zz4=&logoSize=auto&label=Stars&labelColor=444444&color=eac54f)](https://github.com/merlin-kitsune/pcl-aurora)
[![Issues](https://img.shields.io/github/issues/merlin-kitsune/pcl-aurora?style=flat&label=Issues&labelColor=444444&color=1F883D)](https://github.com/merlin-kitsune/pcl-aurora/issues)
[![哔哩哔哩](https://img.shields.io/badge/动态-BiliBili-00A4DB?style=flat&labelColor=444444&logoSize=auto)](https://space.bilibili.com/11343203/dynamic)

包含 PCL 的大部分源代码，包括 UI 库、动画模块、下载模块、Minecraft 启动模块等！<br/>
与原版保持特性同步的同时，面向整合包维护、资源管理与本地自动化场景提供增强能力。<br/>
非常感谢第三方贡献者的大力支持！

<br/>

## 与原版 Plain Craft Launcher 2 的主要功能对比

| 主要功能 | 原版 Plain Craft Launcher 2 | PCL Aurora |
| --- | :---: | :---: |
| 游戏下载与加载器安装（原版 / Forge / NeoForge / Fabric / OptiFine 等） | ⚠️[^1] | ✅ |
| 社区资源下载 V2 & 一键安装（多选筛选、自动前置解析） | ✅ | ✅[^2] |
| 本地 Mod 管理与更新 | ⚠️[^3] | ✅[^4] |
| MC 百科中文名与简介自动翻译 | ✅ | ✅[^5] |
| 启动器自动更新 | ✅[^6] | ✅[^7] |
| 整合包全生命周期管理（常驻页、自建转换、第三方更新源、差异更新/备份/回滚） | ❌ | ✅ |
| 独立「资源包」「光影包」管理页与批量更新 | ❌ | ✅ |
| MCP 服务（预览：本机 Agent 管理、整合包导出与自动试启动） | ❌ | ✅ |
| 专项防护与体验增强（FreeType 2.15.0 防护、内存优化、卡顿诊断、右下角可拖动 Toast） | ❌ | ✅ |
| 内置联机功能 | ✅ | ❌ |
| 赞助体系与部分主题门槛 | ✅ | ❌[^8] |
| 新功能投票、匿名数据收集与「你知道吗」提示 | ✅ | ❌ |

<br/>

### 相关资源
- [PCL Aurora 下载](https://github.com/merlin-kitsune/pcl-aurora/releases)：下载可免费使用的正式版 PCL Aurora！
- [PCL Aurora 反馈与建议](https://github.com/merlin-kitsune/pcl-aurora/issues)：提交问题报告或功能建议！
- [帮助文档库](https://github.com/LTCatt/PCL2Help)：PCL 内置帮助文档的存储库

[^1]: 原版需先登录正版账号后方可下载游戏与安装整合包；PCL Aurora 无登录限制。
[^2]: PCL Aurora 额外支持自动翻译失败/未收录冷却重试与切页补翻。
[^3]: 原版仅提供基础 Mod 列表管理，无列表虚拟化、跨平台语义版本防降级与 Mod 关系检查，且更新 Mod 时采用局部替换命名。
[^4]: PCL Aurora 支持大列表虚拟化、跨平台语义版本防降级、统一按新版远端文件名更新以及 Mod 关系检查（前置/冲突/内嵌/停用影响预览）。
[^5]: PCL Aurora 内置资料库经平台校验重建，并支持每日自动在线同步。
[^6]: 原版使用官方签名增量补丁包更新。
[^7]: PCL Aurora 通过 GitHub Releases + `gh-proxy` 更新，并兼容旧版 `pcl-reborn` 更新链。
[^8]: PCL Aurora 已移除赞助体系与主题解锁门槛，所有主题均可直接使用。
