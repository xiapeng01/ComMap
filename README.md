# ComMap

> 串口 / TCP / UDP 双向通信转发与监视工具，内置 MCP Server，支持 Modbus RTU ⇄ TCP 自动转换

[![Build installers](https://github.com/xiapeng01/ComMap/actions/workflows/build-installers.yml/badge.svg)](https://github.com/xiapeng01/ComMap/actions/workflows/build-installers.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows-0078D6?logo=windows)](https://learn.microsoft.com/windows)
[![M8ven Score](https://m8ven.ai/badge/mcp/xiapeng01-commap-6hys2s?v=9f4675cbc33d46695fe54f2197841cde)](https://m8ven.ai/mcp/xiapeng01-commap-6hys2s?s=readme)

ComMap 是一款 Windows 桌面端的串口 / TCP / UDP **双向通信转发**与**实时监视**工具。
把两个通信端点（对象 1 / 对象 2）接在一起，数据双向流动的同时，所有收发帧都会以
**文本 / HEX** 双模式实时显示、按方向着色、可过滤、可导出。

同时，ComMap 内置了一个 **MCP Server**，AI 助手可以直接连上来读取帧历史、解析 Modbus 报文，
并把解析摘要写回监控区显示在对应帧后面。

---

## 功能特性

### 双向转发

- **对象 1 ⇄ 对象 2** 双向转发，两个方向可独立开关（`对象 1 → 对象 2` / `对象 2 → 对象 1`）。
- 端点类型任意组合：**串口**、**TCP 客户端**、**TCP 服务端**、**UDP**。
  - 串口：端口号、波特率、数据位、校验位、停止位、流控。
  - TCP 客户端：目标主机与端口；TCP 服务端：本地监听地址与端口。
  - UDP：本地监听地址与端口 → 目标主机与端口（两端都要填）。
- 转发启停可控，运行期间锁定链路参数，避免误改打断通信。

### 实时监视

- **文本 / HEX / 两者同时**显示，可切换文本解码字符编码（UTF-8、ASCII、Latin1、GBK、GB18030、Big5、UTF-16 等）。
- 按方向着色（对象 1 → 2 / 对象 2 → 1 各自配色），支持**内容 / 来源过滤**。
- **暂停 / 跟随最新**：暂停后继续查看历史，实时场景不丢帧。
- 支持**导出**日志、**清空**记录；监视器既可内嵌主窗口，也可**独立窗口**打开。

### Modbus RTU ⇄ TCP 自动转换

开启后，收到 RTU 帧而对端是 TCP 时自动加上 MBAP 封装，反之亦然，方便把 Modbus RTU 设备
接入 Modbus TCP 网络，无需外部网关。

### 自动升级

ComMap 内置从 GitHub Releases 检测新版本、下载、校验并覆盖升级的完整闭环，无需用户手动下载安装。

- **入口**：标题栏的 `⟳` 按钮手动检查；启动约 8 秒后也会自动检查一次（24 小时节流）。
- **发现新版本**：状态栏显示新版本号并出现「升级」按钮，点击打开升级对话框，显示版本差异与更新说明。
- **下载内容**：统一使用**便携 ZIP**（`Portable-FD.zip` / `Portable-SC.zip`），**绝不回退到安装包**——
  安装包需要 NSIS 静默安装且会写注册表，升级过程无法保证幂等与可回滚。
  对话框里可在「不含运行时 / 自带运行时」之间切换。
- **完整性校验**：下载后按 Release 中的 `SHA256SUMS.txt` 校验 SHA-256，不符即中止升级。
- **覆盖升级**：解压到暂存目录 → 启动**升级助手** → 助手按主进程 PID 精确等待本进程退出 →
  覆盖程序目录（文件被占用时自动重试）→ 拉起新版本。
- **权限处理**：ComMap 默认装在 `%LOCALAPPDATA%`（用户级安装），目录可写，**升级全程免 UAC**；
  目录不可写时助手才以 `runas` 启动并弹一次 UAC。新版本经 `explorer.exe` 降权拉起，不会以管理员身份运行。
  UAC 被拒绝时给出中文可操作提示，不会抛出原始 Win32 错误。
- **日志**：升级过程写入 `%LOCALAPPDATA%\ComMap\Logs\update.log`（助手进程无界面，也靠这份日志留痕）。

更新偏好（自动检查、自动提示、跳过版本）存放在 `%AppData%\ComMap\update-settings.json`，
与主配置分开存放，配置损坏时不影响主程序启动。

### 内置 MCP Server

ComMap 内置一个基于 **Streamable HTTP**（无状态）的 MCP 服务端，默认监听
`http://127.0.0.1:3001/mcp`，地址可在界面里修改。AI 助手接入后可以：

| 工具 | 作用 |
| --- | --- |
| `get_frames` | 分页读取监视到的全部收发帧（不受 UI 采样限制），可按方向过滤 |
| `get_logs` | 读取系统 / 错误 / 提示类日志行 |
| `get_status` | 查询转发运行状态与累计统计 |
| `get_endpoints` | 读取对象 1 / 对象 2 的完整通讯参数与连接状态 |
| `get_settings` | 读取日志颜色、文本编码、MCP 地址、RTU⇄TCP 开关等设置 |
| `get_monitor` | 读取监视器显示状态（显示模式、解析、过滤、是否暂停） |
| `get_summaries` | 读取已写回监控区的解析摘要 |
| `parse_frame` | 解析一帧 Modbus 数据：自动识别 RTU / TCP 封装、校验 CRC16、解码功能码 / 地址 / 数量 / 寄存器值 |
| `submit_frame_summary` | 把模型对某一帧的解析结果写回监控区，显示在该帧后面 |
| `set_text_encoding` | 切换监控区的文本解码编码 |
| `clear_logs` | 清空监控区日志与帧历史（破坏性操作，需显式确认） |
| `set_endpoints` | 修改对象 1 / 对象 2 的通讯参数（转发运行期间禁止） |
| `set_directions` | 设置转发方向（转发运行期间禁止） |
| `set_modbus_conversion` | 开关 Modbus RTU ⇄ TCP 自动格式转换（转发运行期间禁止） |
| `start_forwarding` | 启动转发 |
| `stop_forwarding` | 停止转发（运行中需显式确认） |

MCP 配置示例：

```json
{
  "mcpServers": {
    "ComMap": {
      "url": "http://127.0.0.1:3001/mcp"
    }
  }
}
```

---

## 安装

### 安装包

CI 每次推送都会构建两个 NSIS 安装包，并作为 workflow artifact 上传（保留 30 天）：

| 变体 | 文件名 | 说明 |
| --- | --- | --- |
| 自带运行时 | `ComMap-<版本>-self-contained-setup.exe` | 体积较大，**无需**预装 .NET |
| 不带运行时 | `ComMap-<版本>-framework-dependent-setup.exe` | 体积小，需本机已安装 .NET 10 **桌面**运行时 |

安装器还会在安装前检查运行库与端口占用：缺少 VC++ 运行库或 .NET 10 桌面运行时时会给出提示，
串口被 ComMap 占用时直接拒绝安装，避免留下半成品目录。

同时 CI 还会打出两个**便携 ZIP**（自动升级下载的就是它们）：

| 资产 | 说明 |
| --- | --- |
| `Portable-FD.zip` | 不含运行时的便携包，解压即用 |
| `Portable-SC.zip` | 自带运行时的便携包，解压即用 |

### GitHub Release

**每次推送到 `main` 都会自动创建 Release**，标签形如 `v<版本号>`（版本号由构建时的 UTC
天数 + 当天秒数生成，单调递增）。同一秒内重复推送时标签会追加运行号后缀，例如
`v0.1.9848.14499.2`——客户端解析标签时只取前四段，后缀不影响版本比较。

每个 Release 挂载 5 个资产：两个安装包、两个便携 ZIP，以及记录全部资产校验和的
`SHA256SUMS.txt`。客户端以该清单作为「资产是否真的发布过」的判据（比 HEAD 探测可靠，
HEAD 只是一次探测请求，网络抖动就会误判为「不存在」）。

> 手动打 tag 不再额外创建 Release：客户端按「最新发布」判定版本，
> 任意标签名（如 `v1.0.0`）会让它拿到比当前版本更旧的包。

### 从源码构建

需要 **.NET 10 SDK**（WPF 工程，仅支持 Windows）。

```bash
# 构建
dotnet build ComMap.slnx -c Release

# 运行单元测试
dotnet test ComMap.slnx -c Release

# 发布（自带运行时 / 不带运行时）
dotnet publish src/ComMap/ComMap.csproj -c Release -r win-x64 --self-contained true -o publish/sc
dotnet publish src/ComMap/ComMap.csproj -c Release -r win-x64 --self-contained false -o publish/fd
```

打安装包需要 [NSIS 3](https://nsis.sourceforge.io/)：

```bash
makensis /INPUTCHARSET UTF8 \
  /DAPP_VERSION=0.1.0.0 \
  /DVARIANT_ID=SelfContained \
  "/DVARIANT_NAME=with runtime" \
  /DINSTALL_KIND=SC \
  /DPAYLOAD_DIR=publish/sc \
  /DOUTFILE=ComMap-SelfContained-setup.exe \
  /DCHECK_VC_RUNTIME=1 \
  installer/ComMap.nsi
```

> `installer/ComMap.nsi` 含中文，必须以 **UTF-8 BOM** 保存，编译时加 `/INPUTCHARSET UTF8`。

---

## 快速开始

1. 启动 ComMap，在「对象 1」「对象 2」两侧分别选择端点类型并填写参数
   （例如对象 1 = 串口 `COM3`，对象 2 = TCP 客户端 `127.0.0.1:5020`）。
2. 按需勾选两个转发方向，必要时开启「RTU ↔ TCP 自动转换」。
3. 点击「开始转发」，链路建立。
4. 打开「通信监视器」，实时查看收发的文本 / HEX 内容；需要时切到独立窗口并导出日志。

---

## 项目结构

```
ComMap.slnx
├─ src/ComMap/                 WPF 主程序（net10.0-windows）
│  ├─ Models/                  端点配置、日志条目、协议与显示模型
│  ├─ Services/                端点实现、转发服务、日志缓冲、Modbus 解析与转换、MCP 服务端与工具、自动升级服务
│  ├─ ViewModels/              MVVM 视图模型与日志格式化
│  ├─ Views/                   主窗口、监视窗口、端点面板、MCP 面板、升级对话框
│  ├─ Converters/              值转换器
│  └─ Resources/               图标与明暗主题资源
├─ tests/ComMap.Tests/         单元测试（xUnit）
├─ installer/
│  ├─ ComMap.nsi               NSIS 安装脚本（两个变体共用）
│  └─ smoke-test.ps1           安装包静默安装 / 卸载冒烟测试（CI 与本地共用）
└─ .github/workflows/          构建与打包流水线
```

---

## 持续集成

`.github/workflows/build-installers.yml` 在每次推送时执行：单元测试 → 两个变体发布 →
已发布程序冒烟 → 打包便携 ZIP → NSIS 打包 → 校验和清单 → 安装包静默安装 / 卸载冒烟 →
上传构件；推送到 `main` 时额外创建 GitHub Release 并挂载 5 个资产。
冒烟脚本 `installer/smoke-test.ps1` 失败时会输出 `::error::` 注解与运行摘要，便于直接定位原因。

CI 在构建安装包时会传入 `/DINSTALL_KIND=FD|SC`，安装器把它与安装目录写入注册表
（`HKCU\...\Uninstall\ComMap-<变体>` 的 `InstallKind` / `InstallLocation`），
客户端据此判断当前是安装态还是便携态，以及该下载哪个便携包。

---

## 许可证

[MIT](LICENSE) © 2026 xiapeng01, Mica Apps
