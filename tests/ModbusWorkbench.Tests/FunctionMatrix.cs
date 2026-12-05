using ModbusWorkbench.Core;

internal static class FunctionMatrix
{
    public static void Run()
    {
        var remote = new SimulatorMemory();
        Verify(1, FunctionCode.ReadDiscreteInputs, 144, [1]);
        Verify(1, FunctionCode.ReadInputRegisters, 144, [0x1234]);

        Write(FunctionCode.WriteSingleCoil, 200, [1], "0500C8FF00");
        Verify(1, FunctionCode.ReadCoils, 200, [1]);

        Write(FunctionCode.WriteMultipleCoils, 200, [0, 1, 0, 0, 1, 0, 1, 0, 1], "0F00C80009025201");
        Verify(1, FunctionCode.ReadCoils, 200, [0, 1, 0, 0, 1, 0, 1, 0, 1]);

        Write(FunctionCode.WriteSingleRegister, 300, [0xABCD], "06012CABCD");
        Verify(1, FunctionCode.ReadHoldingRegisters, 300, [0xABCD]);
        Write(FunctionCode.WriteMultipleRegisters, 302, [0x1234, 0xABCD], "10012E0002041234ABCD");
        Verify(1, FunctionCode.ReadHoldingRegisters, 302, [0x1234, 0xABCD]);

        Require(ModbusPoints.ParseAddress("0x0090") == 144, "hex address");
        Require(ModbusPoints.FormatValue(ModbusPoints.Decode(PointDataType.Int16, WordOrder.HighWordFirst, [0xFFFF])) == "-1",
            "signed word");
        Require(ModbusPoints.FormatValue(ModbusPoints.Decode(PointDataType.Float32, WordOrder.LowWordFirst, [0, 0x3F80])) == "1",
            "float word order");
        Require(ModbusPoints.FormatValue(ModbusPoints.Decode(PointDataType.UInt32, WordOrder.HighWordFirst, [0xFFFF, 0xFFFF])) == "4294967295",
            "unsigned double word");
        Console.WriteLine("All eight function codes and point type checks passed.");

        void Verify(byte unit, FunctionCode function, ushort address, ushort[] expected)
        {
            var request = new ModbusRequest(unit, function, address, (ushort)expected.Length);
            var response = ModbusCodec.DecodeResponse(request, remote.Exchange(ModbusCodec.EncodeRequestPdu(request)));
            Require(response.ExceptionCode is null && response.Values.SequenceEqual(expected), function.ToString());
        }

        void Write(FunctionCode function, ushort address, ushort[] values, string expectedHex)
        {
            var request = new ModbusRequest(1, function, address, (ushort)values.Length, values);
            byte[] pdu = ModbusCodec.EncodeRequestPdu(request);
            Require(Convert.ToHexString(pdu) == expectedHex, function + " encoding");
            Require(ModbusCodec.DecodeResponse(request, remote.Exchange(pdu)).ExceptionCode is null, function + " response");
        }
    }

    private static void Require(bool passed, string check)
    {
        if (!passed)
            throw new InvalidOperationException(check);
    }
}
