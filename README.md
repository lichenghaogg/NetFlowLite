# NetFlowLite — 极简 Windows 软件流量监控器

`NetFlowLite` 是一款面向 Windows 10 (1903+) / Windows 11 (x64) 的极简软件上行/下行流量监控工具。无需安装 .NET 8、无需安装任何第三方网卡驱动（无需 Npcap/WinPcap）、零外部 NuGet 依赖，基于系统原生自带的 **.NET Framework 4.8** 与 Windows 内核 **ETW（Event Tracing for Windows）**，编译产出仅约 **173 KB** 单文件，拷贝到任意现代 Windows 电脑即可直接运行。

## 核心特性

- **真正免装环境（约 173 KB 单文件）**：目标框架采用 Windows 10 (1903+) / Windows 11 出厂自带的 `.NET Framework 4.8`，零第三方 NuGet 包，无需额外安装 `.NET 8` 或任何运行时。
- **极致低占用启动与后台架构**：
  - 开机 `--minimized` 静默启动时延迟加载主窗口 XAML 与图标渲染服务，异步单次查询与配置自启状态、零轮询单实例等待；
  - 主窗口隐藏到托盘 60 秒后自动销毁视觉树与缓存并修剪进程工作集，再次点击托盘时无缝恢复上次窗口位置、尺寸与排序状态，长期后台常驻内存显著回落；
  - ETW 消费线程采用 Opcode 前置剪枝与 Buffer 级本地批量累加，显著降低高带宽下的 CPU 与原子锁开销；
  - 每秒结算与 30 秒按需落盘（空闲零写盘）完全下沉至后台定时器，主窗口隐藏或最小化时自动跳过列表构造与 UI 渲染；
  - 进程版本名与可执行文件图标均采用内存优先缓存 + 后台异步提取回填，列表采用原地差分同步与精准属性通知，消除排序跳动闪烁与 UI 线程磁盘阻塞；
  - 过去日期采用不可变内存缓存与流式 JSON 原子读写，实现日历与近 7/30 天历史统计秒开。
- **现代深色遥测界面**：统一 Obsidian Slate 深色主题、极简隐形轨道细滚动条、自适应列宽、顶部 45 秒实时上行/下行波形面积图、今日上下行占比条、单行流量占比微进度条与 Fluent 风格滑动开关。
- **零驱动内核采集**：使用 Windows 独立 System Logger 会话（`EVENT_TRACE_SYSTEM_LOGGER_MODE` + `EVENT_TRACE_FLAG_NETWORK_TCPIP`），同时支持 IPv4/IPv6 的 TCP 与 UDP 收发统计，不与资源监视器等系统工具冲突。
- **平时零存在感**：常驻系统托盘，悬停托盘图标即可查看当前总上行/下行速率；左键单击展开或隐藏极简深色主窗口；关闭主窗口默认最小化到托盘。
- **开机静默自启动（免弹 UAC）**：内置一键开机自启开关，通过 Windows 任务计划程序（`schtasks`）注册登录时以最高权限启动并传入 `--minimized`，开机后直接无感静默运行于托盘。
- **实时与历史按日统计**：
  - 实时显示各进程/软件的实时上行、实时下行、今日累计上行、累计下行与总计；
  - 每 30 秒在有新流量变化时自动落盘（空闲不写盘），并在退出或关机时立即保存，按天存储至 `%LocalAppData%\NetFlowLite\data\YYYY-MM-DD.json`；
  - 支持顶部现代深色日历弹窗切换**今日**、**最近一周（近 7 天）**、**最近一个月（近 30 天）**，以及按月网格点选**最近一个月内的任意一天**（无流量记录、超期或未来日期自动置灰禁用），并支持一键导出当前周期的 UTF-8 BOM 格式 CSV（Excel 直接打开无乱码）。
- **轻量过滤与实用交互**：
  - 支持“隐藏无流量”、“搜索软件名/进程名/路径”、“合并同名多进程（如浏览器子进程）”切换；
  - 点击任意列头可升降序排序；双击或右键软件行可直达 `.exe` 所在目录或复制路径。
- **异常高网速 / 大流量托盘提醒与历史回看**：
  - 支持自定义单软件上行/下行速率阈值（含连续持续秒数防瞬时毛刺与提醒冷却时间）及单日累计流量阈值，超标时弹出系统托盘气泡通知；其中下行网速提醒默认设为 `0`（关闭），避免日常下载或观看视频时产生频繁打扰，有需要时可按需开启；
  - 所有告警自动持久化保存至 `%LocalAppData%\NetFlowLite\alerts.json`（滚动保留最近 200 条），可通过主窗口工具栏“告警记录”（含未读数量角标）、托盘右键菜单“告警记录”或直接点击系统告警气泡随时回看、按类型筛选、搜索及定位对应程序；
  - 默认忽略本机回环流量（`127.0.0.1` / `::1`），可在“告警设置”中随时调整。

## 运行与编译

- **运行环境要求**：64 位 Windows 10 (1903+) / Windows 11（系统原生自带 `.NET Framework 4.8`，**无需安装任何额外运行库**）。
- **源码编译要求**：.NET SDK + `.NET Framework 4.8` 参考程序集（Targeting Pack）。

```powershell
# 调试构建
dotnet build -c Debug

# 发布构建（产物位于 bin\Release\net48\NetFlowLite.exe，仅约 173 KB，可直接单独拷贝到其他电脑运行）
dotnet build -c Release
```

> **权限说明**：读取 Windows 内核 ETW 网络事件需要管理员权限。
> - 若以普通权限打开，主窗口顶部会出现提示条，点击**“以管理员身份重启”**即可；
> - 提权后勾选底部**“开机静默自启”**，之后每次开机登录均会自动以最高权限静默常驻托盘，不再弹出 UAC 确认框。

## 项目结构

```text
NetFlowLite/
├── NetFlowLite.csproj          # .NET Framework 4.8 WPF + WinForms(托盘) 零第三方依赖项目文件
├── app.manifest                # PerMonitorV2 高 DPI 与执行级别声明
├── App.xaml(.cs)               # 单实例保护、生命周期管理、定时落盘与托盘联动
├── Core/
│   ├── CompatPolyfills.cs      # .NET Framework 4.8 支持 C# record/init 所需编译期占位定义
│   ├── EtwNative.cs            # Win32 ETW 结构体精确布局与 P/Invoke 声明
│   ├── EtwNetworkMonitor.cs    # 原生 ETW 实时内核网络事件采集引擎
│   ├── ProcessInfoCache.cs     # 进程路径、友好软件名与 PID 复用校验缓存
│   └── TrafficAggregator.cs    # 无锁原子计数、每秒速率计算、跨日切换与告警检测
├── Models/
│   └── TrafficModels.cs        # 持久化与设置数据模型（DataContract JSON 序列化）
├── Services/
│   ├── AutoStartService.cs     # 管理员权限检测与任务计划程序自启管理
│   ├── ByteFormatter.cs        # 流量与速率格式化工具
│   ├── IconService.cs          # 可执行文件真实图标提取与缓存
│   └── StorageService.cs       # 本地按日 JSON 原子写盘与 CSV 导出
└── UI/
    ├── MainWindow.xaml(.cs)    # 极简深色主窗口
    ├── AlertHistoryWindow.xaml(.cs)  # 异常流量告警历史记录查看窗
    ├── AlertSettingsWindow.xaml(.cs) # 告警阈值与偏好设置窗
    └── TrayIconManager.cs      # 动态矢量托盘图标与右键菜单
```
