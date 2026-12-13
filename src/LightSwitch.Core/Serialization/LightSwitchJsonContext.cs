using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightSwitch.Core.Ipc;
using LightSwitch.Core.Updates;

namespace LightSwitch.Core.Serialization;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(UpdateState))]
[JsonSerializable(typeof(EngineState))]
[JsonSerializable(typeof(SunTimes))]
[JsonSerializable(typeof(SunTimes?))]
[JsonSerializable(typeof(IpcEnvelope))]
public partial class LightSwitchJsonContext : JsonSerializerContext
{
    public static LightSwitchJsonContext IndentedFile { get; } = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static LightSwitchJsonContext CompactIpc { get; } = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
