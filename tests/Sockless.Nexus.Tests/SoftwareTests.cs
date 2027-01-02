using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using DotNet.Testcontainers.Builders;
using ICSharpCode.SharpZipLib.BZip2;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Agent;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Features.Software;
using Sockless.Nexus.Integrations.Vulnerabilities;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Tests;

/// <summary>What the agent makes of package managers, and how its worker takes orders.</summary>
public sealed class SoftwareAgentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Versions_are_compared_as_debian_does()
    {
        string[] order = ["1.0~rc1-1", "1.0-1", "1.0-1+deb12u1", "1.0-1+deb12u10", "1.0.1-1", "1.0a-1", "1.0+b-1", "1.9-1", "1.10-1", "1:0.1-1"];
        string[] sorted = ["1.0~rc1-1", "1.0-1", "1.0-1+deb12u1", "1.0-1+deb12u10", "1.0a-1", "1.0+b-1", "1.0.1-1", "1.9-1", "1.10-1", "1:0.1-1"];
        Assert.Equal(sorted, order.Order(DebianVersion.Order));
        Assert.Equal(0, DebianVersion.Order.Compare("0:1.0-1", "1.00-1"));
        Assert.True(DebianVersion.Order.Compare("20261228123456789012345678901-1", "20261228123456789012345678902-1") < 0);
    }

    [Fact]
    public void The_simulation_of_apt_is_understood()
    {
        var changes = Apt.ParseSimulation("""
            Reading package lists...
            Remv old [1.0-1]
            Inst libssl3 [3.0.1-1] (3.0.2-1 Debian-Security:12/oldstable-security [amd64]) []
            Inst new-one (2.0-1 Debian:12.15/oldstable [all])
            Inst lib:i386 [1-1] (2-1 Debian:12.15/oldstable [i386])
            Conf libssl3 (3.0.2-1 Debian-Security:12/oldstable-security [amd64])
            """.ReplaceLineEndings("\n"));
        Assert.Equal([("lib:i386", "1-1", "2-1", false), ("libssl3", "3.0.1-1", "3.0.2-1", true), ("new-one", null, "2.0-1", false), ("old", "1.0-1", null, false)], changes.Select(c => (c.Id, c.From, c.To, c.IsSecurity)));
        Assert.Equal(["linux", "linux", "linux-hwe-6.8", "openssl"], new[] { "linux-signed-amd64", "linux-signed", "linux-signed-hwe-6.8", "openssl" }.Select(Apt.SourceOf));
    }

    [Fact]
    public void The_tables_of_winget_are_understood()
    {
        var packages = WindowsSoftware.ParseWinget("""
               - 
            Name                      Id                Version         Available
            ----------------------------------------------------------------------
            7-Zip 26.02 (x64)         7zip.7zip         26.02           26.06
            Example.js Tool 2         Example.Tool      1.0
            Odd                       Example.Odd       < 7.2.5 (517)   7.3.0 (556)
            No version                Example.None      Unknown         1.1
            4 upgrades available.
            2 package(s) have version numbers that cannot be determined. Use --include-unknown to see all results.
            """);
        Assert.Equal([new("7zip.7zip", "7-Zip 26.02 (x64)", "26.02", "26.06"), new("Example.Tool", "Example.js Tool 2", "1.0", null), new("Example.Odd", "Odd", "< 7.2.5 (517)", "7.3.0 (556)"), new("Example.None", "No version", "Unknown", "1.1")], packages);
        Assert.Equal(("Example Tool", "1.2.3"), WindowsSoftware.ParseShow("  \\ \r\r\nGefunden Example Tool [Example.Tool]\r\nVersion: 1.2.3\r\nHerausgeber: Example\r\n", "Example.Tool"));
        Assert.Null(WindowsSoftware.ParseShow("No package found matching input criteria.", "Example.Tool"));
    }

    [Fact]
    public void Winget_gets_the_folders_of_the_packages_it_needs()
    {
        var apps = Directory.CreateTempSubdirectory("nexus-apps-").FullName;
        try
        {
            string Add(string name) => Directory.CreateDirectory(Path.Combine(apps, name)).FullName;
            var folder = Add("Microsoft.DesktopAppInstaller_1.30.0.0_x64__8wekyb3d8bbwe");
            File.WriteAllText(Path.Combine(folder, "AppxManifest.xml"), """
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Dependencies>
                <TargetDeviceFamily Name="Windows.Desktop" /><PackageDependency Name="Example.Libs.140.00" /><PackageDependency Name="Example.Libs.140.00.Desktop" />
                <PackageDependency Name="Example.Missing" /><PackageDependency Name="..\*" /></Dependencies></Package>
                """);
            var libs = Add("Example.Libs.140.00_14.0.1.0_x64__8wekyb3d8bbwe");
            Add("Example.Libs.140.00.Desktop_14.0.9.0_x64__8wekyb3d8bbwe");
            var newest = Add("Example.Libs.140.00.Desktop_14.0.10.0_x64__8wekyb3d8bbwe");
            Add("Example.Libs.140.00.Desktop_14.0.11.0_x86__8wekyb3d8bbwe");
            Assert.Equal([libs, newest], WindowsSoftware.PartsOf(Path.Combine(folder, "winget.exe")));
            Assert.Empty(WindowsSoftware.PartsOf(Path.Combine(folder, "other.exe")));
            Assert.Empty(WindowsSoftware.PartsOf(Path.Combine(libs, "winget.exe"))); // no manifest
        }
        finally
        {
            Directory.Delete(apps, recursive: true);
        }
    }

    [Fact]
    public void Windows_gets_its_updates_without_winget()
    {
        var windows = new WindowsSoftware((_, _) => new(0, "", ""));
        var order = new WorkOrder(Guid.NewGuid(), WorkStep.Plan, WorkAction.UpdateAll);
        var found = new FoundOnWindows(DateTimeOffset.UtcNow, [new("1", "Update", "KB1", true)], [], null, "winget is broken.");
        Assert.Equal("1", windows.Plan(order, found).Single().Id);
        Assert.Contains("winget is broken", Assert.Throws<AgentException>(() => windows.Plan(order, found with { Updates = [] })).Message);
        Assert.Empty(windows.Plan(order, found with { Updates = [], PackagesProblem = null })); // no winget at all: nothing to do, and nothing wrong
        Assert.Empty(windows.Plan(order with { SecurityOnly = true }, found with { Updates = [] }));
        Assert.Contains("winget is broken", Assert.Throws<AgentException>(() => windows.Plan(order with { Action = WorkAction.Update, Targets = [new("A.B", SoftwareForm.Application)] }, found)).Message);
        Assert.Throws<AgentException>(() => windows.Plan(order, found with { Problem = "Windows Update is broken." }));
    }

    [Fact]
    public void Programs_of_a_user_stay_known_while_they_are_signed_out()
    {
        static UserPrograms User(string sid, string version) => new(sid, $"PC\\{sid}", [new("Key", "Program", version)]);
        var merged = WindowsSoftware.Merge([User("b", "2")], [User("a", "1"), User("b", "1"), User("gone", "1")], ["a", "b"]);
        Assert.Equal([("a", "1"), ("b", "2")], merged.Select(u => (u.Sid, u.Programs.Single().Version)));
        Assert.Empty(WindowsSoftware.Merge([new("a", "PC\\a", [])], [User("a", "1")], ["a"]).Single().Programs); // signed in, and removed it
        Assert.False(WindowsSoftware.Merge([], [User("a", "1") with { IsSignedIn = true }], ["a"]).Single().IsSignedIn);
    }

    [Fact]
    public void Store_apps_and_programs_of_a_user_are_only_updated_when_they_are_named()
    {
        var anna = WindowsSoftware.WithPackages(new("S-1", "PC\\anna", [new("Chat", "Chat program", "1.0"), new("Own", "Own tool", "1.0")], IsSignedIn: true), [new("Example.Chat", "Chat program", "1.0", "1.1"), new("Example.Packaged", "Packaged app", "1", "2")]);
        Assert.Equal([("Example.Chat", "1.1"), (null, null)], anna.Programs.Select(p => (p.Package, p.Available)));
        var found = new FoundOnWindows(DateTimeOffset.UtcNow, [], [new("Example.All", "For all", "1", "2")], null, StoreApps: [new("Example.App_abcdefghjkmnp", "Store app", "1.0.0.0")], Users: [anna, anna with { Sid = "S-2", Account = "PC\\bert", IsSignedIn = false }]);
        var windows = new WindowsSoftware((_, _) => new(0, "", ""));
        var order = new WorkOrder(Guid.NewGuid(), WorkStep.Plan, WorkAction.UpdateAll);
        Assert.Equal(["Example.All"], windows.Plan(order, found).Select(c => c.Id));

        WorkTarget app = new("Example.App_abcdefghjkmnp", SoftwareForm.StoreApp), chat = new("S-1|Chat", SoftwareForm.UserApplication);
        order = order with { Action = WorkAction.Update, Targets = [app, chat] };
        Assert.Equal([new(app.Id, "Store app", app.Form, "1.0.0.0", PlannedChange.NewestInStore), new(chat.Id, "Chat program", chat.Form, "1.0", "1.1") { User = "PC\\anna" }], windows.Plan(order, found));
        string Refused(WorkOrder asked) => Assert.Throws<AgentException>(() => windows.Plan(asked, found)).Message;
        Assert.Contains("while PC\\bert is signed in", Refused(order with { Targets = [new("S-2|Chat", SoftwareForm.UserApplication)] }));
        Assert.Contains("no update for Own tool", Refused(order with { Targets = [new("S-1|Own", SoftwareForm.UserApplication)] }));
        Assert.Contains("not installed any more", Refused(order with { Targets = [new("S-3|Chat", SoftwareForm.UserApplication)] }));
        Assert.Contains("doesn't have that app", Refused(order with { Action = WorkAction.Remove, Targets = [app] })); // for nobody in particular
    }

    [Fact]
    public void An_app_or_a_program_is_removed_for_one_user()
    {
        const string app = "Example.App_abcdefghjkmnp", anna = "S-1-5-21-1-1001", bert = "S-1-5-21-1-1002";
        var facts = new TroubleFacts([new(app, [anna, bert, "S-1-5-21-1-501"], CanRemove: true), new("Example.Fixed_abcdefghjkmnp", [anna]), new("Microsoft.WindowsStore_8wekyb3d8bbwe", [anna], CanRemove: true)], [], [], [], [], null, null, []);
        var apps = WindowsTroubles.WithOwners([new(app, "Store app", "1.0"), new("Example.Fixed_abcdefghjkmnp", "Part of Windows", "1"), new("Microsoft.WindowsStore_8wekyb3d8bbwe", "Microsoft Store", "1")], facts, s => $"PC\\{s[^4..]}");
        Assert.Equal([new(anna, "PC\\1001"), new(bert, "PC\\1002")], apps[0].Owners!);
        Assert.Null(apps[1].Owners);
        Assert.Null(apps[2].Owners); // without it, nobody gets anything back
        Assert.Null(WindowsTroubles.WithOwners(apps, null, s => s)[0].Owners);

        var found = new FoundOnWindows(DateTimeOffset.UtcNow, [], [], null, StoreApps: apps, Users: [new(anna, "PC\\anna", [new("Chat", "Chat", "1.0", "Example.Chat"), new("Own", "Own tool", "1.0")], IsSignedIn: true), new(bert, "PC\\bert", [new("Chat", "Chat", "1.0", "Example.Chat")])]);
        var windows = new WindowsSoftware((_, _) => new(0, "", ""));
        var order = new WorkOrder(Guid.NewGuid(), WorkStep.Plan, WorkAction.Remove);
        WorkTarget store = new(SoftwareOwner.IdOf(bert, app), SoftwareForm.StoreApp), chat = new($"{anna}|Chat", SoftwareForm.UserApplication);
        Assert.Equal([new(chat.Id, "Chat", chat.Form, "1.0", null) { User = "PC\\anna" }, new(store.Id, "Store app", store.Form, "1.0", null) { User = "PC\\1002" }], windows.Plan(order with { Targets = [store, chat] }, found));
        string Refused(WorkTarget target) => Assert.Throws<AgentException>(() => windows.Plan(order with { Targets = [target] }, found)).Message;
        Assert.Contains("doesn't have that app", Refused(new(SoftwareOwner.IdOf("S-1-5-21-1-1003", app), SoftwareForm.StoreApp)));
        Assert.Contains("only be removed while PC\\bert is signed in", Refused(new($"{bert}|Chat", SoftwareForm.UserApplication)));
        Assert.Contains("winget doesn't know Own tool", Refused(new($"{anna}|Own", SoftwareForm.UserApplication)));
        Assert.Contains("can't be removed", Refused(new("x", SoftwareForm.SystemUpdate)));
    }

    [Fact]
    public void A_web_app_is_not_taken_for_the_program_with_the_same_name()
    {
        Assert.True(WindowsSoftware.IsWebApp("\"C:\\Program Files\\Browser\\browser.exe\" --profile-directory=Default --uninstall-app-id=abcdefghijklmnopabcdefghijklmnop"));
        Assert.False(WindowsSoftware.IsWebApp("\"C:\\Program Files\\Browser\\setup.exe\" --uninstall"));
        Assert.False(WindowsSoftware.IsWebApp(null));

        var user = WindowsSoftware.WithPackages(new("S-1-5-21-1", "PC\\anna", [new("abc", "Music", "1.0", IsWebApp: true), new("Music", "Music", "1.2"), new("One", "Twin", "1"), new("Two", "Twin", "2")], IsSignedIn: true),
            [new("Example.Music", "Music", "1.2", "1.3"), new("Example.Twin", "Twin", "2", "3")]);
        Assert.Equal([(null, "1.0"), ("Example.Music", "1.2"), (null, "1"), ("Example.Twin", "2")], user.Programs.Select(p => (p.Package, p.Version)));
        // The twins are two programs. The web app is no second copy.
        Assert.Equal("Twin", Assert.Single(WindowsTroubles.Find(new([], [], [], [], [], null, null, []), [], [], [user], s => s)).Subject);
    }

    [Fact]
    public void The_apps_that_are_in_the_way_of_an_update_are_named()
    {
        const string shared = "Microsoft.VCLibs.140.00.UWPDesktop_14.0.33728.0_x64__8wekyb3d8bbwe";
        List<SoftwareTrouble> Find(params string[] users) => WindowsTroubles.Find(new([new("MICROSOFT.MINECRAFTUWP_8wekyb3d8bbwe", ["S-1-5-21-1-1001"])], [], [new(404, shared, unchecked((int)0x80073D02), DateTimeOffset.UtcNow, [.. users])], [], [], null, true, []),
            [], [new("Microsoft.GamingApp_8wekyb3d8bbwe", "Xbox", "1")], [], s => s);
        var found = Find("Microsoft.GamingApp_2701.1.48.0_x64__8wekyb3d8bbwe", "Example.Other_1.0_x64__abcdefghjkmnp");
        var failed = found.Single(t => t.Kind == TroubleKind.Failed);
        Assert.Equal(("Microsoft.VCLibs.140.00.UWPDesktop", "In use by Xbox, Example.Other"), (failed.Subject, failed.Detail));
        Assert.Contains("apps share", ListTroublesModel.HelpFor(failed).Meaning);
        Assert.Contains(found, t => t.Kind == TroubleKind.NoGamingServices); // also when Windows writes its name in capitals
        var many = Find([.. Enumerable.Range(10, 40).Select(i => $"Example.Another{i}_1.0_x64__abcdefghjkmnp")]).Single(t => t.Kind == TroubleKind.Failed).Detail!;
        Assert.EndsWith(" more", many);
        Assert.True(many.Length <= 200);
    }

    [Fact]
    public void What_keeps_apps_from_being_updated_is_found()
    {
        const string music = "SpotifyAB.SpotifyMusic_zpdnekdrzrea0", launcher = "Microsoft.4297127D64EC6_8wekyb3d8bbwe", store = "Microsoft.WindowsStore_8wekyb3d8bbwe", anna = "S-1-5-21-1-1001", bert = "S-1-5-21-1-1002";
        List<StoreApp> apps = [new(music, "Spotify Music", "1.2.0.0"), new(launcher, "Minecraft Launcher", "2.0")];
        List<UserPrograms> users = [new(anna, "PC\\anna", [new("Spotify", "Spotify", "1.1"), new("Chat", "Chat", "3")]), new(bert, "PC\\bert", [new("Spotify", "Spotify", "1.0"), new("Chat", "Chat", "3")])];
        var inUse = unchecked((int)0x80073D02);
        var at = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var facts = new TroubleFacts([new(music, [anna]), new(launcher, [anna]), new(store, [bert, "S-1-5-21-1-501"])], [new(launcher, "Modified, NeedsRemediation")],
            [new(404, "Microsoft.4297127D64EC6_2.1.0.0_neutral_~_8wekyb3d8bbwe", inUse, at), new(404, "Microsoft.4297127D64EC6_2.1.0.0_x64__8wekyb3d8bbwe", inUse, at.AddHours(1)), new(404, music, unchecked((int)0x80073D06), at), new(407, "Example.Other", null, at)],
            ["wuauserv"], ["BlockNonAdminUserInstall"], 2.5, true, []);
        var found = WindowsTroubles.Find(facts, [("Chat", "2")], apps, users, sid => $"name of {sid}");

        // The copy of bert is his only one: the app from the Store is that of anna.
        Assert.Equal([("Spotify Music", "PC\\anna"), ("Chat", "PC\\anna"), ("Chat", "PC\\bert")], found.Where(t => t.Kind == TroubleKind.InstalledTwice).Select(t => (t.Subject, t.User!)));
        var failed = Assert.Single(found, t => t.Kind == TroubleKind.Failed); // one that lost from a newer version is no problem
        Assert.Equal(("Minecraft Launcher", "0x80073D02", 2, at.AddHours(1)), (failed.Subject, failed.Code, failed.Times, failed.LastAt));
        Assert.Equal(["Minecraft Launcher", "Example.Other", "wuauserv", "BlockNonAdminUserInstall", "Minecraft Launcher", $"name of {anna}", "2.5 GB free"],
            new[] { TroubleKind.Broken, TroubleKind.OtherCopy, TroubleKind.ServiceOff, TroubleKind.Policy, TroubleKind.NoGamingServices }.Select(k => found.Single(t => t.Kind == k).Subject)
                .Append(found.Single(t => t.Kind == TroubleKind.NoStore).User).Append(found.Single(t => t.Kind == TroubleKind.DiskFull).Detail));
        Assert.Empty(WindowsTroubles.Find(new([], [], [], [], [], null, null, ["Nothing could be read."]), [], apps, [], s => s)); // what isn't known is no problem
    }

    [Theory]
    [InlineData("Example.Python", "Python 3.12", "Python 3.12.4 (64-bit)", true)]
    [InlineData("Example.Python", "Python 3.12", "Python 3.11.9 (64-bit)", false)]
    [InlineData("Example.Python", "Python 3.12", "Python Launcher", false)]
    [InlineData("Example.Chat", "Chat", "Chat 2.1.0 (x64)", true)]
    [InlineData("Example.Panel", "Example Control Panel", "Example", false)]
    [InlineData("Example.Git", "Git", "Git", false)]
    public void The_same_program_is_recognised_by_its_name(string package, string app, string program, bool isSame) => Assert.Equal(isSame, WindowsTroubles.IsSame(new($"{package}_abcdefghjkmnp", app, "1"), program));

    [Fact]
    public void What_the_store_says_about_an_update_is_passed_on()
    {
        var windows = new WindowsSoftware((_, _) => new(0, "", ""));
        List<PlannedChange> apps = [.. new[] { "Done", "Same", "Busy", "Lost" }.Select(n => new PlannedChange(n, n, SoftwareForm.StoreApp, "1", PlannedChange.NewestInStore))];
        Assert.Equal(["Busy: It is in use.", "Lost: The Store didn't say what became of it."], windows.TakeStore(apps, [new("Done", "Completed", null), new("Same", "Nothing", null), new("Busy", "Error", "It is in use. ")]));
        Assert.Contains("nothing newer: Same", windows.LeftOut(new(Guid.NewGuid(), WorkStep.Apply, WorkAction.Update)));
        Assert.False(windows.IsDone(apps[2]));
    }

    [Fact]
    public void A_script_runs_with_another_token_and_without_a_window()
    {
        if (OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess) // as an administrator it has to refuse
            RunWithToken();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RunWithToken()
    {
        // The token of this process itself: only SYSTEM can have that of somebody else.
        using var token = System.Security.Principal.WindowsIdentity.GetCurrent().AccessToken;
        List<string> said = [];
        var result = UserSession.RunAs(token, "$ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false; $a = [Console]::In.ReadToEnd() | ConvertFrom-Json; Write-Output \"$($a.Id) é\"; [Console]::Error.WriteLine('wrong'); exit 7", """{"Id":"A.B"}""", TimeSpan.FromMinutes(1), said.Add);
        Assert.Equal(7, result.Code);
        Assert.Equal(["A.B é", "wrong"], said.Order());
        Assert.Contains("didn't end", Assert.Throws<AgentException>(() => UserSession.RunAs(token, "Start-Sleep 8", "", TimeSpan.FromSeconds(1), null)).Message);
    }

    [Fact]
    public void Apps_from_the_store_get_the_name_that_people_know()
    {
        var folder = Directory.CreateTempSubdirectory("nexus-store-").FullName;
        try
        {
            StorePackage App(string name, string? shown, string version = "1.0.0.0")
            {
                var at = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
                if (shown is not null)
                    File.WriteAllText(Path.Combine(at, "AppxManifest.xml"), $"""<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Properties><DisplayName>{shown}</DisplayName></Properties></Package>""");
                return new($"{name}_abc", name, version, at);
            }
            List<string> asked = [];
            var apps = WindowsSoftware.StoreApps([App("A.Plain", "Plain app"), App("B.Key", "ms-resource:AppName"), App("C.Path", "ms-resource:/Texts/Name"), App("D.Whole", "ms-resource://D.Whole/Texts/Name"),
                App("E.Unknown", "ms-resource:Gone"), App("F.None", null), new("G_abc", "G", "1.0", null), App("H.Two", "Two", "1.9.0.0"), App("H.Two", "Two", "1.10.0.0")], address =>
            {
                asked.Add(address[(address.IndexOf('?') + 1)..]);
                return address.Contains("Gone") ? null : "From resources";
            });
            Assert.Equal(["Plain app", "From resources", "From resources", "From resources", "E.Unknown", "F.None", "G", "Two"], apps.Select(a => a.Name));
            Assert.Equal(["ms-resource://B.Key/Resources/AppName}", "ms-resource://C.Path/Texts/Name}", "ms-resource://D.Whole/Texts/Name}", "ms-resource://E.Unknown/Resources/Gone}"], asked.Order());
            Assert.Equal(new("H.Two_abc", "Two", "1.10.0.0"), apps[^1]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task What_a_program_says_is_passed_on_line_by_line()
    {
        List<string> said = [];
        const string text = "Get:1 one\r\n  10%\r  50%\rdone\r\n\n-\nlast";
        Assert.Equal(text, await Tool.ReadAsync(new StringReader(text), said.Add));
        Assert.Equal(["Get:1 one", "done", "last"], said);

        // It keeps what could not be sent, and leaves out what must not leave the machine.
        List<string> arrived = [];
        var tries = 0;
        await using (var progress = new Progress(lines =>
        {
            if (Interlocked.Increment(ref tries) == 1)
                throw new AgentException("Nexus restarts.");
            arrived.AddRange(lines);
            return Task.FromResult(true);
        }))
        {
            progress.Say("Get:1 https://user:secret@example.com/debian");
            while (Volatile.Read(ref tries) == 0)
                await Task.Delay(20, Ct);
            progress.Say("two");
        }
        Assert.Equal(["Get:1 https://example.com/debian", "two"], arrived);
    }

    private sealed class FakeManager : ISoftwareManager
    {
        public List<PlannedChange> Planned { get; set; } = [new("a", "a", SoftwareForm.Package, "1", "2"), new("b", "b", SoftwareForm.Package, null, "1")];
        public List<string> Log { get; } = [];
        public string? Trouble { get; set; }
        public HashSet<string> NotDone { get; } = [];
        public SoftwareReport Read(List<string> notes) => new();
        public void Refresh() => Log.Add("refresh");
        public List<PlannedChange> Plan(WorkOrder order) => Planned;
        public string? Apply(WorkOrder order, List<PlannedChange> changes)
        {
            Log.Add("apply");
            return Trouble;
        }
        public bool IsDone(PlannedChange change) => !NotDone.Contains(change.Id);
        public bool RestartNeeded() => true;
        public void Restart() => Log.Add("restart");
        public void ShutDown() => Log.Add("shut down");
    }

    [Fact]
    public void Looking_again_only_reads()
    {
        var manager = new FakeManager();
        foreach (var step in Enum.GetValues<WorkStep>())
        {
            var result = Worker.Do(manager, new(Guid.NewGuid(), step, WorkAction.Check), _ => manager.Log.Add("remember"));
            Assert.Equal((WorkOutcome.Planned, 0), (result.Outcome, result.Changes.Count));
        }
        Assert.Equal(["refresh", "refresh"], manager.Log);
    }

    [Fact]
    public void The_worker_only_does_what_was_previewed()
    {
        var manager = new FakeManager();
        List<WorkResult> remembered = [];
        WorkResult Do(WorkOrder order) => Worker.Do(manager, order, r => { manager.Log.Add("remember"); remembered.Add(r); });
        var order = new WorkOrder(Guid.NewGuid(), WorkStep.Plan, WorkAction.UpdateAll);

        var plan = Do(order);
        Assert.Equal((WorkOutcome.Planned, 2), (plan.Outcome, plan.Changes.Count));
        Assert.Equal(["refresh"], manager.Log);

        var apply = order with { Step = WorkStep.Apply, Expected = plan.Changes };
        foreach (var other in new[] { plan.Changes[..1], [.. plan.Changes, new("c", "c", SoftwareForm.Package, "1", null)], [plan.Changes[0] with { To = "3" }, plan.Changes[1]] })
        {
            manager.Planned = other;
            Assert.Equal(WorkOutcome.Refused, Do(apply).Outcome);
        }
        manager.Planned = plan.Changes;
        Assert.Equal(WorkOutcome.Refused, Do(apply with { Until = DateTimeOffset.UtcNow.AddMinutes(-1) }).Outcome);
        Assert.Equal(["refresh"], manager.Log); // nothing was applied, or looked up again

        var done = Do(apply);
        Assert.Equal((WorkOutcome.Applied, false), (done.Outcome, done.Restarting)); // nobody allowed a restart
        Assert.Equal(["refresh", "remember", "apply"], manager.Log); // what a power cut would leave is written down first
        Assert.Equal(WorkOutcome.Unknown, remembered.Single().Outcome);
        Assert.True(Do(apply with { MayRestart = true }).Restarting);

        manager.NotDone.Add("b");
        var part = Do(apply with { MayRestart = true });
        Assert.Equal((WorkOutcome.Partial, "a", false), (part.Outcome, part.Changes.Single().Id, part.Restarting));
    }

    [Fact]
    public void The_worker_shuts_down_only_after_nexus_heard_it()
    {
        var manager = new FakeManager();
        var order = new WorkOrder(Guid.NewGuid(), WorkStep.Plan, WorkAction.ShutDown);
        var plan = Worker.Do(manager, order, _ => { });
        Assert.Equal((WorkOutcome.Planned, false, "off"), (plan.Outcome, plan.ShuttingDown, plan.Changes.Single().To));
        var done = Worker.Do(manager, order with { Step = WorkStep.Apply, Expected = plan.Changes }, _ => { });
        Assert.Equal((WorkOutcome.Applied, true, false), (done.Outcome, done.ShuttingDown, done.Restarting));
        Assert.Empty(manager.Log);

        // It couldn't tell Nexus. The next one that runs, maybe after somebody turned the machine on again, must not make up for it.
        var late = Worker.AfterBreak(done)!;
        Assert.Equal((order.Id, WorkOutcome.Refused, false), (late.Id, late.Outcome, late.ShuttingDown));
        Assert.Same(plan, Worker.AfterBreak(plan));
        Assert.Null(Worker.AfterBreak(null));
    }

    [Fact]
    public void Only_a_device_in_a_network_of_the_machine_is_woken()
    {
        var packet = Waker.Packet([0, 0, 0x5e, 0, 0x53, 1]);
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(255, b));
        Assert.All(packet[6..].Chunk(6), part => Assert.Equal([0, 0, 0x5e, 0, 0x53, 1], part));
        Assert.Equal(["192.0.2.255", "198.51.103.255", "192.0.2.127"], new[] { "192.0.2.0/24", "198.51.100.0/22", "192.0.2.0/25" }.Select(n => Waker.Everybody(IPNetwork.Parse(n)).ToString()));

        foreach (var (mac, network) in new[] { ("00:00:5e:00:53:01", "198.51.100.0/24"), ("00:00:5e:00:53", "192.0.2.0/24"), ("ff:ff:ff:ff:ff:ff", "192.0.2.0/24"), ("$(id)", "192.0.2.0/24") })
            Assert.Throws<AgentException>(() => Waker.Wake(new(mac, network), ["192.0.2.0/24"]));
        foreach (var order in new[] { new WorkOrder(Guid.NewGuid(), WorkStep.Apply, WorkAction.Wake), new(Guid.NewGuid(), WorkStep.Apply, WorkAction.Wake) { Wake = new("00:00:5e:00:53:01", "203.0.113.0/24") } })
            Assert.Equal(WorkOutcome.Refused, Worker.Do(new FakeManager(), order, _ => { }).Outcome);
    }

    [Fact]
    public void Without_a_person_nothing_is_removed()
    {
        var manager = new FakeManager { Planned = [new("a", "a", SoftwareForm.Package, "1", null), new("b", "b", SoftwareForm.Package, "1", "2")] };
        var result = Worker.Do(manager, new(Guid.NewGuid(), WorkStep.Apply, WorkAction.UpdateAll), _ => { });
        Assert.Equal(WorkOutcome.Refused, result.Outcome);
        Assert.Contains("remove a", result.Message);
        Assert.Equal(["refresh"], manager.Log);
    }

    /// <summary>An older image, so that there is something to update. Everything happens inside a container that is thrown away.</summary>
    [Fact]
    public async Task Apt_does_what_it_said_on_a_real_debian()
    {
        await using var debian = new ContainerBuilder("debian:12.5").WithEntrypoint("sleep", "infinity").Build();
        await debian.StartAsync(Ct);
        var root = Directory.CreateTempSubdirectory("nexus-apt-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "etc"));
        await File.WriteAllTextAsync(Path.Combine(root, "etc/os-release"), "ID=debian\nVERSION_CODENAME=bookworm\n", Ct);
        var apt = new Apt((program, arguments) =>
        {
            var result = debian.ExecAsync(["env", "LC_ALL=C.UTF-8", "DEBIAN_FRONTEND=noninteractive", program, .. arguments], Ct).GetAwaiter().GetResult();
            return new((int)(result.ExitCode ?? -1), result.Stdout, result.Stderr);
        }, root);
        WorkResult Do(WorkAction action, string? name = null, List<PlannedChange>? expected = null, bool securityOnly = false) => Worker.Do(apt, new(Guid.NewGuid(), expected is null ? WorkStep.Plan : WorkStep.Apply, action)
        {
            Targets = name is null ? [] : [new(name, SoftwareForm.Package)], Expected = expected, SecurityOnly = securityOnly,
        }, _ => { });

        var plan = Do(WorkAction.Install, "hello");
        Assert.True(plan.Outcome == WorkOutcome.Planned, plan.Message);
        Assert.Equal(("hello", null), (plan.Changes.Single().Id, plan.Changes.Single().From));
        List<string> notes = [];
        var software = apt.Read(notes);
        Assert.Empty(notes);
        Assert.Equal(("debian", "bookworm"), (software.System, software.Release));
        Assert.True(software.Items.Count > 50);
        Assert.Contains(software.Items, i => i is { IsSecurity: true, Available: not null });
        Assert.Equal("glibc", software.Items.Single(i => i.Id == "libc6").Source);
        Assert.DoesNotContain(software.Items, i => i.Id == "hello"); // a preview changes nothing

        var installed = Do(WorkAction.Install, "hello", plan.Changes);
        Assert.True(installed.Outcome == WorkOutcome.Applied, installed.Message);
        Assert.Contains(apt.Read([]).Items, i => i.Id == "hello");
        Assert.Equal(WorkOutcome.Refused, Do(WorkAction.Install, "hello", plan.Changes).Outcome); // it is there already, so the preview is wrong

        var removal = Do(WorkAction.Remove, "hello");
        Assert.Null(removal.Changes.Single().To);
        Assert.Equal(WorkOutcome.Applied, Do(WorkAction.Remove, "hello", removal.Changes).Outcome);
        Assert.DoesNotContain(apt.Read([]).Items, i => i.Id == "hello");

        // Names that would be patterns, options or something else for apt.
        foreach (var odd in new[] { "hell.", "-y", "hello-", "hello=1", "h*", "hello;id", "../x", "no-such-package-here" })
            Assert.Equal((odd, WorkOutcome.Refused), (odd, Do(WorkAction.Install, odd).Outcome));
        Assert.Equal(WorkOutcome.Refused, Do(WorkAction.Remove, "hello").Outcome);

        var (all, security) = (Do(WorkAction.UpdateAll).Changes, Do(WorkAction.UpdateAll, securityOnly: true).Changes);
        Assert.InRange(security.Count, 1, all.Count);
        var one = security.First(c => c.IsSecurity).Id;
        var update = Do(WorkAction.Update, one);
        Assert.Equal(WorkOutcome.Applied, Do(WorkAction.Update, one, update.Changes).Outcome);
        Assert.Null(apt.Read([]).Items.Single(i => i.Id == one).Available);
        Directory.Delete(root, recursive: true);
    }
}

/// <summary>The lists of vulnerabilities, and what is compared with them. All of them are made up, in the form of the real ones.</summary>
public sealed class VulnerabilityTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    /// <summary>Gives a few bytes at a time, as a network does.</summary>
    private sealed class Slow(byte[] all) : MemoryStream(all)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => base.ReadAsync(buffer[..Math.Min(7, buffer.Length)], ct);
    }

    [Fact]
    public async Task The_list_of_debian_is_read()
    {
        const string json = """
            {"openssl":{
              "CVE-2026-0001":{"description":"Solved \u00e9","debianbug":1,"scope":"local","releases":{"bookworm":{"status":"resolved","repositories":{"bookworm":"3.0.1-1"},"fixed_version":"3.0.2-1","urgency":"high"},"trixie":{"status":"open","urgency":"low"}}},
              "CVE-2026-0002":{"releases":{"bookworm":{"status":"open","repositories":{},"urgency":"not yet assigned","nodsa":"Minor","nodsa_reason":""}}},
              "CVE-2026-0003":{"releases":{"bookworm":{"status":"resolved","fixed_version":"0","urgency":"low"}}},
              "CVE-2026-0004":{"releases":{"bookworm":{"status":"open","urgency":"unimportant"}}},
              "CVE-2026-0005":{"releases":{"trixie":{"status":"open","urgency":"low"}}},
              "TEMP-0000000-ABCDEF":{"releases":{"bookworm":{"status":"open","urgency":"low"}}}},
             "other":{"CVE-2026-0006":{"releases":{"bookworm":{"status":"open","urgency":"low"}}}}}
            """;
        var found = await VulnerabilityLists.ReadDebianAsync(new Slow(Encoding.UTF8.GetBytes(json)), "debian:bookworm", "bookworm", new HashSet<string> { "openssl" }, Ct);
        Assert.Equal([("CVE-2026-0001", "3.0.2-1", Severity.High, "Solved é"), ("CVE-2026-0002", null, Severity.Unknown, "")], found.Select(v => (v.Cve, v.Fixed, v.Severity, v.Summary)));
    }

    [Fact]
    public void The_list_of_ubuntu_is_read()
    {
        const string xml = """
            <oval_definitions xmlns="http://oval.mitre.org/XMLSchema/oval-definitions-5"><definitions>
              <definition id="def:1" class="patch"><metadata><title>USN-1-1 -- OpenSSL vulnerability</title><advisory><cve priority="medium" href="x">CVE-2026-0001</cve><cve priority="high">CVE-2026-0002</cve></advisory></metadata>
                <criteria><criterion test_ref="tst:1" comment="openssl source package in noble, is affected and has been fixed (note: '3.0.13-0ubuntu3.1')." /></criteria></definition>
              <definition id="def:2" class="patch"><metadata><title>USN-2-1 -- Linux kernel vulnerabilities</title><advisory><cve priority="low">CVE-2026-0003</cve></advisory></metadata>
                <criteria><criterion test_ref="tst:2" comment="Is kernel 'linux' running?" /><criterion test_ref="tst:3" comment="'linux' kernel in noble was vulnerable but has been fixed (note: '6.8.0-35.35')." /></criteria></definition>
            </definitions><tests><d:dpkginfo_test xmlns:d="l" id="tst:1"><d:object object_ref="obj:1" /><d:state state_ref="ste:1" /></d:dpkginfo_test></tests>
            <objects><d:dpkginfo_object xmlns:d="l" id="obj:1"><d:name var_ref="var:1" var_check="at least one" /></d:dpkginfo_object></objects>
            <variables><constant_variable id="var:1"><value>libssl3t64</value><value>openssl</value></constant_variable></variables></oval_definitions>
            """;
        using var packed = new MemoryStream();
        using (var writer = new BZip2OutputStream(packed) { IsStreamOwner = false })
            writer.Write(Encoding.UTF8.GetBytes(xml));
        packed.Position = 0;
        var found = VulnerabilityLists.ReadUbuntu(new BZip2InputStream(packed), "ubuntu:noble", new HashSet<string> { "libssl3t64", "source:linux" });
        Assert.Equal([("CVE-2026-0001", "libssl3t64", "3.0.13-0ubuntu3.1", Severity.Medium), ("CVE-2026-0002", "libssl3t64", "3.0.13-0ubuntu3.1", Severity.High), ("CVE-2026-0003", "source:linux", "6.8.0-35.35", Severity.Low)],
            found.Select(v => (v.Cve, v.Package, v.Fixed, v.Severity)).Order());
    }

    [Fact]
    public async Task The_list_of_microsoft_is_read_by_build()
    {
        const string json = """
            {"ProductTree":{"FullProductName":[{"ProductID":"1","Value":"Windows 11 Version 24H2 for x64-based Systems"},{"ProductID":"2","Value":"Windows Server 2025"},{"ProductID":"3","Value":"Microsoft .NET Framework 3.5 on Windows 11"}]},
             "Vulnerability":[{"CVE":"CVE-2026-0001","Title":{"Value":"Example"},"CVSSScoreSets":[{"BaseScore":8.2}],"Remediations":[
               {"FixedBuild":"10.0.26100.4000","ProductID":["1"]},{"FixedBuild":"10.0.26100.33000","ProductID":["2"]},{"FixedBuild":"10.0.26100.1","ProductID":["3"]},{"FixedBuild":"4.8.1","ProductID":["1"]},{"ProductID":["1"]}]}]}
            """;
        var packages = new HashSet<string> { "client:26100", "server:26100" };
        var found = await VulnerabilityLists.ReadMonthAsync(Text(json), "windows", packages, Ct);
        Assert.Equal([("client:26100", "4000", Severity.High), ("server:26100", "33000", Severity.High)], found.Select(v => (v.Package, v.Fixed, v.Severity)));

        List<Finding> Match(string release, bool isServer = false)
        {
            var machine = new MachineSoftware { System = "windows", Release = release, IsServer = isServer };
            return Vulnerabilities.Match(machine, Vulnerabilities.Installed(machine, []), found, new HashSet<string> { "CVE-2026-0001" });
        }
        Assert.True(Assert.Single(Match("26100.3999")).IsExploited);
        Assert.Empty(Match("26100.4000"));
        Assert.Single(Match("26100.4000", isServer: true));
        Assert.Empty(Match("22631.1"));
    }

    private static MemoryStream Packed(string text)
    {
        var packed = new MemoryStream();
        using (var writer = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
            writer.Write(Encoding.UTF8.GetBytes(text));
        packed.Position = 0;
        return packed;
    }

    private const string Rated = """
        {"format":"NVD_CVE","vulnerabilities":[
          {"cve":{"id":"CVE-2026-0001","descriptions":[{"lang":"en","value":"x"}],"metrics":{"cvssMetricV40":[{"source":"a","type":"Secondary","cvssData":{"baseScore":9.9}}],"cvssMetricV31":[{"source":"b","type":"Secondary","cvssData":{"baseScore":2.0}},{"source":"nvd","type":"Primary","cvssData":{"version":"3.1","baseScore":7.5,"baseSeverity":"HIGH"},"impactScore":10.0}]},"weaknesses":[{"type":"Primary"}]}},
          {"cve":{"id":"CVE-2026-0002","metrics":{"cvssMetricV2":[{"type":"Primary","cvssData":{"baseScore":10.0},"baseSeverity":"HIGH"}]}}},
          {"cve":{"id":"CVE-2026-0003","metrics":{"cvssMetricV2":[{"type":"Primary","cvssData":{"baseScore":10.0}}],"cvssMetricV30":[{"type":"Secondary","cvssData":{"baseScore":4.1}}]}}},
          {"cve":{"id":"CVE-2026-0004","metrics":{}}},
          {"cve":{"id":"nonsense","metrics":{"cvssMetricV31":[{"type":"Primary","cvssData":{"baseScore":9.8}}]}}}]}
        """;

    [Fact]
    public async Task The_ratings_of_nvd_are_read() =>
        Assert.Equal(new Dictionary<string, Severity> { ["CVE-2026-0001"] = Severity.High, ["CVE-2026-0002"] = Severity.High, ["CVE-2026-0003"] = Severity.Medium },
            await VulnerabilityLists.ReadRatingsAsync(new Slow(Encoding.UTF8.GetBytes(Rated)), Ct));

    private const string DebianTable = """
        version,codename,series,created,release,eol,eol-lts,eol-elts
        11,Bullseye,bullseye,2019-07-06,2021-08-14,2024-08-14,2026-08-31,2031-06-30
        12,Bookworm,bookworm,2021-08-14,2023-06-10,2026-07-11,2028-06-30,2033-06-30
        13,Trixie,trixie,2023-06-10,2025-08-09,2028-08-09,2030-06-30,2035-06-30
        14,Forky,forky,2025-08-09
        ,Sid,sid,1993-08-16
        15,Bad,../bad,2020-01-01,2026-01-01
        """;
    private const string UbuntuTable = """
        version,codename,series,created,release,eol,eol-server,eol-esm,eol-legacy
        22.04 LTS,Jammy Jellyfish,jammy,2021-10-14,2022-04-21,2027-06-01,2027-06-01,2032-04-09
        24.04 LTS,Noble Numbat,noble,2023-10-12,2024-04-25,2029-05-31,2029-05-31,2034-04-25,2039-04-28
        24.10,Oracular Oriole,oracular,2024-04-25,2024-10-10,2025-07-10
        25.04,Plucky Puffin,plucky,2024-10-10,2025-04-17,2026-01-15
        25.10,Questing Quokka,questing,2025-04-17,2025-10-09,2026-07-09
        26.04 LTS,Resolute Raccoon,resolute,2025-10-09,2026-04-23,2031-05-29,2031-05-29,2036-04-23
        """;
    private const string ProxmoxList = """[{"cycle":"9","releaseDate":"2025-08-05","eol":false},{"cycle":"8","releaseDate":"2023-06-22","eol":"2026-08-31"},{"cycle":"../x","releaseDate":"2023-06-22","eol":false}]""";

    [Fact]
    public void The_next_release_is_one_that_a_machine_can_go_to()
    {
        List<SystemRelease> With(string offered) => [.. VulnerabilityLists.ReadTable(DebianTable, "debian", null), .. VulnerabilityLists.ReadTable(UbuntuTable, "ubuntu", VulnerabilityLists.ReadOffered(offered)), .. VulnerabilityLists.ReadCycles(ProxmoxList)];
        var all = With("Dist: noble\nSupported: 1\n\nDist: resolute\nSupported: 1\n");
        Assert.DoesNotContain(all, r => r.Key.Contains('.') || r.Key is "sid" or "forky");
        var today = new DateOnly(2026, 6, 10);
        ReleaseState? Of(string system, string release, DateOnly? at = null, List<SystemRelease>? releases = null, params (string, string)[] makers) =>
            SystemReleases.Of(new() { System = system, Release = release }, makers.ToDictionary(m => m.Item1, m => m.Item2), releases ?? all, at ?? today);

        Assert.Equal(("Debian 11", "Debian 12", true), (Of("debian", "bullseye")!.Current.Label, Of("debian", "bullseye")!.Next!.Label, Of("debian", "bullseye")!.EndsSoon)); // one step, never two
        Assert.Equal(("Debian 13", false, new DateOnly(2028, 6, 30)), (Of("debian", "bookworm")!.Next!.Label, Of("debian", "bookworm")!.EndsSoon, Of("debian", "bookworm")!.Current.EndsOn));
        Assert.Null(Of("debian", "trixie")!.Next);
        Assert.Null(Of("debian", "forky"));
        Assert.Null(Of("windows", "26100.1"));
        Assert.Null(Of("debian", "bookworm", new(2025, 8, 8))!.Next); // the day before

        Assert.Equal("Ubuntu 24.04 LTS", Of("ubuntu", "jammy")!.Next!.Label);
        Assert.Equal("Ubuntu 26.04 LTS", Of("ubuntu", "noble")!.Next!.Label);
        Assert.Null(Of("ubuntu", "noble", releases: With("Dist: noble"))!.Next); // released, but not offered yet
        Assert.Equal("Ubuntu 25.10", Of("ubuntu", "oracular")!.Next!.Label); // the one in between is over
        Assert.True(Of("ubuntu", "oracular")!.HasEnded);

        var proxmox = Of("debian", "bookworm", makers: ("pve-manager", "8.4.1"))!;
        Assert.Equal(("Proxmox VE 8", "Proxmox VE 9", "https://pve.proxmox.com/wiki/Upgrade_from_8_to_9"), (proxmox.Current.Label, proxmox.Next!.Label, proxmox.Guide));
        Assert.Null(Of("debian", "trixie", makers: ("pve-manager", "9.3.1"))!.Next);
        Assert.Null(Of("debian", "bookworm", makers: ("pmg-api", "8.2-1")));
        Assert.Null(Of("debian", "bookworm", makers: ("proxmox-backup-server", "3.4-1"))); // never taken for a Debian, also without a list
        all.AddRange(VulnerabilityLists.ReadCycles("""[{"cycle":"4","releaseDate":"2025-08-06","eol":false},{"cycle":"3","releaseDate":"2023-06-28","eol":"2026-08-31"}]""", SystemRelease.ProxmoxBackup, "Proxmox Backup Server"));
        var backup = Of("debian", "bookworm", makers: ("proxmox-backup-server", "3.4-1"))!;
        Assert.Equal(("Proxmox Backup Server 3", "https://pbs.proxmox.com/wiki/Upgrade_from_3_to_4", true), (backup.Current.Label, backup.Guide, backup.EndsSoon));
        Assert.Equal("Proxmox VE 8", Of("debian", "bookworm", makers: [("proxmox-backup-server", "3.4-1"), ("pve-manager", "8.4.1")])!.Current.Label);
        Assert.Throws<InvalidDataException>(() => VulnerabilityLists.ReadTable("<html>", "debian", null));
        Assert.Throws<InvalidDataException>(() => VulnerabilityLists.ReadCycles("{}"));
    }

    [Fact]
    public void News_only_leads_to_its_own_site()
    {
        const string rss = """
            <rss version="2.0"><channel><title>x</title><link>https://www.cert.se</link>
              <item><title>Sårbarhet i Ciscos &amp;amp; andras</title><link> https://www.cert.se/2026/12/a.html </link><description>&lt;p&gt;Om CVE-2026-0001,&lt;br&gt; CVE-2026-0001 &amp;amp; CVE-2026-12345678.&lt;/p&gt;</description><pubDate>Fri, 18 Dec 2026 11:15:00 CET</pubDate></item>
              <item><title>b</title><link>https://example.com/b</link><pubDate>Fri, 18 Dec 2026 11:15:00 +0100</pubDate></item>
              <item><title>c</title><link>javascript:alert(1)</link><pubDate>Fri, 18 Dec 2026 11:15:00 +0100</pubDate></item>
              <item><title>d</title><link>https://www.cert.se/d</link><pubDate>some day</pubDate></item></channel></rss>
            """;
        var news = Assert.Single(VulnerabilityLists.ReadRss(Text(rss), "CERT-SE", "www.cert.se"));
        Assert.Equal(("Sårbarhet i Ciscos & andras", "Om CVE-2026-0001, CVE-2026-0001 & CVE-2026-12345678.", "https://www.cert.se/2026/12/a.html", new(2026, 12, 18, 10, 15, 0, TimeSpan.Zero)), (news.Title, news.Summary, news.Url, news.PublishedAt));
        Assert.Equal(["CVE-2026-0001", "CVE-2026-12345678"], news.Cves);

        var makers = Advisories.MakersOf(["Cisco Systems, Inc", "cisco", "HP", null, "Micro-Star"]);
        Assert.Equal(["Cisco", "Micro-Star"], makers);
        Assert.True(Advisories.Names(news.Title, "Cisco"));
        Assert.False(Advisories.Names("Vulnerability in Microsoft products", "Micro"));
    }

    /// <summary>Answers what the lists are asked for, and remembers it.</summary>
    private sealed class FakeSites(Func<string, HttpContent?> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(answer(request.RequestUri.AbsoluteUri) is { } content ? new HttpResponseMessage(HttpStatusCode.OK) { Content = content } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task What_is_here_never_shows_in_what_is_asked_for()
    {
        await using var app = new NexusApp(postgres.NewDatabase());
        await app.ReadyAsync();
        var source = new Source { Name = "server-1", Kind = SourceKind.Agent, Enabled = true };
        async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
        }
        await QueryAsync(async db =>
        {
            db.Sources.Add(source);
            db.Machines.Add(new() { SourceId = source.Id, System = "debian", Release = "bookworm" });
            db.Software.Add(new() { SourceId = source.Id, ItemId = "openssl", Name = "openssl", Version = "3.0.1-1", Source = "openssl", SourceVersion = "3.0.1-1" });
            var device = new Device();
            (device.Entered.Name, device.Entered.Manufacturer) = ("fw", "Cisco Systems");
            db.Devices.Add(device);
            return await db.SaveChangesAsync(Ct);
        });

        var isBroken = true;
        var sites = new FakeSites(url => url switch
        {
            _ when url.EndsWith("tracker/data/json") => new StringContent("""{"openssl":{"CVE-2026-0001":{"releases":{"bookworm":{"status":"open","urgency":"not yet assigned"}}},"CVE-2026-0009":{"releases":{"bookworm":{"status":"open","urgency":"low"}}}}}"""),
            _ when url.EndsWith("/debian.csv") => new StringContent(DebianTable),
            _ when url.EndsWith("/ubuntu.csv") => new StringContent(UbuntuTable),
            _ when url.EndsWith("/meta-release-lts") => new StringContent("Dist: noble"),
            _ when url.EndsWith("/proxmox-ve.json") => new StringContent(isBroken ? ProxmoxList : "[]"),
            _ when url.EndsWith("/proxmox-backup-server.json") => new StringContent("""[{"cycle":"4","releaseDate":"2025-08-06","eol":false}]"""),
            _ when url.Contains("known_exploited") => new StringContent("""{"vulnerabilities":[]}"""),
            _ when url.EndsWith("-2011.json.gz") && isBroken => new ByteArrayContent(Packed(Rated).ToArray()[..60]), // breaks off halfway
            _ when url.EndsWith("-2027.json.gz") => null,
            _ when url.Contains("nvdcve-2.0-") => new StreamContent(Packed(url.Contains("-2026") ? Rated : """{"vulnerabilities":[]}""")),
            _ when url.EndsWith("security-advisories-rss") => new StringContent("""<rss><channel><item><title>2026-001: Flaw in Cisco ASA</title><link>https://cert.europa.eu/publications/security-advisories/2026-001/</link><description>x</description><pubDate>Mon, 21 Dec 2026 16:48:57 CET</pubDate></item></channel></rss>"""),
            _ when url.EndsWith("2026-001/json") => new StringContent("""{"title":"x","content_markdown":"See CVE-2026-0001."}"""),
            _ => null, // CERT-SE is away
        });
        using var refresh = new RefreshVulnerabilities(app.Services.GetRequiredService<IServiceScopeFactory>(), app.Services.GetRequiredService<DatabaseStartup>(), new(new(sites)),
            app.Services.GetRequiredService<IOptions<NexusOptions>>(), NullLogger<RefreshVulnerabilities>.Instance);
        var now = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await refresh.RefreshAsync(now, Ct);
        Assert.Equal([("CVE-2026-0001", Severity.High), ("CVE-2026-0009", Severity.Low)], (await QueryAsync(db => db.Findings.OrderBy(f => f.Cve).ToListAsync(Ct))).Select(f => (f.Cve, f.Severity)));
        Assert.DoesNotContain(sites.Asked, url => url.Contains("CVE-2026") || url.Contains("openssl") || url.Contains("bookworm"));
        Assert.Equal(5, sites.Asked.Count(url => url.EndsWith(".csv") || url.EndsWith("-lts") || url.Contains("endoflife.date"))); // also about what is not here
        Assert.Equal((3, 6, 2), await QueryAsync(async db => (await db.SystemReleases.CountAsync(r => r.System == "debian", Ct), await db.SystemReleases.CountAsync(r => r.System == "ubuntu", Ct), await db.SystemReleases.CountAsync(r => r.System == "proxmox", Ct))));
        var ratings = await QueryAsync(db => db.VulnerabilityFeeds.SingleAsync(f => f.Name == VulnerabilityFeed.Ratings, Ct));
        Assert.Equal((24, false, true), (ratings.Items.Count, ratings.Items.Contains("2011"), ratings.Problem is not null)); // 2002 to 2026 without that one

        // Only what is missing is read again. The year that has just begun has no file yet, and that is fine.
        isBroken = false;
        sites.Asked.Clear();
        await refresh.RefreshAsync(now.AddMinutes(5), Ct);
        Assert.Empty(sites.Asked);
        await refresh.RefreshAsync(now.AddHours(2), Ct);
        Assert.Equal(["2011", "2027", "modified"], sites.Asked.Where(u => u.Contains("nvdcve")).Select(u => u.Split('-')[^1].Split('.')[0]));
        ratings = await QueryAsync(db => db.VulnerabilityFeeds.SingleAsync(f => f.Name == VulnerabilityFeed.Ratings, Ct));
        Assert.Equal((25, null), (ratings.Items.Count, ratings.Problem));

        // After more than a week, changes were missed.
        sites.Asked.Clear();
        await refresh.RefreshAsync(now.AddDays(10), Ct);
        Assert.Equal(27, sites.Asked.Count(u => u.Contains("nvdcve")));
        Assert.Equal(2, await QueryAsync(db => db.SystemReleases.CountAsync(r => r.System == "proxmox", Ct))); // an empty answer wipes nothing out

        var html = await (await app.SignedInAsync(Role.Operator)).GetStringAsync("/software/advisories", Ct);
        Assert.Contains("Found here", html);
        Assert.Contains("You have devices of Cisco", html);
        Assert.Contains("The news of CERT-SE could not be read", html);
    }

    [Fact]
    public void Kernels_and_foreign_packages_are_told_apart()
    {
        static SoftwareItem Item(string id, string version, string source, string? sourceVersion = null) => new() { ItemId = id, Name = id, Version = version, Source = source, SourceVersion = sourceVersion ?? version };
        var machine = new MachineSoftware { System = "debian", Release = "bookworm" };
        List<SoftwareItem> container = [Item("linux-libc-dev", "6.1.1-1", "linux"), Item("libssl3", "3.0.1-1", "openssl"), Item("openssl", "3.0.2-1", "openssl"), Item("gcc", "4:12.2.0-3", "gcc-defaults", "1.203"), Item("lxc", "6.0-1+pve1", "lxc")];
        Assert.Equal(new Dictionary<string, string> { ["openssl"] = "3.0.1-1", ["gcc-defaults"] = "1.203" }, Vulnerabilities.Installed(machine, container)); // no kernel in there
        List<SoftwareItem> host = [.. container, Item("linux-image-6.1.0-1-amd64", "6.1.1-1", "linux"), Item("linux-image-6.1.0-2-amd64", "6.1.2-1", "linux")];
        Assert.Equal("6.1.2-1", Vulnerabilities.Installed(machine, host)["linux"]);
        Assert.Equal("6.1.2-1", Vulnerabilities.Installed(new() { System = "ubuntu", Release = "noble" }, host)["source:linux"]);
        Assert.Equal(["debian:bookworm", null, null], new MachineSoftware[] { machine, new() { System = "debian", Release = "../x" }, new() { System = "arch" } }.Select(Vulnerabilities.FeedOf));
    }
}

/// <summary>The path from a page to a changed machine, and everything that can stop it.</summary>
public sealed class SoftwareTests(PostgresFixture postgres) : IAsyncDisposable
{
    private static readonly Dictionary<string, string> WithoutTwoFactor = new() { ["Nexus:ChangesNeedTwoFactor"] = "false" };
    private NexusApp _app = new(postgres.NewDatabase());
    private readonly string _credential = AgentSecret.Create();
    private readonly Source _source = new() { Name = "server-1", Kind = SourceKind.Agent, Enabled = true };
    private readonly Device _device = new();
    private static readonly PlannedChange Update = new("openssl", "openssl", SoftwareForm.Package, "3.0.1-1", "3.0.2-1") { IsSecurity = true };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Page => $"/software/machines/{_source.Id}";

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private static SoftwareReport Software(string version = "3.0.1-1") => new()
    {
        System = "debian", Release = "bookworm", CheckedAt = DateTimeOffset.Now, RestartNeeded = true,
        Items = [new("openssl", "openssl", SoftwareForm.Package) { Version = version, Source = "openssl", SourceVersion = version, Available = version == "3.0.2-1" ? null : "3.0.2-1", IsSecurity = true, IsManaged = true },
            new("bash", "ba<b>sh\0", SoftwareForm.Package) { Version = "5.2-1", Source = "bash", SourceVersion = "5.2-1", IsManaged = true }],
    };

    private async Task SetUpAsync(bool allowed = true, bool runsNexus = false)
    {
        await _app.ReadyAsync();
        _device.Entered.Name = "server-1";
        _source.ChangesEnabled = allowed;
        var elsewhere = new Device();
        elsewhere.Entered.Name = "nexus-host";
        await QueryAsync(async db =>
        {
            db.Sources.Add(_source);
            db.Agents.Add(new() { SourceId = _source.Id, CredentialHash = AgentSecret.Hash(_credential), Version = "1.0", System = "linux-x64", LastContactAt = DateTimeOffset.UtcNow });
            db.Devices.AddRange(_device, elsewhere);
            db.Records.Add(new() { SourceId = _source.Id, Key = "host", DeviceId = _device.Id, Facts = new("host") { IsWhole = true } });
            db.Protections.Add(new() { DeviceId = runsNexus ? _device.Id : elsewhere.Id, IsNexus = true });
            return await db.SaveChangesAsync(Ct);
        });
        await AskAsync(software: Software());
    }

    private async Task<HttpResponseMessage> SendAsync(string? credential, WorkRequest request)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.WorkPath) { Content = JsonContent.Create(request, ProtocolJson.Default.WorkRequest) };
        message.Headers.Authorization = credential is null ? null : new("Bearer", credential);
        return await _app.Browser().SendAsync(message, Ct);
    }

    /// <summary>What the worker does.</summary>
    private async Task<WorkResponse> AskAsync(WorkResult? result = null, SoftwareReport? software = null, DateTimeOffset? at = null, string? credential = null, bool knowsPower = true, bool knowsCheck = false)
    {
        var response = await SendAsync(credential ?? _credential, new("1.0", at ?? DateTimeOffset.Now, result) { Software = software, SoftwareHash = software is null ? null : SoftwareReader.Hash(software), KnowsPower = knowsPower, KnowsCheck = knowsCheck });
        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
        return (await response.Content.ReadFromJsonAsync(ProtocolJson.Default.WorkResponse, Ct))!;
    }

    private async Task<HttpClient> AdminAsync(string? name = null)
    {
        var admin = await _app.SignedInAsync(Role.Admin, name);
        await TwoFactorTests.TurnOnAsync(admin);
        return admin;
    }

    private Task<SoftwareJob> LastAsync() => QueryAsync(db => db.SoftwareJobs.AsNoTracking().OrderByDescending(j => j.AskedAt).FirstAsync(Ct));

    private static async Task<string> StartAsync(HttpClient browser, string page, string handler, Dictionary<string, string>? fields = null)
    {
        var response = await browser.SubmitAsync(page, fields ?? [], $"?handler={handler}");
        var address = response.Headers.Location?.ToString();
        Assert.True(address?.StartsWith("/software/jobs/"), address ?? await response.TextAsync());
        return address!;
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient browser, string job, string password = NexusApp.Password) => browser.SubmitAsync(job, new() { ["password"] = password }, "?handler=Confirm");

    [Fact]
    public async Task Apps_from_the_store_of_an_older_agent_are_listed_but_not_changed()
    {
        await SetUpAsync();
        static SoftwareReport With(params string[] versions) => Software() with { System = "windows", Items = [.. Software().Items, .. versions.Select((v, i) => new SoftwareItemReport($"Example.App{i}_abc", $"Store app {i}", SoftwareForm.StoreApp) { Version = v })] };
        Task<List<string>> EventsAsync() => QueryAsync(db => db.Events.Where(e => e.Kind == EventKind.Software).OrderBy(e => e.Id).Select(e => e.Text).ToListAsync(Ct));

        await AskAsync(software: With("1.0"));
        Assert.DoesNotContain(await EventsAsync(), e => e.Contains("Store app")); // the agent only learned to read them
        await AskAsync(software: With("1.1", "2.0"));
        Assert.Contains(await EventsAsync(), e => e.Contains("Store app 0 to 1.1") && e.Contains("Installed: Store app 1"));

        var admin = await AdminAsync();
        var html = await admin.GetStringAsync(Page, Ct);
        Assert.Contains("<span class=\"badge\">Store</span>", html);
        Assert.DoesNotContain("StoreApp|", html); // no button
        Assert.Contains("Not known", await admin.GetStringAsync("/software?q=store+app", Ct));
        foreach (var handler in (string[])["Update", "Remove"])
            Assert.Contains(handler == "Remove" ? "remove Store app 0 for this user" : "change Store app 0 by itself", await (await admin.SubmitAsync(Page, new() { ["targets"] = "StoreApp|Example.App0_abc" }, $"?handler={handler}")).TextAsync());
        Assert.Null((await AskAsync()).Order);
    }

    [Fact]
    public async Task A_store_app_and_a_program_of_one_user_are_updated_after_a_preview()
    {
        await SetUpAsync();
        const string app = "Example.App_abcdefghjkmnp", chat = "S-1-5-21-1|Chat";
        await AskAsync(software: Software() with { System = "windows", Items = [new(app, "Store app", SoftwareForm.StoreApp) { Version = "1.0", IsManaged = true },
            new(chat, "Chat program", SoftwareForm.UserApplication) { Version = "1.0", Available = "1.1", IsManaged = true, User = "PC\\anna" }] });
        var admin = await AdminAsync();
        Assert.Contains("Only for PC\\anna", await admin.GetStringAsync("/software/updates", Ct));
        Assert.Contains("Any update (0)", await admin.GetStringAsync("/software", Ct)); // all updates leave it out

        // All apps from the Store, with one button.
        var url = await StartAsync(admin, Page, "UpdateStore");
        var plan = (await AskAsync()).Order!;
        Assert.Equal([new(app, SoftwareForm.StoreApp)], plan.Targets);
        await AskAsync(new(plan.Id, WorkOutcome.Planned) { Changes = [new(app, "Store app", SoftwareForm.StoreApp, "1.0", PlannedChange.NewestInStore)] });
        var html = await admin.GetStringAsync(url, Ct);
        Assert.Contains("newest in the Store", html);
        Assert.Contains("say beforehand which version", html);
        await ConfirmAsync(admin, url);
        var apply = (await AskAsync()).Order!;
        Assert.Equal(PlannedChange.NewestInStore, apply.Expected!.Single().To);
        await AskAsync(new(apply.Id, WorkOutcome.Applied) { Changes = [new(app, "Store app", SoftwareForm.StoreApp, "1.0", "1.2")] });
        Assert.Contains("1.2", await admin.GetStringAsync(url, Ct));

        // The history and alerts don't say what a user has.
        url = await StartAsync(admin, Page, "Update", new() { ["targets"] = $"UserApplication|{chat}" });
        plan = (await AskAsync()).Order!;
        await AskAsync(new(plan.Id, WorkOutcome.Planned) { Changes = [new(chat, "Chat program", SoftwareForm.UserApplication, "1.0", "1.1") { User = "PC\\anna" }] });
        html = await admin.GetStringAsync(url, Ct);
        Assert.Contains("Only for PC\\anna", html);
        Assert.Contains("close it first", html);
        await ConfirmAsync(admin, url);
        apply = (await AskAsync()).Order!;
        await AskAsync(new(apply.Id, WorkOutcome.Unknown) { Message = "The machine stopped halfway.", Changes = apply.Expected! });
        var events = await QueryAsync(db => db.Events.Select(e => e.Text).ToListAsync(Ct));
        Assert.Contains(events, e => e.Contains("Update Store app on server-1"));
        Assert.Contains(events, e => e.Contains("Update a program of one user on server-1"));
        Assert.DoesNotContain(events, e => e.Contains("Chat program") || e.Contains("anna"));
        Assert.Equal("Update a program of one user on server-1", (await LastAsync()).PublicSummary);
        Assert.Equal("Update Chat program on server-1", (await LastAsync()).Summary);
    }

    [Fact]
    public async Task An_app_from_the_store_is_removed_for_one_user_after_a_preview()
    {
        await SetUpAsync();
        const string app = "Example.App_abcdefghjkmnp", anna = "S-1-5-21-1-1001", bert = "S-1-5-21-1-1002", chat = $"{anna}|Chat";
        await AskAsync(software: Software() with { System = "windows", Items = [new(app, "Store app", SoftwareForm.StoreApp) { Version = "1.0", IsManaged = true, Owners = [new(anna, "PC\\anna"), new(bert, "PC\\b<b>ert"), new("\0", "nobody")] },
            new(chat, "Chat program", SoftwareForm.UserApplication) { Version = "1.0", Available = "1.1", IsManaged = true, User = "PC\\anna" }] });
        var admin = await AdminAsync();
        var html = await admin.GetStringAsync(Page, Ct);
        Assert.Contains($"StoreApp|{app}", html); // updating stays possible
        Assert.Contains($"StoreApp|{anna}|{app}", html);
        Assert.Contains("Remove for PC\\b&lt;b&gt;ert", html);
        Assert.DoesNotContain("nobody", html);
        Assert.DoesNotContain($"{anna}|{app}", await (await _app.SignedInAsync(Role.Operator)).GetStringAsync(Page, Ct));

        // Not for everyone at once, and not for somebody who doesn't have it.
        foreach (var target in (string[])[app, $"S-1-5-21-1-1003|{app}", $"{anna}|{app}|x"])
            Assert.Contains("for this user", await (await admin.SubmitAsync(Page, new() { ["targets"] = $"StoreApp|{target}" }, "?handler=Remove")).TextAsync());

        var url = await StartAsync(admin, Page, "Remove", new() { ["targets"] = $"StoreApp|{anna}|{app}" });
        var plan = (await AskAsync()).Order!;
        Assert.Equal((WorkAction.Remove, new WorkTarget($"{anna}|{app}", SoftwareForm.StoreApp)), (plan.Action, plan.Targets.Single()));
        await AskAsync(new(plan.Id, WorkOutcome.Planned) { Changes = [new($"{anna}|{app}", "Store app", SoftwareForm.StoreApp, "1.0", null) { User = "PC\\anna" }] });
        html = await admin.GetStringAsync(url, Ct);
        foreach (var text in (string[])["Remove Store app from server-1, only for PC\\anna", "the worlds of a game", "btn danger"])
            Assert.Contains(text, html);
        Assert.DoesNotContain("say beforehand which version", html);
        await ConfirmAsync(admin, url);
        var apply = (await AskAsync()).Order!;
        Assert.Null(apply.Expected!.Single().To);
        await AskAsync(new(apply.Id, WorkOutcome.Applied) { Changes = apply.Expected! });

        url = await StartAsync(admin, Page, "Remove", new() { ["targets"] = $"UserApplication|{chat}" });
        plan = (await AskAsync()).Order!;
        await AskAsync(new(plan.Id, WorkOutcome.Planned) { Changes = [new(chat, "Chat program", SoftwareForm.UserApplication, "1.0", null) { User = "PC\\anna" }] });
        Assert.Contains("removed in their session", await admin.GetStringAsync(url, Ct));
        await ConfirmAsync(admin, url);
        apply = (await AskAsync()).Order!;
        await AskAsync(new(apply.Id, WorkOutcome.Applied) { Changes = apply.Expected! });
        var events = await QueryAsync(db => db.Events.Select(e => e.Text).ToListAsync(Ct));
        Assert.Contains(events, e => e.Contains("Remove Store app from server-1"));
        Assert.Contains(events, e => e.Contains("Remove a program of one user from server-1"));
        Assert.DoesNotContain(events, e => e.Contains("anna") || e.Contains("Chat program"));
    }

    [Fact]
    public async Task What_keeps_apps_from_being_updated_is_shown_with_what_to_try()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        Assert.Contains("Not known.", await admin.GetStringAsync($"{Page}/troubles", Ct)); // Linux, or an older agent
        Assert.DoesNotContain("Troubleshooting", await admin.GetStringAsync(Page, Ct));
        var refused = await admin.PostAsync($"{Page}/troubles?handler=Check", null, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode); // no antiforgery token

        var report = Software() with { System = "windows", Troubles = [new(TroubleKind.InstalledTwice, "Mu<b>sic") { User = "PC\\anna", Detail = "Two copies" }, new(TroubleKind.Failed, "Game") { Code = "0x80073D02", Times = 3, LastAt = DateTimeOffset.Now }, new((TroubleKind)99, "Odd")] };
        await AskAsync(software: report, knowsCheck: true);
        Assert.Contains("Troubleshooting (2)", await admin.GetStringAsync(Page, Ct));
        var html = await admin.GetStringAsync($"{Page}/troubles", Ct);
        foreach (var text in (string[])["Mu&lt;b&gt;sic is installed twice", "signed in as PC\\anna", "0x80073D02", "3 times", "close the apps that are named", "Look again"])
            Assert.Contains(text, html);
        foreach (var kind in Enum.GetValues<TroubleKind>())
            Assert.NotEmpty(ListTroublesModel.HelpFor(new(kind, kind == TroubleKind.Policy ? "AutoDownload" : "Something")).Steps);

        // Operators may look, but only an Admin gives orders. Viewers see nothing: accounts are in it.
        var reader = await _app.SignedInAsync(Role.Operator);
        Assert.DoesNotContain("Look again", await reader.GetStringAsync($"{Page}/troubles", Ct));
        Assert.Equal("/access-denied", (await reader.SubmitAsync($"{Page}/troubles", [], "?handler=Check")).Headers.Location?.AbsolutePath);
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Viewer)).GetAsync($"{Page}/troubles", Ct)).Headers.Location?.AbsolutePath);

        // It needs no confirmation, and is over when the machine has looked.
        var url = await StartAsync(admin, $"{Page}/troubles", "Check");
        var order = (await AskAsync(knowsCheck: true)).Order!;
        Assert.Equal((WorkStep.Plan, WorkAction.Check), (order.Step, order.Action));
        Assert.Null((await AskAsync(new(order.Id, WorkOutcome.Planned), report with { Troubles = [] }, knowsCheck: true)).Order);
        Assert.Equal(JobState.Applied, (await LastAsync()).State);
        Assert.Contains("Show what it found", await admin.GetStringAsync(url, Ct));
        Assert.Contains("found nothing", await admin.GetStringAsync($"{Page}/troubles", Ct));

        // An older worker couldn't even read the order.
        await AskAsync(knowsCheck: false);
        Assert.Contains("too old for this", await (await admin.SubmitAsync($"{Page}/troubles", [], "?handler=Check")).TextAsync());
    }

    [Fact]
    public async Task Programs_of_one_user_are_listed_with_their_account_but_not_in_the_history()
    {
        await SetUpAsync();
        static SoftwareReport With(params (string Sid, string Account, string Version)[] users) => Software() with { System = "windows", Items = [.. Software().Items, .. users.Select(u => new SoftwareItemReport($"{u.Sid}|Chat", "Chat program", SoftwareForm.UserApplication) { Version = u.Version, User = u.Account })] };

        await AskAsync(software: With(("S-1-5-21-1", "PC\\anna", "1.0"), ("S-1-5-21-2", "PC\\b<b>ert", "2.0")));
        var admin = await AdminAsync();
        foreach (var page in (string[])[Page, "/software?q=chat"])
        {
            var html = await admin.GetStringAsync(page, Ct);
            Assert.Contains("Only for PC\\anna", html);
            Assert.Contains("Only for PC\\b&lt;b&gt;ert", html);
            Assert.DoesNotContain("UserApplication|", html); // no button
            Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Viewer)).GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
        }
        foreach (var handler in (string[])["Update", "Remove"])
            Assert.Contains(handler == "Remove" ? "only be removed while" : "anna is signed in", await (await admin.SubmitAsync(Page, new() { ["targets"] = "UserApplication|S-1-5-21-1|Chat" }, $"?handler={handler}")).TextAsync());

        await AskAsync(software: With(("S-1-5-21-1", "PC\\anna", "1.1")));
        var left = await QueryAsync(db => db.Software.AsNoTracking().SingleAsync(i => i.Form == SoftwareForm.UserApplication, Ct));
        Assert.Equal(("PC\\anna", "1.1"), (left.User, left.Version));
        Assert.DoesNotContain(await QueryAsync(db => db.Events.Select(e => e.Text).ToListAsync(Ct)), e => e.Contains("Chat program") || e.Contains("anna"));
    }

    [Fact]
    public async Task An_update_is_previewed_by_the_machine_and_confirmed_by_a_person()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        var html = await admin.GetStringAsync(Page, Ct);
        Assert.Contains("ba&lt;b&gt;sh", html);
        Assert.Contains("3.0.2-1", html);
        Assert.Null((await AskAsync()).Order);

        var url = await StartAsync(admin, Page, "Update", new() { ["targets"] = "Package|openssl" });
        var plan = (await AskAsync()).Order!;
        Assert.Equal((WorkStep.Plan, WorkAction.Update, "openssl", null), (plan.Step, plan.Action, plan.Targets.Single().Id, plan.Expected));
        Assert.Equal(plan.Id, (await AskAsync()).Order!.Id); // the answer got lost: planning again does no harm

        var waiting = await AskAsync(new(plan.Id, WorkOutcome.Planned) { Changes = [Update] });
        Assert.Equal((null, 3), (waiting.Order, waiting.WaitSeconds)); // it stays near while a person looks
        Assert.Contains("What will change", await admin.GetStringAsync(url, Ct));
        Assert.Contains("password is wrong", await (await ConfirmAsync(admin, url, "guess")).TextAsync());
        Assert.Null((await AskAsync()).Order);

        Assert.Equal(url, (await ConfirmAsync(admin, url)).Headers.Location?.ToString());
        var apply = (await AskAsync()).Order!;
        Assert.Equal((WorkStep.Apply, plan.Id, Update, false), (apply.Step, apply.Id, apply.Expected!.Single(), apply.MayRestart));
        Assert.Equal(JobState.Running, (await LastAsync()).State);

        var result = new WorkResult(apply.Id, WorkOutcome.Applied) { Changes = [Update] };
        Assert.Null((await AskAsync(result, Software("3.0.2-1"))).Order);
        Assert.Null((await AskAsync(result)).Order); // told twice
        Assert.Equal(JobState.Applied, (await LastAsync()).State);
        Assert.Contains("It was done", await admin.GetStringAsync(url, Ct));
        Assert.Contains("None that the machine knows of", await admin.GetStringAsync(Page, Ct));
        Assert.Equal(["software.confirmed", "software.applied"], await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("software.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
        Assert.Equal(["Updated: openssl to 3.0.2-1"], await QueryAsync(db => db.Events.Where(e => e.Kind == EventKind.Software).Select(e => e.Text).ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_newer_release_is_shown_and_the_end_of_support_gives_an_alert()
    {
        await SetUpAsync();
        var @operator = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("debian bookworm", await @operator.GetStringAsync(Page, Ct)); // no list yet
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        async Task<Problem?> ProblemAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<FindProblems>().LookAsync(DateTimeOffset.UtcNow, Ct)).Find(p => p.Kind == AlertKind.EndOfSupport);
        }
        Task<int> EndsAsync(int days) => QueryAsync(async db =>
        {
            await db.SystemReleases.ExecuteDeleteAsync(Ct);
            db.SystemReleases.AddRange(new SystemRelease { System = "debian", Key = "bookworm", Label = "Debian 12", ReleasedOn = today.AddYears(-3), EndsOn = today.AddDays(days) }, new SystemRelease { System = "debian", Key = "trixie", Label = "Debian 13", ReleasedOn = today.AddYears(-1) });
            return await db.SaveChangesAsync(Ct);
        });

        await EndsAsync(200);
        Assert.Null(await ProblemAsync());
        var html = await @operator.GetStringAsync(Page, Ct);
        Assert.Contains("Debian 13 is available", html);
        Assert.Contains("https://www.debian.org/releases/trixie/releasenotes", html);
        Assert.Contains("Debian 13 available", await @operator.GetStringAsync("/software", Ct));

        await EndsAsync(30);
        Assert.Equal(("The support of Debian 12 on server-1 ends soon", 0), ((await ProblemAsync())!.Title, (await ProblemAsync())!.Stage));
        await EndsAsync(-1);
        Assert.Equal(("The support of Debian 12 on server-1 has ended", 1), ((await ProblemAsync())!.Title, (await ProblemAsync())!.Stage));
        Assert.Contains("Support has ended", await @operator.GetStringAsync("/software", Ct));
    }

    private async Task<HttpStatusCode> SayAsync(string? credential, Guid job, params string[] lines)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.ProgressPath) { Content = JsonContent.Create(new(job, [.. lines]), ProtocolJson.Default.WorkProgress) };
        message.Headers.Authorization = credential is null ? null : new("Bearer", credential);
        return (await _app.Browser().SendAsync(message, Ct)).StatusCode;
    }

    [Fact]
    public async Task What_a_machine_says_is_shown_while_it_works()
    {
        await SetUpAsync();
        var second = await AddMachineAsync("server-2");
        var admin = await AdminAsync();
        var url = await StartAsync(admin, Page, "UpdateAll");
        var id = (await AskAsync()).Order!.Id;
        Assert.Equal(HttpStatusCode.NoContent, await SayAsync(_credential, id, "Reading <b>lists</b>\0"));
        Assert.Contains("Reading &lt;b&gt;lists&lt;/b&gt;", await admin.GetStringAsync(url, Ct));

        // Not without a credential, not about the work of another machine, and not when nothing is going on.
        Assert.Equal(HttpStatusCode.Unauthorized, await SayAsync(null, id, "no"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SayAsync("guess", id, "no"));
        Assert.Equal(HttpStatusCode.NotFound, await SayAsync(second.Credential, id, "no"));
        await AskAsync(new(id, WorkOutcome.Planned) { Changes = [Update], Message = "Without programs from winget." });
        Assert.Equal(HttpStatusCode.NotFound, await SayAsync(_credential, id, "no"));
        Assert.Contains("Without programs from winget", await admin.GetStringAsync(url, Ct));

        await ConfirmAsync(admin, url);
        await AskAsync();
        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.NoContent, await SayAsync(_credential, id, [.. Enumerable.Range(i * 200, 200).Select(n => $"line {n}.")]));
        var lines = await QueryAsync(db => db.SoftwareLogs.Where(l => l.JobId == id).Select(l => l.Lines).SingleAsync(Ct));
        Assert.Equal((SoftwareLog.MaxLines, "line 799."), (lines.Count, lines[^1]));
        await QueryAsync(db => db.SoftwareJobs.ExecuteDeleteAsync(Ct));
        Assert.Equal(0, await QueryAsync(db => db.SoftwareLogs.CountAsync(Ct)));
    }

    [Fact]
    public async Task Only_who_may_see_software_can_follow_it()
    {
        await _app.ReadyAsync();
        const string url = SoftwareHub.Path + "/negotiate?negotiateVersion=1";
        Assert.Equal("/sign-in", (await _app.Browser().PostAsync(url, null, Ct)).Headers.Location?.AbsolutePath);
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Viewer)).PostAsync(url, null, Ct)).Headers.Location?.AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, (await (await _app.SignedInAsync(Role.Operator)).PostAsync(url, null, Ct)).StatusCode);
    }

    [Fact]
    public async Task Two_factor_can_be_turned_off_but_not_the_password()
    {
        await _app.DisposeAsync();
        _app = new(postgres.NewDatabase(), WithoutTwoFactor);
        await SetUpAsync(allowed: false);
        var admin = await _app.SignedInAsync(Role.Admin);
        Assert.Contains("password is wrong", await (await admin.SubmitAsync(Page, new() { ["password"] = "guess" }, "?handler=AllowChanges")).TextAsync());
        await admin.SubmitAsync(Page, new() { ["password"] = NexusApp.Password }, "?handler=AllowChanges");
        var job = await StartAsync(admin, Page, "UpdateAll");
        await AskAsync(new((await AskAsync()).Order!.Id, WorkOutcome.Planned) { Changes = [Update] });
        Assert.Contains("password is wrong", await (await ConfirmAsync(admin, job, "guess")).TextAsync());
        await ConfirmAsync(admin, job);
        Assert.Contains("software.confirmed", await QueryAsync(db => db.Audit.Select(a => a.Action).ToListAsync(Ct)));
    }

    [Fact]
    public async Task Only_an_admin_with_two_factor_can_allow_and_change()
    {
        await SetUpAsync(allowed: false);
        var admin = await AdminAsync();
        foreach (var url in new[] { "/software", Page, "/software/vulnerabilities" })
            Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Viewer)).GetAsync(url, Ct)).Headers.Location?.AbsolutePath);

        // Not allowed for the machine: no buttons, and no way around them.
        Assert.DoesNotContain("handler=UpdateAll", await admin.GetStringAsync(Page, Ct));
        Assert.Contains("not turned on", await (await admin.SubmitAsync(Page, [], "?handler=UpdateAll")).TextAsync());
        var password = new Dictionary<string, string> { ["password"] = NexusApp.Password };
        Assert.Contains("two-factor", await (await (await _app.SignedInAsync(Role.Admin)).SubmitAsync(Page, password, "?handler=AllowChanges")).TextAsync());
        Assert.Contains("password is wrong", await (await admin.SubmitAsync(Page, new() { ["password"] = "guess" }, "?handler=AllowChanges")).TextAsync());
        var @operator = await _app.SignedInAsync(Role.Operator);
        foreach (var handler in new[] { "AllowChanges", "StopChanges", "Update", "UpdateAll", "UpdateSecurity", "Install", "Remove", "Restart", "ShutDown" })
            Assert.Equal((handler, "/access-denied"), (handler, (await @operator.SubmitAsync(Page, password, $"?handler={handler}")).Headers.Location?.AbsolutePath));
        Assert.False(await QueryAsync(db => db.Sources.AnyAsync(s => s.ChangesEnabled, Ct)));
        await admin.SubmitAsync(Page, password, "?handler=AllowChanges");

        Assert.Contains("two-factor", await (await (await _app.SignedInAsync(Role.Admin)).SubmitAsync(Page, [], "?handler=UpdateAll")).TextAsync());
        var job = await StartAsync(admin, Page, "UpdateAll");
        await AskAsync(new((await AskAsync()).Order!.Id, WorkOutcome.Planned) { Changes = [Update] });
        Assert.Equal("/access-denied", (await ConfirmAsync(@operator, job)).Headers.Location?.AbsolutePath);
        Assert.Contains("made this preview", await (await ConfirmAsync(await AdminAsync(), job)).TextAsync());

        // Turned off after it was confirmed: the machine gets nothing.
        await ConfirmAsync(admin, job);
        await admin.SubmitAsync(Page, [], "?handler=StopChanges");
        Assert.Null((await AskAsync()).Order);
        foreach (var wrong in new[] { null, "guess" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(wrong, new("1.0", DateTimeOffset.Now, null))).StatusCode);
    }

    [Fact]
    public async Task What_is_asked_for_is_checked_and_what_goes_wrong_is_said()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        foreach (var name in new[] { "-y", "a b", "$(id)", "x;id", "openssl" })
            Assert.Null((await admin.SubmitAsync(Page, new() { ["name"] = name }, "?handler=Install")).Headers.Location);
        Assert.Null((await admin.SubmitAsync(Page, new() { ["targets"] = "Package|unknown" }, "?handler=Remove")).Headers.Location);
        Assert.Contains("Choose something", await (await admin.SubmitAsync(Page, [], "?handler=Update")).TextAsync());

        // The machine refuses.
        var url = await StartAsync(admin, Page, "Install", new() { ["name"] = "htop" });
        await AskAsync(new((await AskAsync()).Order!.Id, WorkOutcome.Refused) { Message = "No source of this machine has htop." });
        Assert.Contains("No source of this machine has htop", await admin.GetStringAsync(url, Ct));

        // It never got the order, and says so by asking for the next one.
        async Task<WorkOrder> RunningAsync()
        {
            url = await StartAsync(admin, Page, "UpdateAll");
            await AskAsync(new((await AskAsync()).Order!.Id, WorkOutcome.Planned) { Changes = [Update] });
            await ConfirmAsync(admin, url);
            return (await AskAsync()).Order!;
        }
        await RunningAsync();
        Assert.Contains("going on there already", await (await admin.SubmitAsync(Page, [], "?handler=UpdateAll")).TextAsync());
        Assert.Null((await AskAsync()).Order);
        Assert.Equal((JobState.Failed, true), ((await LastAsync()).State, (await LastAsync()).Message!.Contains("never arrived")));

        // A power cut halfway. Nobody knows, and it is not repeated.
        await AskAsync(new((await RunningAsync()).Id, WorkOutcome.Unknown) { Message = "The machine stopped halfway." });
        Assert.Equal(JobState.Unknown, (await LastAsync()).State);
        Assert.Null((await AskAsync()).Order);
        await using var scope = _app.Services.CreateAsyncScope();
        Assert.Contains(await scope.ServiceProvider.GetRequiredService<FindProblems>().LookAsync(DateTimeOffset.UtcNow, Ct), p => p.Kind == AlertKind.Software);

        // Confirmed, but the machine came too late.
        url = await StartAsync(admin, Page, "UpdateAll");
        await AskAsync(new((await AskAsync()).Order!.Id, WorkOutcome.Planned) { Changes = [Update] });
        await ConfirmAsync(admin, url);
        await QueryAsync(db => db.SoftwareJobs.Where(j => j.State == JobState.Confirmed).ExecuteUpdateAsync(j => j.SetProperty(x => x.Until, DateTimeOffset.UtcNow.AddMinutes(-1)), Ct));
        Assert.Null((await AskAsync()).Order);
        Assert.Equal(JobState.Failed, (await LastAsync()).State);
    }

    [Fact]
    public async Task What_nexus_runs_on_is_never_restarted()
    {
        await SetUpAsync(runsNexus: true);
        var admin = await AdminAsync();
        Assert.Contains("Nexus can't restart or shut down this machine, but it can install updates", WebUtility.HtmlDecode(await admin.GetStringAsync(Page, Ct)));
        foreach (var (page, handler) in new[] { (Page, "?handler=Restart"), (Page, "?handler=ShutDown"), ($"/devices/{_device.Id}/shut-down", "") })
            Assert.Contains("is protected", await (await admin.SubmitAsync(page, [], handler)).TextAsync());
        Assert.Contains("is protected", await (await admin.SubmitAsync(Page, new() { ["mayRestart"] = "true" }, "?handler=UpdateAll")).TextAsync());
        Assert.Equal(0, await QueryAsync(db => db.SoftwareJobs.CountAsync(Ct)));
        var url = await StartAsync(admin, Page, "UpdateAll");
        Assert.Contains("Nexus runs there", await admin.GetStringAsync(url, Ct));

        // Not by a rule either.
        await QueryAsync(db => db.SoftwareJobs.ExecuteDeleteAsync(Ct));
        await QueryAsync(db => { db.UpdateRules.Add(new() { Name = "always", Machines = [_source.Id], Days = [.. EditRuleModel.Week], StartsAt = new(0, 0), Hours = 12, MayRestart = true, ConfirmedBy = "me", ConfirmedAt = DateTimeOffset.UtcNow }); return db.SaveChangesAsync(Ct); });
        var order = (await AskAsync(at: At(1))).Order!;
        Assert.False(order.MayRestart);
        Assert.Contains("doesn't restart by itself", string.Join(" ", (await LastAsync()).Notes));
    }

    [Fact]
    public async Task A_machine_is_shut_down_after_a_preview_and_a_password()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        var page = $"/devices/{_device.Id}/shut-down";
        foreach (var role in new[] { Role.Viewer, Role.Operator })
        {
            var other = await _app.SignedInAsync(role);
            Assert.Equal("/access-denied", (await other.GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
            Assert.DoesNotContain(page, await other.GetStringAsync($"/devices/{_device.Id}", Ct));
        }
        Assert.Contains(page, await admin.GetStringAsync($"/devices/{_device.Id}", Ct));
        Assert.Contains("two-factor", await (await (await _app.SignedInAsync(Role.Admin)).SubmitAsync(page, [])).TextAsync());

        // An older worker couldn't even read the order.
        await AskAsync(knowsPower: false);
        Assert.Contains("too old", await (await admin.SubmitAsync(page, [])).TextAsync());
        await AskAsync();

        var url = await StartAsync(admin, page, "");
        var plan = (await AskAsync()).Order!;
        Assert.Equal((WorkStep.Plan, WorkAction.ShutDown), (plan.Step, plan.Action));
        await AskAsync(new(plan.Id, WorkOutcome.Planned) { Changes = [new("shutdown", "This machine", SoftwareForm.SystemUpdate, "running", "off")] });
        var html = await admin.GetStringAsync(url, Ct);
        Assert.Contains("stays off until somebody turns it on", html);
        Assert.Contains("no way to wake it again", html);
        Assert.Contains("password is wrong", await (await ConfirmAsync(admin, url, "guess")).TextAsync());
        await ConfirmAsync(admin, url);
        var apply = (await AskAsync()).Order!;
        Assert.Equal((WorkStep.Apply, WorkAction.ShutDown), (apply.Step, apply.Action));

        // A rule whose time has come must not start on a machine that goes off.
        await QueryAsync(db => { db.UpdateRules.Add(new() { Name = "always", Machines = [_source.Id], Days = [.. EditRuleModel.Week], StartsAt = new(0, 0), Hours = 12, ConfirmedBy = "me", ConfirmedAt = DateTimeOffset.UtcNow }); return db.SaveChangesAsync(Ct); });
        Assert.Null((await AskAsync(new(apply.Id, WorkOutcome.Applied) { ShuttingDown = true, Changes = apply.Expected! }, at: At(1))).Order);
        Assert.Equal((JobState.Applied, 1), ((await LastAsync()).State, await QueryAsync(db => db.SoftwareJobs.CountAsync(Ct))));
        Assert.Contains("said that it shuts down", await admin.GetStringAsync(url, Ct));

        // It is silent now, and that is no news. Later it is.
        async Task<bool> IsSilentAsync(DateTimeOffset heard)
        {
            await QueryAsync(db => db.Agents.ExecuteUpdateAsync(a => a.SetProperty(x => x.LastContactAt, heard), Ct));
            await using var scope = _app.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<FindProblems>().LookAsync(DateTimeOffset.UtcNow.AddDays(1), Ct)).Exists(p => p.Kind == AlertKind.Agent);
        }
        Assert.False(await IsSilentAsync(DateTimeOffset.UtcNow));
        Assert.True(await IsSilentAsync(DateTimeOffset.UtcNow.AddHours(1)));
    }

    /// <summary>A UPS that the agent of server-1 reads, and that feeds that machine.</summary>
    private async Task<Device> AddUpsAsync()
    {
        var ups = new Device();
        (ups.Entered.Name, ups.Entered.Kind) = ("ups-1", DeviceKind.Ups);
        await QueryAsync(db =>
        {
            db.AddRange(ups, new Cable { Kind = CableKind.Power, FromId = _device.Id, ToId = ups.Id });
            db.Records.Add(new() { SourceId = _source.Id, Key = "ups/nut:rack", DeviceId = ups.Id, Facts = new("ups/nut:rack") { Ups = new("nut:rack", PowerFrom.Mains) } });
            return db.SaveChangesAsync(Ct);
        });
        return ups;
    }

    private Task<int> SayAsync(Device ups, UpsFact facts, TimeSpan ago = default) => QueryAsync(async db =>
    {
        var record = await db.Records.SingleAsync(r => r.DeviceId == ups.Id && r.SourceId == _source.Id, Ct);
        (record.Facts, record.LastSeenAt) = (record.Facts with { Ups = facts }, DateTimeOffset.UtcNow - ago);
        return await db.SaveChangesAsync(Ct);
    });

    private static UpsFact OnBattery(int minutes, int charge = 90) => new("nut:rack", PowerFrom.Battery) { Charge = charge, RuntimeSeconds = minutes * 60 };

    private Task RuleAsync(Device ups, params Guid[] machines) => QueryAsync(db =>
    {
        db.BatteryRules.Add(new() { DeviceId = ups.Id, SourceId = _source.Id, Machines = [.. machines], Minutes = 10, Charge = 30, ConfirmedBy = "me", ConfirmedAt = DateTimeOffset.UtcNow });
        return db.SaveChangesAsync(Ct);
    });

    private static WorkResult Off(WorkOrder order) => new(order.Id, WorkOutcome.Applied) { ShuttingDown = true, Changes = [new("shutdown", "This machine", SoftwareForm.SystemUpdate, "running", "off")] };

    [Fact]
    public async Task An_admin_confirms_what_shuts_down_with_a_ups()
    {
        await SetUpAsync();
        await AddMachineAsync("server-2", allowed: false);
        var ups = await AddUpsAsync();
        var page = $"/ups/{ups.Id}/shutdown";
        await _app.ReadyAsync();
        Assert.Equal("/sign-in", (await _app.Browser().GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
        var viewer = await _app.SignedInAsync(Role.Viewer);
        Assert.Equal("/access-denied", (await viewer.GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
        var @operator = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("Not set up", await @operator.GetStringAsync(page, Ct));
        Assert.Equal("/access-denied", (await @operator.GetAsync($"{page}/edit", Ct)).Headers.Location?.AbsolutePath);

        var admin = await AdminAsync();
        var edit = await admin.GetStringAsync($"{page}/edit", Ct);
        Assert.Contains($"value=\"{_source.Id}\" checked", edit); // the cables say that it is behind this UPS
        Assert.Contains("Gets its power from here", edit);
        Assert.Contains("Changes are not allowed for this machine", edit);
        foreach (var (minutes, charge) in new[] { ("4", ""), ("", "99") })
            Assert.Contains("Choose from", await (await admin.SubmitAsync($"{page}/edit", new() { ["Input.Minutes"] = minutes, ["Input.Charge"] = charge, ["Input.Machines"] = $"{_source.Id}" })).TextAsync());
        Assert.Contains("at least one machine", await (await admin.SubmitAsync($"{page}/edit", new() { ["Input.Minutes"] = "10" })).TextAsync());
        Assert.Contains("is gone", await (await admin.SubmitAsync($"{page}/edit", new() { ["Input.Minutes"] = "10", ["Input.Machines"] = $"{Guid.NewGuid()}" })).TextAsync());
        Assert.Equal(page, (await admin.SubmitAsync($"{page}/edit", new() { ["Input.Minutes"] = "10", ["Input.Machines"] = $"{_source.Id}" })).Headers.Location?.ToString());

        // Off until it is confirmed, by an Admin with two-factor sign-in and the password.
        await SayAsync(ups, OnBattery(5));
        Assert.Null((await AskAsync()).Order);
        foreach (var handler in new[] { "TurnOn", "TurnOff", "Delete" })
            Assert.Equal("/access-denied", (await PostAsync(@operator, handler)).Headers.Location?.AbsolutePath);
        Assert.Contains("two-factor", await (await (await _app.SignedInAsync(Role.Admin)).SubmitAsync(page, [], "?handler=TurnOn")).TextAsync());
        Assert.Contains("password is wrong", await (await admin.SubmitAsync(page, new() { ["password"] = "guess" }, "?handler=TurnOn")).TextAsync());
        Assert.Null((await AskAsync()).Order);
        Assert.Equal(page, (await admin.SubmitAsync(page, new() { ["password"] = NexusApp.Password }, "?handler=TurnOn")).Headers.Location?.ToString());
        Assert.Contains("Confirmed by", await admin.GetStringAsync(page, Ct));

        // Any change takes the confirmation back.
        await admin.SubmitAsync($"{page}/edit", new() { ["Input.Charge"] = "50", ["Input.Machines"] = $"{_source.Id}" });
        Assert.Null((await QueryAsync(db => db.BatteryRules.AsNoTracking().SingleAsync(Ct))).ConfirmedAt);
        Assert.Null((await AskAsync()).Order);
        Assert.Equal("/ups", (await admin.SubmitAsync(page, [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Equal(0, await QueryAsync(db => db.BatteryRules.CountAsync(Ct)));

        async Task<HttpResponseMessage> PostAsync(HttpClient browser, string handler)
        {
            var token = System.Text.RegularExpressions.Regex.Match(await browser.GetStringAsync("/account/password", Ct), "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
            return await browser.PostAsync($"{page}?handler={handler}", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), Ct);
        }
    }

    [Fact]
    public async Task A_machine_shuts_down_once_when_the_battery_runs_low()
    {
        await SetUpAsync();
        var ups = await AddUpsAsync();
        await RuleAsync(ups, _source.Id);
        async Task<bool> GoesOffAsync(UpsFact facts, TimeSpan ago = default)
        {
            await SayAsync(ups, facts, ago);
            return (await AskAsync()).Order is not null;
        }
        Assert.False(await GoesOffAsync(new("nut:rack", PowerFrom.Mains) { Charge = 5, RuntimeSeconds = 60 })); // it charges again
        Assert.False(await GoesOffAsync(OnBattery(11)));
        Assert.False(await GoesOffAsync(OnBattery(5) with { IsTesting = true }));
        Assert.False(await GoesOffAsync(OnBattery(5) with { IsLost = true }));
        Assert.False(await GoesOffAsync(OnBattery(5), TimeSpan.FromMinutes(6))); // too long ago
        await SayAsync(ups, OnBattery(5));
        Assert.Null((await AskAsync(knowsPower: false)).Order);
        await QueryAsync(db => db.BatteryRules.ExecuteUpdateAsync(r => r.SetProperty(x => x.StartedAt, (DateTimeOffset?)null), Ct));

        // A preview that somebody looks at gives way.
        var preview = Guid.Parse((await StartAsync(await AdminAsync(), Page, "UpdateAll")).Split('/')[^1]);
        await SayAsync(ups, OnBattery(60, charge: 30));
        var order = (await AskAsync()).Order!;
        Assert.Equal((WorkStep.Apply, WorkAction.ShutDown), (order.Step, order.Action));
        Assert.Equal(JobState.Cancelled, await QueryAsync(db => db.SoftwareJobs.Where(j => j.Id == preview).Select(j => j.State).SingleAsync(Ct)));

        // An order that never arrived did nothing, so it is given again. One that arrived is not.
        order = (await AskAsync()).Order!;
        Assert.Equal(WorkAction.ShutDown, order.Action);
        Assert.Null((await AskAsync(Off(order))).Order);
        var job = await LastAsync();
        Assert.Equal((JobState.Applied, "me, with the rule for the battery of ups-1"), (job.State, job.By));
        Assert.Null((await AskAsync()).Order); // somebody turned it on again

        await using (var scope = _app.Services.CreateAsyncScope())
            Assert.Contains((await scope.ServiceProvider.GetRequiredService<FindProblems>().LookAsync(DateTimeOffset.UtcNow, Ct)), p => p is { Kind: AlertKind.Ups, Stage: 2 });

        // With the power back, the next cut counts again.
        Assert.False(await GoesOffAsync(new("nut:rack", PowerFrom.Mains)));
        Assert.True(await GoesOffAsync(OnBattery(60) with { IsBatteryLow = true }));
    }

    [Fact]
    public async Task Another_agent_can_not_say_that_a_battery_runs_low()
    {
        await SetUpAsync();
        var other = await AddMachineAsync("server-2");
        var ups = await AddUpsAsync();
        await RuleAsync(ups, _source.Id);
        await QueryAsync(db => { db.Records.Add(new() { SourceId = other.Id, Key = "ups/nut:rack", DeviceId = ups.Id, Facts = new("ups/nut:rack") { Ups = OnBattery(1) } }); return db.SaveChangesAsync(Ct); });
        Assert.Null((await AskAsync()).Order);
    }

    [Fact]
    public async Task What_nexus_needs_stays_on_when_a_battery_runs_low()
    {
        await SetUpAsync(runsNexus: true);
        var ups = await AddUpsAsync();
        await RuleAsync(ups, _source.Id);
        await SayAsync(ups, OnBattery(5));
        Assert.Null((await AskAsync()).Order);
        Assert.Null((await AskAsync()).Order);
        var job = await QueryAsync(db => db.SoftwareJobs.AsNoTracking().SingleAsync(Ct)); // said once
        Assert.Equal(JobState.Cancelled, job.State);
        Assert.Contains("is protected", job.Message);
    }

    [Fact]
    public async Task Machines_go_off_in_an_order_when_a_battery_runs_low()
    {
        await SetUpAsync();
        var host = await AddMachineAsync("server-2");
        var hostDevice = await QueryAsync(db => db.Records.Where(r => r.SourceId == host.Id).Select(r => r.DeviceId!.Value).SingleAsync(Ct));
        var guest = await AddMachineAsync("guest", inside: hostDevice);
        var ups = await AddUpsAsync();
        await RuleAsync(ups, _source.Id, host.Id, guest.Id);
        await SayAsync(ups, OnBattery(5));
        Task<int> LaterAsync() => QueryAsync(db => db.SoftwareJobs.ExecuteUpdateAsync(j => j.SetProperty(x => x.EndedAt, DateTimeOffset.UtcNow.AddMinutes(-2)), Ct));

        // The one that reads the UPS waits for all, and the host for its guest.
        Assert.Equal((null, 10), await AskedAsync(_credential));
        Assert.Equal((null, 10), await AskedAsync(host.Credential));
        await AskAsync(Off((await AskAsync(credential: guest.Credential)).Order!), credential: guest.Credential);
        Assert.Equal((null, 10), await AskedAsync(host.Credential)); // it is still busy with going off
        await LaterAsync();
        await AskAsync(Off((await AskAsync(credential: host.Credential)).Order!), credential: host.Credential);
        Assert.Equal((null, 10), await AskedAsync(_credential));
        await LaterAsync();
        Assert.Equal(WorkAction.ShutDown, (await AskAsync()).Order!.Action);

        async Task<(WorkOrder?, int?)> AskedAsync(string credential) => await AskAsync(credential: credential) is var answer ? (answer.Order, answer.WaitSeconds) : default;
    }

    [Fact]
    public async Task Nobody_waits_when_the_battery_is_nearly_empty_or_the_others_take_too_long()
    {
        await SetUpAsync();
        var other = await AddMachineAsync("server-2");
        var ups = await AddUpsAsync();
        await RuleAsync(ups, _source.Id, other.Id);
        await SayAsync(ups, OnBattery(5));
        Assert.Equal(10, (await AskAsync()).WaitSeconds);
        await QueryAsync(db => db.BatteryRules.ExecuteUpdateAsync(r => r.SetProperty(x => x.StartedAt, DateTimeOffset.UtcNow.AddMinutes(-6)), Ct));
        Assert.NotNull((await AskAsync()).Order);

        await QueryAsync(async db => { await db.SoftwareJobs.ExecuteDeleteAsync(Ct); return await db.BatteryRules.ExecuteUpdateAsync(r => r.SetProperty(x => x.StartedAt, (DateTimeOffset?)null), Ct); });
        await SayAsync(ups, OnBattery(5) with { IsBatteryLow = true });
        Assert.NotNull((await AskAsync()).Order);
    }

    [Fact]
    public async Task A_device_is_woken_by_a_machine_in_its_network()
    {
        await SetUpAsync();
        var elsewhere = await AddMachineAsync("server-2");
        var closed = await AddMachineAsync("server-3", allowed: false);
        Device Sleeper(string name, string mac, Guid? inside = null, string? ip = null)
        {
            var device = new Device { ParentId = inside };
            device.Entered.Name = name;
            device.Interfaces.Add(new() { Name = "eth0", Mac = MacAddress.Parse(mac) });
            if (ip is not null)
                device.Interfaces[0].Addresses.Add(new() { Ip = IPAddress.Parse(ip) });
            return device;
        }
        var (nas, unknown, guest, phone) = (Sleeper("nas-1", "00:00:5e:00:53:01", ip: "192.0.2.9"), Sleeper("printer", "00:00:5e:00:53:02"), Sleeper("guest", "00:00:5e:00:53:03", _device.Id), Sleeper("phone", "02:00:5e:00:53:04"));
        await QueryAsync(async db =>
        {
            db.Devices.AddRange(nas, unknown, guest, phone);
            foreach (var agent in await db.Agents.ToListAsync(Ct))
                agent.Networks = [agent.SourceId == elsewhere.Id ? "198.51.100.0/24" : "192.0.2.0/24"];
            return await db.SaveChangesAsync(Ct);
        });
        var admin = await AdminAsync();
        var page = $"/devices/{nas.Id}/wake";
        foreach (var role in new[] { Role.Viewer, Role.Operator })
        {
            var other = await _app.SignedInAsync(role);
            Assert.Equal("/access-denied", (await other.GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
            Assert.DoesNotContain(page, await other.GetStringAsync($"/devices/{nas.Id}", Ct));
        }
        Assert.Contains(page, await admin.GetStringAsync($"/devices/{nas.Id}", Ct));
        foreach (var other in new[] { guest, phone })
        {
            Assert.DoesNotContain("/wake", await admin.GetStringAsync($"/devices/{other.Id}", Ct));
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/devices/{other.Id}/wake", Ct)).StatusCode);
        }

        // Only from where it can arrive, and by a machine that may be changed.
        var html = await admin.GetStringAsync(page, Ct);
        Assert.Contains("server-1, to 00:00:5e:00:53:01 in 192.0.2.0/24", html);
        Assert.DoesNotContain("server-2", html);
        Assert.DoesNotContain("server-3", html);
        html = await admin.GetStringAsync($"/devices/{unknown.Id}/wake", Ct);
        Assert.Contains("server-2, to 00:00:5e:00:53:02 in 198.51.100.0/24", html); // its address isn't known
        Assert.Contains("know its address", html);

        var way = new Dictionary<string, string> { ["Way"] = $"{_source.Id}|00:00:5e:00:53:01|192.0.2.0/24" };
        foreach (var wrong in new[] { "", $"{_source.Id}|00:00:5e:00:53:99|192.0.2.0/24", $"{elsewhere.Id}|00:00:5e:00:53:01|192.0.2.0/24", $"{closed.Id}|00:00:5e:00:53:01|192.0.2.0/24" })
            Assert.Contains("Choose another way", WebUtility.HtmlDecode(await (await admin.SubmitAsync(page, new() { ["Way"] = wrong })).TextAsync()));
        Assert.Contains("two-factor", await (await (await _app.SignedInAsync(Role.Admin)).SubmitAsync(page, way)).TextAsync());

        // Nothing is sent before somebody confirmed it.
        var url = await StartAsync(admin, page, "", way);
        Assert.Contains("Wake nas-1", await admin.GetStringAsync(url, Ct));
        Assert.Null((await AskAsync()).Order);
        Assert.Equal(url, (await ConfirmAsync(admin, url)).Headers.Location?.ToString());
        var order = (await AskAsync()).Order!;
        Assert.Equal((WorkStep.Apply, WorkAction.Wake, new WakeTarget("00:00:5e:00:53:01", "192.0.2.0/24")), (order.Step, order.Action, order.Wake));
        await AskAsync(new(order.Id, WorkOutcome.Applied) { Changes = [Update] });
        Assert.Contains("server-1 sent the packet", await admin.GetStringAsync(url, Ct));
        Assert.Equal(("nas-1", nas.Id), await QueryAsync(async db => await db.Events.Where(e => e.Kind == EventKind.Changed).Select(e => new ValueTuple<string, Guid>(e.Subject, e.DeviceId!.Value)).SingleAsync(Ct)));

        // An agent that is off, or too old, is no way.
        await AskAsync(knowsPower: false);
        Assert.Contains("No machine can do that now", await admin.GetStringAsync(page, Ct));
    }

    [Fact]
    public async Task Machines_with_the_same_name_can_be_told_apart()
    {
        await SetUpAsync();
        var twin = new Device();
        twin.Entered.Name = "SERVER-1";
        twin.Entered.Kind = DeviceKind.VirtualMachine;
        twin.Interfaces.Add(new() { Name = "eth0", Addresses = { new() { Ip = IPAddress.Parse("192.0.2.7") } } });
        await QueryAsync(db => { db.Devices.Add(twin); return db.SaveChangesAsync(Ct); });
        var html = await (await AdminAsync()).GetStringAsync("/protection", Ct);
        Assert.Contains("server-1 (other; from the agent server-1)", html);
        Assert.Contains("SERVER-1 (virtual machine; 192.0.2.7; entered by hand)", html);
        Assert.Contains("Some devices have the same name", html);
    }

    /// <summary>This very moment, with an offset that puts it in this hour of the day, so that tests don't depend on the time of day.</summary>
    private static DateTimeOffset At(int hour)
    {
        var now = DateTimeOffset.UtcNow;
        var offset = hour - now.Hour;
        return now.ToOffset(TimeSpan.FromHours(offset < -12 ? offset + 24 : offset > 12 ? offset - 24 : offset));
    }

    [Fact]
    public async Task A_rule_works_once_in_its_window_after_it_was_confirmed()
    {
        await SetUpAsync();
        var admin = await AdminAsync("rules");
        var response = await admin.SubmitAsync("/software/rules/new", new()
        {
            ["Input.Name"] = "At night", ["Input.SecurityOnly"] = "true", ["Input.StartsAt"] = "00:30", ["Input.Hours"] = "2", ["Input.MayRestart"] = "true", ["Input.Machines"] = _source.Id.ToString(),
            ["Input.Days[0]"] = "Monday", ["Input.Days[1]"] = "Tuesday", ["Input.Days[2]"] = "Wednesday", ["Input.Days[3]"] = "Thursday", ["Input.Days[4]"] = "Friday", ["Input.Days[5]"] = "Saturday", ["Input.Days[6]"] = "Sunday",
        });
        var url = response.Headers.Location?.ToString();
        Assert.True(url is not null, await response.TextAsync());
        Assert.Null((await AskAsync(at: At(1))).Order); // saved is not confirmed

        var password = new Dictionary<string, string> { ["password"] = NexusApp.Password };
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Operator)).SubmitAsync(url!, password, "?handler=TurnOn")).Headers.Location?.AbsolutePath);
        Assert.Contains("two-factor", await (await (await _app.SignedInAsync(Role.Admin)).SubmitAsync(url!, password, "?handler=TurnOn")).TextAsync());
        Assert.Contains("password is wrong", await (await admin.SubmitAsync(url!, new() { ["password"] = "guess" }, "?handler=TurnOn")).TextAsync());
        await admin.SubmitAsync(url!, password, "?handler=TurnOn");

        Assert.Null((await AskAsync(at: At(4))).Order); // outside of it
        Assert.Null((await AskAsync(at: At(1).AddHours(3))).Order); // a clock that is wrong
        var order = (await AskAsync(at: At(1))).Order!;
        Assert.Equal((WorkStep.Apply, WorkAction.UpdateAll, true, true, null), (order.Step, order.Action, order.SecurityOnly, order.MayRestart, order.Expected));
        Assert.InRange(order.Until!.Value - DateTimeOffset.UtcNow, TimeSpan.Zero, TimeSpan.FromHours(2));
        Assert.Null((await AskAsync(new(order.Id, WorkOutcome.Refused) { Message = "It would remove x." }, at: At(1))).Order); // once
        Assert.StartsWith("rules, with the rule At night", (await LastAsync()).By);
        await using var scope = _app.Services.CreateAsyncScope();
        Assert.Contains(await scope.ServiceProvider.GetRequiredService<FindProblems>().LookAsync(DateTimeOffset.UtcNow, Ct), p => p.Kind == AlertKind.Software);
        Assert.Contains("At night", await admin.GetStringAsync("/software/rules", Ct));

        // Any change to it turns it off.
        await admin.SubmitAsync(url + "/edit", new() { ["Input.Name"] = "At night", ["Input.SecurityOnly"] = "false", ["Input.StartsAt"] = "00:30", ["Input.Hours"] = "2", ["Input.Machines"] = _source.Id.ToString(), ["Input.Days"] = "Monday" });
        Assert.Null(await QueryAsync(db => db.UpdateRules.Select(r => r.ConfirmedAt).SingleAsync(Ct)));
    }

    [Fact]
    public void A_window_can_go_past_midnight()
    {
        var rule = new UpdateRule { Days = [DayOfWeek.Friday], StartsAt = new(23, 0), Hours = 3 };
        DateTimeOffset On(int day, int hour) => new(2026, 1, day, hour, 0, 0, TimeSpan.FromHours(1)); // the 2nd is a Friday
        Assert.Equal(On(2, 23).ToUniversalTime(), rule.WindowAt(On(2, 23)));
        Assert.Equal(On(2, 23).ToUniversalTime(), rule.WindowAt(On(3, 1)));
        Assert.Null(rule.WindowAt(On(3, 2)));
        Assert.Null(rule.WindowAt(On(3, 23)));
        Assert.Null(rule.WindowAt(On(2, 1)));
    }

    /// <summary>One more machine, next to server-1.</summary>
    /// <returns>Its source, and the credential of its agent.</returns>
    private async Task<(Guid Id, string Credential)> AddMachineAsync(string name, bool allowed = true, Guid? inside = null, bool runsNexus = false)
    {
        var credential = AgentSecret.Create();
        var source = new Source { Name = name, Kind = SourceKind.Agent, Enabled = true, ChangesEnabled = allowed };
        var device = new Device { ParentId = inside };
        device.Entered.Name = name;
        await QueryAsync(async db =>
        {
            db.Sources.Add(source);
            db.Agents.Add(new() { SourceId = source.Id, CredentialHash = AgentSecret.Hash(credential), Version = "1.0", System = "linux-x64", LastContactAt = DateTimeOffset.UtcNow });
            db.Devices.Add(device);
            db.Records.Add(new() { SourceId = source.Id, Key = "host", DeviceId = device.Id, Facts = new("host") { IsWhole = true } });
            if (runsNexus)
                db.Protections.Add(new() { DeviceId = device.Id, IsNexus = true });
            return await db.SaveChangesAsync(Ct);
        });
        await AskAsync(software: Software(), credential: credential);
        return (source.Id, credential);
    }

    /// <summary>A page takes a list as the same name several times, which <see cref="BrowserExtensions.SubmitAsync"/> can't send, so they go by number.</summary>
    private static Dictionary<string, string> Chosen(params Guid[] machines) => machines.Index().ToDictionary(m => $"Machines[{m.Index}]", m => m.Item.ToString());

    private static async Task<string> BatchAsync(HttpClient browser, string handler, Dictionary<string, string> fields, string page = "/software")
    {
        var response = await browser.SubmitAsync(page, fields, handler == "" ? "" : $"?handler={handler}");
        var address = response.Headers.Location?.ToString();
        Assert.True(address?.StartsWith("/software/batches/"), address ?? await response.TextAsync());
        return address!;
    }

    private Task<Dictionary<string, SoftwareJob>> JobsAsync(string batch) =>
        QueryAsync(db => db.SoftwareJobs.AsNoTracking().Where(j => j.BatchId == Guid.Parse(batch.Substring("/software/batches/".Length))).ToDictionaryAsync(j => j.Machine, Ct));

    /// <summary>What the button on the page sends: only the previews that were on it.</summary>
    private static async Task<string?> ConfirmQueryAsync(HttpClient browser, string batch) =>
        System.Text.RegularExpressions.Regex.Match(WebUtility.HtmlDecode(await browser.GetStringAsync(batch, Ct)), @"\?handler=Confirm[^""]*") is { Success: true } match ? match.Value : null;

    [Fact]
    public async Task Several_machines_are_previewed_and_confirmed_together()
    {
        await SetUpAsync();
        var (second, third, closed) = (await AddMachineAsync("server-2"), await AddMachineAsync("server-3"), await AddMachineAsync("server-4", allowed: false));
        var admin = await AdminAsync();
        var html = await admin.GetStringAsync("/software?choose=security", Ct);
        Assert.Equal(3, html.Split("checked=\"checked\"").Length - 1);
        Assert.Contains("Security updates (3)", html);
        Assert.Contains("Choose at least one machine", await (await admin.SubmitAsync("/software", [], "?handler=UpdateAll")).TextAsync());

        // One that may not be changed is left out, also when somebody asks for it anyway, and the others go on.
        var batch = await BatchAsync(admin, "UpdateSecurity", Chosen(_source.Id, second.Id, third.Id, closed.Id));
        var jobs = await JobsAsync(batch);
        Assert.Equal((4, JobState.Cancelled), (jobs.Count, jobs["server-4"].State));
        Assert.Contains("not turned on", jobs["server-4"].Message);
        Assert.Null((await AskAsync(credential: closed.Credential)).Order);
        Assert.Contains("Install security updates on 3 machines", await admin.GetStringAsync(batch, Ct));

        // It can't be confirmed as long as a preview could still appear unseen.
        foreach (var credential in new[] { _credential, second.Credential })
        {
            var plan = (await AskAsync(credential: credential)).Order!;
            Assert.Equal((WorkStep.Plan, WorkAction.UpdateAll, true), (plan.Step, plan.Action, plan.SecurityOnly));
            await AskAsync(new(plan.Id, WorkOutcome.Planned) { Changes = [Update] }, credential: credential);
        }
        Assert.Null(await ConfirmQueryAsync(admin, batch));
        await admin.SubmitAsync(batch, [], "?handler=DontWait");
        Assert.Null((await AskAsync(credential: third.Credential)).Order);
        var confirm = await ConfirmQueryAsync(admin, batch);
        Assert.Equal(2, confirm!.Split("&jobs=").Length - 1);

        // Nobody else, not without the password, and nothing that wasn't on the page.
        var @operator = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("server-2", await @operator.GetStringAsync(batch, Ct));
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Viewer)).GetAsync(batch, Ct)).Headers.Location?.AbsolutePath);
        foreach (var handler in new[] { confirm, "?handler=DontWait", "?handler=Cancel", $"?handler=LeaveOut&job={jobs["server-1"].Id}" })
            Assert.Equal((handler, "/access-denied"), (handler, (await @operator.SubmitAsync(batch, [], handler)).Headers.Location?.AbsolutePath));
        foreach (var handler in new[] { "UpdateSecurity", "UpdateAll", "Restart", "ShutDown" })
            Assert.Equal((handler, "/access-denied"), (handler, (await @operator.SubmitAsync("/software", Chosen(_source.Id), $"?handler={handler}")).Headers.Location?.AbsolutePath));
        Dictionary<string, string> password = new() { ["password"] = NexusApp.Password };
        Assert.Contains("made this preview", await (await (await AdminAsync()).SubmitAsync(batch, password, confirm)).TextAsync());
        Assert.Contains("password is wrong", await (await admin.SubmitAsync(batch, new() { ["password"] = "guess" }, confirm)).TextAsync());
        Assert.Contains("nothing here to confirm", await (await admin.SubmitAsync(batch, password, $"?handler=Confirm&jobs={Guid.NewGuid()}")).TextAsync());
        Assert.All((await JobsAsync(batch)).Values, j => Assert.NotEqual(JobState.Confirmed, j.State));
        await admin.SubmitAsync(batch, password, $"?handler=Confirm&jobs={jobs["server-1"].Id}");
        jobs = await JobsAsync(batch);
        Assert.Equal((JobState.Confirmed, JobState.Planned), (jobs["server-1"].State, jobs["server-2"].State));

        Assert.Equal(batch, (await admin.SubmitAsync(batch, password, (await ConfirmQueryAsync(admin, batch))!)).Headers.Location?.ToString());
        foreach (var (credential, outcome) in new[] { (_credential, WorkOutcome.Applied), (second.Credential, WorkOutcome.Partial) })
        {
            var apply = (await AskAsync(credential: credential)).Order!;
            Assert.Equal((WorkStep.Apply, Update), (apply.Step, apply.Expected!.Single()));
            await AskAsync(new(apply.Id, outcome) { Changes = [Update], Message = outcome == WorkOutcome.Partial ? "The disk is full." : null }, credential: credential);
        }
        html = await admin.GetStringAsync(batch, Ct);
        Assert.Contains("1 of 2 went well", html);
        Assert.Contains("The disk is full", html);
        Assert.Contains("These need a restart", html);
        Assert.DoesNotContain("hx-trigger", html); // nothing to wait for
        Assert.Contains(batch, await admin.GetStringAsync("/software", Ct));
        Assert.Equal(2, await QueryAsync(db => db.Audit.CountAsync(a => a.Action == "software.confirmed", Ct)));
    }

    [Fact]
    public async Task One_program_is_updated_wherever_it_waits()
    {
        await SetUpAsync();
        var (second, closed) = (await AddMachineAsync("server-2"), await AddMachineAsync("server-3", allowed: false));
        await AskAsync(software: Software("3.0.2-1")); // server-1 has it already
        var admin = await AdminAsync();
        var html = await admin.GetStringAsync("/software/updates?q=openssl", Ct);
        Assert.DoesNotContain(">server-1<", html);
        Assert.Contains(">server-2<", html);
        Assert.Contains("Changes not allowed", html);

        Dictionary<string, string> chosen = new() { ["Targets"] = "Package|openssl" };
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Operator)).SubmitAsync("/software/updates", chosen)).Headers.Location?.AbsolutePath);
        Assert.Contains("two-factor", await (await (await _app.SignedInAsync(Role.Admin)).SubmitAsync("/software/updates", chosen)).TextAsync());
        Assert.Contains("Choose at least one program", await (await admin.SubmitAsync("/software/updates", [])).TextAsync());
        Assert.Contains("No machine", await (await admin.SubmitAsync("/software/updates", new() { ["Targets"] = "Package|bash" })).TextAsync());

        var batch = await BatchAsync(admin, "", chosen, "/software/updates");
        Assert.Equal(["server-2"], (await JobsAsync(batch)).Keys);
        var plan = (await AskAsync(credential: second.Credential)).Order!;
        Assert.Equal((WorkAction.Update, new WorkTarget("openssl", SoftwareForm.Package)), (plan.Action, plan.Targets.Single()));
        Assert.Null((await AskAsync(credential: closed.Credential)).Order);
        await admin.SubmitAsync(batch, [], "?handler=Cancel");
        Assert.Null((await AskAsync(credential: second.Credential)).Order);
        Assert.Contains("Nothing was changed", await admin.GetStringAsync(batch, Ct));
    }

    [Fact]
    public async Task A_host_is_not_restarted_together_with_what_runs_in_it()
    {
        await SetUpAsync();
        var guest = await AddMachineAsync("guest-1", inside: _device.Id);
        var other = await AddMachineAsync("server-2");
        var admin = await AdminAsync();

        // The updates go on, but the host waits with its restart.
        var fields = Chosen(_source.Id, guest.Id, other.Id);
        fields["MayRestart"] = "true";
        var jobs = await JobsAsync(await BatchAsync(admin, "UpdateAll", fields));
        Assert.Equal((false, true, true), (jobs["server-1"].MayRestart, jobs["guest-1"].MayRestart, jobs["server-2"].MayRestart));
        Assert.Contains("guest-1 runs in server-1", string.Join(" ", jobs["server-1"].Notes));
        await QueryAsync(db => db.SoftwareJobs.ExecuteDeleteAsync(Ct));

        jobs = await JobsAsync(await BatchAsync(admin, "Restart", Chosen(_source.Id, guest.Id)));
        Assert.Equal((JobState.Cancelled, JobState.Asked), (jobs["server-1"].State, jobs["guest-1"].State));

        await QueryAsync(db => db.SoftwareJobs.ExecuteDeleteAsync(Ct));
        jobs = await JobsAsync(await BatchAsync(admin, "ShutDown", Chosen(_source.Id, guest.Id)));
        Assert.Equal((JobState.Cancelled, JobState.Asked), (jobs["server-1"].State, jobs["guest-1"].State));
        Assert.Contains("Shut down server-1 by itself", jobs["server-1"].Message);

        // What Nexus runs on still gets its updates, and is never restarted.
        await QueryAsync(db => db.SoftwareJobs.ExecuteDeleteAsync(Ct));
        var nexus = await AddMachineAsync("nexus-2", runsNexus: true);
        jobs = await JobsAsync(await BatchAsync(admin, "UpdateAll", new(Chosen(nexus.Id, other.Id)) { ["MayRestart"] = "true" }));
        Assert.Equal((JobState.Asked, false, true), (jobs["nexus-2"].State, jobs["nexus-2"].MayRestart, jobs["server-2"].MayRestart));
        await QueryAsync(db => db.SoftwareJobs.ExecuteDeleteAsync(Ct));
        jobs = await JobsAsync(await BatchAsync(admin, "Restart", Chosen(nexus.Id, other.Id)));
        Assert.Equal((JobState.Cancelled, JobState.Asked), (jobs["nexus-2"].State, jobs["server-2"].State));
    }

    [Fact]
    public async Task Vulnerabilities_are_found_and_go_with_the_update()
    {
        await SetUpAsync();
        await QueryAsync(db =>
        {
            db.VulnerabilityFeeds.AddRange(new VulnerabilityFeed { Name = VulnerabilityFeed.Exploited, Items = ["CVE-2026-0001"], ReadAt = DateTimeOffset.UtcNow }, new VulnerabilityFeed { Name = "debian:bookworm", ReadAt = DateTimeOffset.UtcNow });
            db.KnownVulnerabilities.AddRange(new KnownVulnerability { Feed = "debian:bookworm", Package = "openssl", Cve = "CVE-2026-0001", Fixed = "3.0.2-1", Severity = Severity.High, Summary = "<i>bad</i>" },
                new KnownVulnerability { Feed = "debian:bookworm", Package = "bash", Cve = "CVE-2026-0002" }, new KnownVulnerability { Feed = "debian:trixie", Package = "bash", Cve = "CVE-2026-0003" });
            return db.SaveChangesAsync(Ct);
        });
        var before = Software();
        before.Items.Add(new("new", "new", SoftwareForm.Package) { Version = "1" });
        await AskAsync(software: before);
        var browser = await _app.SignedInAsync(Role.Operator);
        var html = await browser.GetStringAsync("/software/vulnerabilities", Ct);
        Assert.Contains("CVE-2026-0001", html);
        Assert.Contains("Used in attacks", html);
        Assert.Contains("&lt;i&gt;bad", html);
        Assert.DoesNotContain("CVE-2026-0002", html);
        html = await browser.GetStringAsync($"/software/vulnerabilities?all=true&machine={_source.Id}", Ct);
        Assert.Contains("CVE-2026-0002", html);
        Assert.DoesNotContain("CVE-2026-0003", html);
        Assert.Contains("1 used in attacks", await browser.GetStringAsync("/software?q=OPENSSL", Ct));
        async Task<bool> AlertsAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<FindProblems>().LookAsync(DateTimeOffset.UtcNow, Ct)).Exists(p => p.Kind == AlertKind.Vulnerability);
        }
        Assert.True(await AlertsAsync());
        await AskAsync(software: Software("3.0.2-1"));
        Assert.DoesNotContain("CVE-2026-0001", await browser.GetStringAsync("/software/vulnerabilities", Ct));
        Assert.False(await AlertsAsync());
    }

    [Fact]
    public void Only_pages_and_the_worker_reach_what_changes_software()
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var holders = typeof(SoftwareChanger).Assembly.GetTypes().Where(t => t != typeof(SoftwareChanger) && (t.GetConstructors(all).SelectMany(c => c.GetParameters()).Concat(t.GetMethods(all).SelectMany(m => m.GetParameters())).Any(p => p.ParameterType == typeof(SoftwareChanger))))
            .Select(t => t.DeclaringType ?? t).Distinct();
        Assert.All(holders, t => Assert.True(t.IsAssignableTo(typeof(PageModel)) || t == typeof(Features.Agents.WorkForAgent), t.Name));
    }
}
