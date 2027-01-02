using System.Security.Claims;

namespace Sockless.Nexus.Domain;

public enum Role { Viewer, Operator, Admin }

/// <summary>What a user may do. Endpoints ask for a capability, never for a role.</summary>
public static class Capabilities
{
    public const string View = "view";
    public const string EditInventory = "edit-inventory";
    public const string RunCollections = "run-collections";
    public const string ManageSources = "manage-sources";
    public const string ManageTypes = "manage-types";
    public const string ManageProtection = "manage-protection";
    public const string ChangeDevices = "change-devices";
    public const string SwitchDevices = "switch-devices";
    public const string ManageUsers = "manage-users";
    public const string ManageAlerts = "manage-alerts";
    public const string ReadAudit = "read-audit";
    public const string ReadReports = "read-reports";
    public const string ManageReports = "manage-reports";
    public const string AskModel = "ask-model";
    public const string ManageModel = "manage-model";

    public static readonly IReadOnlyDictionary<string, Role[]> Grants = new Dictionary<string, Role[]>
    {
        [View] = [Role.Viewer, Role.Operator, Role.Admin],
        [EditInventory] = [Role.Operator, Role.Admin],
        [RunCollections] = [Role.Operator, Role.Admin],
        [ManageSources] = [Role.Admin],
        [ManageTypes] = [Role.Admin],
        [ManageProtection] = [Role.Admin],
        [ChangeDevices] = [Role.Admin],
        [SwitchDevices] = [Role.Operator, Role.Admin],
        [ManageUsers] = [Role.Admin],
        [ManageAlerts] = [Role.Admin],
        [ReadAudit] = [Role.Admin],
        [ReadReports] = [Role.Operator, Role.Admin],
        [ManageReports] = [Role.Admin],
        [AskModel] = [Role.Operator, Role.Admin],
        [ManageModel] = [Role.Admin],
    };

    public static bool Can(this ClaimsPrincipal user, string capability) =>
        Grants[capability].Any(role => user.IsInRole(role.ToString()));
}
