using System.Net.Sockets;
using System.Text;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.SmartMeter;

/// <summary>
/// A smart meter, through a gateway on its P1 port that passes on what the meter sends over a plain TCP connection. The format is that
/// of the meter, so the make of the gateway doesn't matter. Nexus only listens: it never sends a byte.
/// </summary>
public sealed class SmartMeterCollector : ICollector
{
    private const int Most = 256 * 1024;

    /// <summary>Older meters send every 10 seconds, and the first message is usually cut off.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(35);

    public SourceKind Kind => SourceKind.SmartMeter;
    public string Label => "Smart meter (P1, DSMR)";
    public string AddressHint => "p1-gateway.example.com. The address of the gateway, with :port after it when that isn't 23.";
    public string[] Steps =>
    [
        "The meter needs a gateway on its P1 port that passes on its messages over the network, such as the one of Smart Gateways. Theirs calls it telnet.",
        "In some countries the grid operator has to open the P1 port first.",
        "There is no password and no encryption, and Nexus sends nothing. Keep the gateway in a network that you trust: whoever can read it, can tell when somebody is at home.",
        "Nexus only keeps the last reading. Collect every few minutes to have one that says something about now.",
        "The meter becomes a device of its own. The gateway is another one, which your router or access point knows.",
    ];
    public SourceField[] Fields => [];

    public string? ParseAddress(string text)
    {
        text = text.Trim();
        if (!text.Contains("://"))
            text = "tcp://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri is { Scheme: "tcp", UserInfo: "", PathAndQuery: "" or "/" } && uri.Host != "" ? $"tcp://{uri.Host}:{(uri.Port > 0 ? uri.Port : 23)}/" : null;
    }

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        var telegram = await ListenAsync(new(connection.Address), ct);
        var meter = telegram.Read() ?? throw new SourceException("The meter sends messages, but they don't say how much power is used. In some countries they are encrypted, which Nexus can't read.");
        var serial = telegram.SerialNumber;
        var snapshot = new Snapshot();
        if (meter.Phases.Count == 0)
            snapshot.Notes.Add("This meter only says how much power is used in all, and not for each phase.");
        snapshot.Devices.Add(new("meter/" + (serial ?? telegram.Header)) { IsWhole = true, Name = "Electricity meter", Kind = DeviceKind.EnergyMeter, Model = telegram.Header == "" ? null : telegram.Header, SerialNumber = serial, Meter = meter });
        return snapshot;
    }

    private async Task<Telegram> ListenAsync(Uri address, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(address.IdnHost, address.Port, limit.Token);
        }
        catch (SocketException e)
        {
            throw new SourceException($"It can't be reached: {e.Message}", e);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SourceException("It did not answer in time.", e);
        }

        var (received, buffer, total, isDamaged) = (new StringBuilder(), new byte[4096], 0, false);
        limit.CancelAfter(Patience);
        try
        {
            var stream = client.GetStream();
            while (total < Most && await stream.ReadAsync(buffer, limit.Token) is > 0 and var count)
            {
                total += count;
                received.Append(Encoding.Latin1.GetString(buffer, 0, count));
                bool isWrong;
                do
                {
                    if (Telegram.Take(received, out isWrong) is { } telegram)
                        return telegram;
                    isDamaged |= isWrong;
                } while (isWrong); // the next one may be there already
            }
        }
        catch (IOException e)
        {
            throw new SourceException($"The connection was lost: {e.InnerException?.Message ?? e.Message}", e);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        throw new SourceException(isDamaged ? "The messages of the meter arrive damaged: their checksum is wrong. Is the cable to the meter all right?"
            : total == 0 ? "It can be reached, but sends nothing. Is the gateway connected to the meter, and is the P1 port open?"
            : "What it sends is not a message of a smart meter. Is this the right port?");
    }
}
