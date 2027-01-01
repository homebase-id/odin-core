#nullable enable
using System;
using System.IO;
using System.Net.Http;
using Autofac;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using NUnit.Framework;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// A host that maps its pages as production does, with a small client folder of its own: a development host hands "/" to
/// a dev server.
/// </summary>
public abstract class PublicPageFixture : V2Fixture
{
    /// <summary>What the browser app's page has for a body, after the text of the page</summary>
    protected const string Shell = "the browser app";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "odin-tests-v2-client", Guid.NewGuid().ToString("N"));

    protected override void ConfigureRootContainer(ContainerBuilder cb)
    {
        foreach (var app in new[] { "owner-app", "public-app", "provisioning-app", "apps/feed", "apps/chat", "apps/community", "apps/web-drop" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, "client", app));
            File.WriteAllText(Path.Combine(folder.FullName, "index.html"),
                $"<html><head><!-- @@identifier-content@@ --></head><body><!-- @@page-text@@ -->{Shell}</body></html>");
        }

        cb.RegisterInstance<IWebHostEnvironment>(new ProductionEnvironment(_root));
    }

    [OneTimeTearDown]
    public void RemoveClientFolder() => Directory.Delete(_root, recursive: true);

    /// <summary>A browser no one is signed in to: no header of ours</summary>
    protected HttpClient Visitor()
    {
        var client = Host.CreateClient();
        client.BaseAddress = new Uri($"https://{PrimaryIdentity}/");
        return client;
    }

    private sealed class ProductionEnvironment(string root) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Odin.Hosting";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(root);
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
