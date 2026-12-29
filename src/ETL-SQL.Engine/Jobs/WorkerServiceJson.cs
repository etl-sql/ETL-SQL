using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ETL_SQL.Engine.Jobs;

/// <summary>Part of a list that can be too long for one answer.</summary>
public sealed record WorkerServicePage<T>(IReadOnlyList<T> Rows, bool More);

/// <summary>The JSON form of requests from a hosted worker to its parent, and of the answers.</summary>
public static class WorkerServiceJson
{
    // A member the request does not have, such as a tenant or an owner, makes it invalid.
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    public static JsonElement Write<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    /// <returns>Null when <paramref name="json"/> is not exactly a <typeparamref name="T"/>.</returns>
    public static T? Read<T>(JsonElement json) where T : class
    {
        try
        {
            return json.Deserialize<T>(Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
