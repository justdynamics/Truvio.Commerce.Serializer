using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dynamicweb.Content;
using Dynamicweb.CoreUI.Data;
using Dynamicweb.Security.UserManagement;
using Truvio.Commerce.Serializer.AdminUI.Security;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Serialization;

namespace Truvio.Commerce.Serializer.AdminUI.Queries;

public sealed class SerializerReleaseReviewModel : DataViewModelBase
{
    public string Payload { get; set; } = "[]";
    public string Notice { get; set; } = "";
}

/// <summary>Fixed, operator-provisioned inputs only. No caller-supplied path, host or credentials.</summary>
public sealed class SerializerReleaseReviewQuery : DataQueryModelBase<SerializerReleaseReviewModel>
{
    public override SerializerReleaseReviewModel GetModel()
    {
        try
        {
            if (UserContext.Current?.User?.IsAdmin != true)
                return new() { Notice = "An administrator account is required to review exported content." };

            var files = ConfigPathResolver.TryGetDwFilesRoot();
            var www = files == null ? null : new DirectoryInfo(files).Parent;
            if (www?.Parent == null || !www.Name.Equals("wwwroot", StringComparison.OrdinalIgnoreCase))
                return new() { Notice = "The site needs a private review directory next to wwwroot." };

            return ReviewInputs.Open(Path.Combine(www.Parent.FullName, "SerializerReviews"));
        }
        catch
        {
            return new() { Notice = "Could not load the private review directory. Check site permissions and snapshot configuration." };
        }
    }
}

internal sealed record ReviewProfile(string Name, string Description, int AreaId, int? LivePageId = null, bool Example = false);
internal sealed record ReviewSet(string Name, string Description, int AreaId, bool Live, bool Example,
    string BaselineSha256, string CandidateSha256, IReadOnlyList<ReleaseChange> Changes);

internal static class ReviewInputs
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Setup = "Add review.json and scoped exports under SerializerReviews next to wwwroot. Follow the partner release guide to configure a baseline.";

    internal static SerializerReleaseReviewModel Open(string root)
    {
        if (!Directory.Exists(root)) return new() { Notice = Setup };
        RejectLink(root);
        var sets = new List<ReviewSet>();
        var issues = new List<string>();
        var folders = Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal).Take(5).ToArray();
        if (folders.Length > 4) return new() { Notice = "Use at most four review folders per site." };
        foreach (var folder in folders)
        {
            var number = sets.Count + issues.Count + 1;
            try
            {
                RejectLink(folder);
                var config = Path.Combine(folder, "review.json");
                if (!File.Exists(config)) throw new InvalidDataException();
                RejectLink(config);
                if (new FileInfo(config).Length > 8192) throw new InvalidDataException();
                var profile = JsonSerializer.Deserialize<ReviewProfile>(File.ReadAllText(config), Json);
                if (profile == null || string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 80 ||
                    profile.Description is not { Length: <= 500 } || profile.AreaId < 1 || profile.LivePageId is <= 0)
                    throw new InvalidDataException();
                sets.Add(Load(folder, profile));
            }
            catch (Exception e)
            {
                issues.Add($"Review {number} could not be loaded. " + (e is UnauthorizedAccessException
                    ? "Check page export and directory permissions."
                    : "Check review.json, baseline and candidate exports. Use the same scope and at most 100 changes."));
            }
        }
        var payload = JsonSerializer.Serialize(sets, Json);
        if (payload.Length > 4 * 1024 * 1024)
            return new() { Notice = "This review is too large to display. Split the exports into smaller page scopes." };
        return new() { Payload = payload, Notice = folders.Length == 0 ? Setup : string.Join(" ", issues) };
    }

    private static ReviewSet Load(string folder, ReviewProfile profile)
    {
        var baseline = Path.Combine(folder, "baseline");
        var candidate = Path.Combine(folder, "candidate");
        var stage = Path.Combine(folder, "staging");
        var prod = Path.Combine(folder, "production");
        DirectoryInfo? temporary = null;
        try
        {
            if (profile.LivePageId is int id)
            {
                var page = Services.Pages.GetPage(id);
                if (page == null || page.AreaId != profile.AreaId || !PackageAccess.CanDownload(page))
                    throw new UnauthorizedAccessException();
                temporary = Directory.CreateTempSubdirectory("serializer-review-");
                candidate = temporary.FullName;
                var content = Directory.CreateDirectory(Path.Combine(candidate, "_content"));
                PackageBuilder.ExportContent(content.FullName, ContentPathBuilder.BuildContentPath(page),
                    id, profile.AreaId, PackageBuilder.ScopePageOnly);
                var log = Path.Combine(content.FullName, "export.log");
                if (File.Exists(log)) File.Delete(log);
            }
            var before = Digest(baseline);
            var after = Digest(candidate);
            var changes = ReleaseReview.Compare(baseline, candidate, stage, prod, profile.AreaId);
            if (Digest(baseline) != before || Digest(candidate) != after)
                throw new IOException("Export changed during comparison.");
            return new(profile.Name, profile.Description, profile.AreaId, profile.LivePageId.HasValue,
                profile.Example, before, after, changes);
        }
        finally
        {
            temporary?.Delete(true);
        }
    }

    // The partner's New-ReviewPackages.ps1 checks the same bytes before preparing a ZIP.
    internal static string Digest(string root)
    {
        RejectLink(root);
        var paths = new List<string>();
        long size = 0;
        void Walk(string directory, int depth)
        {
            if (depth > 64) throw new InvalidDataException();
            RejectLink(directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                RejectLink(entry);
                if (Directory.Exists(entry)) { Walk(entry, depth + 1); continue; }
                var length = new FileInfo(entry).Length;
                if (length > 16 * 1024 * 1024 || (size += length) > 256 * 1024 * 1024 || paths.Count >= 20000)
                    throw new InvalidDataException();
                var path = Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/');
                if (path.Any(char.IsControl) || path.Contains('\\')) throw new InvalidDataException();
                paths.Add(path);
            }
        }
        Walk(Path.Combine(root, "_content"), 0);
        if (paths.Count == 0) throw new InvalidDataException();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            using var stream = File.OpenRead(Path.Combine(root, path));
            var value = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            hash.AppendData(Encoding.UTF8.GetBytes(value + "  " + path + "\n"));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }
}
