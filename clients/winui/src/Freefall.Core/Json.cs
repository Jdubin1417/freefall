using System.Text.Json.Serialization;
using Freefall.Core.Settings;

namespace Freefall.Core;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppJson : JsonSerializerContext;

[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
internal sealed partial class FfiJson : JsonSerializerContext;
