#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>The files of the web apps are sent as the image has them compressed (#2453)</summary>
public class WebAppFilesTests
{
    private static readonly byte[] Script = Enumerable.Repeat((byte)'a', 10_000).ToArray();
    private static readonly byte[] Compressed = "the same, compressed"u8.ToArray();

    private string _folder = null!;
    private IHost _host = null!;
    private HttpClient _browser = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        _folder = Directory.CreateTempSubdirectory("odin-web-app-files").FullName;
        foreach (var name in new[] { "app.js", "app.wasm", "font.ttf", "strings.cvr", "en skrift (æøå) 100%20.ttf" })
        {
            await File.WriteAllBytesAsync(Path.Combine(_folder, name), Script);
            await File.WriteAllBytesAsync(Path.Combine(_folder, $"{name}.br"), Compressed);
        }

        await File.WriteAllBytesAsync(Path.Combine(_folder, "only.js"), Script);
        _host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services => services.AddResponseCompression(options => options.EnableForHttps = true))
            .Configure(app =>
            {
                app.UseResponseCompression();
                app.UseWebAppFiles(_folder, "/apps/chat", hasUnknownTypes: true);
            })).StartAsync();
        _browser = _host.GetTestClient();
    }

    [OneTimeTearDown]
    public void Stop()
    {
        _browser.Dispose();
        _host.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [TestCase("app.js", "text/javascript")]
    [TestCase("app.wasm", "application/wasm")]
    [TestCase("font.ttf", "application/x-font-ttf")]
    [TestCase("strings.cvr", "application/octet-stream")]
    [TestCase("en skrift (æøå) 100%20.ttf", "application/x-font-ttf")]
    public async Task ABrowserGetsTheCompressedOne_AsTheFileItIs(string name, string type)
    {
        var response = await GetAsync(name, "gzip, deflate, br, zstd");
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo(type));
        Assert.That(response.Content.Headers.ContentEncoding, Is.EqualTo(new[] { "br" }));
        Assert.That(response.Headers.Vary, Does.Contain("Accept-Encoding"));

        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(Compressed));

        var again = await GetAsync(name, "br", request => request.Headers.IfNoneMatch.Add(response.Headers.ETag!));
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));
    }

    [TestCase("")]
    [TestCase("br;q=0")]
    public async Task OneThatCannotReadIt_GetsTheFile(string accepts)
    {
        var response = await GetAsync("font.ttf", accepts);
        Assert.That(response.Content.Headers.ContentEncoding, Is.Empty);
        Assert.That(response.Headers.Vary, Does.Contain("Accept-Encoding"), "nor is it kept for one that can");
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(Script));
    }

    [Test]
    public async Task APart_IsOneOfTheFileItself()
    {
        var response = await GetAsync("app.wasm", "br", request => request.Headers.Range = new RangeHeaderValue(0, 99));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(Script[..100]));
    }

    [Test]
    public async Task AFileThatHasNone_IsSentAsBefore()
    {
        var response = await GetAsync("only.js", "");
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(Script));
        Assert.That((await GetAsync("only.js", "br")).Content.Headers.ContentEncoding, Is.EqualTo(new[] { "br" }), "compressed on its way");
        Assert.That((await GetAsync("nothing.js", "br")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    private Task<HttpResponseMessage> GetAsync(string name, string accepts, Action<HttpRequestMessage>? change = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/apps/chat/{Uri.EscapeDataString(name)}");
        if (accepts != "") request.Headers.Add("Accept-Encoding", accepts);
        change?.Invoke(request);
        return _browser.SendAsync(request);
    }
}
