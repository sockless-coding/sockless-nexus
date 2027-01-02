using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Software;

/// <summary>
/// What may keep the apps of a machine from being updated, and what a person can do about it. It repairs nothing. Accounts are in here,
/// so it is not for Viewers.
/// </summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListTroublesModel(NexusDbContext db, SoftwareChanger changer) : PageModel
{
    /// <param name="Title">What is wrong.</param>
    /// <param name="Meaning">Why that matters.</param>
    /// <param name="Steps">What to try, the gentlest first.</param>
    /// <param name="FindIt">The app to look up in the list of software. Null when that doesn't help.</param>
    public sealed record Help(string Title, string Meaning, string[] Steps, string? FindIt = null);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Source Source { get; private set; } = null!;
    public MachineSoftware? Machine { get; private set; }
    public List<(SoftwareTrouble Trouble, Help Help)> Troubles { get; private set; } = [];
    public bool CanCheck { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    /// <summary>Has the machine look again. It changes nothing, but it is an order all the same, so the same people may give it.</summary>
    public async Task<IActionResult> OnPostCheckAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            return Redirect($"/software/jobs/{(await changer.AskAsync(User, Id, WorkAction.Check, [], false, false, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == Id && s.Kind == SourceKind.Agent, ct) is not { } source)
            return false;
        Source = source;
        Machine = await db.Machines.AsNoTracking().FirstOrDefaultAsync(m => m.SourceId == Id, ct);
        Troubles = [.. (Machine?.Troubles ?? []).Select(t => (t, HelpFor(t)))];
        CanCheck = source.ChangesEnabled && User.Can(Capabilities.ChangeDevices) && await db.Agents.AnyAsync(a => a.SourceId == Id && a.KnowsCheck, ct);
        return true;
    }

    private const string Repair = "In Settings > Apps > Installed apps, open the menu of the app, choose Advanced options and press Repair. That keeps its data. Reset, next to it, deletes its data, which for a game can be its worlds or saves.";
    private const string AsUser = "Do this while signed in as the user who has the problem. Each user has their own apps from the Store, and repairing one for somebody else doesn't help.";

    public static Help HelpFor(SoftwareTrouble t) => t.Kind switch
    {
        TroubleKind.InstalledTwice => new($"{t.Subject} is installed twice", "Each copy gets its updates in its own way: one from the Store through the Store, another by itself or through winget. They can be in each other's way, and a shortcut may open the old one.",
        [
            "Choose which one to keep. The one from the Store needs no administrator to be updated.",
            $"Close the program, also next to the clock. Then remove the other copy in Settings > Apps > Installed apps, {(t.User is { } user ? $"signed in as {user}. That mostly needs no administrator" : "which needs an administrator for a program that everyone has")}.",
            "Removing an app deletes what it kept on this machine, such as downloads and, for a game, its worlds or saves. Save what matters first.",
            "Start the copy that stays, and look for updates again.",
        ], t.Subject),
        TroubleKind.OtherCopy => new($"Another copy is in the way of {t.Subject}", "Windows refused to install or update it, because a copy from elsewhere is installed already, for this user or for another one.",
            ["Look which copies there are, also for other users of this machine.", "Remove the copy that should not stay, signed in as the user who has it, and save its data first.", "Try the update again."], t.Subject),
        TroubleKind.Broken => new($"{t.Subject} is damaged", "Windows says that something is wrong with this app, and it may not start or update.", [AsUser, Repair, "When that doesn't help, save its data, remove it, and install it again from the Store."], t.Subject),
        TroubleKind.Failed => new($"{t.Subject} could not be installed or updated", $"{(IsShared(t.Subject) ? "This is no app, but a part of Windows that apps share. An app that needs a newer one can't be updated until this works. " : "")}Windows wrote this down in the last 14 days. It may have worked since then.", t.Code switch
        {
            "0x80073D02" => 
            [
                "Save your work and close the apps that are named above, also next to the clock. Sign out other users who have them open.",
                "Look for updates in the Store before opening any of them again, also not the Xbox app.",
                "Some run all the time. Gaming Services stop when an administrator runs this in PowerShell: Stop-Service GamingServices, GamingServicesNet. They start again with the machine.",
                "When it keeps failing, restart the machine, and do this before starting anything else.",
            ],
            "0x80070070" => ["The drive is full. Make room first.", "Then look for updates in the Store again."],
            "0x80073CFB" or "0x80073CF3" => ["It conflicts with a copy or a part that is installed already. Look whether another user of this machine has another version, and let them update it first.", "Update everything in the Store, because apps share parts.", AsUser, Repair],
            _ => [AsUser, "Look for updates in the Store, on the page with the downloads or library.", Repair, "Run wsreset.exe as that user. It empties the cache of the Store and deletes no apps.", "When nothing helps, save its data, remove it, and install it again from the Store."],
        }, t.Subject),
        TroubleKind.ServiceOff => new($"The service {t.Subject} is disabled", "Windows needs it to install or update apps. It doesn't have to run all the time, but it may not be disabled.",
            ["Find out who disabled it. Programs that promise to speed up Windows or stop its updates do that.", "As an administrator, open Services and set its startup type to Manual."]),
        TroubleKind.Policy => t.Subject switch
        {
            "BlockNonAdminUserInstall" => new("Users without administrator rights can't install apps", "A policy forbids it. Signing in as an administrator hides this problem, because it works there.", Allow("Prevent non-admin users from installing packaged Windows apps", "App Package Deployment")),
            "AutoDownload" => new("Apps from the Store are not updated by themselves", "A policy turned that off. Somebody has to update them by hand.", Allow("Turn off Automatic Download and Install of updates", "Store")),
            "RemoveWindowsStore" => new("The Store is turned off", "A policy forbids opening it.", Allow("Turn off the Store application", "Store")),
            "DisableStoreApps" => new("Apps from the Store are turned off", "A policy stops all of them.", Allow("Disable all apps from Microsoft Store", "Store")),
            _ => new($"The policy {t.Subject} is on", "It may keep apps from being updated.", []),
        },
        TroubleKind.NoGamingServices => new($"Gaming Services are missing or disabled, and {t.Subject} needs them", "Games from the Store and the Xbox app, and with them Minecraft, are installed and updated through Gaming Services. Without them an update can fail or start over and over.",
            ["Open the Xbox app. When something is missing, it offers to install it. An administrator may have to approve that.", "Or install Gaming Services from the Store.", "Restart the machine, and look for updates again."]),
        TroubleKind.NoStore => new("This user has no Microsoft Store", "Others on this machine do. Without it, their apps may not be updated.",
            ["Signed in as that user, run this in PowerShell, without administrator rights: Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.WindowsStore_8wekyb3d8bbwe"]),
        TroubleKind.DiskFull => new("The drive of Windows is almost full", "An update needs room for the old and the new version at the same time.", ["Make room, with Settings > System > Storage for a start."]),
        _ => new(t.Subject, "", []),
    };

    private static bool IsShared(string package) => ((string[])["Microsoft.VCLibs.", "Microsoft.UI.Xaml.", "Microsoft.WindowsAppRuntime.", "Microsoft.NET."]).Any(p => package.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static string[] Allow(string policy, string folder) =>
    [
        "When the machine belongs to an employer or a school, ask them. It is probably meant to be like that.",
        $"Otherwise, as an administrator, open the Group Policy editor and set \"{policy}\" to Not configured. It is under Computer Configuration > Administrative Templates > Windows Components > {folder}.",
    ];
}
