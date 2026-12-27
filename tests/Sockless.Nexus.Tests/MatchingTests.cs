using System.Net;
using System.Net.NetworkInformation;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Tests;

/// <summary>One or more tests for every row of the identity table in the plan.</summary>
public sealed class MatchingTests
{
    private static readonly Guid SourceA = Guid.NewGuid(), SourceB = Guid.NewGuid();
    private static readonly Guid Uuid1 = Guid.Parse("11112222-3333-4444-5555-666677778888"), Uuid2 = Guid.Parse("99992222-3333-4444-5555-666677778888");
    private const string Global1 = "00:00:5e:00:53:01", Global2 = "00:00:5e:00:53:02", Local = "02:00:00:00:00:01", Vrrp = "00:00:5e:00:01:05";

    private static DeviceFact Whole(string key, params string[] macs) => new(key) { IsWhole = true, Interfaces = Interfaces(macs) };
    private static DeviceFact Sighting(string mac) => new(mac) { Interfaces = Interfaces(mac) };
    private static List<InterfaceFact> Interfaces(params string[] macs) => [.. macs.Select(m => new InterfaceFact(null) { Mac = MacAddress.Parse(m) })];

    private static Identity Known(params (Guid Source, DeviceFact Fact)[] records)
    {
        var device = new Device();
        return Identity.Of(device, records.Select(r => new SourceRecord { SourceId = r.Source, Key = r.Fact.Key, Facts = r.Fact, DeviceId = device.Id }));
    }

    private static void IsSame(Identity expected, MatchResult result) => Assert.Equal(new SameDevice(expected.DeviceId), result);

    [Fact]
    public void A_system_id_identifies()
    {
        var known = Known((SourceA, Whole("vm", Global1) with { SystemId = Uuid1 }));
        IsSame(known, Matching.Match(Whole("agent", Global2) with { SystemId = Uuid1 }, SourceB, [known]));
    }

    [Fact]
    public void A_serial_number_identifies_unless_the_manufacturer_differs()
    {
        var known = Known((SourceA, Whole("a") with { Manufacturer = "Example Inc.", SerialNumber = "SN-100" }));
        IsSame(known, Matching.Match(Whole("b") with { Manufacturer = "EXAMPLE", SerialNumber = "sn-100 " }, SourceB, [known]));
        IsSame(known, Matching.Match(Whole("b") with { SerialNumber = "SN-100" }, SourceB, [known]));
        Assert.IsType<NewDevice>(Matching.Match(Whole("b") with { Manufacturer = "Other", SerialNumber = "SN-100" }, SourceB, [known]));
    }

    [Theory]
    [InlineData("To Be Filled By O.E.M.")]
    [InlineData("Default string")]
    [InlineData("0000000000")]
    [InlineData("FFFFFFFF")]
    [InlineData("1")]
    [InlineData(null)]
    public void Filler_serial_numbers_say_nothing(string? serial)
    {
        var known = Known((SourceA, Whole("a") with { SerialNumber = serial }));
        Assert.IsType<NewDevice>(Matching.Match(Whole("b") with { SerialNumber = serial }, SourceB, [known]));
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff")]
    [InlineData("03000200-0400-0500-0006-000700080009")]
    public void Filler_system_ids_say_nothing(string id)
    {
        var known = Known((SourceA, Whole("a") with { SystemId = Guid.Parse(id) }));
        Assert.IsType<NewDevice>(Matching.Match(Whole("b") with { SystemId = Guid.Parse(id) }, SourceB, [known]));
    }

    [Fact]
    public void A_mac_address_identifies_but_a_shared_one_does_not()
    {
        var known = Known((SourceA, Whole("a", Global1, Vrrp)));
        IsSame(known, Matching.Match(Sighting(Global1), SourceB, [known]));
        Assert.IsType<NewDevice>(Matching.Match(Sighting(Vrrp), SourceB, [known]));
        Assert.IsType<NewDevice>(Matching.Match(Sighting("ff:ff:ff:ff:ff:ff"), SourceB, [Known((SourceA, Sighting("ff:ff:ff:ff:ff:ff")))]));
    }

    [Fact]
    public void Different_strong_keys_never_merge_even_with_the_same_mac()
    {
        var known = Known((SourceA, Whole("a", Global1) with { SystemId = Uuid1 }));
        Assert.IsType<NewDevice>(Matching.Match(Whole("b", Global1) with { SystemId = Uuid2 }, SourceB, [known]));
        var serial = Known((SourceA, Whole("a", Global1) with { SerialNumber = "SN-100" }));
        Assert.IsType<NewDevice>(Matching.Match(Whole("b", Global1) with { SerialNumber = "SN-200" }, SourceB, [serial]));
    }

    [Fact]
    public void A_made_up_mac_never_joins_a_real_device()
    {
        var laptop = Known((SourceA, Whole("laptop", Global1, Local)));
        Assert.IsType<NewDevice>(Matching.Match(Sighting(Local), SourceB, [laptop]));
        var phone = Known((SourceA, Sighting(Local)));
        Assert.True(phone.IsTransient);
        IsSame(phone, Matching.Match(Sighting(Local), SourceB, [phone])); // two sources see the same phone
    }

    [Fact]
    public void A_made_up_mac_counts_when_a_hypervisor_gave_it_out()
    {
        var fact = new DeviceFact("vm") { IsWhole = true, Interfaces = [new("net0") { Mac = MacAddress.Parse(Local), MacIsAssigned = true }] };
        var machine = Known((SourceA, fact));
        IsSame(machine, Matching.Match(Sighting(Local), SourceB, [machine]));
        var sighting = Known((SourceB, Sighting(Local)));
        IsSame(sighting, Matching.Match(fact, SourceA, [sighting]));
    }

    [Fact]
    public void Several_candidates_go_to_a_person()
    {
        Identity[] both = [Known((SourceA, Whole("a", Global1))), Known((SourceA, Whole("b", Global1)))];
        Assert.Equal(2, Assert.IsType<Unclear>(Matching.Match(Sighting(Global1), SourceB, both)).Candidates.Count);
        Identity[] copies = [Known((SourceA, Whole("a") with { SystemId = Uuid1 })), Known((SourceA, Whole("b") with { SystemId = Uuid1 }))];
        Assert.IsType<Unclear>(Matching.Match(Whole("c") with { SystemId = Uuid1 }, SourceB, copies));
    }

    [Fact]
    public void One_source_does_not_list_the_same_whole_device_twice()
    {
        var known = Known((SourceA, Whole("vm/100") with { SystemId = Uuid1 }));
        Assert.IsType<Unclear>(Matching.Match(Whole("vm/200") with { SystemId = Uuid1 }, SourceA, [known]));
    }

    [Fact]
    public void Names_and_addresses_decide_nothing()
    {
        var fact = Whole("a", Global1) with { Name = "nas-1" };
        fact.Interfaces[0].Addresses.Add(new(IPAddress.Parse("192.0.2.10")));
        var other = Whole("b", Global2) with { Name = "nas-1" };
        other.Interfaces[0].Addresses.Add(new(IPAddress.Parse("192.0.2.10")));
        Assert.IsType<NewDevice>(Matching.Match(other, SourceB, [Known((SourceA, fact))]));
    }

    [Fact]
    public void Sightings_of_one_device_come_together_once_it_is_known()
    {
        var (wired, wireless) = (Known((SourceA, Sighting(Global1))), Known((SourceA, Sighting(Global2))));
        var match = Assert.IsType<SameDevice>(Matching.Match(Whole("laptop", Global1, Global2), SourceB, [wired, wireless]));
        Assert.Contains(match.DeviceId, new[] { wired.DeviceId, wireless.DeviceId });

        var laptop = Known((SourceB, Whole("laptop", Global1, Global2)));
        Assert.Equal(2, Matching.Absorbed(laptop, [laptop, wired, wireless]).Count);

        // Not when another device claims the address too, and not when a person decided.
        var other = Known((SourceB, Whole("other", Global1)));
        Assert.Equal([wireless.DeviceId], Matching.Absorbed(laptop, [laptop, other, wired, wireless]));
        var device = new Device();
        var pinned = Identity.Of(device, [new() { SourceId = SourceA, Facts = Sighting(Global2), Pinned = true }]);
        Assert.Empty(Matching.Absorbed(laptop, [laptop, pinned]));
    }

    [Fact]
    public void What_a_person_entered_counts_too()
    {
        var device = new Device();
        device.Entered.SerialNumber = "SN-100";
        device.Interfaces.Add(new() { DeviceId = device.Id, Name = "eth0", Mac = PhysicalAddress.Parse("020000000001") });
        var identity = Identity.Of(device, []);
        IsSame(identity, Matching.Match(Whole("a") with { SerialNumber = "sn-100" }, SourceA, [identity]));
        IsSame(identity, Matching.Match(Sighting(Local), SourceA, [identity]));
    }
}
