using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ETL_SQL.Data;

namespace ETL_SQL.Core.Common;
/// <summary>
/// Centralized utility for extracting and flattening JSON data into ETL-SQL DataTables.
/// Used by both local JSON file connectors and remote REST API connectors.
/// Optimized for streaming to handle large datasets with low memory footprint.
/// </summary>
public static class JsonExtractor
{
    private static readonly JsonSerializerOptions DefaultOptions = new JsonSerializerOptions
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>
    /// extracts data from a JSON stream based on a root path and flattens it into batches using streaming.
    /// </summary>
    public static async IAsyncEnumerable<DataTable> ExtractBatchesAsync(Stream stream, string? rootPath, int batchSize = 10000,
        bool trimStrings = true, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // 1. Resolve the target element(s) via streaming if possible
        var elements = StreamElementsInternal(stream, rootPath, cancellationToken);

        // 2. Process elements into DataTables
        await foreach (var batch in ProcessElementsAsync(elements, batchSize, trimStrings, cancellationToken))
        {
            yield return batch;
        }
    }

    /// <summary>
    /// The property names (or array indexes) a ROOT_PATH walks. The documented JSONPath form
    /// <c>$.data.orders</c> and the bare <c>data.orders</c> name the same node; a leading <c>$</c>
    /// is the document root, not a property called "$".
    /// </summary>
    private static string[] RootPathParts(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return Array.Empty<string>();
        var parts = rootPath.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts[0] == "$" ? parts[1..] : parts;
    }

    private static async IAsyncEnumerable<JsonElement> StreamElementsInternal(Stream stream, string? rootPath,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var pathParts = RootPathParts(rootPath);
        if (pathParts.Length == 0)
        {
            // Peek through the pipe so compressed and transcoded streams need no rewind.
            var reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
            await using var input = reader.AsStream();
            var prefix = (await reader.ReadAtLeastAsync(3, cancellationToken)).Buffer;
            var hasBom = prefix.Length >= 3 && prefix.Slice(0, 3).ToArray().AsSpan().SequenceEqual(Encoding.UTF8.Preamble);
            reader.AdvanceTo(hasBom ? prefix.GetPosition(3) : prefix.Start);
            var objects = false;
            while (true)
            {
                var result = await reader.ReadAsync(cancellationToken);
                var buffer = result.Buffer;
                var offset = buffer.FirstSpan.IndexOfAnyExcept(" \t\r\n"u8);
                if (offset >= 0)
                {
                    objects = buffer.FirstSpan[offset] == (byte)'{';
                    reader.AdvanceTo(buffer.GetPosition(offset));
                    break;
                }
                var finished = result.IsCompleted && buffer.IsSingleSegment;
                reader.AdvanceTo(buffer.GetPosition(buffer.FirstSpan.Length));
                if (finished) break;
            }
            await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(input, objects, DefaultOptions, cancellationToken))
            {
                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in element.EnumerateArray()) yield return item;
                }
                else
                {
                    yield return element;
                }
            }
            yield break;
        }

        // Deep path navigation requires a more custom approach to stay streaming
        // For simplicity in this engine version, we navigate to the start of the target path
        // and then stream from there.

        // We use a small buffer to find the target property start without loading everything.
        // If the structure is complex, we might still need to buffer the branch, but not the whole document.
        using (var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken))
        {
            JsonElement target = doc.RootElement;
            foreach (var part in pathParts)
            {
                if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty(part, out var next)) target = next;
                else if (target.ValueKind == JsonValueKind.Array && int.TryParse(part, out var idx) && idx >= 0 && idx < target.GetArrayLength()) target = target[idx];
                else yield break;
            }

            if (target.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in target.EnumerateArray()) yield return item;
            }
            else
            {
                yield return target;
            }
        }
    }

    private static async IAsyncEnumerable<DataTable> ProcessElementsAsync(IAsyncEnumerable<JsonElement> elements, int batchSize, bool trimStrings,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var currentBatch = new DataTable();
        var allColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CompleteBatch()
        {
            currentBatch.SetColumns(allColumns);
            foreach (var item in currentBatch.Rows)
                item.SetSchema(currentBatch.Schema);
        }

        await foreach (var element in elements.WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (element.ValueKind != JsonValueKind.Object) continue;

            var row = new Row();
            foreach (var property in element.EnumerateObject())
            {
                row[property.Name] = GetJsonValue(property.Value, trimStrings);
                allColumns.Add(property.Name);
            }

            await currentBatch.AddRowAsync(row);

            if (currentBatch.Rows.Count >= batchSize)
            {
                CompleteBatch();
                yield return currentBatch;
                currentBatch = new DataTable();
            }
        }

        if (currentBatch.Rows.Count > 0)
        {
            CompleteBatch();
            yield return currentBatch;
        }
    }

    /// <summary>
    /// extracts data from a JsonDocument based on a root path and flattens it into batches.
    /// (Legacy support for small documents or memory-buffered sources)
    /// </summary>
    public static async IAsyncEnumerable<DataTable> ExtractBatches(JsonDocument doc, string? rootPath, int batchSize = 10000, bool trimStrings = true)
    {
        JsonElement root = doc.RootElement;

        foreach (var part in RootPathParts(rootPath))
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(part, out var next)) root = next;
            else if (root.ValueKind == JsonValueKind.Array && int.TryParse(part, out var idx) && idx >= 0 && idx < root.GetArrayLength()) root = root[idx];
            else yield break;
        }

        var elements = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray().ToAsyncEnumerable()
            : new[] { root }.ToAsyncEnumerable();

        await foreach (var b in ProcessElementsAsync(elements, batchSize, trimStrings)) yield return b;
    }

    /// <summary>
    /// Infers columns from a JsonDocument.
    /// </summary>
    public static IEnumerable<string> GetColumns(JsonDocument doc, string? rootPath)
    {
        JsonElement root = doc.RootElement;

        foreach (var part in RootPathParts(rootPath))
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(part, out var next)) root = next;
            else if (root.ValueKind == JsonValueKind.Array && int.TryParse(part, out var idx) && idx >= 0 && idx < root.GetArrayLength()) root = root[idx];
            else return Enumerable.Empty<string>();
        }

        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object)
                .SelectMany(item => item.EnumerateObject())
                .Select(property => property.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        if (root.ValueKind == JsonValueKind.Object)
            return root.EnumerateObject().Select(p => p.Name).ToList();

        return Enumerable.Empty<string>();
    }

    public static Task<IEnumerable<string>> GetColumnsAsync(Stream stream, string? rootPath) =>
        GetColumnsAsync(stream, rootPath, CancellationToken.None);

    public static async Task<IEnumerable<string>> GetColumnsAsync(
        Stream stream,
        string? rootPath,
        CancellationToken cancellationToken)
    {
        if (RootPathParts(rootPath).Length == 0)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var item in StreamElementsInternal(stream, rootPath, cancellationToken))
                if (item.ValueKind == JsonValueKind.Object)
                    foreach (var property in item.EnumerateObject())
                        columns.Add(property.Name);
            return columns;
        }

        using (var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken))
        {
            return GetColumns(doc, rootPath);
        }
    }

    /// <summary>A decimal has 28 digits after the point, so 1E-30 became 0 and a number near that lost digits (#636).</summary>
    private static bool LosesDigits(decimal number, JsonElement element) =>
        Math.Abs(number) < 1e-11m && double.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) != element.GetDouble();

    private static object? GetJsonValue(JsonElement element, bool trim) => element.ValueKind switch
    {
        JsonValueKind.String => trim ? element.GetString()?.Trim() : element.GetString(),
        JsonValueKind.Number => element.TryGetDecimal(out var d) && !LosesDigits(d, element) ? d : (object?)element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.GetRawText()
    };
}
