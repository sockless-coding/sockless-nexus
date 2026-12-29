using System.Net;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Exposures;

namespace Sockless.Nexus.Tests;

/// <summary>What is drawn where on the exposure map.</summary>
public sealed class ExposureMapTests
{
    private static readonly AccessFact Everyone = new("Everyone", SiteAccess.Public, null), Lan = new("LAN", SiteAccess.LanOnly, null);

    private static Site Site(string address, string? backend, AccessFact? access = null, bool isEnabled = true, string? redirectsTo = null, params SitePathFact[] paths) =>
        new() { Key = address, Facts = new(address) { Name = address, Hostnames = [address], IsEnabled = isEnabled, Backend = backend, RedirectsTo = redirectsTo, Access = access ?? Everyone, Paths = [.. paths] } };

    private static ContainerFact Container(string name, int port, string state = "running") => new(name) { State = state, Image = "example/" + name, Ports = [new(null, port, 80, "tcp")] };

    private static Device Device(string name, string ip)
    {
        var device = new Device();
        device.Entered.Name = name;
        device.Interfaces.Add(new() { Name = "eth0", Addresses = { new InterfaceAddress { Ip = IPAddress.Parse(ip) } } });
        return device;
    }

    private static ExposureMap Draw(List<Site> sites, List<ContainerHost> hosts, params Device[] devices)
    {
        var read = new ExposureReader.Result(sites, hosts, new(hosts, devices));
        var map = new ExposureMap(sites.SelectMany(read.Entries));
        foreach (var column in map.Boxes.GroupBy(b => b.Column))
        {
            var boxes = column.OrderBy(b => b.Y).ToList();
            Assert.All(boxes, b => Assert.True(b.Y > 30 && b.Y + ExposureMap.BoxHeight <= map.Height && b.Column.X + b.Column.Width <= map.Width, $"{b.Name} is outside"));
            foreach (var (above, below) in boxes.Zip(boxes.Skip(1)))
                Assert.True(above.Y + ExposureMap.BoxHeight <= below.Y, $"{below.Name} is on {above.Name}");
        }
        return map;
    }

    private static string[] Ways(ExposureMap map) => [.. map.Lines.Select(l => $"{l.From.Name} > {l.To.Name}{(l.IsByAddress ? " by address" : "")}").Order(StringComparer.Ordinal)];

    private static ContainerHost Docker(Guid? device = null) => new() { Key = "1", DeviceId = device, Facts = new("1") { Name = "docker", Address = "192.0.2.20", Containers = [Container("shop", 8080), Container("api", 8081, "exited")] } };

    [Fact]
    public void Every_way_is_drawn_and_what_is_shared_has_one_box()
    {
        var map = Draw([Site("shop.example.com", "http://192.0.2.20:8080", paths: [new("/admin", "http://192.0.2.20:8080", Lan, false), new("/api", "http://192.0.2.20:8081", null, true)]), Site("test.example.com", "http://192.0.2.20:8080", isEnabled: false)], [Docker()], Device("web", "192.0.2.20"));
        Assert.Equal(
        [
            "Local network > shop.example.com/admin", "Nobody > test.example.com", "The internet > shop.example.com", "The internet > shop.example.com/api", "api > web by address", "shop > web by address",
            "shop.example.com > shop", "shop.example.com/admin > shop", "shop.example.com/api > api", "test.example.com > shop",
        ], Ways(map));
        Assert.Equal("api", Assert.Single(map.Boxes, b => b.IsWrong).Name);
    }

    [Fact]
    public void What_is_not_known_says_so()
    {
        var nas = Device("nas", "192.0.2.30");
        nas.Status = DeviceStatus.Missing;
        var map = Draw([Site("a.example.com", "http://192.0.2.20:8080"), Site("b.example.com", "http://nowhere:81"), Site("c.example.com", "https://192.0.2.30:5001"), Site("d.example.com", null, redirectsTo: "https://a.example.com/")], [Docker()], nas);
        Assert.Equal(
        [
            "192.0.2.30:5001 > nas by address", "The internet > a.example.com", "The internet > b.example.com", "The internet > c.example.com", "The internet > d.example.com",
            "a.example.com > shop", "b.example.com > nowhere:81", "c.example.com > 192.0.2.30:5001", "d.example.com > a.example.com", "shop > docker",
        ], Ways(map));
        Assert.Equal(["192.0.2.30:5001", "docker", "nowhere:81"], map.Boxes.Where(b => b.IsUnknown).Select(b => b.Name).Order(StringComparer.Ordinal));
        Assert.Contains("No container with this name", map.Boxes.Single(b => b.Name == "nowhere:81").Full);
        Assert.StartsWith("Missing", Assert.Single(map.Boxes, b => b.IsWrong).Text);
    }

    [Fact]
    public void A_device_that_a_person_chose_has_a_solid_line_and_many_sites_fit()
    {
        var web = Device("web", "192.0.2.50");
        var sites = Enumerable.Range(1, 40).Select(i => Site($"a-rather-long-name-of-site-{i}.example.com", i % 3 == 0 ? $"http://192.0.2.{i + 100}" : "http://192.0.2.20:8080", paths: new SitePathFact("/admin", "http://192.0.2.20:8081", Lan, false))).ToList();
        var map = Draw(sites, [Docker(web.Id)], web);
        Assert.DoesNotContain(map.Lines, l => l.IsByAddress);
        Assert.Equal(40, map.Boxes.Count(b => b.Name.EndsWith("…/admin", StringComparison.Ordinal)));
    }
}
