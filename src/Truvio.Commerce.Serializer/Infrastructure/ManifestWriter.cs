using System.Text.Json;

namespace Truvio.Commerce.Serializer.Infrastructure;

/// <summary>
/// Emits the v0.6.0 manifest envelope (<see cref="Manifest"/>) to <c>{mode}-manifest.json</c>
/// at the end of every serialize run. Atomic write via temp-file + File.Move(overwrite: true)
/// + Complete=true sentinel defends pitfall #2: a kill between temp-write and rename leaves
/// the prior manifest intact + readable, with the half-written .tmp as the only byproduct
/// (cleaned up by the next successful run, OR left for forensic inspection if the rename
/// completed on a stale .tmp by mistake — it cannot, because Move is the rename, not Write).
///
/// Phase 42-02 rewrite. Plan 01 owns the type definitions; this class owns the I/O.
/// </summary>
public class ManifestWriter
{
    /// <summary>
    /// Write the manifest envelope atomically. Steps: (1) build envelope with Complete=true,
    /// (2) write JSON to {mode}-manifest.json.tmp, (3) File.Move(tmp, final, overwrite: true).
    /// On Windows NTFS this falls through to MoveFileEx(MOVEFILE_REPLACE_EXISTING |
    /// MOVEFILE_WRITE_THROUGH) — close enough to atomic for our recovery model. On a kill
    /// between (2) and (3) the prior manifest stays intact at {mode}-manifest.json and the
    /// .tmp is the only byproduct on disk.
    /// </summary>
    public void Write(
        string modeRoot,
        string mode,
        IEnumerable<ManifestEntry> entries,
        IReadOnlyDictionary<string, List<string>>? excludeFieldsByItemType = null,
        IReadOnlyDictionary<string, List<string>>? excludeXmlElementsByType = null,
        Action<string>? log = null,
        string? minEngineVersion = null)
    {
        Directory.CreateDirectory(modeRoot);

        var finalPath = Path.Combine(modeRoot, $"{mode}-manifest.json");
        var tmpPath = finalPath + ".tmp";

        // Content ownership R15: repository metadata (dataClass, systemOfRecord, metadata) that a
        // repository added to the previous manifest survives the rewrite.
        var (dataClass, systemOfRecord, metadata) = ReadCarriedMetadata(finalPath, log);

        var envelope = new Manifest
        {
            SchemaVersion = ManifestSchema.CurrentVersion,
            Mode = mode,
            WrittenAtUtc = DateTime.UtcNow,
            Complete = true,
            ExcludeFieldsByItemType = excludeFieldsByItemType ?? new Dictionary<string, List<string>>(),
            ExcludeXmlElementsByType = excludeXmlElementsByType ?? new Dictionary<string, List<string>>(),
            Entries = entries.ToList(),
            DataClass = dataClass,
            SystemOfRecord = systemOfRecord,
            Metadata = metadata,
            MinEngineVersion = minEngineVersion
        };
        if (minEngineVersion is not null)
            log?.Invoke($"{mode}-manifest.json declares minEngineVersion {minEngineVersion}: its documents carry item lists " +
                        "(itemLists), which an engine through 1.0.9-beta misreads. Deliver it only to hosts on that version or newer.");

        // (2) Write JSON to .tmp
        var json = JsonSerializer.Serialize(envelope, ManifestSchema.ManifestJsonOptions);
        File.WriteAllText(tmpPath, json);

        // (3) Atomic rename. overwrite: true → MoveFileEx(MOVEFILE_REPLACE_EXISTING) on NTFS.
        File.Move(tmpPath, finalPath, overwrite: true);
    }

    /// <summary>
    /// Content ownership R15: the carried-through metadata keys of an existing manifest file, read
    /// leniently (a missing, torn or foreign file carries nothing; it never fails a serialize).
    /// A manifest that exists but cannot be read is not silent: the rewrite drops whatever
    /// repository keys it held, so the reason is logged as a WARNING naming the file. A missing
    /// file (first serialize) logs nothing.
    /// </summary>
    internal static (string? DataClass, string? SystemOfRecord, IReadOnlyDictionary<string, JsonElement>? Metadata)
        ReadCarriedMetadata(string path, Action<string>? log = null)
    {
        try
        {
            if (!File.Exists(path)) return (null, null, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                log?.Invoke(CarryWarning(path, $"its root is a JSON {doc.RootElement.ValueKind}, not an object"));
                return (null, null, null);
            }

            string? Text(string name) =>
                doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            Dictionary<string, JsonElement>? metadata = null;
            if (doc.RootElement.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object)
            {
                metadata = new Dictionary<string, JsonElement>();
                foreach (var p in m.EnumerateObject())
                    metadata[p.Name] = p.Value.Clone();
            }

            return (Text("dataClass"), Text("systemOfRecord"), metadata);
        }
        catch (Exception ex)
        {
            log?.Invoke(CarryWarning(path, $"{ex.GetType().Name}: {ex.Message}"));
            return (null, null, null);
        }
    }

    private static string CarryWarning(string path, string reason) =>
        $"WARNING: the previous manifest '{path}' could not be read ({reason}). The manifest is rewritten " +
        "without the repository keys it may have carried (dataClass, systemOfRecord, metadata); " +
        "restore them from the repository if it had any.";

    /// <summary>
    /// Read a v0.6.0 manifest envelope. Two-stage read:
    /// (a) JsonDocument precheck on the schemaVersion field — throws InvalidOperationException
    ///     naming the version mismatch BEFORE typed deserialize. Ensures we never see "couldn't
    ///     bind ContentEntry" downstream noise on a v1 manifest.
    /// (b) Typed deserialize via ManifestSchema.ManifestJsonOptions (UnmappedMemberHandling.Disallow
    ///     + JsonStringEnumConverter + camelCase). Strict reads catch unknown properties and
    ///     missing required fields with a typed JsonException naming the offender.
    /// (c) Post-deserialize, asserts Manifest.Complete == true. A false/missing complete sentinel
    ///     indicates a torn write; throws JsonException so the caller treats the manifest as unreadable.
    ///
    /// Returns null when the manifest file doesn't exist (no run has happened yet).
    /// </summary>
    public Manifest? Read(string modeRoot, string mode)
    {
        var path = Path.Combine(modeRoot, $"{mode}-manifest.json");
        if (!File.Exists(path)) return null;

        var json = File.ReadAllText(path);

        // (a) schemaVersion gate — runs BEFORE typed deserialize.
        using (var doc = JsonDocument.Parse(json))
        {
            if (!doc.RootElement.TryGetProperty("schemaVersion", out var v) || v.ValueKind != JsonValueKind.Number)
                throw new InvalidOperationException(
                    $"Manifest '{path}' is missing a numeric 'schemaVersion' field. " +
                    $"v0.6.0 manifests require schemaVersion={ManifestSchema.CurrentVersion}.");

            var version = v.GetInt32();
            if (!ManifestSchema.ReadableVersions.Contains(version))
                throw new InvalidOperationException(
                    $"Manifest '{path}' has schemaVersion={version}, expected one of " +
                    $"{string.Join(", ", ManifestSchema.ReadableVersions.OrderBy(x => x))}. " +
                    "Re-run serialize against the current Serializer build to regenerate the manifest.");

            // Dictionary deserialization otherwise silently keeps the last value.
            // Reject duplicate file hashes, files[] keys, or preparedFiles envelopes.
            RejectDuplicateKeys(doc.RootElement);
            if (doc.RootElement.TryGetProperty("paragraphChange", out var change)
                && change.ValueKind != JsonValueKind.Object)
                throw new JsonException("Manifest paragraphChange must be an object.");
            if (doc.RootElement.TryGetProperty("preparedFiles", out var files)
                && files.ValueKind != JsonValueKind.Object)
                throw new JsonException("Manifest preparedFiles must be a hash map.");
        }

        // (b) Typed deserialize — strict-mode catches unknown properties / missing required.
        var manifest = JsonSerializer.Deserialize<Manifest>(json, ManifestSchema.ManifestJsonOptions)
            ?? throw new InvalidOperationException($"Manifest '{path}' deserialized to null.");

        // (c) Torn-write sentinel.
        if (!manifest.Complete)
            throw new JsonException(
                $"Manifest '{path}' has Complete=false — torn write detected. Re-run serialize.");

        // (d) Engine floor (content ownership R7): a folder that needs a newer engine than this
        // one is refused before any entry is read.
        ManifestSchema.CheckEngineFloor(manifest, path);

        return manifest;
    }

    private static void RejectDuplicateKeys(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            {
                if (!keys.Add(property.Name))
                    throw new JsonException($"Duplicate manifest key '{property.Name}'.");
                RejectDuplicateKeys(property.Value);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in node.EnumerateArray())
                RejectDuplicateKeys(element);
        }
    }
}
