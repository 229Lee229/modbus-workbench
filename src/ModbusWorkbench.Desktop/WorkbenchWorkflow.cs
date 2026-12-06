using System.Runtime.CompilerServices;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Transport;

using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Desktop;

internal sealed class WorkbenchWorkflow
{
    private readonly ConditionalWeakTable<IModbusTransport, SemaphoreSlim> admission = new();
    private int batch = 1;

    public Guid SessionId { get; } = Guid.NewGuid();
    public int CurrentBatch => Volatile.Read(ref batch);
    public int StartBatch() => Interlocked.Increment(ref batch);

    public async Task<TransactionRecord> IssueAsync(IModbusTransport transport, ModbusRequest request,
        IReadOnlyList<MonitorPoint> points, int? round = null, CancellationToken stopScheduling = default,
        CancellationToken shutdown = default)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopScheduling, shutdown);
        var gate = admission.GetValue(transport, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(waiting.Token);
        try
        {
            waiting.Token.ThrowIfCancellationRequested();
            int issuedBatch = CurrentBatch;
            DateTimeOffset start = DateTimeOffset.UtcNow;
            ExchangeResult exchange = await transport.ExchangeAsync(request, shutdown);
            var parsed = MonitorPoint.Apply(transport.Settings.Name, request, exchange, points, DateTimeOffset.UtcNow);
            return new TransactionRecord(Guid.NewGuid(), SessionId, issuedBatch, transport.Settings, request,
                start, exchange, Round: round, ParsedValues: parsed);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<TransactionRecord?> RunAsync(IReadOnlyList<WorkbenchStep> steps, IReadOnlyList<MonitorPoint> points,
        int rounds, TimeSpan interval, Func<TransactionRecord, Task> publish,
        CancellationToken stopScheduling, CancellationToken shutdown = default)
    {
        if (steps.Count == 0)
            throw new ArgumentException(T("Add a read or write task first.", "请先添加读写任务。"), nameof(steps));
        if (rounds < 0 || (rounds == 0 && steps.Any(step => step.Request.IsWrite)))
            throw new ArgumentOutOfRangeException(nameof(rounds), T("Continuous polling is only available for read tasks.", "无限轮询仅可用于读任务。"));
        if (interval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopScheduling, shutdown);
        try
        {
            for (int round = 1; rounds == 0 || round <= rounds; round = checked(round + 1))
            {
                for (int index = 0; index < steps.Count; index++)
                {
                    waiting.Token.ThrowIfCancellationRequested();
                    if (round != 1 || index != 0)
                        await Task.Delay(interval, waiting.Token);
                    var step = steps[index];
                    var transaction = await IssueAsync(step.Transport, step.Request, points, round, stopScheduling, shutdown);
                    bool tcpDisconnected = step.Transport.Settings.Protocol == ProtocolKind.Tcp && !step.Transport.IsConnected;
                    await publish(transaction);
                    if (tcpDisconnected)
                        return transaction;
                }
            }
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
        }

        return null;
    }
}

internal sealed record WorkbenchStep(IModbusTransport Transport, ModbusRequest Request);

internal sealed class MonitorPoint(string connection, byte unitId, ModbusArea area, ushort address,
    string name, PointDataType type, WordOrder order)
{
    public string Connection { get; } = connection;
    public byte UnitId { get; } = unitId;
    public ModbusArea Area { get; } = area;
    public ushort Address { get; } = address;
    public string Name { get; } = name;
    public PointDataType Type { get; } = type;
    public WordOrder Order { get; } = order;
    public PointValueSnapshot? LastValue { get; private set; }
    public DateTimeOffset? Updated { get; private set; }
    public TransactionStatus? Status { get; private set; }

    public static PointValueSnapshot[]? Apply(string connectionName, ModbusRequest request, ExchangeResult exchange,
        IReadOnlyList<MonitorPoint> points, DateTimeOffset completed)
    {
        if (request.IsWrite)
            return null;

        var area = ModbusPoints.GetArea(request.Function);
        int end = request.Address + request.Quantity;
        var relevant = points.Where(point => point.UnitId == request.UnitId && point.Area == area
            && StringComparer.OrdinalIgnoreCase.Equals(point.Connection, connectionName)
            && point.Address >= request.Address && point.Address + ModbusPoints.WordCount(point.Type) <= end).ToArray();
        foreach (var point in relevant)
            point.Status = exchange.Status;
        if (exchange.Status != TransactionStatus.Success || exchange.Response is null)
            return null;

        var values = exchange.Response.Values;
        var kind = ModbusCodec.IsCoil(request.Function) ? PointDataType.Bit : PointDataType.UInt16;
        var parsed = values.Select((value, offset) =>
        {
            ushort address = (ushort)(request.Address + offset);
            return new PointValueSnapshot(address, string.Empty, kind.ToString(),
                ModbusPoints.FormatValue(ModbusPoints.Decode(kind, WordOrder.HighWordFirst, new ushort[] { value })), [value]);
        }).ToList();
        foreach (var point in relevant)
        {
            int offset = point.Address - request.Address;
            int width = ModbusPoints.WordCount(point.Type);
            var words = values.AsSpan(offset, width);
            var snapshot = new PointValueSnapshot(point.Address, point.Name, point.Type.ToString(),
                ModbusPoints.FormatValue(ModbusPoints.Decode(point.Type, point.Order, words)), words.ToArray());
            point.LastValue = snapshot;
            point.Updated = completed;
            parsed[offset] = snapshot;
        }

        return parsed.ToArray();
    }
}
