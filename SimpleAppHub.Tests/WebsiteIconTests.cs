using System.Net;
using System.Text;
using SimpleAppHub.Services;
using SkiaSharp;

namespace SimpleAppHub.Tests;

internal static class WebsiteIconTests
{
    private static readonly Uri Site = new("https://app.invalid/projects/demo");
    private static readonly SKColor Color = new(0x33, 0x66, 0x99);

    public static async Task RunAsync()
    {
        using var routes = new Routes();
        using var client = new HttpClient(routes);
        var png = Png(128, 64);
        var direct = new Uri("https://images.invalid/project.png");
        routes.Add(direct.AbsoluteUri, Bytes(png));
        VerifyPng(await WebsiteIcons.FetchAsync(client, Site, default, direct), 64, 32);
        var html = """
            <!-- <link rel=icon href=/comment.png> -->
            <script>const text = '<link rel=icon href=/script.png>';</script>
            <link rel="not-icon" href="/other">
            <LINK data-href="/wrong" href='../img/icon.png?a=1&amp;b=2' REL="Shortcut ICON">
            """;
        // A prefix of a large home page still supplies its icon. Relative links resolve
        // against the final document URL, not the original website or host root.
        routes.Add(direct.AbsoluteUri, new HttpResponseMessage(HttpStatusCode.NotFound));
        routes.Add(Site.AbsoluteUri, Redirect("/products/demo/"));
        routes.Add("https://app.invalid/products/demo/", Html(html + new string(' ', 160_000)));
        routes.Add("https://app.invalid/products/img/icon.png?a=1&b=2", Bytes(png));
        VerifyPng(await WebsiteIcons.FetchAsync(client, Site, default, direct), 64, 32);

        routes.Add(Site.AbsoluteUri, Html("""<link href="https://assets.invalid/icon" rel=apple-touch-icon>"""));
        routes.Add("https://assets.invalid/icon", Bytes(png));
        VerifyPng(await WebsiteIcons.FetchAsync(client, Site, default), 64, 32);

        // Fallback works for HTML without usable links and when the page itself is unavailable.
        routes.Add(Site.AbsoluteUri, Html("""
            <link rel=icon href="file:///not-an-icon"><link rel=icon href="data:image/png;base64,AAAA">
            <link rel=icon href="https://user:pass@private.invalid/icon">
            <link rel=icon href="/broken"><link rel=icon href="/bad-redirect">
            """));
        routes.Add("https://app.invalid/broken", Bytes("<svg/>"u8.ToArray()));
        routes.Add("https://app.invalid/bad-redirect", Redirect("https://user:pass@private.invalid/icon"));
        routes.Add("https://app.invalid/favicon.ico", Bytes(Ico()));
        VerifyPng(await WebsiteIcons.FetchAsync(client, Site, default), 2, 2);

        routes.Add(Site.AbsoluteUri, new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        routes.Add("https://app.invalid/favicon.ico", Bytes(Ico(png: Png(2, 2))));
        VerifyPng(await WebsiteIcons.FetchAsync(client, Site, default), 2, 2);

        // False length on a stream, excessive decoded dimensions, and invalid bytes must not
        // reach the UI. An image prefix alone must not be accepted as a complete response.
        routes.Add(Site.AbsoluteUri, Html("<link rel=icon href=/huge><link rel=icon href=/wide>"));
        var huge = Bytes([.. png, .. new byte[600_000]]);
        huge.Content.Headers.ContentLength = 1;
        routes.Add("https://app.invalid/huge", huge);
        routes.Add("https://app.invalid/wide", Bytes(Png(1025, 2)));
        routes.Add("https://app.invalid/favicon.ico", Bytes([0, 0, 1, 0, 1, 0, 16, 16]));
        if (await WebsiteIcons.FetchAsync(client, Site, default) is not null)
            throw new InvalidOperationException("Bad or oversized icon was accepted.");

        foreach (var bad in new[] { new Uri("../relative", UriKind.Relative), new Uri("file:///C:/icon.png"),
            new Uri("ftp://app.invalid/index"), new Uri("http://name:secret@app.invalid/") })
            if (await WebsiteIcons.FetchAsync(client, bad, default) is not null)
                throw new InvalidOperationException("Non-web address or embedded credentials were accepted.");
        using var cancellation = new CancellationTokenSource();
        routes.Add(Site.AbsoluteUri, () =>
        {
            cancellation.Cancel();
            return Html("<link rel=icon href=/cancelled>");
        });
        try
        {
            await WebsiteIcons.FetchAsync(client, Site, cancellation.Token);
            throw new InvalidOperationException("Caller cancellation was not propagated.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        routes.VerifyDone();
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(Color);
        using var image = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return image.ToArray();
    }

    private static void VerifyPng(byte[]? icon, int width, int height)
    {
        if (icon is null || !icon.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidOperationException("Expected a PNG icon.");
        using var bitmap = SKBitmap.Decode(icon);
        if (bitmap is null || bitmap.Width != width || bitmap.Height != height || bitmap.GetPixel(0, 0) != Color)
            throw new InvalidOperationException("Decoded icon has the wrong dimensions or pixel content.");
    }

    private static byte[] Ico(byte[]? png = null)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[] { 0, 0, 1, 0, 1, 0, 2, 2, 0, 0, 1, 0, 32, 0 }); // 2×2, 32 bpp.
        writer.Write(png?.Length ?? 64);
        writer.Write(22);
        if (png != null) writer.Write(png);
        else
        {
            writer.Write(40); writer.Write(2); writer.Write(4); // DIB height includes the AND mask.
            writer.Write((short)1); writer.Write((short)32); writer.Write(new byte[24]);
            for (int i = 0; i < 4; i++) writer.Write(0xff336699u);
            writer.Write(new byte[8]);
        }
        return stream.ToArray();
    }

    private static HttpResponseMessage Bytes(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK)
        { Content = new StringContent(html, Encoding.UTF8, "text/html") };
    private static HttpResponseMessage Redirect(string uri) => new(HttpStatusCode.Found)
        { Headers = { Location = new Uri(uri, UriKind.RelativeOrAbsolute) } };

    private sealed class Routes : HttpMessageHandler
    {
        private readonly Queue<(string Url, Func<HttpResponseMessage> Reply)> replies = new();
        public void Add(string url, HttpResponseMessage reply) => Add(url, () => reply);
        public void Add(string url, Func<HttpResponseMessage> reply) => replies.Enqueue((url, reply));
        public void VerifyDone()
        {
            if (replies.Count != 0) throw new InvalidOperationException($"Expected request to {replies.Peek().Url}.");
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!token.CanBeCanceled || request.Method != HttpMethod.Get || !replies.TryDequeue(out var route) ||
                request.RequestUri?.AbsoluteUri != route.Url)
                throw new InvalidOperationException($"Unexpected icon request: {request.Method} {request.RequestUri}.");
            return Task.FromResult(route.Reply());
        }
    }
}
