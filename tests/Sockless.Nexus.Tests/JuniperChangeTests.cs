using System.Xml.Linq;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Juniper;

namespace Sockless.Nexus.Tests;

/// <summary>Changes over real SSH against the fake switch, which keeps a configuration and takes back what nobody confirms.</summary>
public sealed class JuniperChangeTests(JunosFixture fixture)
{
    private static readonly JuniperChanger Changer = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Show(ChangePlan plan) => string.Join("; ", plan.Values.Select(v => $"{v.What}: {v.Now} > {v.After}"));

    /// <summary>What <see cref="DeviceChanger"/> does when all goes well.</summary>
    private static async Task<ChangePlan> MakeAsync(SourceConnection connection, ChangeRequest request)
    {
        var plan = await Changer.PlanAsync(connection, request, Ct);
        await using var applied = await Changer.ApplyAsync(connection, request, plan, Ct);
        Assert.True((await Changer.PlanAsync(connection, request, Ct)).IsDone);
        await applied.KeepAsync(Ct);
        return plan;
    }

    [Fact]
    public async Task Ports_are_changed_and_put_back_exactly()
    {
        await using var junos = await fixture.StartAsync();
        var connection = await junos.ConnectionAsync();
        var before = await Changer.PlanAsync(connection, new SetPortDescription("ge-0/0/1", null), Ct);
        Assert.True(before.IsDone);
        var original = Normal(await junos.RunAsync("cat /state/running.xml"));

        (ChangeRequest, string)[] changes =
        [
            (new SetPortDescription("ge-0/0/1", "desk <&> \"left\""), "Description:  > desk <&> \"left\""),
            (new SetPortDescription("ge-0/0/10", null), "Description: to the cabinet > "),
            (new SetPortEnabled("ge-0/0/1", false), "Port: On > Off"),
            (new SetPortEnabled("ge-0/0/2", true), "Port: Off > On"),
            (new SetPortVlans("ge-0/0/10", 20, []), "Untagged VLAN: 10 main > 20 iot; Tagged VLANs:  > "),
            (new SetPortVlans("ge-0/0/10", 10, [20, 30]), "Untagged VLAN: 10 main > 10 main; Tagged VLANs:  > 20 iot, 30 guests"),
            (new SetPortVlans("ge-0/0/0", 20, []), "Untagged VLAN: 10 main > 20 iot; Tagged VLANs: 20 iot > "),
            (new SetVlan("sw", 40, "lab"), "VLAN 40:  > lab"),
            (new SetPortVlans("ge-0/0/2", null, [30]), "Untagged VLAN:  > ; Tagged VLANs:  > 30 guests"),
        ];
        foreach (var (request, expected) in changes)
        {
            var plan = await MakeAsync(connection, request);
            Assert.Equal(expected, Show(plan));
            Assert.False(plan.IsDone);
            await MakeAsync(connection, plan.Undo!);
            Assert.True((await Changer.PlanAsync(connection, plan.Undo!, Ct)).IsDone);
        }
        Task<string> RefusedAsync(SetVlan change) => MessageAsync(() => Changer.PlanAsync(connection, change, Ct));
        Assert.Contains("It is called guests", await RefusedAsync(new("sw", 30, "lab")));
        Assert.Contains("another number", await RefusedAsync(new("sw", 40, "guests")));
        Assert.Contains("still used", await RefusedAsync(new("sw", 20, null)));
        Assert.Contains("starts with a letter", await RefusedAsync(new("sw", 40, "a b")));
        // A port without its own mode is now one in access mode, which is the same.
        Assert.Equal(original, Normal(await junos.RunAsync("cat /state/running.xml")));
        Assert.DoesNotContain("commit\ncommit confirmed", await junos.RunAsync("head -8 /state/log"));

        static string Normal(string xml)
        {
            var root = XElement.Parse(xml);
            root.Descendants("port-mode").Where(m => m.Value == "access").Remove();
            return string.Join("\n", root.Descendants("interface").OrderBy(i => i.Element("name")!.Value).Select(i => string.Join(' ', i.DescendantNodes().OfType<XText>().Select(t => t.Value.Trim()).Where(t => t != "").Order()) + (i.Element("disable") is null ? "" : " off")));
        }
    }

    [Fact]
    public async Task Nothing_is_changed_when_something_is_in_the_way()
    {
        await using var junos = await fixture.StartAsync();
        var connection = await junos.ConnectionAsync();
        var request = new SetPortDescription("ge-0/0/1", "x");
        var plan = await Changer.PlanAsync(connection, request, Ct);
        Task<string> RefusedAsync() => MessageAsync(() => Changer.ApplyAsync(connection, request, plan, Ct));

        // Someone else is in the middle of something.
        await junos.RunAsync("sed 's/to ap-hall/half done/' /state/running.xml > /state/candidate.xml && chmod 666 /state/candidate.xml");
        Assert.Contains("not committed yet", await RefusedAsync());
        await junos.RunAsync("cp /state/running.xml /state/candidate.xml; sleep 300 & echo $! > /state/lock");
        Assert.Contains("locked by another", await RefusedAsync());
        await junos.RunAsync("rm /state/lock");

        foreach (var operation in (string[])["edit-config", "validate", "commit"])
        {
            await junos.RunAsync($"touch /state/fail-{operation}");
            Assert.Contains($"{operation} failed", await RefusedAsync());
            await junos.RunAsync($"rm /state/fail-{operation}; cmp /state/running.xml /state/candidate.xml");
        }
        await junos.RunAsync("sed -i 's#<name>ge-0/0/1</name>#<name>ge-0/0/1</name><description>new</description>#' /state/running.xml && cp /state/running.xml /state/candidate.xml && chmod 666 /state/*.xml");
        Assert.Contains("no longer set as the preview", await RefusedAsync());
        Assert.DoesNotContain(">x<", await junos.RunAsync("cat /state/running.xml"));
    }

    [Fact]
    public async Task What_is_not_understood_is_refused()
    {
        await using var junos = await fixture.StartAsync();
        var connection = await junos.ConnectionAsync();
        async Task RefusesAsync(string because, ChangeRequest request, string? sed = null)
        {
            await junos.RunAsync($"rm -rf /state/* && cp /fake/running.xml /state/running.xml && {(sed is null ? "true" : $"sed -i '{sed}' /state/running.xml")} && cp /state/running.xml /state/candidate.xml && chown nexus /state/*");
            Assert.Contains(because, await MessageAsync(() => Changer.PlanAsync(connection, request, Ct)));
        }
        var vlans = new SetPortVlans("ge-0/0/1", 20, []);
        await RefusesAsync("not a port", new SetPortEnabled("me0", false));
        await RefusesAsync("not a port", new SetPortEnabled("ge-0/0/1</name>", false));
        await RefusesAsync("no VLAN 99", new SetPortVlans("ge-0/0/1", 99, []));
        await RefusesAsync("once", new SetPortVlans("ge-0/0/1", 20, [20]));
        await RefusesAsync("one line", new SetPortDescription("ge-0/0/1", "a\nb"));
        await RefusesAsync("range of ports", vlans, "s#<interfaces>#<interfaces><interface-range><name>desks</name><member>ge-0/0/[0-5]</member></interface-range>#");
        await RefusesAsync("range of ports", new SetPortEnabled("ge-0/0/1", false), "s#<interfaces>#<interfaces><interface-range><name>desks</name><member-range><name>ge-0/0/0</name><end-range>ge-0/0/11</end-range></member-range></interface-range>#");
        await RefusesAsync("group", vlans, "s#<interfaces>#<interfaces><apply-groups>g</apply-groups>#");
        await RefusesAsync("bundle", vlans, "s#<name>ge-0/0/1</name>#<name>ge-0/0/1</name><ether-options><ieee-802.3ad><bundle>ae0</bundle></ieee-802.3ad></ether-options>#");
        await RefusesAsync("list of VLANs", vlans, "s#<name>iot</name>#<name>iot</name><interface><name>ge-0/0/1.0</name></interface>#");
        await RefusesAsync("deactivated", vlans, "s#<interface><name>ge-0/0/1<#<interface inactive=\"inactive\"><name>ge-0/0/1<#");
        await RefusesAsync("newer kind", vlans, "s#<vlan><members>main</members></vlan></ethernet#<interface-mode>access</interface-mode><vlan><members>main</members></vlan></ethernet#");

        await junos.RunAsync("sed -i 's/12.3R1.7/21.4R3/' /fake/replies/get-software-information.xml");
        await RefusesAsync("never tested on Junos 21.4R3", new SetPortDescription("ge-0/0/1", "x"));
        await junos.RunAsync("sed -i 's/21.4R3/12.3R1.7/' /fake/replies/get-software-information.xml && sed -i 's/confirmed-commit/other/' /fake/netconf.py");
        await RefusesAsync("take a change back by itself", new SetPortDescription("ge-0/0/1", "x"));
    }

    [Theory]
    [InlineData("drop-commit")]
    [InlineData("drop-after-commit")]
    public async Task A_dropped_connection_leaves_the_old_configuration_in_place(string trouble)
    {
        await using var junos = await fixture.StartAsync();
        var connection = await junos.ConnectionAsync();
        var request = new SetPortEnabled("ge-0/0/1", false);
        var plan = await Changer.PlanAsync(connection, request, Ct);
        await junos.RunAsync("touch /state/" + trouble);
        var lost = await Assert.ThrowsAnyAsync<SourceException>(() => Changer.ApplyAsync(connection, request, plan, Ct));
        Assert.IsNotType<ChangeRefusedException>(lost); // nobody knows

        await junos.RunAsync("rm /state/drop-*; if [ -f /state/deadline ]; then echo 1 > /state/deadline; fi"); // ten minutes later
        Assert.True((await Changer.PlanAsync(connection, request, Ct)).IsSameAs(plan.Values));
        await MakeAsync(connection, request); // and it can be changed again
    }

    [Fact]
    public async Task A_change_can_be_taken_back_before_it_is_confirmed()
    {
        await using var junos = await fixture.StartAsync();
        var connection = await junos.ConnectionAsync();
        var request = new SetPortVlans("ge-0/0/1", 20, []);
        var plan = await Changer.PlanAsync(connection, request, Ct);
        await using (var applied = await Changer.ApplyAsync(connection, request, plan, Ct))
        {
            Assert.True((await Changer.PlanAsync(connection, request, Ct)).IsDone);
            await applied.UndoAsync(Ct);
        }
        Assert.True((await Changer.PlanAsync(connection, request, Ct)).IsSameAs(plan.Values));
        Assert.Equal("no", (await junos.RunAsync("[ -f /state/deadline ] && echo yes || echo no")).Trim());
    }

    private static async Task<string> MessageAsync(Func<Task> action) => (await Assert.ThrowsAsync<ChangeRefusedException>(action)).Message;
}
