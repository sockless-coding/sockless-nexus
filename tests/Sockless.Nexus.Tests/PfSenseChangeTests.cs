using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.PfSense;

namespace Sockless.Nexus.Tests;

/// <summary>Reservations are changed with pfSense's own functions, on the released version and on the one in development.</summary>
public sealed class PfSenseChangeTests(PfSenseFixture fixture)
{
    private const string Laptop = "00:00:5e:00:53:02", Nas = "00:00:5e:00:53:01";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static PfSenseChanger Changer(string version = "2.7.2-RELEASE") => new([version]);

    private static string Show(ChangePlan plan) => string.Join("; ", plan.Values.Select(v => $"{v.What}: {v.Now} > {v.After}"));
    private static async Task<string> MessageAsync(Func<Task> action) => (await Assert.ThrowsAsync<ChangeRefusedException>(action)).Message;

    private static async Task<ChangePlan> MakeAsync(PfSenseChanger changer, SourceConnection connection, ChangeRequest request)
    {
        var plan = await changer.PlanAsync(connection, request, Ct);
        await using var applied = await changer.ApplyAsync(connection, request, plan, Ct);
        Assert.Null(applied.Problem);
        Assert.True((await changer.PlanAsync(connection, request, Ct)).IsDone);
        return plan;
    }

    [Theory]
    [InlineData(PfSenseFixture.Old, "2.7.2-RELEASE")]
    [InlineData(PfSenseFixture.New, "2.9.0-DEVELOPMENT")]
    public async Task A_reservation_is_made_changed_and_removed(string commit, string version)
    {
        await using var pfsense = await fixture.StartAsync(commit);
        var (changer, connection) = (Changer(version), await pfsense.ConnectionAsync());
        var before = await pfsense.RunAsync("grep -A40 '<dhcpd>' /cf/conf/config.xml");

        var made = await MakeAsync(changer, connection, new SetReservation(Laptop, "192.0.2.11", new("192.0.2.11", "laptop", "Anna's <laptop> $(id) `id`")));
        Assert.Equal("Fixed address in LAN:  > 192.0.2.11; Name:  > laptop; Description:  > Anna's <laptop> $(id) `id`", Show(made));
        Assert.Contains("DNS", Assert.Single(made.Notes)); // the fake one doesn't put reservations into DNS
        var seen = (await new PfSenseCollector().CollectAsync(connection, Ct)).Devices.Single(d => d.Key == "mac/" + Laptop);
        Assert.Contains(seen.Interfaces[0].Addresses, a => a.Ip.ToString() == "192.0.2.11" && a.Assignment == Assignment.Reservation);
        Assert.Contains("Sockless Nexus", await pfsense.RunAsync("grep -A6 '<revision>' /cf/conf/config.xml"));
        Assert.NotEqual("0", (await pfsense.RunAsync("ls /cf/conf/backup | grep -c config-")).Trim());
        Assert.Contains("192.0.2.11", await pfsense.RunAsync("cat /var/dhcpd/etc/dhcpd.conf")); // and the server has it

        var moved = await MakeAsync(changer, connection, new SetReservation(Laptop, "192.0.2.12", new("192.0.2.12", null, null)));
        await MakeAsync(changer, connection, moved.Undo!);
        Assert.Equal(made.Values.Select(v => v.After), (await changer.PlanAsync(connection, new SetReservation(Laptop, "192.0.2.11", null), Ct)).Values.Select(v => v.Now));
        await MakeAsync(changer, connection, made.Undo!);
        var removed = await MakeAsync(changer, connection, new SetReservation(Nas, "192.0.2.10", null));
        await MakeAsync(changer, connection, removed.Undo!);

        // The same as at the start, apart from how it is written.
        Assert.Equal(Words(before), Words(await pfsense.RunAsync("grep -A40 '<dhcpd>' /cf/conf/config.xml")));
        static string Words(string xml) => string.Concat(xml.Split("</dhcpd>")[0].Replace("<![CDATA[", "").Replace("]]>", "").Where(c => !char.IsWhiteSpace(c)));
    }

    [Fact]
    public async Task What_pfsense_itself_would_not_accept_is_refused()
    {
        await using var pfsense = await fixture.StartAsync(PfSenseFixture.Old);
        var (changer, connection) = (Changer(), await pfsense.ConnectionAsync());
        Task<string> RefusedAsync(string ip, string? name = null) => MessageAsync(() => changer.PlanAsync(connection, new SetReservation(Laptop, ip, new(ip, name, null)), Ct));

        Assert.Contains("192.0.2.50 to 192.0.2.99", await RefusedAsync("192.0.2.51"));
        Assert.Contains("reserved for nas-1", await RefusedAsync("192.0.2.10"));
        Assert.Contains("none of the networks", await RefusedAsync("203.0.113.5"));
        Assert.Contains("can't be used", await RefusedAsync("192.0.2.1"));
        Assert.Contains("can't be used", await RefusedAsync("192.0.2.127"));
        Assert.Contains("letters, digits", await RefusedAsync("192.0.2.11", "a.b"));
        Assert.Contains("letters, digits", await RefusedAsync("192.0.2.11", "a;id"));
        Assert.Contains("turned off for WAN", await RefusedAsync("198.51.100.30"));
        Assert.Contains("not a reservation", await RefusedAsync("192.0.2.11 "));

        var request = new SetReservation(Laptop, "192.0.2.11", new("192.0.2.11", "x", null));
        Assert.Contains("never tested on pfSense 2.7.2-RELEASE", await MessageAsync(() => Changer("2.6.0-RELEASE").PlanAsync(connection, request, Ct)));
        var plan = await changer.PlanAsync(connection, request, Ct);
        await MakeAsync(changer, connection, new SetReservation(Laptop, "192.0.2.12", new("192.0.2.12", "other", null)));
        Assert.Contains("no longer what the preview", await MessageAsync(() => changer.ApplyAsync(connection, request, plan, Ct)));
        await pfsense.RunAsync("touch /var/run/dhcpd.dirty");
        Assert.Contains("not applied yet", await MessageAsync(() => changer.PlanAsync(connection, request, Ct)));
        await pfsense.RunAsync("rm /var/run/dhcpd.dirty; sed -i 's#<hostname>nas-1</hostname>#&<gateway>192.0.2.3</gateway>#' /cf/conf/config.xml; rm -f /tmp/config.cache");
        Assert.Contains("more settings (gateway)", await MessageAsync(() => changer.PlanAsync(connection, new SetReservation(Nas, "192.0.2.10", null), Ct)));

        // Settings that Nexus doesn't know stay when something else is changed.
        await MakeAsync(changer, connection, new SetReservation(Nas, "192.0.2.10", new("192.0.2.10", "store", null)));
        Assert.Contains("<gateway>192.0.2.3</gateway>", await pfsense.RunAsync("cat /cf/conf/config.xml"));
    }
}
