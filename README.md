# Modbus Workbench

Windows x64 上的 Modbus TCP 和 RTU 调试工具。当前分支包含开发计划 M0–M3 的软件实现。

## Windows x64 下载

在 [Windows build](https://github.com/229Lee229/modbus-workbench/actions/workflows/windows-build.yml) 中打开最近一次成功构建，下载 `ModbusWorkbench-win-x64.zip`。解压整个 ZIP 后运行 `ModbusWorkbench.Desktop.exe`。包内包含 Windows Desktop 运行时。

## 构建与启动

在 Windows 上准备 .NET 10 SDK。仓库根目录的 `global.json` 指定 SDK 版本。

```powershell
dotnet build ModbusWorkbench.slnx -c Release
dotnet run --project src/ModbusWorkbench.Desktop -c Release
```

在主窗口填写 TCP 主机和端口，或选择 RTU 串口与通信参数。连接后先用 `0x03` 读取保持寄存器。选中事务可查看逐项解析和原始收发。需要验证写入时，可用 `0x06` 修改设备的测试寄存器，再发送独立读请求核对实际值。

## 项目文件

使用窗口顶部的「保存项目」可把连接配置、读写序列、监视点定义、轮数和间隔一起保存到 `.modbus.json` 文件。使用「打开项目」恢复这些设置，再手动连接和运行。事务历史继续保存在本机。

## 数据和统计

- 输入地址采用 Modbus PDU 零基地址，支持十进制与 `0x` 前缀的十六进制。按设备手册转换 `4xxxx` 引用地址。
- TCP 读请求完整发送后，如果应答超时且没有留下半包，会记录超时并继续下一轮。遇到半包超时或 TCP 连接中断时，当前任务会停止。重新连接后可再次启动任务。
- TCP 写请求开始发送后，遇到超时、断线或异常报文时，执行结果未知。请用独立读请求核对实际值。
- 「清除记录」删除点击时事务列表显示的记录及其本机历史，统计随之更新。清零则开始新统计批次。在途请求归入发出时的批次。失败率使用失败数除以成功数与失败数之和。响应时间仅统计成功事务。
- 连接配置和 SQLite 事务记录保存在 `%LOCALAPPDATA%\ModbusWorkbench`。Excel 报告基于导出触发时的筛选结果。

