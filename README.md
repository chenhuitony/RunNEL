# RunNEL

**网易《我的世界》中国版第三方启动器 · WinUI 3 / .NET 9 · Windows**

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-lightgrey)](#环境要求)
[![.NET](https://img.shields.io/badge/.NET-9.0-512BD4)](https://dotnet.microsoft.com/)
[![GitHub](https://img.shields.io/badge/GitHub-chenhuitony%2FRunNEL-181717?logo=github)](https://github.com/chenhuitony/RunNEL)
[![Gitee](https://img.shields.io/badge/Gitee-chenhuitony%2FRunNEL-C71D23?logo=gitee)](https://gitee.com/chenhuitony/RunNEL)

RunNEL 是一个用 **WinUI 3 + .NET 9** 写的网易《我的世界》中国版（X19）第三方启动器，
基于 [Codexus.OpenSDK](https://github.com/corpnetease/Codexus.OpenSDK) 与 Codexus.Development.SDK 构建。
本仓库是 **OpenNEL 的维护修复分支**，重点在版本适配、角色/服务器接口和各种崩溃问题的修复。

- GitHub：<https://github.com/chenhuitony/RunNEL>
- Gitee：<https://gitee.com/chenhuitony/RunNEL>
- 两个仓库内容保持同步，Release 各自发布，互不覆盖旧版本。

---

## 功能

- **账号**：网易账号登录（Cookie / 手机号），多账号保存与切换
- **版本**：自动下载网易客户端版本，按 MD5 配对校验文件完整性
- **角色**：创建角色、角色列表、角色搜索
- **服务器**：服务器 / 租赁服搜索（分页）、点击「加入服务端」自动下载并解压对应整合包
- **插件**：插件页下载与管理
- **界面**：中文 WinUI 3 原生界面，无浏览器内核依赖

## 与上游 OpenNEL 的差异

本分支主要做了以下修复与适配：

| 类别 | 修复内容 |
| --- | --- |
| 版本 | 支持 **1.21.11**（版本号归一化 + 与官方 MD5 配对），补全多个网易客户端版本的 MD5 |
| 角色 | 修复「添加角色成功但不出现在列表」的问题 |
| 服务器 | 修复租赁服列表枚举崩溃（`server_type` 出现 SDK 枚举未定义值时导致整份 JSON 反序列化失败，改为宽松解析） |
| 搜索 | 修复物品 / 服务器搜索只取到首页的问题（接口单页上限 100，改为逐页拉取） |
| 并发 | 修复多处异步加载竞争与资源释放缺陷 |
| 进服 | 点击「加入服务端」时自动下载并解压整合包，落到 SDK 自身缓存目录 |

## 环境要求

- Windows 10 1809（`10.0.17763`）及以上 / Windows 11，**x64**
- 从 Release 安装：安装包为自包含发布（`SelfContained` + `WindowsAppSDKSelfContained`），**无需另行安装 .NET 运行时**
- 从源码构建：**.NET 9 SDK** + Windows App SDK（随 NuGet 还原）

## 下载与安装

1. 到 [GitHub Releases](https://github.com/chenhuitony/RunNEL/releases) 或 [Gitee Releases](https://gitee.com/chenhuitony/RunNEL/releases) 下载最新版本压缩包
2. 解压到**非系统盘、路径不含特殊符号**的目录
3. 双击 `RunNEL.exe` 运行

> 首次启动会在程序目录下生成 `.game_cache`（客户端本体、Java 运行时、整合包缓存），体积较大，请预留 **10 GB 以上** 磁盘空间。

## 从源码构建

```powershell
git clone https://github.com/chenhuitony/RunNEL.git
cd RunNEL

# 构建（约 20 秒 ~ 2 分钟）
dotnet build RunNEL\RunNEL.csproj -c Release -p:Platform=x64

# 产物
# RunNEL\bin\x64\Release\net9.0-windows10.0.19041.0\win-x64\RunNEL.exe
```

发布单文件自包含版本：

```powershell
dotnet publish RunNEL\RunNEL.csproj -c Release -p:Platform=x64 -r win-x64
```

## 目录结构

```
RunNEL/           WinUI 3 主程序（页面、账号与角色管理、服务器、启动逻辑 Utils/GameLauncher.cs）
RunNEL.Core/      核心库（网络、协议、工具）
SDK/              Codexus.* 依赖二进制（Codexus.OpenSDK 系列）
plugins/          运行时插件目录（不入库）
```

## 使用流程

1. 登录网易账号
2. 选择游戏版本（不存在会自动下载，含 1.21.11）
3. 创建 / 选择角色
4. 搜索服务器（如「布吉岛」），点「加入服务端」
5. 首次加入会自动下载并解压该服务器整合包，随后启动游戏

## 已知问题

- **进服环节**：部分环境下点「加入服务端」后，客户端在图形栈初始化阶段被静默终止（退出码 `0xC0000005`，无崩溃报告），正在排查网易认证 native 库（`api-ms-win-crt-utility-l1-1-1.dll`）与 FML 早期服务阶段的交互。
- 不开网易 native 认证时能进到服务器握手，但会停在 `Invalid session` / `Authentication servers are down`。
- 缺少管理员权限时，个别目录写入（日志、配置）会失败，建议把启动器放在用户可写目录。

问题反馈请开 Issue，并附上 `diag.log`（设置环境变量 `RUNNEL_DIAG=1` 后生成的诊断日志，启用后启动器会把游戏标准输出与诊断信息写入该文件）。

## 免责声明

- 本项目为**非官方**第三方启动器，与网易、Mojang、Microsoft 均无关联，也未获其授权或认可。
- 仅用于**学习与研究**，不得用于商业用途，不得用于绕过任何付费或授权机制。
- 使用第三方启动器登录可能存在账号风险，请自行评估并承担后果。
- 游戏本体、模组、整合包的版权归各自权利人所有，本项目不分发这些内容。

## 开源协议

本项目遵循 **[GNU GPLv3](https://www.gnu.org/licenses/gpl-3.0.html)** 协议开源，详见 [LICENSE](LICENSE)。

```text
OpenNEL Copyright (C) 2025 OpenNEL Studio
本程序是自由软件，你可以重新发布或修改它，但必须：
- 保留原始版权声明
- 采用相同许可证分发
- 提供完整的源代码
```

### 修改说明（GPLv3 §5）

本仓库为 OpenNEL 的修改版本，修改始于 2026 年 12 月，主要改动见上文「与上游 OpenNEL 的差异」。
修改版同样以 GPLv3 分发，源代码即本仓库。

## 致谢

- [Codexus.OpenSDK](https://github.com/corpnetease/Codexus.OpenSDK) 与 Codexus.Development.SDK
- OpenNEL Studio（上游 OpenNEL）
- NeoForge / FancyModLoader、LWJGL、.NET 与 WinUI 团队
