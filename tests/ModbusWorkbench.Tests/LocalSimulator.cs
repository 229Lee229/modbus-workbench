using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ModbusWorkbench.Core;

internal static class LocalSimulator
{
    public static async Task RunAsync(int port)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, args) =>
        {
            args.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        var listener = new TcpListener(IPAddress.Loopback, port);
        var memory = new SimulatorMemory();
        try
        {
            listener.Start();
            Console.WriteLine($"Modbus TCP simulator listening on 127.0.0.1:{port} (Unit ID 1).");
            while (!stop.IsCancellationRequested)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                using NetworkStream stream = client.GetStream();
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var header = new byte[6];
                        await stream.ReadExactlyAsync(header, stop.Token);
                        int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                        if (length is < 2 or > 254)
                            break;
                        byte[] request = new byte[6 + length];
                        header.CopyTo(request, 0);
                        await stream.ReadExactlyAsync(request.AsMemory(6), stop.Token);
                        TcpFrame frame = ModbusCodec.DecodeTcpFrame(request);
                        byte[] response = frame.UnitId == 1 ? memory.Exchange(frame.Pdu) : [(byte)(frame.Pdu[0] | 0x80), 0x0B];
                        await stream.WriteAsync(ModbusCodec.EncodeTcpFrame(frame.TransactionId, frame.UnitId, response), stop.Token);
                    }
                }
                catch (IOException)
                {
                    // The client can disconnect and reconnect while the simulated data remains in memory.
                }
                catch (ModbusFrameException)
                {
                    // Invalid framing ends this connection. The listener stays available for new clients.
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            listener.Stop();
            Console.CancelKeyPress -= cancel;
        }
    }
}

internal sealed class SimulatorMemory
{
    private readonly ushort[] coils = new ushort[65536];
    private readonly ushort[] inputs = new ushort[65536];
    private readonly ushort[] holding = new ushort[65536];
    private readonly ushort[] inputRegisters = new ushort[65536];

    public SimulatorMemory()
    {
        ushort[] sample = [0, 1, 1, 0, 0, 1, 1, 1, 0];
        sample.CopyTo(holding, 144);
        inputs[144] = 1;
        inputRegisters[144] = 0x1234;
    }

    public byte[] Exchange(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length < 5)
            return [(byte)((pdu.IsEmpty ? 0 : pdu[0]) | 0x80), 3];

        byte function = pdu[0];
        if (!Enum.IsDefined((FunctionCode)function))
            return [(byte)(function | 0x80), 1];

        var code = (FunctionCode)function;
        int address = BinaryPrimitives.ReadUInt16BigEndian(pdu[1..]);
        int field = BinaryPrimitives.ReadUInt16BigEndian(pdu[3..]);
        int count = code is FunctionCode.WriteSingleCoil or FunctionCode.WriteSingleRegister ? 1 : field;
        if (count <= 0 || count > ModbusCodec.MaxQuantity(code))
            return [(byte)(function | 0x80), 3];
        if (address + count > 65536)
            return [(byte)(function | 0x80), 2];

        ushort[] data = ModbusPoints.GetArea(code) switch
        {
            ModbusArea.Coils => coils,
            ModbusArea.DiscreteInputs => inputs,
            ModbusArea.HoldingRegisters => holding,
            _ => inputRegisters
        };
        bool bits = ModbusCodec.IsCoil(code);
        int bytes = bits ? (count + 7) / 8 : count * 2;

        if (ModbusCodec.IsRead(code))
        {
            byte[] response = new byte[2 + bytes];
            response[0] = function;
            response[1] = (byte)bytes;
            for (int index = 0; index < count; index++)
            {
                ushort value = data[address + index];
                if (bits)
                    response[2 + index / 8] |= (byte)(value << (index % 8));
                else
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2 + 2 * index), value);
            }
            return response;
        }

        if (code is FunctionCode.WriteSingleCoil or FunctionCode.WriteSingleRegister)
        {
            if (bits && field is not (0 or 0xFF00))
                return [(byte)(function | 0x80), 3];
            data[address] = bits ? (ushort)(field == 0 ? 0 : 1) : (ushort)field;
            return pdu[..5].ToArray();
        }

        if (pdu.Length != bytes + 6 || pdu[5] != bytes)
            return [(byte)(function | 0x80), 3];
        for (int index = 0; index < count; index++)
        {
            data[address + index] = bits ? (ushort)((pdu[6 + index / 8] >> (index % 8)) & 1) :
                BinaryPrimitives.ReadUInt16BigEndian(pdu[(6 + index * 2)..]);
        }
        return pdu[..5].ToArray();
    }
}
