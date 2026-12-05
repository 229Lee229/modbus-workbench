using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Transport;

namespace ModbusWorkbench.Desktop;

public partial class MainWindow
{
    internal async Task VerifyStartupAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var address = new ModbusRequest(1, FunctionCode.ReadHoldingRegisters, 144, 9);
        ushort[] registers = [0, 1, 1, 0, 0, 1, 1, 1, 0];
        var waiting = new TaskCompletionSource<ExchangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var simulated = new StartupTransport((_, token) =>
        {
            sent.TrySetResult();
            return waiting.Task.WaitAsync(token);
        });
        var point = new MonitorPoint(simulated.Settings.Name, 1, ModbusArea.HoldingRegisters, 144,
            "Sample", PointDataType.UInt16, WordOrder.HighWordFirst);
        int previousBatch = workflow.CurrentBatch;
        Task<TransactionRecord> pending = workflow.IssueAsync(simulated, address, [point], shutdown: deadline.Token);
        await sent.Task.WaitAsync(deadline.Token);
        int nextBatch = workflow.StartBatch();
        waiting.SetResult(Success(address, registers));
        TransactionRecord completed = await pending;
        Verify(completed.BatchNumber == previousBatch && workflow.CurrentBatch == nextBatch,
            "An in-flight request must remain in the batch where it was dispatched.");
        Verify(point.LastValue?.Value == "0" && completed.ParsedValues?.Length == 9,
            "The response must populate the point and each register row.");

        journal.Add(completed);
        activeFilter = new TransactionFilter(SessionId: workflow.SessionId, BatchNumber: previousBatch);
        RefreshView(completed.Id);
        Verify(Transactions.SelectedItem is TransactionRow row && row.Record.Id == completed.Id &&
               PacketTree.Items.Count > 0 && RawFrames.Text.Contains("03 00 90 00 09", StringComparison.Ordinal) &&
               completed.ParsedValues![^1].Address == 152,
               "Selecting the completed request must display its parsed and raw frames.");

        var failure = new ExchangeResult(TransactionStatus.Timeout, [], [], TimeSpan.FromSeconds(1));
        MonitorPoint.Apply(simulated.Settings.Name, address, failure, [point], DateTimeOffset.UtcNow);
        Verify(point.LastValue?.Value == "0" && point.Status == TransactionStatus.Timeout,
            "A failed poll must preserve the last successful point value.");

        var writes = new[] { new ModbusRequest(1, FunctionCode.WriteSingleRegister, 144, 1, [1]),
            new ModbusRequest(1, FunctionCode.WriteSingleRegister, 180, 1, [2]) };
        await using var echo = new StartupTransport((request, _) => Task.FromResult(Success(request, [])));
        var queue = writes.Select(request => new WorkbenchStep(echo, request)).ToArray();
        var recorded = new List<TransactionRecord>();
        await workflow.RunAsync(queue, [], 2, TimeSpan.Zero, record =>
        {
            recorded.Add(record);
            return Task.CompletedTask;
        }, deadline.Token);
        Verify(recorded.Select(record => record.Round).SequenceEqual(new int?[] { 1, 1, 2, 2 }) &&
               recorded.Select(record => record.Request!.Address).SequenceEqual(new ushort[] { 144, 180, 144, 180 }),
               "A two-round write sequence must keep task order, address and round.");

        using var stop = new CancellationTokenSource();
        var flight = new TaskCompletionSource<ExchangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var delayed = new StartupTransport((_, token) =>
        {
            writeSent.TrySetResult();
            return flight.Task.WaitAsync(token);
        });
        queue = writes.Select(request => new WorkbenchStep(delayed, request)).ToArray();
        recorded.Clear();
        Task running = workflow.RunAsync(queue, [], 2, TimeSpan.Zero, record =>
        {
            recorded.Add(record);
            return Task.CompletedTask;
        }, stop.Token, deadline.Token);
        await writeSent.Task.WaitAsync(deadline.Token);
        stop.Cancel();
        flight.SetResult(Success(writes[0], []));
        await running;
        Verify(recorded.Count == 1 && recorded[0].Result.Status == TransactionStatus.Success,
            "Stopping a write sequence must record the active exchange and suppress later sends.");
    }

    private static ExchangeResult Success(ModbusRequest request, ushort[] words)
    {
        byte[] tx = ModbusCodec.EncodeTcpFrame(1, request.UnitId, ModbusCodec.EncodeRequestPdu(request));
        byte[] rx = request.IsWrite ? tx.ToArray() : ModbusCodec.EncodeTcpFrame(1, request.UnitId,
            new byte[] { 3, 18 }.Concat(words.SelectMany(value => new byte[] { (byte)(value >> 8), (byte)value })).ToArray());
        return new ExchangeResult(TransactionStatus.Success, tx, rx, TimeSpan.FromMilliseconds(10), new ModbusResponse(words));
    }

    private static void Verify(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }

    private sealed class StartupTransport(Func<ModbusRequest, CancellationToken, Task<ExchangeResult>> exchange) : IModbusTransport
    {
        public ConnectionSettings Settings { get; } = new("Startup check", ProtocolKind.Tcp);
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<ExchangeResult> ExchangeAsync(ModbusRequest request, CancellationToken cancellationToken = default) =>
            exchange(request, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
