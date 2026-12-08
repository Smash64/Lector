using System.Text.Json;
using Lector.Core;

namespace Lector.Infrastructure.ModelServices;

internal static class AiJson
{
    internal static JsonDocument Parse(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { throw new AiProviderException(AiRequestFailure.Interrupted); }
    }

    internal static JsonElement Property(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    internal static string? Text(this JsonElement value, string name) =>
        value.Property(name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    internal static IEnumerable<JsonElement> Items(this JsonElement value, string name) =>
        value.Property(name) is { ValueKind: JsonValueKind.Array } property ? property.EnumerateArray() : [];
}
