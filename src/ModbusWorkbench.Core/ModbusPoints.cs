using System.Globalization;

using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Core;

public enum ModbusArea { Coils, DiscreteInputs, HoldingRegisters, InputRegisters }
public enum PointDataType { Bit, UInt16, Int16, UInt32, Int32, Float32 }
public enum WordOrder { HighWordFirst, LowWordFirst }

public static class ModbusPoints
{
    public static int WordCount(PointDataType type) =>
        type is PointDataType.UInt32 or PointDataType.Int32 or PointDataType.Float32 ? 2 : 1;

    public static bool TryParseAddress(string? text, out ushort address)
    {
        string value = text?.Trim() ?? string.Empty;
        bool hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return ushort.TryParse(hex ? value[2..] : value, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out address);
    }

    public static ushort ParseAddress(string text) =>
        TryParseAddress(text, out ushort address) ? address :
            throw new FormatException(T("Enter an address in 0–65535 or 0x0000–0xFFFF.", "地址须为 0–65535 或 0x0000–0xFFFF。"));

    public static ModbusArea GetArea(FunctionCode function) => function switch
    {
        FunctionCode.ReadCoils or FunctionCode.WriteSingleCoil or FunctionCode.WriteMultipleCoils => ModbusArea.Coils,
        FunctionCode.ReadDiscreteInputs => ModbusArea.DiscreteInputs,
        FunctionCode.ReadHoldingRegisters or FunctionCode.WriteSingleRegister or FunctionCode.WriteMultipleRegisters => ModbusArea.HoldingRegisters,
        FunctionCode.ReadInputRegisters => ModbusArea.InputRegisters,
        _ => throw new ArgumentOutOfRangeException(nameof(function))
    };

    public static FunctionCode GetReadFunction(ModbusArea area) => area switch
    {
        ModbusArea.Coils => FunctionCode.ReadCoils,
        ModbusArea.DiscreteInputs => FunctionCode.ReadDiscreteInputs,
        ModbusArea.HoldingRegisters => FunctionCode.ReadHoldingRegisters,
        ModbusArea.InputRegisters => FunctionCode.ReadInputRegisters,
        _ => throw new ArgumentOutOfRangeException(nameof(area))
    };

    public static object Decode(PointDataType type, WordOrder order, ReadOnlySpan<ushort> words)
    {
        int count = WordCount(type);
        if (words.Length < count)
        {
            throw new ArgumentException(T("There are not enough raw words to decode the value.", "可用原始字不足。"), nameof(words));
        }
        if (count == 1)
        {
            return type switch
            {
                PointDataType.Bit when words[0] <= 1 => words[0] != 0,
                PointDataType.UInt16 => words[0],
                PointDataType.Int16 => unchecked((short)words[0]),
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            };
        }

        uint bits = order switch
        {
            WordOrder.HighWordFirst => ((uint)words[0] << 16) | words[1],
            WordOrder.LowWordFirst => ((uint)words[1] << 16) | words[0],
            _ => throw new ArgumentOutOfRangeException(nameof(order))
        };
        return type switch
        {
            PointDataType.UInt32 => (object)bits,
            PointDataType.Int32 => (object)unchecked((int)bits),
            PointDataType.Float32 => BitConverter.Int32BitsToSingle(unchecked((int)bits)),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
    }

    public static string FormatValue(object value) => value switch
    {
        bool bit => bit ? "1" : "0",
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };
}
