using System.IO.Compression;
using System.Xml.Linq;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Reporting;
using ModbusWorkbench.Infrastructure.Storage;

internal static class ReportingTests
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(8));
    private static readonly ConnectionSettings Connection = new("Workbench A", ProtocolKind.Tcp);

    public static void Run()
    {
        Guid session = Guid.NewGuid();
        TransactionRecord[] history = Enumerable.Range(0, 10).Select(index => Row(session, 1, index,
            index < 7 ? TransactionStatus.Success : index < 9 ? TransactionStatus.Timeout : TransactionStatus.DeviceException)).ToArray();
        var all = history.ToList();
        all.Add(Row(session, 2, 10, TransactionStatus.Success));
        all.Add(Row(Guid.NewGuid(), 1, 11, TransactionStatus.Success));
        var filter = new TransactionFilter(SessionId: session, BatchNumber: 1);
        var snapshot = ReportSnapshot.Create(all, filter);
        Require(snapshot.Statistics.Completed == 10 && snapshot.Statistics.Successes == 7 &&
            snapshot.Statistics.Failures == 3 && Math.Abs(snapshot.Statistics.FailureRate - .30) < 1e-8, "7/2/1 statistics");
        var latency = snapshot.Statistics.Latency;
        Require(latency.Count == 7 && latency.MinMs == 10 && latency.MeanMs == 40 &&
            latency.MedianMs == 40 && latency.P95Ms == 70 && latency.MaxMs == 70, "success-only latency");
        Require(ReportSnapshot.Create(all, new(SessionId: session, BatchNumber: 2)).Statistics.Completed == 1, "new batch");
        Require(ReportSnapshot.Create(all, new(SessionId: session, BatchNumber: 1, FailuresOnly: true)).Transactions.Count == 3, "failed-only range");
        string folder = Directory.CreateTempSubdirectory("modbus-workbench-tests-").FullName;
        try
        {
            string dbPath = Path.Combine(folder, "history.sqlite");
            var store = new SqliteTransactionStore(dbPath);
            foreach (var row in all)
                store.Append(row);
            all.Clear();
            Require(snapshot.Transactions.Count == 10, "fixed report snapshot");
            var reopened = new SqliteTransactionStore(dbPath);
            var saved = reopened.Load(filter).OrderBy(row => row.StartedAt).ToArray();
            Require(saved.Length == 10 && saved[0].Id == history[0].Id && saved[0].Connection == Connection &&
                saved[0].Result.Tx.SequenceEqual(history[0].Result.Tx) && saved[0].ParsedValues![0].Name == "Pump low" &&
                saved[^1].Result.Response!.ExceptionCode == 2, "history and payload round-trip");
            Require(reopened.Load(new(SessionId: session, BatchNumber: 1, UnitId: 2, Status: TransactionStatus.Timeout))
                .Single().Id == history[7].Id, "SQLite query uses the same rules");

            string defaultPath = Path.Combine(folder, "default.xlsx");
            ExcelReportWriter.Write(defaultPath, snapshot, ReportOptions.Default);
            using (ZipArchive book = ZipFile.OpenRead(defaultPath))
            {
                Require(Names(book).SequenceEqual(new[] { "Metadata", "Communication", "Response times", "Failures" }), "default sheets");
                Require(Cells(book, 2).Contains("10") && Cells(book, 2).Contains("7") && Cells(book, 2).Contains("3"), "exported counts");
                Require(Cells(book, 3).Contains("70"), "exported latency");
                Require(Read(book, "xl/worksheets/sheet4.xml").Descendants(Sheet + "row").Count() == 4, "three failure rows");
            }

            var filtered = ReportSnapshot.Create(snapshot.Transactions, new(SessionId: session, UnitId: 1, From: Start, To: Start.AddSeconds(5)));
            string selectedPath = Path.Combine(folder, "selected.xlsx");
            ExcelReportWriter.Write(selectedPath, filtered, ReportOptions.Journal | ReportOptions.ParsedValues | ReportOptions.RawFrames);
            using ZipArchive selected = ZipFile.OpenRead(selectedPath);
            Require(Names(selected).SequenceEqual(new[] { "Metadata", "Journal", "Parsed values", "Raw frames" }), "selected sheets");
            Require(Cells(selected, 3).Contains("Pump low"), "parsed values sheet");
            Require(Cells(selected, 4).Any(cell => cell.Replace(" ", "", StringComparison.Ordinal).Contains("0300900009", StringComparison.Ordinal)), "raw frame sheet");
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(folder))
                File.Delete(file);
            Directory.Delete(folder);
        }
        Console.WriteLine("Statistics, batch history, SQLite and Excel report checks passed.");
    }

    private static TransactionRecord Row(Guid session, int batch, int index, TransactionStatus status)
    {
        ModbusRequest request = new((byte)(index % 2 + 1), FunctionCode.ReadHoldingRegisters, 144, 9);
        byte[] tx = ModbusCodec.EncodeTcpFrame((ushort)index, request.UnitId, ModbusCodec.EncodeRequestPdu(request));
        ModbusResponse? response = status switch
        {
            TransactionStatus.Success => new([0, 1, 1, 0, 0, 1, 1, 1, 0]),
            TransactionStatus.DeviceException => new([], 2),
            _ => null
        };
        return new(Guid.NewGuid(), session, batch, Connection, request, Start.AddSeconds(index),
            new(status, tx, [], TimeSpan.FromMilliseconds(10 * (index + 1)), response),
            ParsedValues: index == 0 ? [new(144, "Pump low", "UInt16", "0", [0])] : null);
    }

    private static void Require(bool passed, string check)
    {
        if (!passed)
            throw new InvalidOperationException($"Reporting verification failed: {check}");
    }

    private static XDocument Read(ZipArchive book, string path)
    {
        using Stream stream = (book.GetEntry(path) ?? throw new InvalidOperationException(path)).Open();
        return XDocument.Load(stream);
    }

    private static IEnumerable<string> Names(ZipArchive book) =>
        Read(book, "xl/workbook.xml").Descendants(Sheet + "sheet").Select(node => (string)node.Attribute("name")!);

    private static IEnumerable<string> Cells(ZipArchive book, int sheet) =>
        Read(book, $"xl/worksheets/sheet{sheet}.xml").Descendants(Sheet + "c").Select(node => node.Value);
}
