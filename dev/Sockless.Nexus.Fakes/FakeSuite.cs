namespace Sockless.Nexus.Fakes;

/// <summary>Answers like the list for programs of Sockless Gate. The names are those of <c>ListHostsForPrograms</c> there.</summary>
public sealed class FakeGate : FakeHttps
{
    public const string Token = "sgt_0000000000000000000000000000000000000000000000000000000000000001";

    public static readonly object Everyone = new { name = "Everyone", kind = "Public", summary = "Everyone gets in." }, LanOnly = new { name = "Only my network", kind = "LanOnly", summary = "Only the local network gets in." };

    /// <summary>Other than 200, it answers only that.</summary>
    public int Status { get; set; } = 200;

    public List<object> Hosts { get; } =
    [
        Host(1, "Shop", "shop.example.com", "http://192.0.2.20:8080", routes: [new { path = "/admin", backend = "http://192.0.2.20:8080", access = LanOnly, skipsSignIn = false }, new { path = "/api", backend = "http://192.0.2.20:8081", access = (object?)null, skipsSignIn = true }]),
        Host(2, "Wiki", "wiki.example.com", "http://wiki:3000", signIn: "Authentik"),
        Host(3, "Hypervisor", "pve.example.com", "https://192.0.2.5:8006", LanOnly),
        Host(4, "Old shop", "old.example.com", null, redirectsTo: "https://shop.example.com/"),
        Host(5, "Test", "test.example.com", "http://192.0.2.99", enabled: false),
    ];

    public static object Host(int id, string name, string hostname, string? backend, object? access = null, string? signIn = null, string? firewall = "Standard", string? redirectsTo = null, bool enabled = true, object[]? routes = null) => new
    {
        id = $"00000000-0000-4000-8000-{id:000000000000}", name, hostnames = new[] { hostname }, enabled, maintenance = false, backend, redirectsTo, access = access ?? Everyone, signIn, firewall, routes = routes ?? [],
    };

    protected override async Task AnswerAsync(HttpContext context)
    {
        if (context.Request.Path != "/api/v1/hosts")
            context.Response.StatusCode = 404;
        else if (Status != 200)
            context.Response.StatusCode = Status;
        else if (context.Request.Headers.Authorization != $"Bearer {Token}")
            context.Response.StatusCode = 401;
        else
            await context.Response.WriteAsJsonAsync(new { hosts = Hosts });
    }
}

/// <summary>Answers like the inventory of Sockless Port. The names are those of <c>InventoryApi</c> there.</summary>
public sealed class FakePort : FakeHttps
{
    public const string Token = "spi_0000000000000000000000000000000000000000000000000000000000000001";

    public List<object> Endpoints { get; } =
    [
        Endpoint(1, "local", null, Container("gate-traefik-1", "example/traefik:3", "gate", 443, 443), Container("wiki", "example/wiki:2", "wiki")),
        Endpoint(2, "docker-web", "192.0.2.20", Container("shop-web-1", "example/shop:4", "shop", 8080, 80), Container("shop-api-1", "example/shop-api:4", "shop", 8081, 8080, "exited"), Container("shop-db-1", "example/postgres:18", "shop")),
    ];

    /// <summary>Null for a Port that is too old to have them.</summary>
    public List<object>? Scans { get; set; } =
    [
        Scan("example/shop:4", 1, 1, new { id = "CVE-2026-0001", package = "openssl", installed = "3.0.1", @fixed = "3.0.2", severity = "Critical", title = "Example" }, new { id = "GHSA-aaaa-bbbb-cccc", package = "example", installed = "1.0", @fixed = "1.1", severity = "High", title = (string?)null }),
        Scan("example/wiki:2", 0, 0),
    ];

    public static object Scan(string image, int critical, int high, params object[] findings) => new { id = $"sha256:{image}", name = image, scannedAt = "2026-12-28T10:00:00+00:00", os = "debian 12", osEndOfLife = false, critical, high, medium = 2, low = 0, unknown = 0, fixable = findings.Length, accepted = 0, findings };

    public static object Endpoint(int id, string name, string? address, params object[] containers) => new { id, name, address, engine = "Docker 29.1.0", problem = (string?)null, containers };
    public static object Offline(int id, string name, string? address) => new { id, name, address, engine = (string?)null, problem = "Offline: the agent does not answer.", containers = Array.Empty<object>() };

    public static object Container(string name, string image, string stack, int? published = null, int inside = 0, string state = "running", string? ip = null, string mode = "bridge", string? bind = null, string? service = null) => new
    {
        id = name, name, image, imageId = $"sha256:{image}", state, unhealthy = false, stack, service, networkMode = mode,
        ports = published is { } port ? new object[] { new { ip = bind, @public = port, @private = inside, type = "tcp" } } : [],
        networks = new object[] { new { name = stack + "_default", ip, mac = (string?)null, driver = "bridge" } },
    };

    /// <summary>One with an address of its own on the LAN. Without a MAC address, it is stopped.</summary>
    public static object OnLan(string name, string? mac, string? ip, string driver = "macvlan") => new
    {
        id = name, name, image = "example/dns:1", imageId = "sha256:example/dns:1", state = mac is null ? "exited" : "running", unhealthy = false, stack = "dns", service = "dns", networkMode = "lan", ports = Array.Empty<object>(),
        networks = new object[] { new { name = "lan", ip, mac, driver }, new { name = "dns_default", ip = "172.18.0.2", mac = "02:00:00:00:00:99", driver = "bridge" } },
    };

    protected override async Task AnswerAsync(HttpContext context)
    {
        if (context.Request.Path != "/api/inventory" && (Scans is null || context.Request.Path != "/api/inventory/images"))
            context.Response.StatusCode = 404;
        else if (context.Request.Headers.Authorization != $"Bearer {Token}")
            context.Response.StatusCode = 401;
        else if (context.Request.Path == "/api/inventory/images")
            await context.Response.WriteAsJsonAsync(new { scans = Scans });
        else
            await context.Response.WriteAsJsonAsync(new { endpoints = Endpoints });
    }
}
