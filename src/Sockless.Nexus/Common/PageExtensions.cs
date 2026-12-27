using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Sockless.Nexus.Common;

public static class PageExtensions
{
    public static void Notify(this PageModel page, string message) => page.TempData["Notice"] = message;

    public static bool HasError(this ModelStateDictionary state, string key) =>
        state.TryGetValue(key, out var entry) && entry.Errors.Count > 0;
}
