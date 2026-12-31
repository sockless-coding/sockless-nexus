using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Tests;

/// <summary>Racks, what is mounted in them, and cables.</summary>
public sealed class RackTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private readonly Dictionary<string, Device> _devices = [];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task AddAsync(params (string Name, DeviceKind Kind, int Ports)[] devices)
    {
        await _app.ReadyAsync();
        foreach (var (name, kind, ports) in devices)
        {
            var device = _devices[name] = new();
            (device.Entered.Name, device.Entered.Kind) = (name, kind);
            for (var i = 1; i <= ports; i++)
                device.Interfaces.Add(new() { DeviceId = device.Id, Name = $"Port {i}" });
        }
        await QueryAsync(db => { db.Devices.AddRange(_devices.Values); return db.SaveChangesAsync(Ct); });
    }

    private Guid Id(string device) => _devices[device].Id;
    private string Port(string device, int number) => $"{_devices[device].Interfaces.Single(i => i.Name == $"Port {number}").Id}";

    private static async Task<string> CreatedAsync(HttpClient browser, string url, Dictionary<string, string> fields, string handler = "")
    {
        var response = await browser.SubmitAsync(url, fields, handler);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.TextAsync());
        return response.Headers.Location!.ToString();
    }

    private static Dictionary<string, string> Item(string what, int unit, int height = 1, string face = "Front", bool half = false)
    {
        var form = new Dictionary<string, string> { [Guid.TryParse(what, out _) ? "Input.DeviceId" : "Input.Label"] = what, ["Input.Unit"] = $"{unit}", ["Input.Height"] = $"{height}", ["Input.Face"] = face };
        if (half)
            form["Input.IsHalfDepth"] = "true";
        return form;
    }

    [Theory]
    [InlineData(1, 1, RackFace.Front, false, null)]
    [InlineData(5, 1, RackFace.Front, true, "Units 4 to 5 are taken by server.")]
    [InlineData(3, 2, RackFace.Front, true, "Units 4 to 5 are taken by server.")]
    [InlineData(5, 1, RackFace.Rear, true, "Units 4 to 5 are taken by server, which is mounted at the front.")]
    [InlineData(8, 1, RackFace.Front, true, "Unit 8 is taken by panel.")]
    [InlineData(8, 1, RackFace.Rear, true, null)]
    [InlineData(8, 1, RackFace.Rear, false, "Unit 8 is taken by panel, which is mounted at the front.")]
    [InlineData(10, 1, RackFace.Front, false, null)]
    [InlineData(10, 2, RackFace.Front, false, "It doesn't fit. This rack has units 1 to 10.")]
    [InlineData(0, 5, RackFace.Front, false, null)] // beside the units
    public void Two_things_are_never_in_one_place(int unit, int height, RackFace face, bool half, string? problem)
    {
        var rack = new Rack { Height = 10 };
        rack.Items.AddRange([new() { Label = "server", Unit = 4, Height = 2 }, new() { Label = "panel", Unit = 8, IsHalfDepth = true }, new() { Label = "strip", Unit = 0 }]);
        Assert.Equal(problem, rack.Problem(new() { Unit = unit, Height = height, Face = face, IsHalfDepth = half }, i => i.Label!));
        Assert.Equal(3, rack.Used);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Things_stand_side_by_side_on_a_shelf_and_come_along(bool fromTop)
    {
        static string Name(RackItem i) => i.Label!;
        var rack = new Rack { Height = 12, CountsFromTop = fromTop };
        // Written as counted from the bottom.
        int Unit(int unit, int height) => fromTop ? rack.Height - unit - height + 2 : unit;
        RackPlace At(int unit, int height, int left = 0, int width = Rack.InnerWidth, RackItem? on = null) => new(unit == 0 ? 0 : Unit(unit, height), height, RackFace.Front, false, left, width, on?.Id);
        string? Add(RackItem item, RackPlace place)
        {
            if (rack.Put(item, place, Name) is { } problem)
                return problem;
            rack.Items.Add(item);
            return null;
        }
        RackItem shelf = new() { Label = "shelf" }, nas = new() { Label = "nas" }, pc = new() { Label = "pc" }, server = new() { Label = "server", DeviceId = Guid.NewGuid() }, pi = new() { Label = "pi" };
        Assert.Null(Add(shelf, At(2, 1)));
        Assert.Contains("taken by shelf", Add(nas, At(2, 4, 225, 225)));
        Assert.Null(Add(nas, At(2, 4, 225, 225, shelf)));
        Assert.Contains("taken by nas", Add(pc, At(2, 2, 0, 270, shelf))); // wider than what is left
        Assert.Contains("side to side", Add(pc, At(2, 2, 300, 270, shelf)));
        Assert.Contains("What stands on shelf", Add(pc, At(1, 1, 0, 225, shelf)));
        Assert.Contains("What stands on shelf", Add(pc, At(4, 1, 0, 225, shelf)));
        Assert.Null(Add(pc, At(2, 2, 0, 225, shelf)));

        Assert.Null(Add(server, At(8, 2)));
        Assert.Contains("What stands on server", Add(pi, At(8, 1, 0, 90, server)));
        Assert.Null(Add(pi, At(0, 1, 0, 90, server)));
        Assert.Contains("pi is there already", Add(new() { Label = "other" }, At(0, 1, 60, 90, server)));
        Assert.Contains("on itself", rack.Put(shelf, shelf.Place with { StandsOnId = nas.Id }, Name));

        // Up by three, the nas would be in the server. Nothing moves then.
        Assert.Equal((Unit(2, 1), Unit(2, 4)), (shelf.Unit, nas.Unit));
        Assert.Contains("nas stands on it, and can't come along", rack.Put(shelf, At(5, 1), Name));
        Assert.Equal((Unit(2, 1), Unit(2, 4)), (shelf.Unit, nas.Unit));
        Assert.Null(rack.Put(shelf, At(3, 1), Name));
        Assert.Equal((Unit(3, 4), Unit(3, 2)), (nas.Unit, pc.Unit));

        // On a taller server, what stands on top goes up with the top.
        Assert.Null(rack.Put(pi, At(10, 1, 0, 90, server), Name));
        Assert.Null(rack.Put(server, At(8, 3), Name));
        Assert.Equal(Unit(11, 1), pi.Unit);
        Assert.Null(rack.Put(server, server.Place with { Face = RackFace.Rear }, Name));
        Assert.Equal(RackFace.Rear, pi.Face);
    }

    [Fact]
    public async Task A_shelf_carries_two_things_and_a_server_a_small_one()
    {
        await AddAsync(("nas", DeviceKind.Storage, 0), ("server", DeviceKind.Server, 0), ("pi", DeviceKind.Computer, 0));
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await CreatedAsync(browser, "/racks/new", new() { ["Input.Name"] = "Cabinet", ["Input.Height"] = "12" });
        Task<RackItem> FindAsync(string? device) => QueryAsync(db => db.Racks.AsNoTracking().SelectMany(r => r.Items).SingleAsync(i => i.DeviceId == (device == null ? null : Id(device)), Ct));
        Dictionary<string, string> On(Guid carrier, int left, int width, Dictionary<string, string> form) => new(form) { ["Input.StandsOnId"] = $"{carrier}", ["Input.Left"] = $"{left}", ["Input.Width"] = $"{width}" };

        await CreatedAsync(browser, url + "/items/new", Item("shelf", 2));
        await CreatedAsync(browser, url + "/items/new", Item($"{Id("server")}", 8, 2));
        var (shelf, server) = (await FindAsync(null), await FindAsync("server"));
        await CreatedAsync(browser, url + "/items/new", On(shelf.Id, 225, 225, Item($"{Id("nas")}", 2, 4)));
        await CreatedAsync(browser, url + "/items/new", On(server.Id, 0, 90, Item($"{Id("pi")}", 0)));
        Assert.Contains("no longer in this rack", await (await browser.SubmitAsync(url + "/items/new", On(Guid.NewGuid(), 0, 90, Item("x", 5)))).TextAsync());

        var html = await browser.GetStringAsync(url, Ct);
        Assert.Contains("nas, units 2 to 5, on shelf", html);
        Assert.Contains("pi, on server", html);
        Assert.Contains("pi on top", html);
        Assert.Contains("225 mm wide, 225 mm from the left", html);
        Assert.Contains("on server, in no unit of its own", await browser.GetStringAsync($"/devices/{Id("pi")}", Ct));

        // The shelf takes the nas along. Dragged off it, the nas stands on nothing.
        await CreatedAsync(browser, url, new() { ["mounted"] = $"{shelf.Id}", ["unit"] = "3", ["face"] = "Front", ["left"] = "0" }, "?handler=Move");
        var nas = await FindAsync("nas");
        Assert.Equal((3, shelf.Id), (nas.Unit, nas.StandsOnId));
        Assert.Contains("upside down", await (await browser.SubmitAsync(url + "/edit", new() { ["Input.Name"] = "Cabinet", ["Input.Height"] = "12", ["Input.CountsFromTop"] = "true" })).TextAsync());
        await CreatedAsync(browser, url, new() { ["mounted"] = $"{nas.Id}", ["unit"] = "4", ["face"] = "Front", ["left"] = "0" }, "?handler=Move");
        nas = await FindAsync("nas");
        Assert.Equal((4, 0, shelf.Id), (nas.Unit, nas.Left, nas.StandsOnId)); // on top of the shelf is still on it
        await CreatedAsync(browser, url + "/edit", new() { ["Input.Name"] = "Cabinet", ["Input.Height"] = "20" });
        await CreatedAsync(browser, url, new() { ["mounted"] = $"{nas.Id}", ["unit"] = "12", ["face"] = "Front", ["left"] = "0" }, "?handler=Move");
        Assert.Null((await FindAsync("nas")).StandsOnId);

        // Without the server, the small one stays in the rack.
        await CreatedAsync(browser, $"{url}/items/{server.Id}", [], "?handler=Remove");
        Assert.Equal((0, null), ((await FindAsync("pi")).Unit, (await FindAsync("pi")).StandsOnId));
        await CreatedAsync(browser, url + "/edit", [], "?handler=Delete");
    }

    [Theory]
    [InlineData("20", 1)]
    [InlineData("44.45", 1)]
    [InlineData("95", 2)] // slightly more than two
    [InlineData("101", 3)]
    [InlineData("182.7", 4)]
    public void Units_follow_from_the_real_height(string millimetres, int units) =>
        Assert.Equal(units, Rack.UnitsFor(decimal.Parse(millimetres, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Something_on_a_shelf_is_as_high_as_it_is(bool fromTop)
    {
        await AddAsync(("nas", DeviceKind.Storage, 0), ("sw", DeviceKind.Switch, 0));
        var browser = await _app.SignedInAsync(Role.Operator);
        var form = new Dictionary<string, string> { ["Input.Name"] = "Cabinet", ["Input.Height"] = "12" };
        if (fromTop)
            form["Input.CountsFromTop"] = "true";
        var url = await CreatedAsync(browser, "/racks/new", form);
        // A shelf of half depth in the third and fourth unit from the top, and a switch behind it.
        var shelfAt = fromTop ? 3 : 9;
        await CreatedAsync(browser, url + "/items/new", Item("shelf", shelfAt, 2, half: true));
        await CreatedAsync(browser, url + "/items/new", Item($"{Id("sw")}", shelfAt, 1, "Rear", half: true));
        var shelf = await QueryAsync(db => db.Racks.AsNoTracking().SelectMany(r => r.Items).SingleAsync(i => i.DeviceId == null, Ct));
        Dictionary<string, string> Nas(string height) => new(Item($"{Id("nas")}", 0)) { ["Input.StandsOnId"] = $"{shelf.Id}", ["Input.Left"] = "225", ["Input.Width"] = "225", ["Input.HeightMm"] = height };

        Assert.Contains("such as 182.7", await (await browser.SubmitAsync(url + "/items/new", Nas("high"))).TextAsync());
        Assert.Contains("fit", await (await browser.SubmitAsync(url + "/items/new", Nas("230"))).TextAsync()); // more than up to the top
        await CreatedAsync(browser, url + "/items/new", Nas("182,7"));
        var nas = await QueryAsync(db => db.Racks.AsNoTracking().SelectMany(r => r.Items).SingleAsync(i => i.DeviceId == Id("nas"), Ct));
        Assert.Equal((fromTop ? 1 : 9, 4, 182.7m), (nas.Unit, nas.Height, nas.HeightMm));
        Assert.Contains("182.7 mm high", await browser.GetStringAsync(url, Ct));
        Assert.Contains("value=\"182.7\"", await browser.GetStringAsync($"{url}/items/{nas.Id}", Ct));
    }

    [Fact]
    public async Task A_rack_is_filled_moved_around_in_and_deleted()
    {
        await AddAsync(("nas", DeviceKind.Storage, 0), ("sw", DeviceKind.Switch, 0));
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await CreatedAsync(browser, "/racks/new", new() { ["Input.Name"] = "Cabinet", ["Input.Height"] = "12" });
        await CreatedAsync(browser, url + "/items/new", Item($"{Id("nas")}", 1, 2));
        await CreatedAsync(browser, url + "/items/new", Item("shelf <1>", 5, half: true));
        Assert.Contains("Units 1 to 2 are taken by nas", await (await browser.SubmitAsync(url + "/items/new", Item($"{Id("sw")}", 2))).TextAsync());
        Assert.Contains("say what it is", await (await browser.SubmitAsync(url + "/items/new", Item("", 3))).TextAsync());
        Assert.DoesNotContain(Id("nas").ToString(), await browser.GetStringAsync(url + "/items/new", Ct));
        Assert.Contains("something in unit 5", await (await browser.SubmitAsync(url + "/edit", new() { ["Input.Name"] = "Cabinet", ["Input.Height"] = "4" })).TextAsync());

        var rack = await QueryAsync(db => db.Racks.AsNoTracking().Include(r => r.Items).SingleAsync(Ct));
        var (nas, shelf) = (rack.Items.Single(i => i.DeviceId is not null), rack.Items.Single(i => i.DeviceId is null));
        var html = await browser.GetStringAsync(url, Ct);
        Assert.Contains("3 of 12 units in use", html);
        Assert.Contains("nas, units 1 to 2", html);
        Assert.Contains("shelf &lt;1&gt;", html);

        // Dragged, from a page that may be old.
        Dictionary<string, string> Move(RackItem item, int unit, string face = "Front") => new() { ["mounted"] = $"{item.Id}", ["unit"] = $"{unit}", ["face"] = face };
        await CreatedAsync(browser, url, Move(shelf, 1 + 9, "Rear"), "?handler=Move");
        Assert.Contains("nas can't go there. Unit 10 is taken by shelf &lt;1&gt;", (await (await browser.SubmitAsync(url, Move(nas, 9), "?handler=Move")).Content.ReadAsStringAsync(Ct)).Replace("&#x27;", "'"));
        Assert.Contains("not a place", await (await browser.SubmitAsync(url, Move(nas, 0), "?handler=Move")).TextAsync());
        Assert.Contains("In <a href=\"" + url, await browser.GetStringAsync($"/devices/{Id("nas")}", Ct));

        var labels = await browser.GetStringAsync($"/labels?rack={rack.Id}", Ct);
        Assert.Contains("<strong>nas</strong>", labels);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/labels?device={Guid.NewGuid()}", Ct)).StatusCode);

        await CreatedAsync(browser, $"{url}/items/{shelf.Id}", [], "?handler=Remove");
        await CreatedAsync(browser, url + "/edit", [], "?handler=Delete");
        Assert.Equal(2, await QueryAsync(db => db.Devices.CountAsync(Ct)));
        Assert.Equal(["rack.created", "rack.item-added", "rack.item-added", "rack.item-moved", "rack.item-removed", "rack.deleted"],
            await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("rack.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
    }

    [Fact]
    public async Task Cables_are_followed_through_panels_and_power_to_its_source()
    {
        await AddAsync(("pc", DeviceKind.Computer, 1), ("outlet", DeviceKind.WallOutlet, 1), ("panel", DeviceKind.PatchPanel, 2), ("sw", DeviceKind.Switch, 2), ("strip", DeviceKind.PowerStrip, 0), ("ups", DeviceKind.Ups, 0));
        var browser = await _app.SignedInAsync(Role.Operator);
        Task<string> CableAsync(string from, string to, string label = "") => CreatedAsync(browser, $"/devices/{Id(from)}/cables/new", new() { ["Input.Port"] = Port(from, 1), ["Input.Other"] = $"{Id(to)}/{Port(to, 1)}", ["Input.Label"] = label });
        await CableAsync("pc", "outlet");
        await CableAsync("panel", "outlet", "W-12");
        await CableAsync("sw", "panel");
        var full = await (await browser.SubmitAsync($"/devices/{Id("sw")}/cables/new", new() { ["Input.Port"] = Port("sw", 1), ["Input.Other"] = $"{Id("panel")}/{Port("panel", 1)}" })).TextAsync();
        Assert.Contains("There is a cable in this port already", full);
        Assert.Contains("a cable on both sides already", full);

        Task<string> PowerAsync(string from, string to, string socket) => CreatedAsync(browser, $"/devices/{Id(from)}/cables/new?kind=Power", new() { ["Input.Other"] = $"{Id(to)}", ["Input.Socket"] = socket });
        await PowerAsync("sw", "strip", "3");
        await PowerAsync("strip", "ups", "A");
        await PowerAsync("ups", "strip", "in a circle"); // nonsense, but it may not hang

        var all = await QueryAsync(db => db.Cables.AsNoTracking().ToListAsync(Ct));
        var cabling = new Cabling(_devices.Values.ToDictionary(d => d.Id), all);
        string Way(string device) => string.Join(" ", cabling.Follow(Id(device), cabling.Network(Id(device)).Single()).Select(e => _devices.Single(d => d.Value.Id == e.DeviceId).Key));
        Assert.Equal(("outlet panel sw", "panel outlet pc"), (Way("pc"), Way("sw")));
        Assert.Equal([("strip", 0), ("ups", 1), ("strip", 2)], cabling.Supply(Id("sw")).Select(s => (_devices.Single(d => d.Value.Id == s.Cable.ToId).Key, s.Depth)));

        var html = await browser.GetStringAsync($"/devices/{Id("sw")}", Ct);
        Assert.Contains("Power comes from", html);
        Assert.Contains("Gives power to", await browser.GetStringAsync($"/devices/{Id("ups")}", Ct));

        // From the other end it is the same cable.
        var cable = all.Single(c => c.FromId == Id("pc"));
        await CreatedAsync(browser, $"/devices/{Id("outlet")}/cables/{cable.Id}", new() { ["Input.Port"] = Port("outlet", 1), ["Input.Other"] = $"{Id("pc")}", ["Input.Notes"] = "blue" });
        var changed = await QueryAsync(db => db.Cables.AsNoTracking().SingleAsync(c => c.Id == cable.Id, Ct));
        Assert.Equal((Id("pc"), null, Id("outlet"), "blue"), (changed.FromId, changed.FromInterfaceId, changed.ToId, changed.Notes));
        await CreatedAsync(browser, $"/devices/{Id("pc")}/cables/{cable.Id}", [], "?handler=Delete");

        // Merged devices keep the place and cables of both.
        await QueryAsync(async db =>
        {
            var rack = new Rack { Name = "r" };
            rack.Items.Add(new() { DeviceId = Id("sw"), Unit = 1 });
            db.Racks.Add(rack);
            return await db.SaveChangesAsync(Ct);
        });
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Reconciler>().MergeAsync(Id("pc"), Id("sw"), Ct);
            await scope.ServiceProvider.GetRequiredService<NexusDbContext>().SaveChangesAsync(Ct);
        }
        Assert.Equal(Id("pc"), (await QueryAsync(db => db.Racks.SelectMany(r => r.Items).SingleAsync(Ct))).DeviceId);
        Assert.Equal(2, await QueryAsync(db => db.Cables.CountAsync(c => c.FromId == Id("pc"), Ct)));
    }

    [Fact]
    public async Task A_viewer_can_look_but_not_move()
    {
        await AddAsync(("nas", DeviceKind.Storage, 0));
        var rack = new Rack { Name = "Cabinet" };
        rack.Items.Add(new() { DeviceId = Id("nas"), Unit = 3 });
        await QueryAsync(db => { db.Racks.Add(rack); return db.SaveChangesAsync(Ct); });
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = await viewer.GetStringAsync($"/racks/{rack.Id}", Ct);
        Assert.Contains("nas, unit 3", html);
        Assert.DoesNotContain("rack-move", html);
        Assert.Equal("/access-denied", (await viewer.SubmitAsync($"/racks/{rack.Id}", new() { ["mounted"] = $"{rack.Items[0].Id}", ["unit"] = "5", ["face"] = "Front" }, "?handler=Move")).Headers.Location?.AbsolutePath);
        foreach (var url in (string[])[$"/racks/{rack.Id}/edit", $"/racks/{rack.Id}/items/new", $"/racks/{rack.Id}/items/{rack.Items[0].Id}", $"/devices/{Id("nas")}/cables/new"])
            Assert.Equal((url, "/access-denied"), (url, (await viewer.GetAsync(url, Ct)).Headers.Location?.AbsolutePath));
    }
}
