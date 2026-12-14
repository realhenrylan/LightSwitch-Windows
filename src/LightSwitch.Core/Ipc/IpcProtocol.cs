using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightSwitch.Core.Serialization;

namespace LightSwitch.Core.Ipc;

public static class IpcKinds
{
    public const string Request = "req";
    public const string Response = "res";
    public const string Event = "evt";
}

public static class IpcMethods
{
    public const string GetSnapshot = "get_snapshot";
    public const string SaveSettings = "save_settings";
    public const string ManualApply = "manual_apply";
    public const string RestoreAuto = "restore_auto";
    public const string PreviewWallpaper = "preview_wallpaper";
    public const string ExitDaemon = "exit_daemon";
}

public static class IpcEvents
{
    public const string StateUpdated = "state_updated";
    public const string ActivateWindow = "activate_window";
    public const string DaemonExiting = "daemon_exiting";
}

public sealed class IpcEnvelope
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("method")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Method { get; set; }

    [JsonPropertyName("ok")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ok { get; set; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }

    [JsonPropertyName("settings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppSettings? Settings { get; set; }

    [JsonPropertyName("state")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineState? State { get; set; }

    [JsonPropertyName("daemonVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DaemonVersion { get; set; }

    [JsonPropertyName("evaluate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Evaluate { get; set; }

    [JsonPropertyName("light")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Light { get; set; }

    [JsonPropertyName("revision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Revision { get; set; }

    public static IpcEnvelope CreateRequest(string method) => new()
    {
        Kind = IpcKinds.Request,
        Id = Guid.NewGuid().ToString("N"),
        Method = method,
    };

    public static IpcEnvelope CreateResponse(IpcEnvelope request, bool ok = true, string? error = null) => new()
    {
        Kind = IpcKinds.Response,
        Id = request.Id,
        Method = request.Method,
        Ok = ok,
        Error = error,
    };

    public static IpcEnvelope CreateEvent(string eventName) => new()
    {
        Kind = IpcKinds.Event,
        Method = eventName,
    };
}

public static partial class IpcProtocol
{
    public const string PipeNamePrefix = "LightSwitch.Ipc.S";
    public const string SettingsSingleInstanceMutexName = @"Local\LightSwitch.Settings.SingleInstance";
    public const string SettingsActivateEventName = @"Local\LightSwitch.Settings.Activate";
    public const int MaxMessageBytes = 256 * 1024;
    public const int MaxServerInstances = 8;

    public static string DefaultPipeName => GetPipeName();

    public static string GetPipeName(int? sessionId = null) =>
        $"{PipeNamePrefix}{sessionId ?? GetCurrentSessionId()}";

    public static byte[] SerializeLineBytes(IpcEnvelope envelope)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, LightSwitchJsonContext.CompactIpc.IpcEnvelope);
        var line = new byte[jsonBytes.Length + 1];
        Buffer.BlockCopy(jsonBytes, 0, line, 0, jsonBytes.Length);
        line[^1] = (byte)'\n';
        return line;
    }

    public static IpcEnvelope? DeserializeLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        return JsonSerializer.Deserialize(line, LightSwitchJsonContext.CompactIpc.IpcEnvelope);
    }

    private static int GetCurrentSessionId()
    {
        if (ProcessIdToSessionId((uint)Environment.ProcessId, out var sessionId))
        {
            return unchecked((int)sessionId);
        }

        return 0;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);
}

/// <summary>
/// Reads UTF-8 newline-delimited frames from a stream while enforcing a strict
/// byte ceiling so a misbehaving peer cannot trigger unbounded memory growth.
/// </summary>
internal sealed class BoundedLineReader
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private readonly byte[] _buffer = new byte[4096];
    private int _offset;
    private int _count;

    public BoundedLineReader(Stream stream, int maxLineBytes = IpcProtocol.MaxMessageBytes)
    {
        _stream = stream;
        _maxLineBytes = maxLineBytes;
    }

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        using var line = new MemoryStream(256);

        while (true)
        {
            if (_offset < _count)
            {
                var span = _buffer.AsSpan(_offset, _count - _offset);
                var newlineIndex = span.IndexOf((byte)'\n');
                if (newlineIndex >= 0)
                {
                    var segmentLen = newlineIndex;
                    if (line.Length + segmentLen > _maxLineBytes)
                    {
                        throw new InvalidDataException($"IPC message exceeded the {_maxLineBytes}-byte limit.");
                    }

                    if (segmentLen > 0)
                    {
                        line.Write(_buffer, _offset, segmentLen);
                    }

                    _offset += newlineIndex + 1;
                    return DecodeTrimmedLine(line);
                }

                if (line.Length + span.Length > _maxLineBytes)
                {
                    throw new InvalidDataException($"IPC message exceeded the {_maxLineBytes}-byte limit.");
                }

                line.Write(_buffer, _offset, span.Length);
                _offset = _count;
            }

            _offset = 0;
            _count = await _stream.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (_count == 0)
            {
                return line.Length == 0 ? null : DecodeTrimmedLine(line);
            }
        }
    }

    private static string DecodeTrimmedLine(MemoryStream line)
    {
        var length = (int)line.Length;
        if (length == 0)
        {
            return string.Empty;
        }

        var buffer = line.GetBuffer();
        if (buffer[length - 1] == (byte)'\r')
        {
            length--;
        }

        return Utf8NoBom.GetString(buffer, 0, length);
    }
}
