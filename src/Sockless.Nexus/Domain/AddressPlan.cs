using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Sockless.Nexus.Domain;

/// <summary>Stored by name.</summary>
public enum RangeKind { Reserved, Dhcp }

/// <summary>Addresses in a network that are set apart: kept for something by a person, or given out by a DHCP server. Often only one.</summary>
public sealed class AddressRange
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid NetworkId { get; init; }
    public required IPAddress First { get; set; }
    public required IPAddress Last { get; set; }
    public RangeKind Kind { get; set; }
    public string? Name { get; set; }
    public string? Notes { get; set; }

    /// <summary>The source it was discovered by. Null when a person entered it: then no source may change or remove it.</summary>
    public Guid? SourceId { get; set; }

    public string Text => First.Equals(Last) ? First.ToString() : $"{First} – {Last}";
    public bool Contains(IPAddress ip) => ip.AddressFamily == First.AddressFamily && Network.SortKey(ip) is var key && key >= Network.SortKey(First) && key <= Network.SortKey(Last);
    public bool Overlaps(AddressRange other) => First.AddressFamily == other.First.AddressFamily && Network.SortKey(First) <= Network.SortKey(other.Last) && Network.SortKey(other.First) <= Network.SortKey(Last);
    public object Snapshot() => new { First = First.ToString(), Last = Last.ToString(), Kind = Kind.ToString(), Name, Notes };
}

/// <summary>What every address of a network is for. Only for IPv4 networks from /16 to /30: others are too large to list, or have no room.</summary>
public sealed class AddressPlan
{
    /// <summary>Addresses next to each other that no device uses.</summary>
    /// <param name="Range">What they are set apart for. Null when they are free.</param>
    public sealed record Block(IPAddress First, IPAddress Last, int Count, AddressRange? Range, bool IsGateway)
    {
        public bool IsFree => Range is null && !IsGateway;
    }

    public List<Block> Blocks { get; } = [];
    public int Total { get; private init; }
    public int InUse { get; private set; }
    public int Free => Blocks.Where(b => b.IsFree).Sum(b => b.Count);
    public IPAddress? NextFree => Blocks.Find(b => b.IsFree)?.First;

    public static AddressPlan? Of(Network network, IEnumerable<AddressRange> ranges, IEnumerable<IPAddress> used)
    {
        if (network.Prefix is not { BaseAddress.AddressFamily: AddressFamily.InterNetwork, PrefixLength: >= 16 and <= 30 } prefix)
            return null;
        var start = Number(prefix.BaseAddress);
        var plan = new AddressPlan { Total = (int)(1u << 32 - prefix.PrefixLength) - 2 };
        var taken = used.Where(prefix.Contains).Select(Number).ToHashSet();
        var gateway = network.Gateway is { AddressFamily: AddressFamily.InterNetwork } ip ? Number(ip) : (uint?)null;
        // What a person kept something for says more than the pool it is in.
        var apart = ranges.Where(r => r.First.AddressFamily == AddressFamily.InterNetwork).OrderBy(r => r.SourceId is not null).ThenBy(r => r.Kind).Select(r => (First: Number(r.First), Last: Number(r.Last), Range: r)).ToList();
        for (var at = start + 1; at <= start + plan.Total; at++) // without the network's own address and the broadcast address
        {
            if (taken.Contains(at))
            {
                plan.InUse++;
                continue;
            }
            var (address, isGateway) = (Address(at), at == gateway);
            var range = isGateway ? null : apart.Find(r => r.First <= at && at <= r.Last).Range;
            if (plan.Blocks is [.., var last] && Number(last.Last) == at - 1 && last.Range == range && !last.IsGateway && !isGateway)
                plan.Blocks[^1] = last with { Last = address, Count = last.Count + 1 };
            else
                plan.Blocks.Add(new(address, address, 1, range, isGateway));
        }
        return plan;
    }

    private static uint Number(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());

    private static IPAddress Address(uint number)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, number);
        return new(bytes);
    }
}
