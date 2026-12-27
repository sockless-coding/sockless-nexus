using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Overview;

[Authorize(Capabilities.View)]
public sealed class OverviewModel : PageModel;
