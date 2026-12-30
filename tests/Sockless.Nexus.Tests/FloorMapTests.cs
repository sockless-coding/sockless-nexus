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
        foreach (var handler in new[] { "Place", "Move", "Remove" })
        {
            var form = At(handler == "Place" ? "thing" : "moved", _devices["nas"].Id, "1", "1");
            form["__RequestVerificationToken"] = Regex.Match(await viewer.GetStringAsync("/account/password", Ct), "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;
            Assert.Equal("/access-denied", (await viewer.PostAsync($"{url}?handler={handler}", new FormUrlEncodedContent(form), Ct)).Headers.Location?.AbsolutePath);
        }
        Assert.Equal(0, await QueryAsync(db => db.Pins.CountAsync(Ct)));
    }
}
