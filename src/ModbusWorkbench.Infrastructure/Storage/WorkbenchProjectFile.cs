using System.Text.Json;
using ModbusWorkbench.Core;
using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Infrastructure.Storage;

public sealed record WorkbenchProject(int Version, string ActiveConnection, ConnectionSettings[] Connections,
    ProjectTask[] Tasks, ProjectPoint[] Points, int Rounds, int IntervalMs, ProjectRequestEditor Request);

public sealed record ProjectTask(string Connection, ModbusRequest Request);

public sealed record ProjectPoint(string Connection, byte UnitId, ModbusArea Area, ushort Address,
    string Name, PointDataType Type, WordOrder Order);

public sealed record ProjectRequestEditor(FunctionCode Function, byte UnitId, string Address, string Quantity, string Values);

public static class WorkbenchProjectFile
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static async Task<WorkbenchProject> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        WorkbenchProject project;
        try
        {
            project = await JsonSerializer.DeserializeAsync<WorkbenchProject>(file, Json, cancellationToken).ConfigureAwait(false)
                ?? throw Invalid("The project is empty.", "项目文件为空。");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(T("The project file is not valid JSON for Modbus Workbench.",
                "项目文件不是有效的 Modbus Workbench JSON。"), exception);
        }

        Validate(project);
        return project;
    }

    public static async Task SaveAsync(string path, WorkbenchProject project, CancellationToken cancellationToken = default)
    {
        Validate(project);
        string destination = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".modbus-project-{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(file, project, Json, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static void Validate(WorkbenchProject project)
    {
        if (project.Version != CurrentVersion)
            throw Invalid($"Unsupported project version {project.Version}.", $"不支持项目版本 {project.Version}。");
        if (project.Connections is null || project.Tasks is null || project.Points is null)
            throw Invalid("The project is missing connection, task, or monitor lists.", "项目缺少连接、任务或监视点列表。");
        if (project.Rounds is < 0 or > 65535 || project.IntervalMs is < 0 or > 600000)
            throw Invalid("The project contains invalid polling settings.", "项目包含无效的轮询设置。");
        if (project.Request is not { Address: not null, Quantity: not null, Values: not null } request ||
            !Enum.IsDefined(request.Function))
            throw Invalid("The project is missing valid request editor settings.", "项目缺少有效的请求编辑器设置。");

        var connections = new Dictionary<string, ConnectionSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var connection in project.Connections)
        {
            if (connection is null || string.IsNullOrWhiteSpace(connection.Name) || connection.Name != connection.Name.Trim()
                || !ValidConnection(connection) || !connections.TryAdd(connection.Name, connection))
                throw Invalid("The project contains an invalid or duplicate connection.", "项目包含无效或重复的连接。");
        }
        Resolve(project.ActiveConnection);

        foreach (var task in project.Tasks)
        {
            if (task?.Request is not { } queued)
                throw Invalid("The project contains an empty task.", "项目包含空任务。");
            var connection = Resolve(task.Connection);
            if (!ValidUnit(connection, queued.UnitId))
                throw Invalid("An RTU task uses an invalid Unit ID.", "RTU 任务使用了无效的站号。");
            ModbusCodec.ValidateRequest(queued);
        }

        var addresses = new HashSet<(string, byte, ModbusArea, ushort)>();
        foreach (var point in project.Points)
        {
            if (point is null || point.Name is null || !Enum.IsDefined(point.Area) ||
                !Enum.IsDefined(point.Type) || !Enum.IsDefined(point.Order))
                throw Invalid("The project contains an invalid monitor point.", "项目包含无效的监视点。");

            var connection = Resolve(point.Connection);
            bool bitArea = point.Area is ModbusArea.Coils or ModbusArea.DiscreteInputs;
            if (!ValidUnit(connection, point.UnitId) || bitArea != (point.Type == PointDataType.Bit) ||
                point.Address + ModbusPoints.WordCount(point.Type) > 65536 ||
                !addresses.Add((connection.Name, point.UnitId, point.Area, point.Address)))
                throw Invalid("The project contains an invalid or duplicate monitor point.", "项目包含无效或重复的监视点。");
        }

        ConnectionSettings Resolve(string? name)
        {
            if (name is not null && connections.TryGetValue(name, out var connection))
                return connection;
            throw Invalid($"The project references a missing connection '{name}'.", $"项目引用了不存在的连接“{name}”。");
        }
    }

    private static bool ValidConnection(ConnectionSettings connection) =>
        connection.TimeoutMs is >= 10 and <= 60000 && (connection.Protocol switch
        {
            ProtocolKind.Tcp => !string.IsNullOrWhiteSpace(connection.Host) && connection.Port is >= 1 and <= 65535,
            ProtocolKind.Rtu => !string.IsNullOrWhiteSpace(connection.SerialPortName) && connection.BaudRate is >= 1 and <= 2000000
                && connection.DataBits == 8 && Enum.IsDefined(connection.Parity) && Enum.IsDefined(connection.StopBits),
            _ => false
        });

    private static bool ValidUnit(ConnectionSettings connection, byte unitId) =>
        connection.Protocol != ProtocolKind.Rtu || unitId is >= 1 and <= 247;

    private static InvalidDataException Invalid(string english, string chinese) => new(T(english, chinese));
}
