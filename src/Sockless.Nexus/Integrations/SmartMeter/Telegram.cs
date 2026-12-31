using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.SmartMeter;

/// <summary>
/// One message from the P1 port of a smart meter, in the format of the Dutch Smart Meter Requirements (DSMR). Meters in Belgium, Sweden and
/// elsewhere use it too. It starts with "/" and ends with "!" and a checksum, which older meters leave out.
/// </summary>
public sealed partial class Telegram
{
    private readonly Dictionary<string, string> _lines;

    /// <summary>What the meter says it is, without the maker and the code for its speed.</summary>
    public string Header { get; }

    private Telegram(string text)
    {
        Header = Speed().Replace(text[1..text.IndexOf('\n')], "").Trim();
        _lines = Line().Matches(text).GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => g.First().Groups[2].Value);
    }

    /// <summary>Takes the first whole message from what was received, and removes it there together with what came before it.</summary>
    /// <param name="isDamaged">There was one, but its checksum is wrong.</param>
    public static Telegram? Take(StringBuilder received, out bool isDamaged)
    {
        isDamaged = false;
        var match = Whole().Match(received.ToString());
        if (!match.Success)
            return null;
        received.Remove(0, match.Index + match.Length);
        var (text, sum) = (match.Groups[1].Value, match.Groups[2].Value);
        // Some gateways change the ends of the lines. The checksum is over those that the meter sent.
        isDamaged = sum != "" && int.Parse(sum, NumberStyles.HexNumber, CultureInfo.InvariantCulture) is var expected && Checksum(text) != expected && Checksum(LineEnd().Replace(text, "\r\n")) != expected;
        return isDamaged ? null : new(text);
    }

    /// <summary>CRC-16 with the polynomial x16 + x15 + x2 + 1, from "/" up to and with "!".</summary>
    internal static int Checksum(string text)
    {
        var sum = 0;
        foreach (var value in Encoding.Latin1.GetBytes(text))
        {
            sum ^= value;
            for (var bit = 0; bit < 8; bit++)
                sum = (sum & 1) == 1 ? (sum >> 1) ^ 0xA001 : sum >> 1;
        }
        return sum;
    }

    /// <summary>The number of the meter. It is sent as the codes of its letters. Not every country has it in there.</summary>
    public string? SerialNumber
    {
        get
        {
            if (!_lines.TryGetValue("0-0:96.1.1", out var value) || value.Length is 0 or > 200)
                return null;
            var text = value.Length % 2 == 0 && value.All(char.IsAsciiHexDigit) ? Encoding.Latin1.GetString(Convert.FromHexString(value)) : value;
            text = text.Trim('\0', ' ');
            return text != "" && text.All(c => c is > ' ' and <= '~') ? text : null;
        }
    }

    public MeterFact? Read()
    {
        // Each is two numbers: what is taken from the grid, and what is given back.
        int? Watts(int taken) => (Number($"1-0:{taken}.7.0", "kW"), Number($"1-0:{taken + 1}.7.0", "kW")) is var (used, given) && (used ?? given) is null ? null : (int)Math.Round(((used ?? 0) - (given ?? 0)) * 1000);
        if (Watts(1) is not { } total)
            return null;
        List<PhaseFact> phases = [];
        foreach (var (at, phase) in new[] { Phases.L1, Phases.L2, Phases.L3 }.Index())
            if (new PhaseFact(phase, Watts(21 + 20 * at), Number($"1-0:{31 + 20 * at}.7.0", "A"), Number($"1-0:{32 + 20 * at}.7.0", "V")) is var fact && (fact.Watts is not null || fact.Amperes is not null || fact.Volts is not null))
                phases.Add(fact);
        return new(total, phases);
    }

    private decimal? Number(string code, string unit) =>
        _lines.TryGetValue(code, out var value) && value.Split('*') is [var number, var given] && given == unit
        && decimal.TryParse(number, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var read) && Math.Abs(read) < 100_000 ? read : null;

    [GeneratedRegex(@"(/[^/]{4,}?\n!)([0-9A-Fa-f]{0,4})\r?\n")]
    private static partial Regex Whole();

    [GeneratedRegex(@"^(\d+-\d+:\d+\.\d+\.\d+)\(([^()\r\n]*)\)\r?$", RegexOptions.Multiline)]
    private static partial Regex Line();

    [GeneratedRegex(@"\r?\n")]
    private static partial Regex LineEnd();

    /// <summary>Such as "ISK5\2": three letters for the maker and the speed, sometimes with a code after it.</summary>
    [GeneratedRegex(@"^[A-Za-z]{3}\d(\\.)?")]
    private static partial Regex Speed();
}
