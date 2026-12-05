using System.Collections.ObjectModel;

namespace ModbusWorkbench.Core;

public sealed record TransactionFilter(
    Guid? SessionId = null, int? BatchNumber = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null,
    string? ConnectionName = null, byte? UnitId = null,
    FunctionCode? Function = null, bool? IsWrite = null,
    TransactionStatus? Status = null, bool FailuresOnly = false)
{
    public void Validate()
    {
        if (From > To)
            throw new ArgumentException("The start time must precede or equal the end time.");
    }

    public bool Matches(TransactionRecord transaction) =>
        (SessionId is null || transaction.SessionId == SessionId) &&
        (BatchNumber is null || transaction.BatchNumber == BatchNumber) &&
        (From is null || transaction.StartedAt >= From) &&
        (To is null || transaction.StartedAt <= To) &&
        (ConnectionName is null || string.Equals(transaction.Connection.Name, ConnectionName, StringComparison.OrdinalIgnoreCase)) &&
        (UnitId is null || transaction.Request?.UnitId == UnitId) &&
        (Function is null || transaction.Request?.Function == Function) &&
        (IsWrite is null || transaction.Request?.IsWrite == IsWrite) &&
        (Status is null || transaction.Result.Status == Status) &&
        (!FailuresOnly || TransactionStatistics.IsFailure(transaction.Result.Status));
}

public sealed record LatencyStatistics(int Count, double? MinMs, double? MeanMs, double? MedianMs, double? P95Ms, double? MaxMs);

public sealed record TransactionStatistics(int Successes, int Failures, int Cancelled, int ConnectionFailures, LatencyStatistics Latency)
{
    public int Completed => Successes + Failures;
    public double FailureRate => Completed == 0 ? 0 : (double)Failures / Completed;

    public static bool IsFailure(TransactionStatus status) => status is
        TransactionStatus.Timeout or TransactionStatus.DeviceException or
        TransactionStatus.FrameError or TransactionStatus.TransportError;

    public static TransactionStatistics Calculate(IEnumerable<TransactionRecord> transactions)
    {
        var successfulTimes = new List<double>();
        int failures = 0;
        int cancelled = 0;
        int connectionFailures = 0;
        foreach (var transaction in transactions)
        {
            var status = transaction.Result.Status;
            switch (status)
            {
                case TransactionStatus.Success:
                    successfulTimes.Add(transaction.Result.Elapsed.TotalMilliseconds);
                    break;
                case TransactionStatus.Cancelled:
                    cancelled++;
                    break;
                case TransactionStatus.ConnectionFailed:
                    connectionFailures++;
                    break;
                default:
                    if (IsFailure(status))
                        failures++;
                    break;
            }
        }

        return new TransactionStatistics(successfulTimes.Count, failures, cancelled, connectionFailures,
            CalculateLatency(successfulTimes));
    }

    private static LatencyStatistics CalculateLatency(List<double> times)
    {
        if (times.Count == 0)
            return new LatencyStatistics(0, null, null, null, null, null);

        times.Sort();
        var middle = times.Count / 2;
        var median = times.Count % 2 == 0 ? (times[middle - 1] + times[middle]) / 2 : times[middle];
        int p95Index = (int)Math.Ceiling(times.Count * 0.95) - 1;
        return new LatencyStatistics(times.Count, times[0], times.Average(), median, times[p95Index], times[^1]);
    }
}

[Flags]
public enum ReportOptions
{
    Summary = 1,
    Latency = 2,
    Failures = 4,
    Journal = 8,
    ParsedValues = 16,
    RawFrames = 32,
    Default = Summary | Latency | Failures,
    All = Default | Journal | ParsedValues | RawFrames
}

public sealed class ReportSnapshot
{
    private ReportSnapshot(TransactionFilter filter, DateTimeOffset capturedAt, ReadOnlyCollection<TransactionRecord> transactions)
    {
        Filter = filter;
        CapturedAt = capturedAt;
        Transactions = transactions;
        Statistics = TransactionStatistics.Calculate(transactions);
    }

    public TransactionFilter Filter { get; }
    public DateTimeOffset CapturedAt { get; }
    public IReadOnlyList<TransactionRecord> Transactions { get; }
    public TransactionStatistics Statistics { get; }

    public static ReportSnapshot Create(IEnumerable<TransactionRecord> transactions, TransactionFilter filter)
    {
        filter.Validate();
        var capturedAt = DateTimeOffset.UtcNow;
        var copy = transactions.Where(filter.Matches).Select(CopyTransaction).ToArray();
        return new ReportSnapshot(filter, capturedAt, Array.AsReadOnly(copy));
    }

    private static TransactionRecord CopyTransaction(TransactionRecord transaction)
    {
        var request = transaction.Request;
        var result = transaction.Result;
        var response = result.Response;
        return transaction with
        {
            Request = request is null ? null : request with { Values = request.Values?.ToArray() },
            Result = result with
            {
                Tx = result.Tx.ToArray(),
                Rx = result.Rx.ToArray(),
                Response = response is null ? null : response with { Values = response.Values.ToArray() }
            },
            ParsedValues = transaction.ParsedValues?.Select(point =>
                point with { RawWords = point.RawWords.ToArray() }).ToArray()
        };
    }
}
