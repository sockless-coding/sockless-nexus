using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Api;

/// <summary>What other programs get to see of a device. Adding a field is fine, changing one breaks them.</summary>
public sealed record ApiDevice(Guid Id, string Name, string Kind, string? Type, string Status, string? Manufacturer, string? Model, string? Location, string[] Addresses, string[] MacAddresses);

/// <summary>All devices, or those with an address. Anonymous for sign-in: the token of the program is checked here. It only reads.</summary>
public static class FindDevices
{
    private static readonly TimeSpan UseIsNoted = TimeSpan.FromMinutes(5);

    public static void Map(IEndpointRouteBuilder app) => app.MapGet("/api/v1/devices", async (HttpContext context, NexusDbContext db, DatabaseStartup database, string? ip, string? mac, CancellationToken ct) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!database.IsReady)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (context.Request.Headers.Authorization.ToString() is not ['B', 'e', 'a', 'r', 'e', 'r', ' ', .. { Length: > 0 and <= 200 } secret])
            return Results.Unauthorized();
        var hash = AgentSecret.Hash(secret);
        if (await db.ApiTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Hash == hash, ct) is not { } token)
            return Results.Unauthorized();
        var now = DateTimeOffset.UtcNow;
        if (token.LastUsedAt is null || now - token.LastUsedAt > UseIsNoted)
            await db.ApiTokens.Where(t => t.Id == token.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.LastUsedAt, now), ct);

        var (address, physical) = (Network.ParseAddress(ip), MacAddress.Parse(mac));
        if ((ip is not null && address is null) || (mac is not null && physical is null))
            return Results.BadRequest(new { error = "That is not an address." });

        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery()
            .Where(d => d.Status != DeviceStatus.Retired && (address == null || d.Interfaces.Any(i => i.Addresses.Any(a => a.Ip == address))) && (physical == null || d.Interfaces.Any(i => i.Mac == physical))).ToListAsync(ct);
        var tree = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct));
        return Results.Ok(devices.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id).Select(d => new ApiDevice(d.Id, d.Name, d.Kind.ToString(), d.Type?.Name, d.Status.ToString(), d.Manufacturer, d.Model, tree.Path(d.LocationId),
            [.. d.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip).Distinct().OrderBy(Network.SortKey).Select(a => a.ToString())],
            [.. d.Interfaces.Select(i => i.Mac).OfType<System.Net.NetworkInformation.PhysicalAddress>().Select(MacAddress.Format).Distinct()])));
    }).AllowAnonymous();
}
