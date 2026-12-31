using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.FloorMaps;

namespace Sockless.Nexus.Tests;

/// <summary>Uploaded floor plans, and what is on them.</summary>
public sealed class FloorMapTests(PostgresFixture postgres) : IAsyncDisposable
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

    /// <summary>Red at the left, and nothing at the right.</summary>
    private static byte[] Picture(SKEncodedImageFormat format, int width = 60, int height = 20)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        using var red = new SKPaint { Color = SKColors.Red };
        surface.Canvas.DrawRect(0, 0, width / 2f, height, red);
        using var image = surface.Snapshot();
        using var data = image.Encode(format, 100);
        return data.ToArray();
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient browser, string url, string name, byte[]? file)
    {
        var token = Regex.Match(await browser.GetStringAsync(url, Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
        using var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { new StringContent(name), "Input.Name" } };
        if (file is not null)
            form.Add(new ByteArrayContent(file), "image", "../plan.png");
        return await browser.PostAsync(url, form, Ct);
    }

    // ---- Pictures ----

    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void A_picture_is_written_again(SKEncodedImageFormat format)
    {
        byte[] file = [.. Picture(format), .. Encoding.ASCII.GetBytes("<script>alert(1)</script>")];
        var image = MapImage.Read(file, out _)!;
        Assert.Equal((60, 20), (image.Width, image.Height));
        Assert.Equal("RIFF", Encoding.ASCII.GetString(image.Content, 0, 4));
        Assert.DoesNotContain("script", Encoding.Latin1.GetString(image.Content));
        using var bitmap = SKBitmap.Decode(image.Content);
        Assert.True(bitmap.GetPixel(10, 10) is { Red: > 200, Green: < 60 });
        Assert.True(bitmap.GetPixel(50, 10).Green is var green && (format == SKEncodedImageFormat.Jpeg ? green < 60 : green > 200)); // nothing becomes white
    }

    [Fact]
    public void A_photo_is_turned_the_way_the_camera_was_held()
    {
        // The camera's note "turn this a quarter clockwise", as the first block of the file.
        byte[] exif = [0xFF, 0xE1, 0, 34, .. "Exif\0\0"u8, .. "MM\0*"u8, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
        var jpeg = Picture(SKEncodedImageFormat.Jpeg);
        var image = MapImage.Read([.. jpeg[..2], .. exif, .. jpeg[2..]], out _)!;
        Assert.Equal((20, 60), (image.Width, image.Height));
        using var bitmap = SKBitmap.Decode(image.Content);
        Assert.True(bitmap.GetPixel(10, 10).Red > 200); // what was left is now at the top
        Assert.True(bitmap.GetPixel(10, 50).Red < 60);
    }

    [Fact]
    public void Other_files_and_giant_pictures_are_refused()
    {
        foreach (var file in new[] { "<svg xmlns=\"http://www.w3.org/2000/svg\"><script/></svg>"u8.ToArray(), "GIF89a\u0001\0\u0001\0"u8.ToArray(), "no"u8.ToArray(), [] })
        {
            Assert.Null(MapImage.Read(file, out var problem));
            Assert.Contains("not a PNG", problem);
        }

        // Says that it is 60000 by 60000. Nexus must not find out by making room for it.
        var png = Picture(SKEncodedImageFormat.Png);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 60000);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 60000);
        var crc = 0xFFFFFFFFu;
        foreach (var value in png.AsSpan(12, 17))
        {
            crc ^= value;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), ~crc);
        Assert.Null(MapImage.Read(png, out var tooLarge));
        Assert.Contains("60000", tooLarge);

        var wide = MapImage.Read(Picture(SKEncodedImageFormat.Png, 8192, 100), out _)!;
        Assert.Equal((4096, 50), (wide.Width, wide.Height));
    }

    // ---- Maps and pins ----

    private async Task AddAsync(params (string Name, DeviceKind Kind)[] devices)
    {
        await _app.ReadyAsync();
        foreach (var (name, kind) in devices)
        {
            var device = _devices[name] = new();
            (device.Entered.Name, device.Entered.Kind) = (name, kind);
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = "Port 1" });
        }
        await QueryAsync(db => { db.Devices.AddRange(_devices.Values); return db.SaveChangesAsync(Ct); });
    }

    private async Task<string> MapAsync(HttpClient browser, string name)
    {
        var response = await UploadAsync(browser, "/maps/new", name, Picture(SKEncodedImageFormat.Png));
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.TextAsync());
        return response.Headers.Location!.ToString();
    }

    private static Dictionary<string, string> At(string field, Guid id, string x, string y) => new() { [field] = $"{id}", ["x"] = x, ["y"] = y };

    [Fact]
    public async Task A_map_is_added_changed_and_deleted()
    {
        await _app.ReadyAsync();
        var browser = await _app.SignedInAsync(Role.Operator);
        Assert.Contains("Choose a picture", await (await UploadAsync(browser, "/maps/new", "Ground", null)).TextAsync());
        Assert.Contains("not a PNG", await (await UploadAsync(browser, "/maps/new", "Ground", "<svg/>"u8.ToArray())).TextAsync());
        Assert.Contains("at most 15 MB", await (await UploadAsync(browser, "/maps/new", "Ground", new byte[MapImage.MaxBytes + 1])).TextAsync());
        var url = await MapAsync(browser, "Ground");

        async Task<HttpResponseMessage> ImageAsync() => await browser.GetAsync(WebUtility.HtmlDecode(Regex.Match(await browser.GetStringAsync(url, Ct), " src=\"(/maps/[^\"]+)").Groups[1].Value), Ct);
        var first = await ImageAsync();
        Assert.Equal(("image/webp", true), (first.Content.Headers.ContentType!.MediaType, first.Headers.CacheControl!.NoStore));
        Assert.Equal(HttpStatusCode.Redirect, (await UploadAsync(browser, url + "/edit", "Ground floor", null)).StatusCode); // keeps the picture
        Assert.Equal(first.RequestMessage!.RequestUri, (await ImageAsync()).RequestMessage!.RequestUri);
        await UploadAsync(browser, url + "/edit", "Ground floor", Picture(SKEncodedImageFormat.Png, 80));
        Assert.NotEqual(first.RequestMessage.RequestUri, (await ImageAsync()).RequestMessage!.RequestUri);

        var stranger = _app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal("/sign-in", (await stranger.GetAsync(url + "?handler=Image", Ct)).Headers.Location?.AbsolutePath);

        Assert.Equal("/maps", (await browser.SubmitAsync(url + "/edit", [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.Equal(0, await QueryAsync(db => db.FloorImages.CountAsync(Ct)));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(url, Ct)).StatusCode);
    }

    [Fact]
    public async Task Pins_are_placed_moved_and_lead_to_what_they_stand_for()
    {
        await AddAsync(("nas", DeviceKind.Storage), ("ap <1>", DeviceKind.AccessPoint), ("outlet", DeviceKind.WallOutlet), ("sw", DeviceKind.Switch), ("vm", DeviceKind.VirtualMachine));
        var rack = new Rack { Name = "Cabinet" };
        rack.Items.Add(new() { RackId = rack.Id, DeviceId = _devices["sw"].Id, Unit = 1 });
        LinkEnd End(string name) => new(_devices[name].Id, _devices[name].Interfaces[0].Id);
        await QueryAsync(db =>
        {
            db.Racks.Add(rack);
            db.Cables.Add(new() { FromId = End("outlet").DeviceId, FromInterfaceId = End("outlet").InterfaceId, ToId = End("sw").DeviceId, ToInterfaceId = End("sw").InterfaceId });
            return db.SaveChangesAsync(Ct);
        });
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await MapAsync(browser, "Ground");
        Task<HttpResponseMessage> PlaceAsync(Guid what, string x = "25", string y = "50.5") => browser.SubmitAsync(url, At("thing", what, x, y), "?handler=Place");

        foreach (var (x, y) in new[] { ("-1", "5"), ("5", "100.1"), ("NaN", "5"), ("", "5"), ("5,5", "5") })
            Assert.Contains("from 0 to 100", await (await PlaceAsync(_devices["nas"].Id, x, y)).TextAsync());
        foreach (var what in new[] { _devices["vm"].Id, _devices["sw"].Id, Guid.NewGuid() }) // the switch is where its rack is
            Assert.Contains("isn't on a map yet", await (await PlaceAsync(what)).TextAsync());
        foreach (var what in new[] { rack.Id, _devices["outlet"].Id, _devices["ap <1>"].Id })
            Assert.Equal(HttpStatusCode.Redirect, (await PlaceAsync(what)).StatusCode);
        Assert.Contains("isn't on a map yet", await (await PlaceAsync(rack.Id)).TextAsync());

        var pins = await QueryAsync(db => db.Pins.AsNoTracking().ToListAsync(Ct));
        var outlet = pins.Single(p => p.DeviceId == _devices["outlet"].Id);
        Assert.Equal((0.25, 0.505), (outlet.X, outlet.Y));

        // From an outlet to its switch port, and from a device to its rack on the map.
        var html = await browser.GetStringAsync($"{url}?pin={outlet.Id}", Ct);
        Assert.Contains($"/devices/{End("sw").DeviceId}#port-{End("sw").InterfaceId}", html);
        Assert.Contains("x=\"25%\" y=\"50.5%\"", html);
        Assert.Contains("ap &lt;1&gt;", html);
        Assert.Contains($"{url}?pin={pins.Single(p => p.RackId == rack.Id).Id}", await browser.GetStringAsync($"/devices/{_devices["sw"].Id}", Ct));
        var list = await browser.GetStringAsync("/maps", Ct);
        Assert.Contains("Not on a map (1)", list);
        Assert.Contains("On a map (4)", list);

        // Layers. What is selected stays.
        async Task<int> CountAsync(string query) => Regex.Count(await browser.GetStringAsync(url + query, Ct), "data-pin=");
        Assert.Equal((3, 3, 1, 1, 2), (await CountAsync(""), await CountAsync("?layer=Network"), await CountAsync("?layer=Wireless"), await CountAsync("?layer=Power"), await CountAsync($"?layer=Power&pin={outlet.Id}")));

        Assert.Equal($"{url}?layer=Network&pin={outlet.Id}", (await browser.SubmitAsync(url, At("moved", outlet.Id, "0", "100"), "?handler=Move&layer=Network")).Headers.Location?.ToString());
        Assert.Contains("no longer on the map", await (await browser.SubmitAsync(url, At("moved", Guid.NewGuid(), "0", "100"), "?handler=Move")).TextAsync());

        // One view at a time.
        Assert.Contains("Not placed: 1", html);
        Assert.DoesNotContain("<table", html);
        var table = await browser.GetStringAsync($"{url}?view=list&layer=Network", Ct);
        Assert.DoesNotContain("data-pin=", table);
        Assert.Contains("ap &lt;1&gt;", table);
        Assert.DoesNotContain("ap &lt;1&gt;", await browser.GetStringAsync($"{url}?view=list&layer=Power", Ct));
        Assert.Contains($"?place={_devices["nas"].Id}", await browser.GetStringAsync($"{url}?view=unplaced", Ct));
        Assert.Contains("Where is nas?", await browser.GetStringAsync($"{url}?place={_devices["nas"].Id}", Ct));

        // Merged devices keep the pin.
        await QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            var reconciler = new Reconciler(db);
            await db.LockAsync(NexusLock.Inventory, Ct);
            await reconciler.MergeAsync(_devices["nas"].Id, _devices["outlet"].Id, Ct);
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            return 0;
        });
        var moved = await QueryAsync(db => db.Pins.AsNoTracking().SingleAsync(p => p.Id == outlet.Id, Ct));
        Assert.Equal((_devices["nas"].Id, 0.0, 1.0), (moved.DeviceId!.Value, moved.X, moved.Y));

        await browser.SubmitAsync(url, new() { ["moved"] = $"{outlet.Id}" }, "?handler=Remove");
        Assert.Equal(2, await QueryAsync(db => db.Pins.CountAsync(Ct)));
        Assert.Equal(["map.created", "map.pin-placed", "map.pin-placed", "map.pin-placed", "map.pin-moved", "map.pin-removed"],
            await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("map.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
    }

    [Fact]
    public async Task The_smart_home_has_a_layer_of_its_own()
    {
        await AddAsync(("nas", DeviceKind.Storage), ("plug", DeviceKind.SmartPlug), ("valve", DeviceKind.Thermostat));
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await MapAsync(browser, "Ground");
        foreach (var device in _devices.Values)
            await browser.SubmitAsync($"{url}?place={device.Id}", At("thing", device.Id, "10", "10"), "&handler=Place");
        var html = await browser.GetStringAsync(url + "?layer=SmartHome", Ct);
        Assert.Equal(2, Regex.Count(html, "data-pin="));
        Assert.Contains(">Smart home</a>", html);
    }

    // ---- Outlets and phases ----

    [Fact]
    public void Phases_come_from_the_outlet_unless_a_person_said_otherwise()
    {
        Device Make(Phases phases = Phases.None) => new() { Phases = phases };
        var (one, two, strip, pc, server, charger, lost) = (Make(Phases.L1), Make(Phases.L2), Make(), Make(), Make(), Make(Phases.L1 | Phases.L2 | Phases.L3), Make());
        Cable Power(Device device, Device from) => new() { Kind = CableKind.Power, FromId = device.Id, ToId = from.Id };
        var cabling = new Cabling(new[] { one, two, strip, pc, server, charger, lost }.ToDictionary(d => d.Id),
            [Power(strip, one), Power(pc, strip), Power(server, strip), Power(server, two), Power(charger, one), Power(one, pc), new() { FromId = lost.Id, ToId = one.Id }]);
        Assert.Equal(Phases.L1, cabling.PhasesOf(pc.Id));
        Assert.Equal(Phases.L1 | Phases.L2, cabling.PhasesOf(server.Id)); // two power supplies
        Assert.Equal(Phases.L1 | Phases.L2 | Phases.L3, cabling.PhasesOf(charger.Id));
        Assert.Equal(Phases.None, cabling.PhasesOf(lost.Id)); // a network cable gives no phase

        one.Phases = Phases.None; // now the cables go round in a circle
        Assert.Equal(Phases.None, cabling.PhasesOf(pc.Id));
    }

    [Fact]
    public async Task An_outlet_is_added_on_the_map_with_its_phase()
    {
        await AddAsync(("lamp", DeviceKind.Light), ("heat pump", DeviceKind.Other), ("nas", DeviceKind.Storage));
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await MapAsync(browser, "Ground");
        await browser.SubmitAsync(url + "/rooms/new", new() { ["Name"] = "Kitchen", ["Corners"] = Left });
        var room = await QueryAsync(db => db.MapRooms.AsNoTracking().SingleAsync(Ct));
        var form = url + "?layer=Everything&adding=true";
        Assert.Contains("Where is the power outlet?", await browser.GetStringAsync(form, Ct));
        Task<HttpResponseMessage> OutletAsync(string name, string phases, string x, string inside = "", string another = "false") =>
            browser.SubmitAsync(form, new() { ["name"] = name, ["phases"] = phases, ["x"] = x, ["y"] = x, ["inside"] = inside, ["another"] = another }, "&handler=Outlet");

        Assert.Contains("Enter a name", await (await OutletAsync(" ", "1", "10")).TextAsync());
        var refused = await (await OutletAsync("By <the> door", "2", "101")).TextAsync();
        Assert.Contains("from 0 to 100", refused);
        Assert.Contains("value=\"By <the> door\"", refused);
        Assert.Contains("value=\"2\" selected", refused);
        await OutletAsync("Wrong", "8", "10");
        Assert.Equal(3, await QueryAsync(db => db.Devices.CountAsync(Ct)));

        Assert.EndsWith("adding=true", (await OutletAsync("By the door", "2", "10", another: "true")).Headers.Location!.ToString());
        Assert.Contains("pin=", (await OutletAsync("Counter", "0", "", $"{room.Id}")).Headers.Location!.ToString());
        var outlets = await QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.Entered.Kind == DeviceKind.PowerOutlet).ToDictionaryAsync(d => d.Entered.Name!, Ct));
        Assert.Equal((Phases.L2, room.LocationId), (outlets["By the door"].Phases, outlets["By the door"].LocationId!.Value));
        Assert.Equal((Phases.None, room.LocationId), (outlets["Counter"].Phases, outlets["Counter"].LocationId!.Value));

        // What is plugged in follows its outlet. What is wired gets its phases on its own page.
        await QueryAsync(db => { db.Cables.Add(new() { Kind = CableKind.Power, FromId = _devices["lamp"].Id, ToId = outlets["By the door"].Id }); return db.SaveChangesAsync(Ct); });
        await browser.SubmitAsync($"/devices/{_devices["heat pump"].Id}/edit", new() { ["Input.Name"] = "heat pump", ["Input.Phases"] = "7" });
        foreach (var name in new[] { "lamp", "heat pump", "nas" })
            await browser.SubmitAsync($"{url}?place={_devices[name].Id}", At("thing", _devices[name].Id, "80", "80"), "&handler=Place");
        var html = WebUtility.HtmlDecode(await browser.GetStringAsync(url + "?layer=Power", Ct));
        Assert.Equal(4, Regex.Count(html, "data-pin="));
        Assert.Contains(">By the door · L2<", html);
        Assert.Contains(">lamp · L2<", html);
        Assert.Contains(">heat pump · L1, L2, L3<", html);
        Assert.DoesNotContain("door · L2", WebUtility.HtmlDecode(await browser.GetStringAsync(url, Ct))); // only where the map is about power
        var pin = await QueryAsync(db => db.Pins.AsNoTracking().SingleAsync(p => p.DeviceId == outlets["By the door"].Id, Ct));
        Assert.Contains($"href=\"/devices/{_devices["lamp"].Id}\"", await browser.GetStringAsync($"{url}?pin={pin.Id}", Ct));
        Assert.Contains("L1, L2, L3 (three-phase)", await browser.GetStringAsync(url + "?layer=Power&view=list", Ct));
        Assert.Contains("L2, through what it is plugged into", await browser.GetStringAsync($"/devices/{_devices["lamp"].Id}", Ct));

        // By phase, also what is listed apart otherwise.
        async Task<int> CountAsync(string query) => Regex.Count(await browser.GetStringAsync("/devices" + query, Ct), "<td><a href=\"/devices/");
        Assert.Equal((2, 1, 3, 1), (await CountAsync(""), await CountAsync("?phase=L1"), await CountAsync("?phase=L2"), await CountAsync("?phase=L3")));
        Assert.Contains("2 power outlets are listed apart", await browser.GetStringAsync("/devices", Ct));
        Assert.Contains("\"L1, L2, L3\"", await browser.GetStringAsync("/devices/export", Ct));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/devices/{outlets["Counter"].Id}", Ct)).StatusCode);
    }

    // ---- Rooms ----

    private static readonly Corner[] LShape = [new(0.1, 0.1), new(0.5, 0.1), new(0.5, 0.2), new(0.2, 0.2), new(0.2, 0.6), new(0.1, 0.6)];

    [Fact]
    public void An_outline_knows_what_is_inside()
    {
        Assert.True(Outline.Contains(LShape, new(0.45, 0.15)));
        Assert.True(Outline.Contains(LShape, new(0.15, 0.5)));
        Assert.False(Outline.Contains(LShape, new(0.4, 0.5))); // in the corner that it leaves out
        Assert.Equal(0.08, Outline.Area(LShape), 6);
        Assert.False(Outline.CrossesItself(LShape));

        // The middle of its corners is outside. A place for a pin never is, and never on top of another pin.
        List<Corner> taken = [];
        for (var i = 0; i < 8; i++)
        {
            var spot = Outline.FreeSpot(LShape, 1.5, taken);
            Assert.True(Outline.Contains(LShape, spot));
            Assert.All(taken, t => Assert.True(Math.Abs(t.X - spot.X) + Math.Abs(t.Y - spot.Y) > 0.02));
            taken.Add(spot);
        }
    }

    [Theory]
    [InlineData("10 10\n40 10\n40 40", null)]
    [InlineData("10, 10\r\n40, 10\r\n\r\n40, 40\r\n10, 10", null)]
    [InlineData("10 10\n40 10", "at least three")]
    [InlineData("", "at least three")]
    [InlineData("10 10\n40 10\n40 101", "Corner 3")]
    [InlineData("10 10\n40 NaN\n40 40", "Corner 2")]
    [InlineData("10,5 10,5\n40 10\n40 40", "Corner 1")]
    [InlineData("10 10\n40 40\n40 10\n10 40", "cross each other")]
    [InlineData("10 10\n10.1 10\n10.1 10.1", "too small")]
    public void Corners_are_checked(string text, string? expected)
    {
        var corners = DrawRoomModel.Read(text, out var problem);
        Assert.Equal(expected is null, corners is not null);
        Assert.Contains(expected ?? "", problem);
        if (corners is not null)
            Assert.Equal([new(0.1, 0.1), new(0.4, 0.1), new(0.4, 0.4)], corners);
        Assert.Null(DrawRoomModel.Read(string.Join('\n', Enumerable.Range(0, 101).Select(i => $"{i * 0.5} {(i % 2 == 0 ? 10 : 10 + i * 0.1)}")), out _));
    }

    private const string Left = "0 0\n50 0\n50 100\n0 100", Right = "50 0\n100 0\n100 100\n50 100";

    [Fact]
    public async Task Rooms_are_drawn_changed_and_taken_off()
    {
        await _app.ReadyAsync();
        Location floor = new() { Name = "Ground", Kind = LocationKind.Floor }, kitchen = new() { Name = "Kitchen <1>", Kind = LocationKind.Room, ParentId = floor.Id }, elsewhere = new() { Name = "Shed", Kind = LocationKind.Room };
        await QueryAsync(db => { db.Locations.AddRange(floor, kitchen, elsewhere); return db.SaveChangesAsync(Ct); });
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await MapAsync(browser, "Ground");
        await QueryAsync(async db => { (await db.FloorMaps.SingleAsync(Ct)).LocationId = floor.Id; return await db.SaveChangesAsync(Ct); });
        Task<HttpResponseMessage> DrawAsync(string? location, string name, string corners) => browser.SubmitAsync(url + "/rooms/new", new() { ["LocationId"] = location ?? "", ["Name"] = name, ["Corners"] = corners });

        var form = await browser.GetStringAsync(url + "/rooms/new", Ct);
        Assert.Contains($"{kitchen.Id}", form);
        Assert.DoesNotContain($"{elsewhere.Id}", form); // on another floor
        Assert.Contains("enter the name", await (await DrawAsync(null, " ", Left)).TextAsync());
        Assert.Contains("gone, or it is on a map", await (await DrawAsync($"{elsewhere.Id}", "", Left)).TextAsync());
        var refused = await (await DrawAsync(null, "Hall", "1 1")).TextAsync();
        Assert.Contains("at least three", refused);
        Assert.Contains("value=\"Hall\"", refused);
        Assert.Equal(3, await QueryAsync(db => db.Locations.CountAsync(Ct)));

        var drawn = await DrawAsync($"{kitchen.Id}", "", Left);
        Assert.StartsWith(url + "?room=", drawn.Headers.Location!.ToString());
        Assert.Contains("gone, or it is on a map", await (await DrawAsync($"{kitchen.Id}", "", Left)).TextAsync());
        Assert.Contains("is on a map already", await (await DrawAsync(null, "kitchen <1>", Left)).TextAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await DrawAsync(null, "Hall", Right)).StatusCode);
        var hall = await QueryAsync(db => db.Locations.AsNoTracking().SingleAsync(l => l.Name == "Hall", Ct));
        Assert.Equal((LocationKind.Room, floor.Id), (hall.Kind, hall.ParentId));

        var html = await browser.GetStringAsync(url, Ct);
        Assert.Equal(2, Regex.Count(html, "data-room="));
        Assert.Contains("points=\"0,0 50,0 50,100 0,100\"", html);
        Assert.Contains("Kitchen &lt;1&gt;", html);
        Assert.Contains("Rooms: 2", html);

        var room = await QueryAsync(db => db.MapRooms.AsNoTracking().SingleAsync(r => r.LocationId == kitchen.Id, Ct));
        Assert.Contains("50 100", await browser.GetStringAsync($"{url}/rooms/{room.Id}", Ct));
        Assert.Equal(HttpStatusCode.Redirect, (await browser.SubmitAsync($"{url}/rooms/{room.Id}", new() { ["Corners"] = "0 0\n40 0\n40 100" })).StatusCode);
        Assert.Equal([new(0, 0), new(0.4, 0), new(0.4, 1)], await QueryAsync(async db => (await db.MapRooms.AsNoTracking().SingleAsync(r => r.Id == room.Id, Ct)).Corners));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"{url}/rooms/{Guid.NewGuid()}", Ct)).StatusCode);

        // The outline goes, the room stays. A room that is deleted takes its outline with it.
        Assert.Equal(url, (await browser.SubmitAsync($"{url}/rooms/{room.Id}", [], "?handler=Delete")).Headers.Location?.ToString());
        Assert.True(await QueryAsync(db => db.Locations.AnyAsync(l => l.Id == kitchen.Id, Ct)));
        await browser.SubmitAsync($"/locations/{hall.Id}", [], "?handler=Delete");
        Assert.Equal(0, await QueryAsync(db => db.MapRooms.CountAsync(Ct)));
        Assert.Equal(["map.created", "map.room-drawn", "map.room-drawn", "map.room-changed", "map.room-removed"],
            await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("map.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_room_fills_in_a_location_but_never_replaces_one()
    {
        await AddAsync(("new", DeviceKind.Sensor), ("broad", DeviceKind.Sensor), ("other", DeviceKind.Sensor), ("late", DeviceKind.Sensor), ("waiting", DeviceKind.Sensor));
        Location floor = new() { Name = "Ground", Kind = LocationKind.Floor }, kitchen = new() { Name = "Kitchen", Kind = LocationKind.Room, ParentId = floor.Id }, hall = new() { Name = "Hall", Kind = LocationKind.Room, ParentId = floor.Id };
        var rack = new Rack { Name = "Cabinet" };
        await QueryAsync(async db =>
        {
            db.Locations.AddRange(floor, kitchen, hall);
            db.Racks.Add(rack);
            await db.SaveChangesAsync(Ct);
            foreach (var (name, location) in new[] { ("broad", floor), ("other", hall), ("waiting", kitchen) })
                (await db.Devices.SingleAsync(d => d.Id == _devices[name].Id, Ct)).LocationId = location.Id;
            return await db.SaveChangesAsync(Ct);
        });
        async Task<Guid?> LocationAsync(string name) => await QueryAsync(db => db.Devices.Where(d => d.Id == _devices[name].Id).Select(d => d.LocationId).SingleAsync(Ct));
        var browser = await _app.SignedInAsync(Role.Operator);
        var url = await MapAsync(browser, "Ground");
        Task<HttpResponseMessage> PlaceAsync(Guid what, string x, string y, Guid? inside = null) =>
            browser.SubmitAsync($"{url}?place={what}", new() { ["thing"] = $"{what}", ["x"] = x, ["y"] = y, ["inside"] = $"{inside}" }, "&handler=Place");

        await PlaceAsync(_devices["late"].Id, "10", "10"); // before there is a room
        Assert.Null(await LocationAsync("late"));
        await browser.SubmitAsync(url + "/rooms/new", new() { ["LocationId"] = $"{kitchen.Id}", ["Corners"] = Left });
        await browser.SubmitAsync(url + "/rooms/new", new() { ["LocationId"] = $"{hall.Id}", ["Corners"] = Right });
        var room = await QueryAsync(db => db.MapRooms.AsNoTracking().SingleAsync(r => r.LocationId == kitchen.Id, Ct));
        Assert.Null(await LocationAsync("late")); // drawing doesn't change devices

        Assert.Equal(HttpStatusCode.Redirect, (await PlaceAsync(_devices["new"].Id, "", "", room.Id)).StatusCode);
        var pin = await QueryAsync(db => db.Pins.AsNoTracking().SingleAsync(p => p.DeviceId == _devices["new"].Id, Ct));
        Assert.True(pin.X is > 0.05 and < 0.45);
        await PlaceAsync(_devices["broad"].Id, "20", "20", null);
        await PlaceAsync(rack.Id, "30", "30");
        await PlaceAsync(_devices["other"].Id, "40", "40");
        Assert.Equal((kitchen.Id, kitchen.Id, hall.Id), (await LocationAsync("new"), await LocationAsync("broad"), await LocationAsync("other")));
        Assert.Equal(kitchen.Id, await QueryAsync(db => db.Racks.Select(r => r.LocationId).SingleAsync(Ct)));

        // Moving to another room keeps what is there, too.
        await browser.SubmitAsync(url, At("moved", pin.Id, "80", "50"), "?handler=Move");
        Assert.Equal(kitchen.Id, await LocationAsync("new"));
        Assert.Contains("Change it to Hall", await browser.GetStringAsync($"{url}?pin={pin.Id}", Ct));
        await browser.SubmitAsync($"{url}?pin={pin.Id}", new() { ["moved"] = $"{pin.Id}" }, "&handler=UseRoom");
        Assert.Equal(hall.Id, await LocationAsync("new"));

        // The room lists what is in it, and what should be.
        var html = await browser.GetStringAsync($"{url}?room={room.Id}", Ct);
        Assert.Contains("Ground / Hall", html);
        Assert.Contains($"?place={_devices["waiting"].Id}", html);
        Assert.Contains("One thing in this room", html);
        await browser.SubmitAsync($"{url}?room={room.Id}", [], "&handler=UseRoom");
        Assert.Equal((kitchen.Id, hall.Id), (await LocationAsync("late"), await LocationAsync("other"))); // only where nobody said it
        var other = await QueryAsync(db => db.Pins.AsNoTracking().SingleAsync(p => p.DeviceId == _devices["other"].Id, Ct));
        await browser.SubmitAsync($"{url}?room={room.Id}", new() { ["moved"] = $"{other.Id}" }, "&handler=UseRoom");
        Assert.Equal(kitchen.Id, await LocationAsync("other"));

        var viewer = await _app.SignedInAsync(Role.Viewer);
        Assert.DoesNotContain("UseRoom\" class=\"actions", await viewer.GetStringAsync($"{url}?room={room.Id}", Ct));
        Assert.DoesNotContain("/rooms/", await viewer.GetStringAsync($"{url}?view=rooms", Ct));
        foreach (var path in new[] { $"{url}?handler=UseRoom&room={room.Id}", $"{url}/rooms/new", $"{url}/rooms/{room.Id}", $"{url}/rooms/{room.Id}?handler=Delete" })
        {
            var token = Regex.Match(await viewer.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
            Assert.Equal("/access-denied", (await viewer.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), Ct)).Headers.Location?.AbsolutePath);
        }
        Assert.Equal(2, await QueryAsync(db => db.MapRooms.CountAsync(Ct)));
    }

    [Fact]
    public async Task A_viewer_looks_but_changes_nothing()
    {
        await AddAsync(("nas", DeviceKind.Storage));
        var url = await MapAsync(await _app.SignedInAsync(Role.Operator), "Ground");
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = await viewer.GetStringAsync(url, Ct);
        Assert.DoesNotContain("pin-move", html);
        Assert.DoesNotContain("pin-place", await viewer.GetStringAsync($"{url}?place={_devices["nas"].Id}", Ct));
        Assert.DoesNotContain("?place=", await viewer.GetStringAsync(url + "?view=unplaced", Ct));
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(url + "?handler=Image", Ct)).StatusCode);
        Assert.DoesNotContain("pin-place", await viewer.GetStringAsync(url + "?adding=true", Ct));
        foreach (var handler in new[] { "Place", "Move", "Remove", "Outlet" })
        {
            var form = At(handler == "Place" ? "thing" : "moved", _devices["nas"].Id, "1", "1");
            form["__RequestVerificationToken"] = Regex.Match(await viewer.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
            Assert.Equal("/access-denied", (await viewer.PostAsync($"{url}?handler={handler}", new FormUrlEncodedContent(form), Ct)).Headers.Location?.AbsolutePath);
        }
        Assert.Equal(0, await QueryAsync(db => db.Pins.CountAsync(Ct)));
    }
}
