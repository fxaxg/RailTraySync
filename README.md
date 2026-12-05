# RailTraySync

轻量、零依赖的 Windows RemoteApp（RAIL）系统托盘图标自动同步守护程序。

A lightweight, zero-dependency, event-driven system tray icon synchronizer for Windows RemoteApp (RAIL) sessions.

## 背景

在 Windows RDP RemoteApp（RAIL）模式下，服务端运行的是 `rdpinit.exe` + `rdpshell.exe`，而非完整的 `explorer.exe`。部分桌面客户端（如百度网盘、QQ、微信及各类多进程/自绘框架应用）在首次调用 `Shell_NotifyIcon(NIM_ADD)` 注册托盘图标时，容易因初始化时序或结构兼容问题未被同步到宿主机任务栏。

`RailTraySync` 运行在 RemoteApp 服务端用户会话中，通过纯 Win32 事件钩子监听新 GUI 进程启动与 RDP 会话重连，自动定向补发 `TaskbarCreated` 消息，让宿主机托盘图标自动出现。

## 特性

- **事件驱动、极低开销**：基于 `SetWinEventHook(EVENT_OBJECT_SHOW)` 与 `WTSRegisterSessionNotification`，不轮询、平时 CPU 占用接近 0%。
- **定向刷新不闪烁**：检测到新 GUI 进程后（按 PID 去重，排除系统进程），仅在 `t+2.5s` 与 `t+6.0s` 向该应用及其同安装目录子进程的顶层窗口与 `HWND_MESSAGE` 窗口发送 `TaskbarCreated`，不影响其他已显示的托盘图标。
- **重连自动恢复**：监听 `WTS_REMOTE_CONNECT` 与 `WTS_SESSION_UNLOCK`，在虚拟机挂起恢复或 RDP 断线重连后自动延迟广播一次 `TaskbarCreated`，拉回所有托盘图标。
- **零外部依赖**：使用 Windows 系统内置 `.NET Framework 4.x` 编译器（`csc.exe`）直接编译，单文件体积约 14 KB，无命令行黑框，内置单实例互斥锁。

## 快速使用

### 1. 下载或自行编译

从 [Releases](../../releases) 下载 `RailTraySync.exe`，或在任意 Windows 10/11 机器上直接执行编译脚本（无需安装 Visual Studio 或 .NET SDK）：

```powershell
.\build.ps1
```

编译产物输出至 `dist\RailTraySync.exe`。

### 2. 部署到 RemoteApp 服务端（虚拟机）

RemoteApp 会话不会启动 `explorer.exe`，因此不会加载常规的启动文件夹或 `Run` 注册表项。推荐使用交互式登录计划任务自动拉起：

1. 将 `RailTraySync.exe` 复制到服务端，例如 `C:\ProgramData\RailTraySync\RailTraySync.exe`。
2. 在服务端以管理员权限运行：

```powershell
.\install-task.ps1 -ExePath "C:\ProgramData\RailTraySync\RailTraySync.exe" -UserName "<你的用户名>"
```

任务会在该用户登录（含 RemoteApp 会话）时以 `Interactive` 模式自动启动并常驻。

## 命令行参数与日志

- **常驻守护模式（默认）**：
  ```powershell
  RailTraySync.exe
  ```
- **单次全量刷新后退出**：
  ```powershell
  RailTraySync.exe --once
  ```
- **运行日志**：自动写入 `%TEMP%\RailTraySync.log`（超过 200 KB 自动滚动清理）。

## 卸载

```powershell
Stop-Process -Name RailTraySync -Force -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName RailTraySync -Confirm:$false
Remove-Item -Path C:\ProgramData\RailTraySync -Recurse -Force
```

## License

[MIT](LICENSE)
