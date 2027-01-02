using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Sockless.Nexus.Common;

/// <summary>Links an input to its error message for screen readers.</summary>
[HtmlTargetElement("input", Attributes = "asp-for")]
[HtmlTargetElement("select", Attributes = "asp-for")]
[HtmlTargetElement("textarea", Attributes = "asp-for")]
public sealed class AriaInvalidTagHelper : TagHelper
{
    [HtmlAttributeName("asp-for")] public ModelExpression For { get; set; } = null!;
    [HtmlAttributeNotBound, ViewContext] public ViewContext ViewContext { get; set; } = null!;

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (!ViewContext.ModelState.HasError(For.Name))
            return;
        output.Attributes.SetAttribute("aria-invalid", "true");
        output.Attributes.SetAttribute("aria-describedby", FieldErrorTagHelper.IdFor(For.Name));
    }
}

/// <summary>The errors of one field, or nothing.</summary>
[HtmlTargetElement("field-error", Attributes = "for", TagStructure = TagStructure.WithoutEndTag)]
public sealed class FieldErrorTagHelper : TagHelper
{
    public ModelExpression For { get; set; } = null!;
    [HtmlAttributeNotBound, ViewContext] public ViewContext ViewContext { get; set; } = null!;

    public static string IdFor(string name) => $"{name.Replace('.', '_')}-error";

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (!ViewContext.ModelState.HasError(For.Name))
        {
            output.SuppressOutput();
            return;
        }

        output.TagName = "p";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("id", IdFor(For.Name));
        output.Attributes.SetAttribute("class", "field-error");
        output.Content.SetContent(string.Join(" ", ViewContext.ModelState[For.Name]!.Errors.Select(e => e.ErrorMessage)));
    }
}

/// <summary>
/// A form without an address posts to that of the page. After "Test it" or "Delete" that failed, the address still names that handler, and
/// Save would do it again instead of saving.
/// </summary>
[HtmlTargetElement("form", Attributes = "method")]
public sealed class PlainFormTagHelper : TagHelper
{
    [HtmlAttributeNotBound, ViewContext] public ViewContext ViewContext { get; set; } = null!;

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        var request = ViewContext.HttpContext.Request;
        if (!request.Query.ContainsKey("handler") || context.AllAttributes.Any(a => a.Name == "action" || a.Name.StartsWith("asp-page", StringComparison.Ordinal)))
            return;
        var rest = QueryString.Create(request.Query.Where(q => !q.Key.Equals("handler", StringComparison.OrdinalIgnoreCase)));
        output.Attributes.SetAttribute("action", request.PathBase + request.Path + rest);
    }
}
