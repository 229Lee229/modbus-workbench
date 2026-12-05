using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Transport;

internal static class TcpSmokeTests
{
    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task server = ServeAsync(listener, deadline.Token);
            await using var connection = new TcpModbusTransport(new("Loopback", ProtocolKind.Tcp, Port: port));
            await connection.ConnectAsync(deadline.Token);

            var read = new ModbusRequest(1, FunctionCode.ReadHoldingRegisters, 144, 9);
            ExchangeResult response = await connection.ExchangeAsync(read, deadline.Token);
            Verify(response.Status == TransactionStatus.Success &&
                   response.Response?.Values.SequenceEqual(new ushort[] { 0, 1, 1, 0, 0, 1, 1, 1, 0 }) == true,
                   "FC03 fragmented and coalesced reply byte stream");

            var write = new ModbusRequest(1, FunctionCode.WriteSingleRegister, 144, 1, [0x1234]);
            response = await connection.ExchangeAsync(write, deadline.Token);
            Verify(response.Status == TransactionStatus.Success, "FC06 exact write echo");

            response = await connection.ExchangeAsync(read with { Quantity = 1 }, deadline.Token);
            Verify(response.Status == TransactionStatus.Success && response.Response?.Values.Single() == 0x1234,
                   "Independent read-back after FC06");

            response = await connection.ExchangeAsync(read with { Address = 100 }, deadline.Token);
            Verify(response.Status == TransactionStatus.DeviceException && response.Response?.ExceptionCode == 2,
                   "Correlated FC03 exception reply");
            await server;
            Console.WriteLine("Four TCP loopback checks passed.");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task ServeAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using TcpClient peer = await listener.AcceptTcpClientAsync(cancellationToken);
        using NetworkStream stream = peer.GetStream();

        TcpFrame read = await ReadAsync(stream, cancellationToken);
        byte[] sample = [0x03, 18, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 1, 0, 1, 0, 0];
        byte[] stale = ModbusCodec.EncodeTcpFrame(unchecked((ushort)(read.TransactionId - 1)), read.UnitId, sample);
        byte[] response = Reply(read, sample);
        await stream.WriteAsync(stale.AsMemory(0, 3), cancellationToken);
        await Task.Delay(30, cancellationToken);
        await stream.WriteAsync(stale[3..].Concat(response).ToArray(), cancellationToken);

        TcpFrame write = await ReadAsync(stream, cancellationToken);
        await stream.WriteAsync(Reply(write, write.Pdu), cancellationToken);

        TcpFrame readBack = await ReadAsync(stream, cancellationToken);
        await stream.WriteAsync(Reply(readBack, [0x03, 2, write.Pdu[3], write.Pdu[4]]), cancellationToken);

        TcpFrame error = await ReadAsync(stream, cancellationToken);
        await stream.WriteAsync(Reply(error, [0x83, 2]), cancellationToken);
    }

    private static async Task<TcpFrame> ReadAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] prefix = new byte[6];
        await stream.ReadExactlyAsync(prefix, token);
        int length = BinaryPrimitives.ReadUInt16BigEndian(prefix.AsSpan(4));
        byte[] frame = new byte[prefix.Length + length];
        prefix.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(prefix.Length), token);
        return ModbusCodec.DecodeTcpFrame(frame);
    }

    private static byte[] Reply(TcpFrame frame, ReadOnlySpan<byte> pdu) =>
        ModbusCodec.EncodeTcpFrame(frame.TransactionId, frame.UnitId, pdu);

    private static void Verify(bool passed, string name)
    {
        if (!passed)
        {
            throw new InvalidOperationException(name);
        }
    }
}
