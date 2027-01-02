#nullable enable
using System;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace Odin.Hosting;

/// <summary>
/// The files of a web app. Beside the large ones the image has each compressed as small as Brotli makes it, which takes too
/// long to do while somebody waits (docker/Dockerfile-identity-host). A browser that accepts Brotli gets that one; any other,
/// and a developer's machine, where there are none, has the file itself.
/// </summary>
public static class WebAppFiles
{
    private const string Brotli = ".br";

    /// <summary>
    /// Sends the files in the folder at the address, which is empty for the root. An app can have files of a type that isn't
    /// known, as the chat app's string table (.cvr) is: they are sent as bytes. Else the app's fallback answers for them.
    /// </summary>
    public static void UseWebAppFiles(this IApplicationBuilder app, string folder, string address, bool hasUnknownTypes = false)
    {
        var files = new PhysicalFileProvider(folder);
        app.Use((context, next) =>
        {
            var request = context.Request;
            if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
                request.Path.StartsWithSegments(address, out var file) && files.GetFileInfo(file.Value + Brotli).Exists)
            {
                context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
                // a part that is asked for is one of the file itself
                if (AcceptsBrotli(request) && !request.Headers.ContainsKey(HeaderNames.Range))
                {
                    // not from the text, which would be unescaped once more
                    request.Path = new PathString(request.Path.Value + Brotli);
                }
            }

            return next(context);
        });

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            RequestPath = address,
            ContentTypeProvider = new TypeOfTheFileItself(),
            ServeUnknownFileTypes = hasUnknownTypes,
            DefaultContentType = "application/octet-stream",
            OnPrepareResponse = context =>
            {
                if (context.File.Name.EndsWith(Brotli, StringComparison.Ordinal))
                {
                    context.Context.Response.Headers.ContentEncoding = "br";
                }

                SpaFallback.NoCacheIndexHtml(context);
            }
        });
    }

    private static bool AcceptsBrotli(HttpRequest request) =>
        request.GetTypedHeaders().AcceptEncoding.Any(encoding => encoding.Value == "br" && encoding.Quality != 0);

    private sealed class TypeOfTheFileItself : IContentTypeProvider
    {
        private readonly FileExtensionContentTypeProvider _types = new();

        public bool TryGetContentType(string subpath, out string contentType) =>
            _types.TryGetContentType(subpath.EndsWith(Brotli, StringComparison.Ordinal) ? subpath[..^Brotli.Length] : subpath,
                out contentType!);
    }
}
