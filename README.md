# Modbus Workbench

Windows x64 上的 Modbus TCP 和 RTU 调试工具。当前分支包含开发计划 M0–M3 的软件实现。

## 开发与验证

在 Windows 上准备 .NET 10 SDK。仓库根目录的 `global.json` 指定 SDK 版本。

```powershell
dotnet build ModbusWorkbench.slnx -c Release
dotnet run --project tests/ModbusWorkbench.Tests -c Release
dotnet run --project src/ModbusWorkbench.Desktop -c Release
```

在独立终端运行仅监听本机的 TCP 模拟设备。

```powershell
dotnet run --project tests/ModbusWorkbench.Tests -c Release -- --simulator
```

在主窗口设主机为 `127.0.0.1`、端口为 `1502`，再连接模拟器。设 Unit ID 为 `1`，用 `0x03` 读取地址 `144` 起的 9 个保持寄存器。预置值依次为 `0, 1, 1, 0, 0, 1, 1, 1, 0`。选中事务可查看逐寄存器解析和原始收发。可用 `0x06` 写入其中一个地址，再用独立请求读回。模拟设备重启后会恢复预置值。

## 数据和统计

- 输入地址采用 Modbus PDU 零基地址，支持十进制与 `0x` 前缀的十六进制。按设备手册转换 `4xxxx` 引用地址。
- 发送写入后发生超时，执行结果未知。可用独立读回核对实际值。
- 清零开始新统计批次。在途请求归入发出时的批次。失败率使用失败数除以成功数与失败数之和。响应时间仅统计成功事务。
- 连接配置和 SQLite 事务记录保存在 `%LOCALAPPDATA%\ModbusWorkbench`。Excel 报告基于导出触发时的筛选结果。

