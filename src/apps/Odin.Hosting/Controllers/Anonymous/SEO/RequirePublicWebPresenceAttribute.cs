using System;
using System.Net.Mime;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Odin.Services.PublicPage;

namespace Odin.Hosting.Controllers.Anonymous.SEO;

/// <summary>
/// Short-circuits public-page endpoints with a plain placeholder page when the
/// public site isn't shown: the plan doesn't allow it, or the owner disabled it.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class RequirePublicWebPresenceAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var publicSiteSwitch = context.HttpContext.RequestServices.GetRequiredService<PublicSiteSwitch>();
        if (!await publicSiteSwitch.IsShownAsync())
        {
            var response = context.HttpContext.Response;
            response.ContentType = MediaTypeNames.Text.Html;
            await response.WriteAsync(HomebasePublicPageService.NoWebPresenceHtml);
            context.Result = new EmptyResult();
            return;
        }

        await next();
    }
}
