using System.Security.Cryptography;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Serialization;

namespace Truvio.Commerce.Serializer.Infrastructure;

/// <summary>
/// Providers read directories, so check the union of files[] against disk before
/// any entry runs. A prepared package also pins the bytes of every payload file.
/// </summary>
public static class ManifestFileValidation
{
    public static void Validate(Manifest manifest, string modeRoot, SerializerMode mode)
    {
        var modeName = mode.ToString().ToLowerInvariant();
        if (!manifest.Complete || !ManifestSchema.ReadableVersions.Contains(manifest.SchemaVersion)
            || manifest.Mode != modeName || manifest.Entries is null)
            throw Invalid($"Incomplete, unsupported or mismatched {modeName} manifest.");

        var hashes = manifest.PreparedFiles;
        if (hashes != null && (mode != SerializerMode.Merge || manifest.SchemaVersion != ManifestSchema.CurrentVersion
            || manifest.Entries.Count == 0 || hashes.Count == 0))
            throw Invalid("A prepared package requires a nonempty current-schema merge manifest.");

        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Entries)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.EntryId) || !ids.Add(entry.EntryId))
                throw Invalid($"Missing or duplicate entry id '{entry?.EntryId}'.");
            if (entry.Files is not { Count: > 0 })
                throw Invalid($"Entry '{entry.EntryId}' has no files. Re-serialize the mode.");
            if (entry is SqlTableEntry table &&
                (!SafeSegment(table.Table) || !tables.Add(table.Table)))
                throw Invalid($"Invalid or repeated SQL table '{table.Table}'.");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in entry.Files)
            {
                if (!SafePath(file) || !file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                    throw Invalid($"Invalid document path '{file}' in '{entry.EntryId}'.");
                if (entry is SqlTableEntry sql)
                {
                    if (!file.StartsWith($"_sql/{sql.Table}/", StringComparison.Ordinal)
                        || file.Count(c => c == '/') != 2)
                        throw Invalid($"File '{file}' is outside table '{sql.Table}'.");
                }
                else if (!file.StartsWith("_content/", StringComparison.Ordinal))
                    throw Invalid($"File '{file}' is outside _content/.");

                if (!seen.Add(file))
                    throw Invalid($"Duplicate file '{file}' in '{entry.EntryId}'.");
                if (!declared.Add(file))
                {
                    // Two content predicates may have the same area or page ancestor.
                    // A payload row, however, must have one owner.
                    if (!declared.TryGetValue(file, out var first) || first != file ||
                        entry is not ContentEntry || !(file.EndsWith("/area.yml", StringComparison.Ordinal)
                        || file.EndsWith("/page.yml", StringComparison.Ordinal)
                        || file == "_content/" + TemplateAssetManifest.ManifestFileName))
                        throw Invalid($"Ambiguous document '{file}'.");
                }
            }
        }

        if (hashes != null && (hashes.Count != declared.Count ||
            hashes.Keys.Any(k => !declared.TryGetValue(k, out var file) || file != k)))
            throw Invalid("preparedFiles must match the union of the manifest entries' files exactly.");

        var root = new DirectoryInfo(modeRoot);
        RejectLink(root);
        foreach (var payload in Enumerate(root))
        {
            var file = Path.GetRelativePath(root.FullName, payload.FullName).Replace(Path.DirectorySeparatorChar, '/');
            if (file == $"{modeName}-manifest.json")
                continue;
            if (!declared.TryGetValue(file, out var expected) || expected != file)
            {
                // A normal export can include package assets, an export log and target-local
                // cross-mode ledgers. None may be supplied with a prepared release.
                if (hashes == null && (file is "_content/export.log" or DeferredLinkLedger.FileName
                    or DeferredPermissionLedger.FileName ||
                    file.StartsWith("_content/" + PackageBuilder.AssetsFolderName + "/", StringComparison.Ordinal)))
                    continue;
                throw Invalid($"Unexpected file '{file}'. Remove it or regenerate the package.");
            }
            declared.Remove(file);
            if (hashes != null)
            {
                using var stream = payload.OpenRead();
                var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (hash != hashes[file])
                    throw Invalid($"SHA-256 mismatch for '{file}'.");
            }
        }

        if (declared.Count > 0)
            throw Invalid($"Missing file '{declared.First()}'. Regenerate the package.");

        manifest.ParagraphChange?.ReadTarget(manifest, modeRoot);
    }

    internal static bool SafePath(string path) =>
        !string.IsNullOrEmpty(path) && path.IsNormalized() && path.Split('/').All(SafeSegment);

    private static bool SafeSegment(string segment) =>
        !string.IsNullOrWhiteSpace(segment) && !segment.EndsWith('.') && !segment.EndsWith(' ')
        && segment.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 && !segment.Any(char.IsControl);

    private static IEnumerable<FileInfo> Enumerate(DirectoryInfo root)
    {
        var folders = new Stack<DirectoryInfo>();
        folders.Push(root);
        while (folders.TryPop(out var folder))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var child in folder.EnumerateFileSystemInfos())
            {
                RejectLink(child);
                if (!names.Add(child.Name))
                    throw Invalid($"Ambiguous file or directory '{child.Name}'.");
                if (child is DirectoryInfo directory)
                    folders.Push(directory);
                else
                    yield return (FileInfo)child;
            }
        }
    }

    private static void RejectLink(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw Invalid($"Symbolic links or reparse points are not allowed ('{item.Name}').");
    }

    private static InvalidOperationException Invalid(string reason) =>
        new($"Manifest file validation failed. {reason} No provider was run.");
}
