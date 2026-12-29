using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>
/// Tells the pages about changes of software that something moved, so that they don't have to keep asking. It says nothing else: a
/// page then loads its own part again, with the checks that every request goes through. Browsers can't send anything.
/// </summary>
[Authorize(Capabilities.RunCollections)]
public sealed class SoftwareHub : Hub
{
    public const string Path = "/live/software";
}

public static class SoftwareHubExtensions
{
    /// <summary>After it was saved, or the page would load what was there before.</summary>
    public static Task TellAsync(this IHubContext<SoftwareHub> pages) => pages.Clients.All.SendAsync("moved");
}
