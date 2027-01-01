using System.Net;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Proxmox;

/// <summary>
/// The packages that wait on a Proxmox VE or Backup Server, which both list them in the same way. It only reads the list that the
/// server has. A POST to the same path would make it look for updates, and that is a change.
/// </summary>
internal static class ProxmoxUpdates
{
    /// <summary>Extra, so without it the snapshot is still complete.</summary>
    /// <param name="refused">What to say when the token may not see it.</param>
    public static async Task<UpdatesFact> ReadAsync(string node, string refused, Func<string, Task<JsonElement>> get)
    {
        try
        {
            var answer = await get($"/nodes/{Uri.EscapeDataString(node)}/apt/update");
            if (answer.ValueKind != JsonValueKind.Array)
                return new(UpdateAnswer.Failed, []) { Reason = "It gave no list of updates." };
            return new(UpdateAnswer.Known, [.. from item in answer.Items()
                                               where item.Text("Package") is not null
                                               select new WaitingUpdateFact(item.Text("Package")!, item.Text("OldVersion"), item.Text("Version"))]);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.Forbidden)
        {
            return new(UpdateAnswer.NotTold, []) { Reason = refused };
        }
        catch (SourceException e) when (e is not UntrustedSourceException)
        {
            return new(UpdateAnswer.Failed, []) { Reason = e.Message };
        }
    }
}
