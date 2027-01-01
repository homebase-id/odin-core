#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Odin.Hosting.Tests.V2.Hosting;
using Odin.Services.Base;
using Odin.Services.PublicPage;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The public page (the index the browser app and link previews get), written as the host's catch-all does. Called
/// directly: in Development the test host proxies that route to a dev server.
/// </summary>
public static class PublicPageCall
{
    public static async Task<string> GetAsync(OdinHost odinHost, string identity, string path, int status = StatusCodes.Status200OK,
        HostString? host = null, string query = "", CallerContext? caller = null)
    {
        var indexFile = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.html");
        await File.WriteAllTextAsync(indexFile,
            "<html><head><!-- @@identifier-content@@ --></head><body><!-- @@page-text@@ --></body></html>");

        await using var scope = odinHost.GetTenantScope(identity).BeginLifetimeScope();
        var http = new DefaultHttpContext { RequestServices = new AutofacServiceProvider(scope) };
        http.Request.Scheme = "https";
        http.Request.Host = host ?? new HostString(identity);
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(query);
        http.Response.Body = new MemoryStream();
        scope.Resolve<IHttpContextAccessor>().HttpContext = http;

        scope.Resolve<IOdinContext>().Caller = caller;
        await scope.Resolve<HomebasePublicPageService>().WriteIndexFileAsync(indexFile);
        File.Delete(indexFile);
        var body = Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray());
        Assert.That(http.Response.StatusCode, Is.EqualTo(status), $"{path}: {body}");
        return body;
    }
}
