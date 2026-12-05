using System.Text.Json.Serialization;

namespace OpenThunderControl.Models;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(StatusReport))]
[JsonSerializable(typeof(GpuSummary))]
[JsonSerializable(typeof(FanChannelState))]
[JsonSerializable(typeof(PciIdentifiers))]
[JsonSerializable(typeof(CurveConfig))]
[JsonSerializable(typeof(CurvePoint))]
[JsonSerializable(typeof(ServiceConfig))]
[JsonSerializable(typeof(ServiceStatusReport))]
public partial class OtcJsonContext : JsonSerializerContext
{
}
