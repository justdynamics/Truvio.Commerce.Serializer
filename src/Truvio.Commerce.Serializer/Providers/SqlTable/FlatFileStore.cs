using System.Globalization;
using System.Text;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Truvio.Commerce.Serializer.Providers.SqlTable;

/// <summary>
/// Per-row YAML file I/O in _sql/{TableName}/ layout.
/// Uses a YAML serializer that preserves nulls for SQL NULL fidelity: a NULL column is written
/// as an empty plain scalar (<c>"Column": </c>) and reads back as null; an empty string is
/// written as <c>""</c> and reads back as "".
/// </summary>
public class FlatFileStore
{
    private readonly ISerializer _serializer;
    private readonly IDeserializer _deserializer;

    public FlatFileStore()
    {
        // SQL-specific serializer: preserves null values as empty scalars (NOT OmitNull like content YAML)
        // ForceStringScalarEmitter selects Literal block style for LF-only multiline strings
        // (pretty-printed XML from XmlFormatter uses LF-only, so this emits readable YAML blocks)
        _serializer = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithEventEmitter(next => new ForceStringScalarEmitter(next))
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.Preserve)
            .Build();
        _deserializer = YamlConfiguration.BuildDeserializer();
    }

    /// <summary>
    /// Write a single row as a YAML file to _sql/{tableName}/{rowIdentity}.yml. When a non-null
    /// <paramref name="writtenFiles"/> list is supplied, the resolved absolute path is appended
    /// (Phase 37-01 Task 2 — fuels per-mode manifest cleanup). When <paramref name="mode"/> is
    /// set, the document starts with the <see cref="DocumentHeader"/> ownership header.
    /// </summary>
    public void WriteRow(string outputRoot, string tableName, string rowIdentity,
        Dictionary<string, object?> rowData, HashSet<string>? usedNames = null,
        List<string>? writtenFiles = null, Configuration.SerializerMode? mode = null,
        Configuration.ExistingDocumentLifecycle? onExisting = null)
    {
        var directory = Path.Combine(outputRoot, "_sql", tableName);
        Directory.CreateDirectory(directory);

        var sanitized = SanitizeFileName(rowIdentity);
        var fileName = DeduplicateFileName(sanitized, rowIdentity, usedNames);
        var filePath = Path.Combine(directory, fileName + ".yml");

        var columns = rowData.ToDictionary(kv => kv.Key, kv => AsScalar(kv.Value));
        var document = columns;
        if (mode is not null)
        {
            // Content ownership R1: the lifecycle rides in the header only when the predicate sets
            // one, so rows serialized without it are byte-identical to before.
            var header = new Dictionary<string, object?> { ["mode"] = DocumentHeader.For(mode.Value).Mode };
            if (onExisting is not null)
                header[DocumentHeader.OnExistingKey] = onExisting.Value.ToString().ToLowerInvariant();
            document = new Dictionary<string, object?>
            {
                [DocumentHeader.Key] = header
            };
            foreach (var kv in columns)
                document[kv.Key] = kv.Value;
        }

        var yaml = _serializer.Serialize(document);
        File.WriteAllText(filePath, yaml, Encoding.UTF8);

        writtenFiles?.Add(Path.GetFullPath(filePath));
    }

    /// <summary>
    /// Write table metadata as _meta.yml. Appends the path to <paramref name="writtenFiles"/>
    /// when supplied.
    /// </summary>
    public void WriteMeta(string outputRoot, string tableName, TableMetadata metadata,
        List<string>? writtenFiles = null)
    {
        var directory = Path.Combine(outputRoot, "_sql", tableName);
        Directory.CreateDirectory(directory);

        var filePath = Path.Combine(directory, "_meta.yml");
        var yaml = _serializer.Serialize(metadata);
        File.WriteAllText(filePath, yaml, Encoding.UTF8);

        writtenFiles?.Add(Path.GetFullPath(filePath));
    }

    /// <summary>
    /// Read all row YAML files from _sql/{tableName}/, excluding _meta.yml. The ownership header
    /// is stripped from each row; use <see cref="ReadAllDocuments"/> to read it.
    /// </summary>
    public IEnumerable<Dictionary<string, object?>> ReadAllRows(string inputRoot, string tableName) =>
        ReadAllDocuments(inputRoot, tableName).Select(d => d.Row);

    /// <summary>
    /// Read all row YAML files from _sql/{tableName}/, excluding _meta.yml, with each document's
    /// header mode (null when the file carries no <see cref="DocumentHeader"/>). The header key is
    /// removed from the returned row so it never reaches column matching or checksums.
    /// </summary>
    public IEnumerable<(Dictionary<string, object?> Row, Configuration.SerializerMode? Mode)> ReadAllDocuments(
        string inputRoot, string tableName) =>
        ReadAllDocuments(inputRoot, tableName, manifestFiles: null, log: null);

    /// <summary>
    /// Engine issue #20: the directory-read contract.
    ///
    /// <para><b>Order.</b> Documents are read in <see cref="StringComparer.Ordinal"/> order of
    /// their file name. The previous <c>OrderBy(f =&gt; f)</c> used the culture-sensitive default
    /// comparer, so the order — and with it which of two same-identity documents was applied
    /// last — could differ between hosts.</para>
    ///
    /// <para><b>The manifest's <c>files[]</c>.</b> When <paramref name="manifestFiles"/> is
    /// supplied (the entry's <c>Files</c> list, POSIX-relative to the mode root), any document in
    /// the directory that no manifest entry names is reported as a <c>WARNING</c> naming the
    /// file. The document is still read — dropping it would silently change what a composed
    /// layer writes — but the drift between the manifest and the directory is no longer
    /// invisible. The <c>WARNING</c> prefix rides the strict-mode escalator.</para>
    /// </summary>
    /// <param name="manifestFiles">The manifest entry's <c>files[]</c> list, or null to skip the
    /// check. Paths are POSIX-relative to the mode root; only the file names are compared.</param>
    /// <param name="log">Optional log sink for the drift warning.</param>
    public IEnumerable<(Dictionary<string, object?> Row, Configuration.SerializerMode? Mode)> ReadAllDocuments(
        string inputRoot, string tableName, IReadOnlyCollection<string>? manifestFiles, Action<string>? log) =>
        ReadAllDocumentsWithHeaders(inputRoot, tableName, manifestFiles, log)
            .Select(d => (d.Row, DocumentHeader.ParseMode(d.Header)));

    /// <summary>
    /// Content ownership R1: <see cref="ReadAllDocuments(string, string, IReadOnlyCollection{string}?, Action{string}?)"/>
    /// with each document's whole header (mode and <c>onExisting</c>), null when it has none.
    /// </summary>
    public IEnumerable<(Dictionary<string, object?> Row, DocumentHeader? Header)> ReadAllDocumentsWithHeaders(
        string inputRoot, string tableName, IReadOnlyCollection<string>? manifestFiles, Action<string>? log)
    {
        var directory = Path.Combine(inputRoot, "_sql", tableName);
        if (!Directory.Exists(directory))
            yield break;

        // Ordinal, not Comparer<string>.Default: an ordering that depends on the host's culture
        // is not a contract. Order by file name so the path prefix cannot influence it.
        var files = Directory.EnumerateFiles(directory, "*.yml")
            .Where(f => !Path.GetFileName(f).Equals("_meta.yml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();

        if (manifestFiles is { Count: > 0 })
        {
            var named = new HashSet<string>(
                manifestFiles.Select(f => Path.GetFileName(f.Replace('\\', '/'))),
                StringComparer.OrdinalIgnoreCase);

            var unlisted = files
                .Select(Path.GetFileName)
                .Where(name => name is not null && !named.Contains(name))
                .ToList();

            if (unlisted.Count > 0 && log != null)
            {
                log(
                    $"WARNING: [{tableName}] {unlisted.Count} document(s) in _sql/{tableName}/ are not named by " +
                    $"the manifest entry's files[] and are applied anyway: {string.Join(", ", unlisted)}. " +
                    "Re-serialize or re-compose so the manifest names every document it ships.");
            }
        }

        foreach (var file in files)
        {
            var yaml = File.ReadAllText(file, Encoding.UTF8);
            var row = _deserializer.Deserialize<Dictionary<string, object?>>(yaml);
            // Ensure case-insensitive lookup for column name matching with DB schema
            var caseInsensitive = new Dictionary<string, object?>(
                row ?? new Dictionary<string, object?>(),
                StringComparer.OrdinalIgnoreCase);
            var header = DocumentHeader.TakeHeaderFromRow(caseInsensitive);
            yield return (caseInsensitive, header);
        }
    }

    /// <summary>
    /// Read table metadata from _meta.yml.
    /// </summary>
    public TableMetadata ReadMeta(string inputRoot, string tableName)
    {
        var filePath = Path.Combine(inputRoot, "_sql", tableName, "_meta.yml");
        var yaml = File.ReadAllText(filePath, Encoding.UTF8);
        return _deserializer.Deserialize<TableMetadata>(yaml);
    }

    /// <summary>
    /// The two column types the YAML library writes as a collection are written as the text
    /// <see cref="TargetSchemaCache.Coerce"/> reads: binary as base64, datetimeoffset as ISO 8601.
    /// </summary>
    private static object? AsScalar(object? value) => value switch
    {
        byte[] bytes => Convert.ToBase64String(bytes),
        DateTimeOffset moment => moment.ToString("O", CultureInfo.InvariantCulture),
        _ => value
    };

    /// <summary>The file name (without extension) of a row, see <see cref="FileNames.FileStem"/>.</summary>
    public static string SanitizeFileName(string name)
    {
        var stem = FileNames.FileStem(name);
        // _meta.yml describes the table: a row of that name replaced it and was never read.
        return stem.Equals("_meta", StringComparison.OrdinalIgnoreCase) ? stem + "_" : stem;
    }

    private static string DeduplicateFileName(string sanitized, string originalIdentity, HashSet<string>? usedNames)
    {
        if (usedNames == null)
            return sanitized;

        if (usedNames.Add(sanitized))
            return sanitized;

        // Phase 38 C.1 (D-38-10): monotonic-counter dedup. For N rows with
        // identical originalIdentity (e.g., N empty-name EcomProducts), emit
        // N distinct filenames instead of collapsing to 1. The previous
        // hash-of-identity approach silently dropped duplicates via file overwrite
        // (HashSet.Add returned false and was ignored).
        // Scope note: ORDER BY in SqlTableReader is OUT OF SCOPE for this fix
        // (deferred per RESEARCH Open Question 4 RESOLVED + checker warning W1).
        // This fix stays within DeduplicateFileName only.
        var hashPrefix = FileNames.ShortHash(originalIdentity);
        for (int n = 1; n < 100_000; n++)
        {
            var candidate = $"{sanitized} [{hashPrefix}-{n}]";
            if (usedNames.Add(candidate))
                return candidate;
        }
        throw new InvalidOperationException(
            $"Exhausted 100000 filename variants for identity '{originalIdentity}' — refuse to silently drop rows.");
    }
}
