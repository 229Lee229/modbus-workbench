# Modbus Workbench

Windows 上的 Modbus TCP 和 RTU 调试工具。当前提交包含 M0 工程骨架和固定报文校验。

```powershell
dotnet build ModbusWorkbench.slnx -c Release
dotnet run --project tests/ModbusWorkbench.Tests -c Release
dotnet run --project src/ModbusWorkbench.Desktop -c Release
```
