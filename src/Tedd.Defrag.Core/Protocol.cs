using System.Buffers.Binary;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Reflection;

namespace Tedd.Defrag.Core;

public sealed record BrokerCommand(string Action, JobRequest? Job = null, Guid Id = default, ConcurrencySettings? Settings = null, string? ClientBuild = null,
    long StartCluster = 0, long ClusterCount = 0, int MapCells = 0, bool IncludeFiles = false,
    string? Path = null, ulong? FileId = null, string? Stream = null, string? Volume = null);
public sealed record BrokerReply(bool Success, string? Error = null, Guid Id = default, JobSnapshot? Snapshot = null,
    JobSnapshot[]? Jobs = null, ConcurrencySettings? Settings = null, WorkerIdentity? Worker = null, MapRegion? Region = null,
    VolumeSnapshotInfo? VolumeSnapshots = null, SnapshotActionResult? SnapshotAction = null);
public sealed record WorkerIdentity(string Build, int ProcessId, string ExecutablePath, bool Stopping = false);
public static class BrokerProtocol
{
    public const string LayoutUnavailableMessage = "The detailed map is no longer in memory. Analyze the volume again.";
    public static string BuildVersion { get; } = typeof(BrokerProtocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(BrokerProtocol).Assembly.GetName().Version?.ToString() ?? "unknown";
    public static string PipeName => "Tedd.Defrag." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserDomainName + "\\" + Environment.UserName)))[..24];
    public static async Task Write<T>(Stream stream, T data, JsonSerializerOptions options, CancellationToken token)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data, options);
        if (bytes.Length > 16 * 1024 * 1024) throw new IOException("Broker message exceeds the size limit.");
        byte[] length = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        await stream.WriteAsync(length, token); await stream.WriteAsync(bytes, token); await stream.FlushAsync(token);
    }
    public static async Task<T> Read<T>(Stream stream, JsonSerializerOptions options, CancellationToken token)
    {
        byte[] length = new byte[4]; await stream.ReadExactlyAsync(length, token);
        int n = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (n is <= 0 or > 16 * 1024 * 1024) throw new IOException("Invalid broker message length.");
        byte[] bytes = new byte[n]; await stream.ReadExactlyAsync(bytes, token);
        return JsonSerializer.Deserialize<T>(bytes, options) ?? throw new IOException("Empty broker message.");
    }
}
