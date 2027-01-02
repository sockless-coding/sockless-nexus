using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Agents;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Features.Api;
using Sockless.Nexus.Features.Auth;
using Sockless.Nexus.Features.Ask;
using Sockless.Nexus.Features.Reports;
using Sockless.Nexus.Features.Software;
using Sockless.Nexus.Features.Zigbee;
using Sockless.Nexus.Integrations.Gate;
using Sockless.Nexus.Integrations.HomeAssistant;
using Sockless.Nexus.Integrations.IntelAmt;
using Sockless.Nexus.Integrations.Juniper;
using Sockless.Nexus.Integrations.Notifications;
using Sockless.Nexus.Integrations.PfSense;
using Sockless.Nexus.Integrations.Port;
using Sockless.Nexus.Integrations.Proxmox;
using Sockless.Nexus.Integrations.ProxmoxBackup;
using Sockless.Nexus.Integrations.Qnap;
using Sockless.Nexus.Integrations.Redfish;
using Sockless.Nexus.Integrations.Slzb;
using Sockless.Nexus.Integrations.SmartMeter;
using Sockless.Nexus.Integrations.Snmp;
using Sockless.Nexus.Integrations.TpLink;
using Sockless.Nexus.Integrations.UniFi;
using Sockless.Nexus.Integrations.Veeam;
using Sockless.Nexus.Integrations.Vulnerabilities;
using Sockless.Nexus.Integrations.Zigbee2Mqtt;

if (args is ["healthcheck"])
    return await HealthCheck.RunAsync();

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;

services.AddOptions<NexusOptions>().BindConfiguration("Nexus").ValidateDataAnnotations()
    .Validate(nexus => nexus.Oidc.IsValid, "Nexus__Oidc needs an https Authority, a ClientId, and at least one of AdminGroup, OperatorGroup and ViewerGroup.").ValidateOnStart();
services.AddSingleton(TimeProvider.System);
services.AddDbContext<NexusDbContext>((provider, db) =>
    db.UseNpgsql(provider.GetRequiredService<IConfiguration>().GetConnectionString("Nexus")));
services.AddSingleton<DatabaseStartup>().AddHostedService(provider => provider.GetRequiredService<DatabaseStartup>());

services.AddSingleton<SecretVault>();
services.AddScoped<Reconciler>();
services.AddScoped<TopologyReader>();
services.AddScoped<ExposureReader>();
services.AddScoped<OutageReader>();
services.AddSingleton<ICollector, ProxmoxCollector>();
services.AddSingleton<ICollector, PfSenseCollector>();
services.AddSingleton<ICollector, UniFiCollector>();
services.AddSingleton<ICollector, JuniperCollector>();
services.AddSingleton<ICollector, SnmpCollector>();
services.AddSingleton<ICollector, TpLinkCollector>();
services.AddSingleton<ICollector, QnapCollector>();
services.AddSingleton<ICollector, HomeAssistantCollector>();
services.AddSingleton<ICollector, Zigbee2MqttCollector>();
services.AddSingleton<ICollector, SlzbCollector>();
services.AddSingleton<ICollector, SmartMeterCollector>();
services.AddSingleton<ICollector, RedfishCollector>();
services.AddSingleton<ICollector, AmtCollector>();
services.AddSingleton<ICollector, ProxmoxBackupCollector>();
services.AddSingleton<ICollector, VeeamCollector>();
services.AddSingleton<ICollector, GateCollector>();
services.AddSingleton<ICollector, PortCollector>();
services.AddSingleton<IConfigReader, PfSenseConfig>();
services.AddSingleton<IConfigReader, JuniperConfig>();
services.AddSingleton<IChanger, PfSenseChanger>();
services.AddSingleton<IChanger, JuniperChanger>();
services.AddSingleton<IChanger, ProxmoxChanger>();
services.AddSingleton<IChanger, UniFiChanger>();
services.AddSingleton<IChanger, RedfishChanger>();
services.AddSingleton<IChanger, AmtChanger>();
services.AddSingleton<IChanger>(new HomeAssistantChanger());
services.AddSingleton<DeviceChanger>().AddHostedService(provider => provider.GetRequiredService<DeviceChanger>());
services.AddSingleton<CollectionRunner>().AddHostedService(provider => provider.GetRequiredService<CollectionRunner>());
services.AddScoped<Sockless.Nexus.Features.SmartHome.SwitchChoices>();
services.AddSingleton<Zigbee2MqttMesh>();
services.AddSingleton<MeshReader>().AddHostedService(provider => provider.GetRequiredService<MeshReader>());
services.AddSingleton<ConfigBackupRunner>().AddHostedService(provider => provider.GetRequiredService<ConfigBackupRunner>());

services.AddScoped<SoftwareChanger>();
services.AddSignalR();
services.AddHttpClient<VulnerabilityLists>(http => http.Timeout = Timeout.InfiniteTimeSpan) // it has a limit of its own
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(15), UseCookies = false }).RemoveAllLoggers();
services.AddSingleton<RefreshVulnerabilities>().AddHostedService(provider => provider.GetRequiredService<RefreshVulnerabilities>());

services.AddScoped<BackupReader>();
services.AddScoped<FindProblems>();
services.AddHttpClient<Notifier>(http => http.Timeout = TimeSpan.FromSeconds(10)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
services.AddHttpClient<AgentDownloads>(http => http.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
services.AddSingleton(NexusVersion.OfThisBuild);
services.AddSingleton<LanguageModel>().AddHostedService(provider => provider.GetRequiredService<LanguageModel>());
services.AddScoped<StatusReport>().AddScoped<RiskReport>().AddScoped<LabReport>().AddScoped<IncidentReport>();
services.AddScoped<SummariseReport>();
services.AddScoped<Lookups>().AddScoped<Subjects>().AddScoped<AnswerQuestion>();
services.AddSingleton<MakeReports>().AddHostedService(provider => provider.GetRequiredService<MakeReports>());
services.AddSingleton<WatchForProblems>().AddHostedService(provider => provider.GetRequiredService<WatchForProblems>());

services.AddDataProtection().SetApplicationName("sockless-nexus");
services.AddOptions<KeyManagementOptions>().Configure<IOptions<NexusOptions>, ILoggerFactory>((keys, nexus, logs) =>
    keys.XmlRepository = new FileSystemXmlRepository(Directory.CreateDirectory(nexus.Value.KeysPath), logs));

// Sign-in: local accounts, and optionally an OpenID Connect provider. Authorization below only looks at the role claim.
services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
services.AddOidc(builder.Configuration);
services.AddScoped<ExternalAccounts>();
services.AddScoped<PasswordCheck>();
services.AddIdentityCore<NexusUser>(identity =>
    {
        identity.Password.RequiredLength = 12;
        identity.Password.RequireDigit = identity.Password.RequireUppercase =
            identity.Password.RequireLowercase = identity.Password.RequireNonAlphanumeric = false;
        identity.Password.RequiredUniqueChars = 5;
        identity.Lockout.MaxFailedAccessAttempts = 5;
        identity.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        identity.Stores.SchemaVersion = IdentitySchemaVersions.Version3; // the first with passkeys
        identity.SignIn.RequireConfirmedAccount = true; // "confirmed" means enabled, see EnabledUsersOnly
    })
    .AddUserStore<NexusUserStore>().AddSignInManager().AddDefaultTokenProviders()
    .AddClaimsPrincipalFactory<NexusClaimsFactory>();
services.AddScoped<IUserConfirmation<NexusUser>, EnabledUsersOnly>();
services.Configure<IdentityPasskeyOptions>(passkey =>
{
    passkey.UserVerificationRequirement = "required"; // a fingerprint, face or PIN, so that it counts as both steps
    passkey.ResidentKeyRequirement = "required"; // so that nobody has to enter a name first
});
services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero); // role changes apply at once
var secureCookies = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
services.ConfigureApplicationCookie(cookie =>
{
    cookie.Cookie.Name = "sockless-nexus";
    cookie.Cookie.SameSite = SameSiteMode.Lax;
    cookie.Cookie.SecurePolicy = secureCookies;
    cookie.ExpireTimeSpan = TimeSpan.FromHours(12);
    cookie.LoginPath = "/sign-in";
    cookie.AccessDeniedPath = "/access-denied";
    cookie.Events.OnSigningIn = context =>
    {
        ExternalSession.Limit(context);
        return Task.CompletedTask;
    };
    var checkStamp = cookie.Events.OnValidatePrincipal;
    cookie.Events.OnValidatePrincipal = async context =>
    {
        if (!await ExternalSession.HasEndedAsync(context))
            await checkStamp(context);
    };
});
// Holds the provider's answer for the one redirect between its callback and /sign-in/external.
services.Configure<CookieAuthenticationOptions>(IdentityConstants.ExternalScheme, cookie =>
{
    cookie.Cookie.Name = "sockless-nexus-external";
    cookie.Cookie.SecurePolicy = secureCookies;
});
// Holds only "this user's password was right" while the second step is open.
services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme, cookie =>
{
    cookie.Cookie.Name = "sockless-nexus-step2";
    cookie.Cookie.SecurePolicy = secureCookies;
});

// Deny by default: without its own policy, an endpoint still needs a signed-in user with a known role.
var authorization = services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireRole(Enum.GetNames<Role>()).Build());
foreach (var (capability, roles) in Capabilities.Grants)
    authorization.AddPolicy(capability, policy => policy.RequireAuthenticatedUser().RequireRole(roles.Select(r => r.ToString())));

services.AddRazorPages(pages =>
{
    pages.RootDirectory = "/Features";
    pages.Conventions.AddPageRoute("/Users/EditUser", "/users/new");
    pages.Conventions.AddPageRoute("/Devices/EditDevice", "/devices/new");
    pages.Conventions.AddPageRoute("/Devices/EditInterface", "/devices/{deviceId:guid}/interfaces/new");
    pages.Conventions.AddPageRoute("/Networks/EditNetwork", "/networks/new");
    pages.Conventions.AddPageRoute("/Networks/EditRange", "/networks/{networkId:guid}/ranges/new");
    pages.Conventions.AddPageRoute("/Locations/EditLocation", "/locations/new");
    pages.Conventions.AddPageRoute("/DeviceTypes/EditDeviceType", "/devices/types/new");
    pages.Conventions.AddPageRoute("/Racks/EditRack", "/racks/new");
    pages.Conventions.AddPageRoute("/Racks/EditRackItem", "/racks/{rackId:guid}/items/new");
    pages.Conventions.AddPageRoute("/FloorMaps/EditFloorMap", "/maps/new");
    pages.Conventions.AddPageRoute("/FloorMaps/DrawRoom", "/maps/{id:guid}/rooms/new");
    pages.Conventions.AddPageRoute("/Cables/EditCable", "/devices/{deviceId:guid}/cables/new");
    pages.Conventions.AddPageRoute("/Software/EditRule", "/software/rules/new");
    pages.Conventions.AddPageRoute("/Sources/EditSource", "/sources/new/{kind}");
});

services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<NexusOptions>>((forwarded, nexus) =>
{
    forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var network in nexus.Value.TrustedProxies)
        forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler(error => error.Run(context =>
    context.Response.WriteAsync("Something went wrong in Sockless Nexus. The details are in its log.")));
app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; form-action 'self'; base-uri 'none'; object-src 'none'";
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "same-origin";
    return next();
});
app.UseRouting();
app.UseWhen(context => context.GetEndpoint()?.Metadata.GetMetadata<PageActionDescriptor>() is not null, pages => pages.Use(async (context, next) =>
{
    if (context.RequestServices.GetRequiredService<DatabaseStartup>().IsReady)
    {
        await next();
        return;
    }

    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    context.Response.Headers.RetryAfter = "5";
    await context.Response.WriteAsync("Sockless Nexus is starting and waiting for its database. Try again in a few seconds.");
}));
app.UseAuthentication();
app.UseAuthorization();

// Anonymous on purpose: the sign-in page needs its styles, and the health check reveals nothing.
// ShortCircuit skips sign-in for static files. It renews the session cookie on every request, and a response that does so is
// marked no-store: browsers would load every style, font and icon again on every page.
app.MapStaticAssets().AllowAnonymous().ShortCircuit();
app.MapGet("/health", (DatabaseStartup database) => database.IsReady ? Results.Text("ok") : Results.Text("starting", statusCode: StatusCodes.Status503ServiceUnavailable)).AllowAnonymous();
EnrolAgent.Map(app);
ReportFromAgent.Map(app);
UpdateAgent.Map(app);
WorkForAgent.Map(app);
FindDevices.Map(app);
app.MapHub<SoftwareHub>(SoftwareHub.Path);
app.MapRazorPages().WithStaticAssets();

await app.RunAsync();
return 0;

public partial class Program;
