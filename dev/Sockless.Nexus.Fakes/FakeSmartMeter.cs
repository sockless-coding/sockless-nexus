using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sockless.Nexus.Fakes;

/// <summary>Sends what a smart meter with three phases does, like a gateway on its P1 port. Whoever connects comes in halfway a message.</summary>
public sealed class FakeSmartMeter : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private TcpListener _listener = new(IPAddress.Loopback, 0);

    public string Address => $"tcp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
    public TimeSpan Every { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>One message without its checksum. Null sends nothing.</summary>
    public string? Message { get; set; } = string.Join("\r\n",
        "/XMX5\\2EXAMPLE-3P", "", "1-3:0.2.8(50)", "0-0:1.0.0(261231120000W)", "0-0:96.1.1(4558414D504C4530303031)", "1-0:1.8.1(001234.567*kWh)", "1-0:1.7.0(03.450*kW)", "1-0:2.7.0(00.000*kW)",
        "1-0:32.7.0(231.4*V)", "1-0:52.7.0(229.8*V)", "1-0:72.7.0(233.1*V)", "1-0:31.7.0(9.52*A)", "1-0:51.7.0(6.10*A)", "1-0:71.7.0(1.70*A)",
        "1-0:21.7.0(02.210*kW)", "1-0:41.7.0(01.640*kW)", "1-0:61.7.0(00.000*kW)", "1-0:22.7.0(00.000*kW)", "1-0:42.7.0(00.000*kW)", "1-0:62.7.0(00.400*kW)", "!");

    /// <summary>How many of the next ones arrive damaged.</summary>
    public int Damaged { get; set; }

    /// <summary>Anything that was sent to it. A meter only talks.</summary>
    public int Received { get; private set; }

    public void Start(int port = 0)
    {
        _listener = new(IPAddress.Loopback, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
                _ = SendAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task SendAsync(TcpClient client)
    {
        using (client)
            try
            {
                var stream = client.GetStream();
                _ = Task.Run(async () => { while (await stream.ReadAsync(new byte[100], _stop.Token) is > 0 and var count) Received += count; });
                for (var first = true; ; first = false)
                {
                    if (Message is { } text)
                    {
                        text += $"{Checksum(text):X4}\r\n";
                        if (Damaged > 0 && !first)
                            (text, Damaged) = (text.Replace("*kW)", "*kX)"), Damaged - 1);
                        await stream.WriteAsync(Encoding.Latin1.GetBytes(first ? text[(text.Length / 2)..] : text), _stop.Token);
                    }
                    await Task.Delay(first ? TimeSpan.FromMilliseconds(20) : Every, _stop.Token);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static int Checksum(string text) => Encoding.Latin1.GetBytes(text).Aggregate(0, (sum, value) => Enumerable.Range(0, 8).Aggregate(sum ^ value, (s, _) => (s & 1) == 1 ? (s >> 1) ^ 0xA001 : s >> 1));

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}
