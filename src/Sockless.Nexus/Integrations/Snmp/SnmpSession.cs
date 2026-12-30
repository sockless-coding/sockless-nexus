using System.Net;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Sockless.Nexus.Common.Collection;

namespace Sockless.Nexus.Integrations.Snmp;

/// <summary>Nothing came back. Over UDP, that looks the same for a switch that is off, a firewall, and a model without SNMP.</summary>
public sealed class SnmpSilentException() : SourceException("It doesn't answer over SNMP.");

/// <param name="Password">Signs the messages. It is never sent.</param>
/// <param name="EncryptionPassword">Encrypts them. Many devices use the same one for both.</param>
/// <param name="UsesDes">DES can be broken today. Only for a device that has nothing better, and after an Admin allowed it.</param>
public sealed record SnmpLogin(string User, string Password, string EncryptionPassword, bool UsesSha256 = false, bool UsesDes = false);

/// <summary>
/// Reads tables over SNMPv3, with signed and encrypted messages. Older versions send their password in the clear, so they are not
/// here. It can only ask: there is no way to set anything.
/// </summary>
public sealed class SnmpSession
{
    private const int Rows = 25, MaxRows = 50_000, Tries = 3;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);
    private readonly IPEndPoint _switch;
    private readonly OctetString _user;
    private readonly IPrivacyProvider _privacy;
    private ISnmpMessage _engine = null!; // says which device it is, and its clock

    private SnmpSession(IPEndPoint address, SnmpLogin login)
    {
        (_switch, _user) = (address, new(login.User));
#pragma warning disable CS0618 // Many switches offer nothing newer than SHA-1 and AES-128.
        IAuthenticationProvider signing = login.UsesSha256 ? new SHA256AuthenticationProvider(new OctetString(login.Password)) : new SHA1AuthenticationProvider(new OctetString(login.Password));
        var encryption = new OctetString(login.EncryptionPassword);
        _privacy = login.UsesDes ? new DESPrivacyProvider(encryption, signing) : new AESPrivacyProvider(encryption, signing);
#pragma warning restore CS0618
    }

    public static async Task<SnmpSession> OpenAsync(IPEndPoint address, SnmpLogin login, CancellationToken ct)
    {
        if (login.Password.Length < 8 || login.EncryptionPassword.Length < 8)
            throw new SourceException("The SNMP password is too short. SNMPv3 needs at least 8 characters.");
        var session = new SnmpSession(address, login);
        session._engine = await TryAsync(async limit => await Messenger.GetNextDiscovery(SnmpType.GetBulkRequestPdu).GetResponseAsync(address, limit), ct);
        return session;
    }

    /// <summary>Everything below a column, by the rest of its number: that is the row.</summary>
    public async Task<List<(uint[] Row, ISnmpData Value)>> ReadAsync(string column, CancellationToken ct)
    {
        var start = ObjectIdentifier.Convert(column);
        List<(uint[], ISnmpData)> found = [];
        var last = new ObjectIdentifier(start);
        while (true)
        {
            var answer = await AskAsync(last, ct);
            foreach (var item in answer)
            {
                var id = item.Id.ToNumerical();
                if (item.Data.TypeCode is SnmpType.EndOfMibView or SnmpType.NoSuchObject or SnmpType.NoSuchInstance || id.Length <= start.Length || !id.AsSpan(0, start.Length).SequenceEqual(start))
                    return found;
                if (item.Id.CompareTo(last) <= 0 || found.Count >= MaxRows)
                    throw new SourceException("Its answer over SNMP has no end."); // some switches repeat themselves
                found.Add((id[start.Length..], item.Data));
                last = item.Id;
            }
            if (answer.Count == 0)
                return found;
        }
    }

    private async Task<IList<Variable>> AskAsync(ObjectIdentifier after, CancellationToken ct)
    {
        for (var isSecond = false; ; isSecond = true)
        {
            var answer = await TryAsync(limit => new GetBulkRequestMessage(VersionCode.V3, Messenger.NextMessageId, Messenger.NextRequestId, _user, OctetString.Empty, 0, Rows,
                [new Variable(after)], _privacy, Messenger.MaxMessageSize, _engine).GetResponseAsync(_switch, limit), ct);
            if (answer.Pdu().TypeCode == SnmpType.ReportPdu)
            {
                // Its clock went on, or it restarted. The report has the new time.
                var reason = answer.Pdu().Variables is [var first, ..] ? first.Id.ToString() : "";
                if (reason.StartsWith("1.3.6.1.6.3.15.1.1.2", StringComparison.Ordinal) && !isSecond)
                {
                    _engine = answer;
                    continue;
                }
                throw new SourceException("It refused the SNMP user or password.");
            }
            if ((answer.Header.SecurityLevel & Levels.Authentication) == 0)
                throw new SourceException("Its answer over SNMP was not signed.");
            if (answer.Pdu().ErrorStatus.ToInt32() is var error and not 0)
                throw new SourceException($"It answered with SNMP error {error}.");
            return answer.Pdu().Variables;
        }
    }

    /// <summary>Messages get lost, so it asks more than once.</summary>
    private static async Task<ISnmpMessage> TryAsync(Func<CancellationToken, Task<ISnmpMessage>> ask, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Wait);
            try
            {
                return await ask(limit.Token);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is OperationCanceledException or System.Net.Sockets.SocketException or Lextm.SharpSnmpLib.Messaging.TimeoutException)
            {
                if (i == Tries)
                    throw new SnmpSilentException();
            }
            catch (SnmpException e)
            {
                throw new SourceException("Its answer over SNMP can't be read. Is the password right?", e);
            }
        }
    }
}
