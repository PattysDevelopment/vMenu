using System.Globalization;

using CitizenFX.Core;
using CitizenFX.Core.Native;

using vMenu.Legacy.Hosting;

namespace vMenu.Enhanced.Permissions.Server;

// Duty-gated permissions. A role's permissions are granted to group.duty_<role> and only count for a
// player who holds vMenu.Enhanced.Duty.<role> and is on duty right now. Nothing is added to the ACE
// tables: the group is asked directly with IsPrincipalAceAllowed, so nothing needs cleaning up when a
// player leaves or vMenu restarts. Duty state comes only from a server event, never from the client,
// so it cannot be spoofed.
public static class DutyGate
{
    public const string RolePermissionPrefix = "vMenu.Enhanced.Duty.";

    public const string GroupPrefix = "group.duty_";

    private static readonly HashSet<int> OnDuty = [];

    private static Func<string> _roles = static () => string.Empty;

    private static string _parsedFrom = string.Empty;

    private static string[] _parsed = [];

    // Handed in rather than read here, because the configuration module cannot be referenced from this one.
    public static void SourceRoles(Func<string> roles) => _roles = roles;

    public static bool Enabled => Roles.Length > 0;

    public static bool IsOnDuty(int serverId) => OnDuty.Contains(serverId);

    // Returns true when the player's state actually changed.
    public static bool SetOnDuty(int serverId, bool onDuty) =>
        onDuty ? OnDuty.Add(serverId) : OnDuty.Remove(serverId);

    public static void Forget(int serverId) => OnDuty.Remove(serverId);

    // The duty groups whose permissions the player borrows right now. Empty for anyone off duty.
    public static string[] ActiveGroups(string source)
    {
        var roles = Roles;

        if (roles.Length == 0
            || !int.TryParse(source, NumberStyles.Integer, CultureInfo.InvariantCulture, out var serverId)
            || !OnDuty.Contains(serverId))
        {
            return [];
        }

        var groups = new List<string>(roles.Length);

        foreach (var role in roles)
        {
            if (API.IsPlayerAceAllowed(source, RolePermissionPrefix + role))
            {
                groups.Add(GroupPrefix + role);
            }
        }

        return [.. groups];
    }

    public static bool AnyAllows(string[] groups, string ace)
    {
        foreach (var group in groups)
        {
            if (API.IsPrincipalAceAllowed(group, ace))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] Roles
    {
        get
        {
            var raw = _roles() ?? string.Empty;

            if (!string.Equals(raw, _parsedFrom, StringComparison.Ordinal))
            {
                _parsedFrom = raw;
                _parsed = raw
                    .Split(',')
                    .Select(static role => role.Trim())
                    .Where(IsValidRole)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }

            return _parsed;
        }
    }

    private static bool IsValidRole(string role) =>
        role.Length is > 0 and <= 32 && role.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
