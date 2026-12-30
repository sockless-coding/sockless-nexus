using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Sockless.Nexus.Fakes;

/// <summary>An HTTPS server with a self-signed certificate, as devices in a home lab have. Some have only HTTP.</summary>
public abstract class FakeHttps : IAsyncDisposable
{
    private WebApplication? _app;

    public string Address { get; private set; } = "";
    public string Fingerprint { get; private set; } = "";

    /// <summary>Every request that arrived, as "GET /path".</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = [];

    protected virtual bool HasCertificate => true;

    protected abstract Task AnswerAsync(HttpContext context);

    public async Task StartAsync(int port = 0)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=fake.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        Fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port, l => { if (HasCertificate) l.UseHttps(certificate); }));
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Run(context =>
        {
            Requests.Enqueue($"{context.Request.Method} {context.Request.Path}");
            return AnswerAsync(context);
        });
        await _app.StartAsync();
        Address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/";
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
