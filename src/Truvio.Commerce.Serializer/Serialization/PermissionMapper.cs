using Truvio.Commerce.Serializer.Models;
using Dynamicweb.Security.Permissions;
using Dynamicweb.Security.UserManagement;

namespace Truvio.Commerce.Serializer.Serialization;

/// <summary>
/// Maps Truvio Commerce content entity (page, grid row, or paragraph) permissions to/from
/// SerializedPermission DTOs.
/// Serialization: resolves role names directly and group names via AccessUser lookup.
/// Deserialization: restores permissions by role name, resolves groups by name on target,
/// and applies a safety fallback (Anonymous=None) when groups are missing.
/// </summary>
public class PermissionMapper
{
    private static readonly HashSet<string> RoleIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Anonymous",
        "AuthenticatedBackend",
        "AuthenticatedFrontend",
        "Administrator"
    };

    private readonly Action<string>? _log;
    private Dictionary<string, int>? _groupNameCache;
    private Dictionary<string, List<int>> _sharedGroupNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reportedSharedGroupNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Entities whose permission set could not be applied cleanly because a referenced group did
    /// not exist on target at content-write time (the groups-after-content ordering trap). The
    /// FULL intended list is recorded per entity so the end-of-run deferred pass
    /// (<see cref="DeferredPermissionLedger.Finalize"/>) can re-apply it against a fresh group
    /// cache once the group-creating predicates have run. The caller flushes this to the ledger.
    /// </summary>
    public List<DeferredPermissionRecord> PendingDeferrals { get; } = new();

    public PermissionMapper(Action<string>? log = null)
    {
        _log = log;
    }

    private void Log(string message) => _log?.Invoke(message);

    /// <summary>
    /// Returns true if the given ownerId is one of the 4 built-in DW roles.
    /// </summary>
    public static bool IsRole(string ownerId) => RoleIds.Contains(ownerId);

    /// <summary>
    /// Converts a PermissionLevel enum value to a human-readable name.
    /// </summary>
    public static string GetLevelName(PermissionLevel level) => level switch
    {
        PermissionLevel.None => "none",
        PermissionLevel.Read => "read",
        PermissionLevel.Edit => "edit",
        PermissionLevel.Create => "create",
        PermissionLevel.Delete => "delete",
        PermissionLevel.All => "all",
        _ => level.ToString().ToLowerInvariant()
    };

    /// <summary>
    /// Reverses GetLevelName: parses a human-readable level name back to PermissionLevel.
    /// Throws ArgumentException for unrecognized names (caller should fall back to LevelValue).
    /// </summary>
    public static PermissionLevel ParseLevelName(string levelName) => levelName.ToLowerInvariant() switch
    {
        "none" => PermissionLevel.None,
        "read" => PermissionLevel.Read,
        "edit" => PermissionLevel.Edit,
        "create" => PermissionLevel.Create,
        "delete" => PermissionLevel.Delete,
        "all" => PermissionLevel.All,
        _ => throw new ArgumentException($"Unknown permission level name: '{levelName}'", nameof(levelName))
    };

    // -------------------------------------------------------------------------
    // Deserialization — apply permissions from YAML to target page
    // -------------------------------------------------------------------------

    /// <summary>
    /// Restores permissions on a content entity from serialized data.
    /// Roles are matched by name directly. Groups are resolved by name on the target.
    /// If any group is unresolvable, Anonymous is set to None as a safety fallback.
    /// </summary>
    public void ApplyPermissions(int entityId, string entityName, List<SerializedPermission> permissions)
    {
        if (permissions == null || permissions.Count == 0)
            return;

        var permissionService = new PermissionService();

        // Clear existing explicit permissions (source-wins model). Each queried Permission
        // carries its own exact identifier (SubName included); remove it outright so no
        // explicit-deny rows linger to drift into future serializations.
        var query = new PermissionQuery { Key = entityId.ToString(), Name = entityName };
        var existing = permissionService.GetPermissionsByQuery(query);
        foreach (var perm in existing)
        {
            permissionService.RemovePermission(perm.OwnerId, perm.Identifier);
        }

        // Build group name cache lazily (reused across entities in same run)
        var groupCache = BuildGroupNameCache();

        bool anyGroupUnresolvable = false;
        string? lastUnresolvableGroup = null;

        foreach (var perm in permissions)
        {
            // Determine permission level: try name first, fall back to LevelValue
            PermissionLevel level;
            try
            {
                level = ParseLevelName(perm.Level);
            }
            catch (ArgumentException)
            {
                level = (PermissionLevel)perm.LevelValue;
            }

            var identifier = new PermissionEntityIdentifier(entityId.ToString(), entityName, perm.SubName ?? string.Empty);

            if (string.Equals(perm.OwnerType, "role", StringComparison.OrdinalIgnoreCase))
            {
                permissionService.SetPermission(perm.Owner, identifier, level);
                Log($"Applied {perm.Owner} = {perm.Level} on {entityName.ToLowerInvariant()} {entityId}");
            }
            else if (string.Equals(perm.OwnerType, "group", StringComparison.OrdinalIgnoreCase))
            {
                if (groupCache.TryGetValue(perm.Owner, out var groupId))
                {
                    // A permission names its group by name. With two groups of that name the
                    // first one gets it, which may be the wrong one: say so, once per name.
                    if (_sharedGroupNames.TryGetValue(perm.Owner, out var ids) && _reportedSharedGroupNames.Add(perm.Owner))
                        Log($"WARNING: {ids.Count} user groups are named '{perm.Owner}' (ids {string.Join(", ", ids)}). " +
                            $"Permissions for '{perm.Owner}' go to group {groupId}. Rename the others so the name says which group is meant.");
                    permissionService.SetPermission(groupId.ToString(), identifier, level);
                    Log($"Applied {perm.Owner} (group ID={groupId}) = {perm.Level} on {entityName.ToLowerInvariant()} {entityId}");
                }
                else
                {
                    Log($"Skipped permission for '{perm.Owner}' -- group not found on target");
                    anyGroupUnresolvable = true;
                    lastUnresolvableGroup = perm.Owner;
                }
            }
        }

        // Safety fallback: if any group was unresolvable, deny Anonymous access AND record the
        // entity's full intended list for the end-of-run deferred re-apply. The Anonymous=None
        // deny is the safe interim state while the run continues; the deferred pass re-applies
        // the complete list once the group-creating predicates have executed (its clear-loop
        // then wipes this interim deny and converges on the intended state — LRN-rowperm-03).
        if (anyGroupUnresolvable)
        {
            var fallbackIdentifier = new PermissionEntityIdentifier(entityId.ToString(), entityName);
            permissionService.SetPermission("Anonymous", fallbackIdentifier, PermissionLevel.None);
            Log($"Group '{lastUnresolvableGroup}' not found on target. Setting Anonymous=None on {entityName.ToLowerInvariant()} {entityId} as safety fallback (deferred for re-apply after group creation).");
            PendingDeferrals.Add(new DeferredPermissionRecord(entityId, entityName, permissions));
        }
    }

    /// <summary>
    /// Builds a case-insensitive dictionary mapping group names to group IDs.
    /// Cached on first call and reused across pages in the same deserialization run.
    /// </summary>
    private Dictionary<string, int> BuildGroupNameCache()
    {
        if (_groupNameCache != null)
            return _groupNameCache;

        var groups = UserManagementServices.UserGroups.GetGroups();
        (_groupNameCache, _sharedGroupNames) = GroupIdsByName(groups.Select(g => (g.Name, g.ID)));

        Log($"Built group name cache: {_groupNameCache.Count} group(s)");
        return _groupNameCache;
    }

    /// <summary>
    /// Group ids by name, ignoring case; the first group with a name has it. <c>Shared</c> holds
    /// every name that more than one group has, with all their ids.
    /// </summary>
    internal static (Dictionary<string, int> ByName, Dictionary<string, List<int>> Shared) GroupIdsByName(
        IEnumerable<(string? Name, int Id)> groups)
    {
        var all = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, id) in groups)
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (!all.TryGetValue(name, out var ids))
                all[name] = ids = new List<int>();
            ids.Add(id);
        }

        return (
            all.ToDictionary(g => g.Key, g => g.Value[0], StringComparer.OrdinalIgnoreCase),
            all.Where(g => g.Value.Count > 1).ToDictionary(g => g.Key, g => g.Value, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Queries DW PermissionService for explicit permissions on a content entity and maps them to DTOs.
    /// Returns an empty list if no explicit permissions are set.
    /// </summary>
    public List<SerializedPermission> MapPermissions(int entityId, string entityName)
    {
        var permissionService = new PermissionService();
        var query = new PermissionQuery
        {
            Key = entityId.ToString(),
            Name = entityName
        };

        var permissions = permissionService.GetPermissionsByQuery(query);
        var result = new List<SerializedPermission>();

        foreach (var permission in permissions)
        {
            var ownerId = permission.OwnerId;
            var subName = string.IsNullOrEmpty(permission.SubName) ? null : permission.SubName;

            if (IsRole(ownerId))
            {
                result.Add(new SerializedPermission
                {
                    Owner = ownerId,
                    OwnerType = "role",
                    OwnerId = null,
                    SubName = subName,
                    Level = GetLevelName(permission.Level),
                    LevelValue = (int)permission.Level
                });
            }
            else
            {
                // Group: look up name via UserGroups service
                string ownerName = ownerId;
                if (int.TryParse(ownerId, out var groupId))
                {
                    var group = UserManagementServices.UserGroups.GetGroupById(groupId);
                    if (group != null)
                    {
                        ownerName = !string.IsNullOrEmpty(group.Name) ? group.Name : ownerId;
                        Log($"Resolved group ID {ownerId} to name '{ownerName}'");
                    }
                    else
                    {
                        Log($"Warning: Group ID {ownerId} not found (deleted group). Using raw ID as owner name.");
                    }
                }

                result.Add(new SerializedPermission
                {
                    Owner = ownerName,
                    OwnerType = "group",
                    OwnerId = ownerId,
                    SubName = subName,
                    Level = GetLevelName(permission.Level),
                    LevelValue = (int)permission.Level
                });
            }
        }

        Log($"{entityName} {entityId}: {result.Count} permission(s) mapped");
        return result;
    }
}
