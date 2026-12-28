using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using WorkshopVault.App.Services;
using WorkshopVault.Core;

namespace WorkshopVault.App.Cli;

/// <summary>
/// Writes command results as human text, a single JSON envelope (<c>--json</c>), or newline-delimited
/// JSON events (<c>--ndjson</c>). Steam 64-bit IDs (item, manifest, SteamID) are emitted as strings
/// so JavaScript consumers never lose precision.
/// </summary>
public sealed class CliOutput(TextWriter stdout, TextWriter stderr, OutputMode mode, string command)
{
    public static readonly JsonSerializerOptions Indented = CreateOptions(indented: true);
    public static readonly JsonSerializerOptions Compact = CreateOptions(indented: false);
    private readonly object _gate = new();

    public OutputMode Mode { get; } = mode;
    public string Command { get; } = command;
    public TextWriter Out { get; } = stdout;
    public TextWriter Err { get; } = stderr;
    public bool IsHuman => Mode == OutputMode.Human;
    public bool IsMachineOutput => !IsHuman;

    public static JsonSerializerOptions CreateOptions(bool indented)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        options.Converters.Add(new UInt64AsStringConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    /// <summary>Human text line on stdout (ignored in machine modes).</summary>
    public void Line(string text = "")
    {
        if (!IsHuman) return;
        lock (_gate) Out.WriteLine(text);
    }

    /// <summary>Diagnostic line on stderr (all modes; never pollutes machine stdout).</summary>
    public void Note(string text)
    {
        lock (_gate) Err.WriteLine(text);
    }

    /// <summary>Streaming event, only written in NDJSON mode.</summary>
    public void Event(string type, object payload)
    {
        if (Mode != OutputMode.Ndjson) return;
        var node = JsonSerializer.SerializeToNode(payload, Compact) as System.Text.Json.Nodes.JsonObject
                   ?? new System.Text.Json.Nodes.JsonObject();
        var envelope = new System.Text.Json.Nodes.JsonObject { ["type"] = type };
        foreach (var (key, value) in node.ToList())
        {
            node.Remove(key);
            envelope[key] = value;
        }
        lock (_gate) Out.WriteLine(envelope.ToJsonString(Compact));
    }

    /// <summary>Final success payload (JSON envelope or NDJSON <c>result</c> event).</summary>
    public void Result(object data)
    {
        switch (Mode)
        {
            case OutputMode.Json:
                lock (_gate) Out.WriteLine(JsonSerializer.Serialize(new { ok = true, command = Command, data }, Indented));
                break;
            case OutputMode.Ndjson:
                lock (_gate) Out.WriteLine(JsonSerializer.Serialize(new { type = "result", ok = true, command = Command, data }, Compact));
                break;
        }
    }

    public void Error(string kind, string message, int exitCode, object? details = null)
    {
        switch (Mode)
        {
            case OutputMode.Json:
                lock (_gate)
                {
                    Out.WriteLine(JsonSerializer.Serialize(new { ok = false, command = Command, error = new { kind, message, exitCode, details } }, Indented));
                    Err.WriteLine("error: " + message);
                }
                break;
            case OutputMode.Ndjson:
                lock (_gate)
                {
                    Out.WriteLine(JsonSerializer.Serialize(new { type = "error", ok = false, command = Command, error = new { kind, message, exitCode, details } }, Compact));
                    Err.WriteLine("error: " + message);
                }
                break;
            default:
                lock (_gate) Err.WriteLine("error: " + message);
                break;
        }
    }
}

public sealed class UInt64AsStringConverter : JsonConverter<ulong>
{
    public override ulong Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? ulong.Parse(reader.GetString()!, NumberStyles.None, CultureInfo.InvariantCulture)
            : reader.GetUInt64();

    public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}

/// <summary>Stable JSON shapes for CLI output.</summary>
internal static class CliDto
{
    public static object Item(WorkshopItemDetails d) => new
    {
        id = d.PublishedFileId,
        title = d.Title,
        appId = d.ConsumerAppId,
        creatorAppId = d.CreatorAppId,
        type = d.IsCollection ? "collection" : d.IsLegacyUgc ? "legacy" : "item",
        manifestId = d.HasDepotManifest ? d.HContentFile : 0UL,
        fileSize = d.FileSize,
        sizeText = Format.Bytes(d.FileSize),
        created = d.TimeCreated,
        updated = d.TimeUpdated,
        visibility = Format.VisibilityEnglish(d.Visibility),
        banned = d.Banned,
        creatorSteamId = d.CreatorSteamId,
        tags = d.Tags,
        children = d.Children,
        previewUrl = d.PreviewUrl,
        url = Format.WorkshopUrl(d.PublishedFileId),
        description = BbCodeStripper.ToPlainText(d.Description)
    };

    public static object Revision(WorkshopRevision r, int index) => new
    {
        index,
        manifestId = r.ManifestId,
        updated = r.UpdatedAt,
        timestamp = r.Timestamp,
        isCurrent = r.IsCurrent,
        summary = BbCodeStripper.SummaryLine(r.PlainNotes, 160),
        notes = r.PlainNotes,
        rawNotes = r.RawNotes
    };

    public static object Download(DownloadResult r) => new
    {
        id = r.PublishedFileId,
        title = r.Title,
        appId = r.AppId,
        depotId = r.DepotId,
        manifestId = r.ManifestId,
        updated = r.UpdatedAt,
        outputPath = r.OutputPath,
        metadataPath = r.MetadataPath,
        totalBytes = r.TotalBytes,
        downloadedBytes = r.DownloadedBytes,
        reusedBytes = r.ReusedBytes,
        repeatedBytes = r.RepeatedBytes,
        fileCount = r.FileCount,
        chunkCount = r.ChunkCount,
        elapsedMs = r.ElapsedMs,
        retries = r.Retries,
        isLegacyUgc = r.IsLegacyUgc
    };

    public static object Progress(DownloadProgress p) => new
    {
        id = p.PublishedFileId,
        phase = p.Phase,
        percent = Math.Round(Format.ProgressRatio(p) * 100, 1),
        bytesDownloaded = p.BytesDownloaded,
        bytesReused = p.BytesReused,
        totalBytes = p.TotalBytes,
        chunksCompleted = p.ChunksCompleted,
        totalChunks = p.TotalChunks,
        elapsedMs = p.ElapsedMs,
        speedBytesPerSecond = p.ElapsedMs > 0 ? (long)(p.BytesDownloaded * 1000.0 / p.ElapsedMs) : 0,
        retries = p.Retries,
        currentFile = p.CurrentFile
    };

    public static IReadOnlyList<object> DeltaPaths(IEnumerable<string> paths) =>
        paths.Select(DiffPath.Parse).Select(x => (object)new { kind = x.Kind, path = x.Path }).ToArray();
}

/// <summary>Parses Core diff paths (<c>"+ a"</c>, <c>"~ b"</c>, <c>"- c"</c>).</summary>
public readonly record struct DiffPath(string Kind, string Path)
{
    public static DiffPath Parse(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return new("modified", "");
        if (raw.Length >= 2 && raw[1] == ' ')
        {
            var kind = raw[0] switch
            {
                '+' => "added",
                '-' => "removed",
                '~' => "modified",
                _ => null
            };
            if (kind != null) return new(kind, raw[2..]);
        }
        return new("modified", raw);
    }
}
