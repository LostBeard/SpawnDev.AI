using System.Net;

/// <summary>
/// A static file server for the published app, with the SAME headers PlaywrightMultiTest sets.
/// </summary>
/// <remarks>
/// COOP/COEP make the page cross-origin isolated, which SharedArrayBuffer needs. The live demo on GitHub Pages has neither: <see cref="Isolated"/> = false (<c>--not-isolated</c>) serves as it does.
/// </remarks>
internal static class StaticServer
{
    private static readonly Dictionary<string, string> Mime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html", [".htm"] = "text/html", [".js"] = "text/javascript",
        [".mjs"] = "text/javascript", [".css"] = "text/css", [".json"] = "application/json",
        [".wasm"] = "application/wasm", [".dll"] = "application/octet-stream",
        [".pdb"] = "application/octet-stream", [".dat"] = "application/octet-stream",
        [".blat"] = "application/octet-stream", [".woff"] = "font/woff", [".woff2"] = "font/woff2",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon", [".wav"] = "audio/wav", [".mp3"] = "audio/mpeg",
        [".onnx"] = "application/octet-stream", [".txt"] = "text/plain", [".md"] = "text/markdown",
        [".br"] = "application/octet-stream", [".gz"] = "application/octet-stream",
    };

    public static bool Isolated { get; set; } = true;

    /// <summary>A script that is served behind ILGPU's <c>webgpuDispatchPlan.js</c>, so that it is in every scope before the first kernel is built. The published files stay as they are.</summary>
    public static string? Probe { get; set; }

    /// <summary>More flags to start Chrome with (<c>--chrome</c>).</summary>
    public static string[] ChromeFlags { get; set; } = [];

    public static void Start(string root, int port)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { break; }
                _ = Task.Run(() => Serve(ctx, root));
            }
        });
    }

    private static void Serve(HttpListenerContext ctx, string root)
    {
        try
        {
            var rel = Uri.UnescapeDataString(ctx.Request.Url?.AbsolutePath ?? "/").TrimStart('/');
            if (rel.Length == 0) rel = "index.html";
            var path = Path.GetFullPath(Path.Combine(root, rel));
            // Never serve outside the published root, whatever the request says.
            if (!path.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path))
            {
                // A Blazor SPA route is not a missing file - fall back to the document.
                path = Path.Combine(root, "index.html");
                if (!File.Exists(path)) { ctx.Response.StatusCode = 404; ctx.Response.Close(); return; }
            }
            if (Isolated)
            {
                ctx.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
                ctx.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
            }
            ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
            ctx.Response.ContentType = Mime.TryGetValue(Path.GetExtension(path), out var m)
                ? m : "application/octet-stream";
            var bytes = File.ReadAllBytes(path);
            if (Probe != null && Path.GetFileName(path) == "webgpuDispatchPlan.js") bytes = [.. bytes, (byte)'\n', .. System.Text.Encoding.UTF8.GetBytes(Probe)];
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        }
        catch { try { ctx.Response.StatusCode = 500; } catch { } }
        finally { try { ctx.Response.Close(); } catch { } }
    }
}
