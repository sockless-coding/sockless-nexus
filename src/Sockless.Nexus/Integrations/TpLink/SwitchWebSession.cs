using System.Net;
using System.Text;
using Sockless.Nexus.Common.Collection;

namespace Sockless.Nexus.Integrations.TpLink;

/// <summary>
/// Signed in to the web page of an Easy Smart switch. That page has no HTTPS, so there is no certificate to check, and the password
/// can be read on the way: an Admin has to allow that first. It asks for a fixed list of pages that only show something. Changes go
/// through other addresses, which are not in here.
/// </summary>
public sealed class SwitchWebSession : IAsyncDisposable
{
    public const string System = "SystemInfoRpm.htm", Ports = "PortSettingRpm.htm", Vlans = "Vlan8021QRpm.htm", PortVlans = "Vlan8021QPvidRpm.htm", Power = "PoeConfigRpm.htm";

    /// <summary>Signs of newer pages, which encrypt the password in a way of their own.</summary>
    private static readonly string[] Encrypted = ["encryptType", "cryp_new.js", "securityEncode", "g_tid"];
    private readonly HttpClient _client;

    private SwitchWebSession(string address)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = true, ConnectTimeout = TimeSpan.FromSeconds(5) };
        _client = new(handler) { BaseAddress = new(address), Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1024 * 1024 };
        _client.DefaultRequestHeaders.Referrer = new(address);
        _client.DefaultRequestHeaders.ConnectionClose = true;
    }

    public static async Task<SwitchWebSession> OpenAsync(string address, string user, string password, CancellationToken ct)
    {
        var session = new SwitchWebSession(address);
        try
        {
            await session.SignInAsync(user, password, ct);
            return session;
        }
        catch
        {
            session._client.Dispose();
            throw;
        }
    }

    /// <summary>The password is only sent to something that shows the sign-in page of such a switch, and at most once.</summary>
    private async Task SignInAsync(string user, string password, CancellationToken ct)
    {
        // Some give a cookie here, and ignore a sign-in without it.
        var html = await SendAsync(new(HttpMethod.Get, ""), ct);
        var page = SwitchPage.Read(html);
        if (!page.Has("logonInfo"))
            return; // still signed in from before: older ones go by the address of Nexus. Reading shows whether it is a switch at all
        if (Array.Exists(Encrypted, sign => html.Contains(sign, StringComparison.Ordinal)))
            throw new SourceException("Its software has a newer way to sign in, which Nexus doesn't know yet. The password was not sent.");
        Check(page); // with a new switch, signing in would set its first password
        if (!html.Contains("logon.cgi", StringComparison.Ordinal))
            throw new SourceException("This doesn't look like the web page of a TP-Link Easy Smart switch. The password was not sent.");

        var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = user, ["password"] = password, ["cpassword"] = "", ["logon"] = "Login" });
        Check(SwitchPage.Read(await SendAsync(new(HttpMethod.Post, "logon.cgi") { Content = form }, ct)));
    }

    /// <summary>The page to sign in says what is wrong. It also comes after signing in, then with a 0.</summary>
    private static void Check(SwitchPage page)
    {
        if (page.Numbers("logonInfo") is [var code, ..] && code != 0)
            throw new SourceException(code switch
            {
                1 => "It refused the user or password.",
                2 => "It doesn't let this user sign in.",
                3 or 4 => "Too many people are signed in to it.",
                5 => "The sign-in expired.",
                6 => "It still has no password of its own. Open its web page and choose one first. Nothing was sent to it.",
                _ => $"It refused the sign-in with code {code}.",
            });
    }

    /// <exception cref="SourceException">Also when the page doesn't have <paramref name="variable"/>.</exception>
    public async Task<SwitchPage> GetAsync(string path, string variable, CancellationToken ct)
    {
        var page = SwitchPage.Read(await SendAsync(new(HttpMethod.Get, path), ct));
        if (page.Has("logonInfo"))
            throw new SourceException("It wants a new sign-in. It lets in one person at a time, so someone else may have opened its web page.");
        return page.Has(variable) ? page : throw new SourceException($"Its page {path} is not as expected. Is this a TP-Link Easy Smart switch?");
    }

    private async Task<string> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using (request)
            using (var response = await _client.SendAsync(request, ct))
                return response.StatusCode == HttpStatusCode.OK ? Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(ct)) : throw new SourceException($"It answered {(int)response.StatusCode} for its page.");
        }
        catch (HttpRequestException e)
        {
            throw new SourceException($"It can't be reached: {e.InnerException?.Message ?? e.Message}", e);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SourceException("It did not answer in time.", e);
        }
    }

    /// <summary>Signs out, also after a failure: some switches let in everything from the address of Nexus until then.</summary>
    public async ValueTask DisposeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await SendAsync(new(HttpMethod.Get, "Logout.htm"), limit.Token);
        }
        catch (Exception e) when (e is SourceException or OperationCanceledException)
        {
            // It ends by itself after some minutes.
        }
        _client.Dispose();
    }
}
