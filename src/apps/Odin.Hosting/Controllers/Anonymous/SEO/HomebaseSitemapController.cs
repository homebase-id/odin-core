using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Odin.Hosting.Controllers.Base;
using Odin.Services.PublicPage;

namespace Odin.Hosting.Controllers.Anonymous.SEO;

[Route("")]
[ApiController]
public class HomebaseSitemapController(HomebaseSsrService ssrService, PublicSiteSwitch publicSiteSwitch) : OdinControllerBase
{
    [HttpGet("sitemap.xml")]
    public async Task RenderSiteMap()
    {
        var (state, site) = await publicSiteSwitch.GetStateAsync();
        if (state != PublicSiteState.Shown)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var contentBuilder = new StringBuilder();
        await ssrService.WriteSitemap(contentBuilder, site?.Site, WebOdinContext);
        Response.ContentType = "text/xml; charset=utf-8";

        var seconds = TimeSpan.FromDays(7).TotalSeconds;
        Response.Headers.TryAdd("Cache-Control", $"max-age={seconds}");

        await Response.WriteAsync(contentBuilder.ToString());
    }

    [HttpGet("feed.xml")]
    public async Task RenderFeed()
    {
        if (!await publicSiteSwitch.IsShownAsync())
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        Response.ContentType = "application/rss+xml; charset=utf-8";
        Response.Headers.TryAdd("Cache-Control", $"max-age={TimeSpan.FromHours(1).TotalSeconds}");
        await Response.WriteAsync(await ssrService.BuildFeed(WebOdinContext, HttpContext.RequestAborted));
    }

    [HttpGet("llms.txt")]
    public async Task RenderLlmsTxt()
    {
        if (!await publicSiteSwitch.IsShownAsync())
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        Response.ContentType = "text/plain; charset=utf-8";
        Response.Headers.TryAdd("Cache-Control", $"max-age={TimeSpan.FromHours(1).TotalSeconds}");
        await Response.WriteAsync(await ssrService.BuildLlmsTxt(WebOdinContext));
    }

    [HttpGet("robots.txt")]
    public async Task<IActionResult> RenderRobots()
    {
        if (!await publicSiteSwitch.IsShownAsync())
        {
            return Content("""
                           User-agent: *
                           Disallow: /
                           """, "text/plain");
        }

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var content = $"""
                       User-agent: *
                       Disallow: /preview

                       Sitemap: {baseUrl}/sitemap.xml
                       """;

        return Content(content, "text/plain");
    }
}