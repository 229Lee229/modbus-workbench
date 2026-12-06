using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using ModbusWorkbench.Core;
using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Infrastructure.Reporting;

public sealed record ReportSheetPreview(string Name, int DataRows);

public static class ExcelReportWriter
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace DocRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const int DataLimit = 1_048_575;

    public static IReadOnlyList<ReportSheetPreview> Preview(ReportSnapshot snapshot, ReportOptions options, bool chinese = false) =>
        BuildSheets(snapshot, options, chinese).Select(sheet => new ReportSheetPreview(sheet.Name, sheet.Count)).ToArray();

    public static void Write(string path, ReportSnapshot snapshot, ReportOptions options, CancellationToken cancellationToken = default,
        bool chinese = false)
    {
        var sheets = BuildSheets(snapshot, options, chinese).ToArray();
        string fullPath = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(fullPath)!, $".modbus-report-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var sheetNames = new List<string>();
                foreach (var sheet in sheets)
                {
                    int page = 0;
                    foreach (var rows in sheet.Rows.Chunk(DataLimit).DefaultIfEmpty([]))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string name = ++page == 1 ? sheet.Name : $"{sheet.Name} {page}";
                        sheetNames.Add(name);
                        SaveSheet(zip, sheetNames.Count, sheet.Headers, rows, cancellationToken);
                    }
                }

                var ids = Enumerable.Range(1, sheetNames.Count).ToArray();
                Save(zip, "[Content_Types].xml", new XElement(Types + "Types",
                    new XElement(Types + "Default", new XAttribute("Extension", "rels"),
                        new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                    new XElement(Types + "Default", new XAttribute("Extension", "xml"),
                        new XAttribute("ContentType", "application/xml")),
                    ContentType("/xl/workbook.xml", "sheet.main"),
                    ContentType("/xl/styles.xml", "styles"),
                    ids.Select(id => ContentType($"/xl/worksheets/sheet{id}.xml", "worksheet"))));
                Save(zip, "_rels/.rels", new XElement(Rel + "Relationships",
                    Relationship("rId1", "officeDocument", "xl/workbook.xml")));
                Save(zip, "xl/_rels/workbook.xml.rels", new XElement(Rel + "Relationships",
                    ids.Select(id => Relationship($"rId{id}", "worksheet", $"worksheets/sheet{id}.xml")),
                    Relationship("rIdStyles", "styles", "styles.xml")));
                Save(zip, "xl/workbook.xml", new XElement(Sheet + "workbook", new XAttribute(XNamespace.Xmlns + "r", DocRel),
                    new XElement(Sheet + "bookViews", new XElement(Sheet + "workbookView")),
                    new XElement(Sheet + "sheets", ids.Select(id => new XElement(Sheet + "sheet",
                        new XAttribute("name", sheetNames[id - 1]), new XAttribute("sheetId", id),
                        new XAttribute(DocRel + "id", $"rId{id}"))))));
                Save(zip, "xl/styles.xml", XElement.Parse("""
                    <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                      <fonts count="2"><font><name val="Calibri"/></font><font><b/><name val="Calibri"/></font></fonts>
                      <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
                      <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
                      <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                      <cellXfs count="3">
                        <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                        <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/>
                        <xf numFmtId="10" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                      </cellXfs>
                      <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                    </styleSheet>
                    """));
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static IEnumerable<ReportSheet> BuildSheets(ReportSnapshot snapshot, ReportOptions options, bool chinese)
    {
        string L(string english, string translated) => Select(chinese, english, translated);

        if (options == 0 || (options & ~ReportOptions.All) != 0)
            throw new ArgumentException(L("Select at least one export module.", "请至少选择一个导出模块。"), nameof(options));

        var modules = new (ReportOptions Option, string Title)[]
        {
            (ReportOptions.Summary, L("Communication", "通信结果")),
            (ReportOptions.Latency, L("Response times", "响应时间")),
            (ReportOptions.Failures, L("Failures", "失败明细")),
            (ReportOptions.Journal, L("Journal", "事务流水")),
            (ReportOptions.ParsedValues, L("Parsed values", "解析值")),
            (ReportOptions.RawFrames, L("Raw frames", "原始报文"))
        };
        var filter = snapshot.Filter;
        var metadata = new List<object?[]>
        {
            new object?[] {L("Captured at", "取数时间"), snapshot.CapturedAt},
            new object?[] {L("Session", "会话"), filter.SessionId?.ToString() ?? L("All", "全部")},
            new object?[] {L("Batch", "批次"), filter.BatchNumber?.ToString(CultureInfo.InvariantCulture) ?? L("All", "全部")},
            new object?[] {L("Start time (inclusive)", "开始时间（包含）"), filter.From},
            new object?[] {L("End time (inclusive)", "结束时间（包含）"), filter.To},
            new object?[] {L("Connection", "连接"), filter.ConnectionName ?? L("All", "全部")},
            new object?[] {L("Unit ID", "Unit ID / 站号"), filter.UnitId},
            new object?[] {L("Function code", "功能码"), Function(filter.Function)},
            new object?[] {L("Operation", "读写"), filter.IsWrite is bool write ? (write ? L("Write", "写") : L("Read", "读")) : L("All", "全部")},
            new object?[] {L("Result", "结果"), filter.Status is { } status ? StatusLabel(status, chinese) : L("All", "全部")},
            new object?[] {L("Failures only", "仅失败"), filter.FailuresOnly ? L("Yes", "是") : L("No", "否")},
            new object?[] {L("Selected modules", "选中模块"), string.Join(", ", modules.Where(module => options.HasFlag(module.Option)).Select(module => module.Title))},
            new object?[] {L("Transactions", "事务数"), snapshot.Transactions.Count},
            new object?[] {L("Counting rules", "统计口径"), L("Completed = successful + failed requests. Cancellations and connection failures are counted separately. Response times include only successful requests. P95 uses the nearest-rank method.", "已完成 = 成功 + 失败。取消和连接失败另计。响应时间仅统计成功事务。P95 使用最邻近秩。")}
        };
        foreach (var setup in snapshot.Transactions.Select(row => row.Connection).Distinct())
        {
            string target = setup.Protocol == ProtocolKind.Tcp ? $"{setup.Host}:{setup.Port}" :
                $"{setup.SerialPortName}, {setup.BaudRate} baud, {setup.DataBits} bits, {setup.Parity}, {setup.StopBits}";
            metadata.Add([L($"Connection settings · {setup.Name}", $"连接参数 · {setup.Name}"), $"{setup.Protocol} | {target} | {setup.TimeoutMs} ms"]);
        }
        yield return new ReportSheet(L("Metadata", "工作簿信息"), [L("Item", "项目"), L("Value", "值")], metadata, metadata.Count);

        var groups = new List<Group> { new(L("Total", "合计"), null, snapshot.Statistics) };
        groups.AddRange(snapshot.Transactions.GroupBy(row => (Name: row.Connection.Name, UnitId: row.Request?.UnitId))
            .OrderBy(group => group.Key.Name, StringComparer.OrdinalIgnoreCase).ThenBy(group => group.Key.UnitId)
            .Select(group => new Group(group.Key.Name, group.Key.UnitId, TransactionStatistics.Calculate(group))));

        if (options.HasFlag(ReportOptions.Summary))
            yield return new ReportSheet(L("Communication", "通信结果"),
                [L("Connection", "连接"), "Unit ID", L("Completed", "已完成"), L("Succeeded", "成功"), L("Failed", "失败"), L("Failure rate", "失败率"), L("Cancelled", "主动取消"), L("Connection failures", "连接失败")],
                groups.Select(group => new object?[] { group.Name, group.Unit, group.Stats.Completed, group.Stats.Successes,
                    group.Stats.Failures, new Percent(group.Stats.FailureRate), group.Stats.Cancelled, group.Stats.ConnectionFailures }), groups.Count);
        if (options.HasFlag(ReportOptions.Latency))
            yield return new ReportSheet(L("Response times", "响应时间"),
                [L("Connection", "连接"), "Unit ID", L("Samples", "样本"), L("Minimum (ms)", "最短 ms"), L("Mean (ms)", "平均 ms"), L("Median (ms)", "中位 ms"), L("P95 (ms)", "P95 ms"), L("Maximum (ms)", "最长 ms")],
                groups.Select(group => new object?[] { group.Name, group.Unit, group.Stats.Latency.Count, group.Stats.Latency.MinMs,
                    group.Stats.Latency.MeanMs, group.Stats.Latency.MedianMs, group.Stats.Latency.P95Ms, group.Stats.Latency.MaxMs }), groups.Count);
        if (options.HasFlag(ReportOptions.Failures))
            yield return Journal(L("Failures", "失败明细"), snapshot.Transactions.Where(row => TransactionStatistics.IsFailure(row.Result.Status)), snapshot.Statistics.Failures, chinese);
        if (options.HasFlag(ReportOptions.Journal))
            yield return Journal(L("Journal", "事务流水"), snapshot.Transactions, snapshot.Transactions.Count, chinese);
        if (options.HasFlag(ReportOptions.ParsedValues))
            yield return new ReportSheet(L("Parsed values", "解析值"),
                [L("Transaction ID", "事务 ID"), L("Started at", "开始时间"), L("Connection", "连接"), "Unit ID", L("Function code", "功能码"), L("Wire address", "线上地址"), L("Name", "名称"), L("Type", "类型"), L("Decoded value", "解码值"), L("Raw words", "原始字")],
                snapshot.Transactions.SelectMany(row => (row.ParsedValues ?? []).Select(point => new object?[]
                {
                    row.Id.ToString("D"), row.StartedAt, row.Connection.Name, row.Request?.UnitId, Function(row.Request?.Function),
                    point.Address, PointLabel(point.Name, point.Address, chinese), point.DataType, point.Value, string.Join(" ", point.RawWords.Select(word => $"0x{word:X4}"))
                })), snapshot.Transactions.Sum(row => row.ParsedValues?.Length ?? 0));
        if (options.HasFlag(ReportOptions.RawFrames))
            yield return new ReportSheet(L("Raw frames", "原始报文"), [L("Transaction ID", "事务 ID"), L("Started at", "开始时间"), L("Connection", "连接"), "Unit ID", L("Function code", "功能码"), "TX", "RX"],
                snapshot.Transactions.Select(row => new object?[] { row.Id.ToString("D"), row.StartedAt, row.Connection.Name,
                    row.Request?.UnitId, Function(row.Request?.Function), Hex(row.Result.Tx), Hex(row.Result.Rx) }), snapshot.Transactions.Count);
    }

    private static ReportSheet Journal(string name, IEnumerable<TransactionRecord> transactions, int count, bool chinese)
    {
        string L(string english, string translated) => Select(chinese, english, translated);
        return new(
            name, [L("Transaction ID", "事务 ID"), L("Session ID", "会话 ID"), L("Batch", "批次"), L("Sent at", "发送时间"), L("Connection", "连接"), L("Protocol", "协议"), "Unit ID", L("Function code", "功能码"), L("Operation", "读写"), L("Wire address", "线上地址"), L("Quantity", "数量"), L("Write values", "写入值"),
                   L("Round", "轮次"), L("Attempts", "尝试"), L("Result", "结果"), L("Elapsed (ms)", "耗时 ms"), L("Device exception code", "设备异常码"), L("Details", "说明")],
            transactions.Select(row => new object?[]
            {
                row.Id.ToString("D"), row.SessionId.ToString("D"), row.BatchNumber, row.StartedAt, row.Connection.Name, row.Connection.Protocol.ToString(),
                row.Request?.UnitId, Function(row.Request?.Function), row.Request?.IsWrite switch {true => L("Write", "写"), false => L("Read", "读"), _ => null},
                row.Request?.Address, row.Request?.Quantity,
                row.Request?.Values is { } values ? string.Join(" ", values.Select(value => $"0x{value:X4}")) : null,
                row.Round, row.Attempts, StatusLabel(row.Result.Status, chinese), row.Result.Elapsed.TotalMilliseconds,
                row.Result.Response?.ExceptionCode is byte code ? $"0x{code:X2}" : null, row.Result.Detail
            }), count);
    }

    private static void SaveSheet(ZipArchive zip, int id, string[] headers, object?[][] rows, CancellationToken cancellationToken)
    {
        using var writer = Open(zip, $"xl/worksheets/sheet{id}.xml");
        new XStreamingElement(Sheet + "worksheet",
            new XElement(Sheet + "sheetViews", new XElement(Sheet + "sheetView", new XAttribute("workbookViewId", 0),
                new XElement(Sheet + "pane", new XAttribute("ySplit", 1), new XAttribute("topLeftCell", "A2"),
                    new XAttribute("activePane", "bottomLeft"), new XAttribute("state", "frozen")))),
            new XElement(Sheet + "cols", headers.Select((header, index) => new XElement(Sheet + "col",
                new XAttribute("min", index + 1), new XAttribute("max", index + 1),
                new XAttribute("width", header.Contains("时间", StringComparison.Ordinal) || header.EndsWith(" at", StringComparison.Ordinal) ||
                    header.EndsWith("ID", StringComparison.Ordinal) ? 34 : 20),
                new XAttribute("customWidth", 1)))),
            new XStreamingElement(Sheet + "sheetData", Row(1, headers, true),
                rows.Select((row, index) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Row(index + 2, row, false);
                })),
            new XElement(Sheet + "autoFilter", new XAttribute("ref", $"A1:{Column(headers.Length)}{rows.Length + 1}"))).Save(writer);
    }

    private static XElement Row(int number, IEnumerable<object?> data, bool heading) =>
        new(Sheet + "row", new XAttribute("r", number), data.Select((value, offset) => Cell(number, offset + 1, value, heading)));

    private static XElement? Cell(int row, int column, object? value, bool heading)
    {
        if (value is null)
            return null;

        var cell = new XElement(Sheet + "c", new XAttribute("r", Column(column) + row.ToString(CultureInfo.InvariantCulture)));
        if (heading)
            cell.Add(new XAttribute("s", 1));
        switch (value)
        {
            case Percent percent:
                cell.Add(new XAttribute("s", 2), new XElement(Sheet + "v", percent.Value.ToString("R", CultureInfo.InvariantCulture)));
                break;
            case byte or ushort or int or long or double:
                cell.Add(new XElement(Sheet + "v", Convert.ToString(value, CultureInfo.InvariantCulture)));
                break;
            default:
                string text = value is DateTimeOffset date ? date.ToString("O", CultureInfo.InvariantCulture) :
                    Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                cell.Add(new XAttribute("t", "inlineStr"), new XElement(Sheet + "is", new XElement(Sheet + "t",
                    new XAttribute(XNamespace.Xml + "space", "preserve"), Clean(text))));
                break;
        }
        return cell;
    }

    private static string Clean(string text)
    {
        int length = Math.Min(text.Length, 32767);
        var output = new System.Text.StringBuilder(length);
        for (int index = 0; index < length; index++)
        {
            char value = text[index];
            if (XmlConvert.IsXmlChar(value))
                output.Append(value);
            else if (char.IsHighSurrogate(value) && index + 1 < length && char.IsLowSurrogate(text[index + 1]))
                output.Append(value).Append(text[++index]);
            else
                output.Append('\uFFFD');
        }
        return output.ToString();
    }

    private static string Column(int index)
    {
        string name = "";
        while (index > 0)
        {
            index--;
            name = (char)('A' + index % 26) + name;
            index /= 26;
        }
        return name;
    }

    private static void Save(ZipArchive zip, string path, XElement root)
    {
        using var writer = Open(zip, path);
        root.Save(writer);
    }

    private static XmlWriter Open(ZipArchive zip, string path) => XmlWriter.Create(zip.CreateEntry(path, CompressionLevel.Fastest).Open(),
        new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), CloseOutput = true });

    private static XElement ContentType(string path, string type) => new(Types + "Override",
        new XAttribute("PartName", path), new XAttribute("ContentType", $"application/vnd.openxmlformats-officedocument.spreadsheetml.{type}+xml"));

    private static XElement Relationship(string id, string kind, string target) => new(Rel + "Relationship",
        new XAttribute("Id", id), new XAttribute("Type", $"{DocRel}/{kind}"), new XAttribute("Target", target));

    private static string? Function(FunctionCode? code) => code is FunctionCode value ? $"0x{(byte)value:X2}" : null;
    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace('-', ' ');

    private sealed record ReportSheet(string Name, string[] Headers, IEnumerable<object?[]> Rows, int Count);
    private sealed record Group(string Name, byte? Unit, TransactionStatistics Stats);
    private readonly record struct Percent(double Value);
}
