using ModbusWorkbench.Core;

if (args is ["--simulator"] || args is ["--simulator", _])
{
    int port = args.Length == 1 ? 1502 : int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
    await LocalSimulator.RunAsync(port);
    return;
}

var read = new ModbusRequest(1, FunctionCode.ReadHoldingRegisters, 144, 9);
Check("TCP FC03 request", "123400000006010300900009",
    ModbusCodec.EncodeTcpFrame(0x1234, read.UnitId, ModbusCodec.EncodeRequestPdu(read)));
Check("RTU FC03 request", "01030000000AC5CD",
    ModbusCodec.EncodeRtuFrame(1, ModbusCodec.EncodeRequestPdu(read with { Address = 0, Quantity = 10 })));
Check("TCP FC06 request", "AE1000000006010600901234",
    ModbusCodec.EncodeTcpFrame(0xAE10, 1, ModbusCodec.EncodeRequestPdu(
        new ModbusRequest(1, FunctionCode.WriteSingleRegister, 144, 1, [0x1234]))));
if (ModbusCodec.DecodeResponse(read, [0x83, 0x02]).ExceptionCode != 2)
{
    throw new InvalidOperationException("FC03 exception response mismatch.");
}
Console.WriteLine("Four fixed Modbus frame checks passed.");
await TcpSmokeTests.RunAsync();
await RtuSmokeTests.RunAsync();
ReportingTests.Run();
FunctionMatrix.Run();

static void Check(string name, string expected, byte[] frame)
{
    string actual = Convert.ToHexString(frame);
    if (!string.Equals(actual, expected, StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"{name}: expected {expected}, received {actual}.");
    }
}
