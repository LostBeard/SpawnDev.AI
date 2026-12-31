using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>Models by their names in Ollama's registry: the real one for names and headers, and a stand-in with a 1 MB model for downloads that break off, arrive damaged, or change on the way.</summary>
static class OllamaRegistryChecks
{
    public static async Task<int> RunAsync()
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }

        foreach (var (name, means) in new (string, (string, string)?)[] { ("llama3.2:1b", ("llama3.2", "1b")), ("Gemma4", ("gemma4", "latest")), ("library/qwen3:0.6b", ("qwen3", "0.6b")), ("someone/My-Model:1b-Q4_K_M", ("someone/My-Model", "1b-Q4_K_M")),
            ("https://ollama.com/library/llama3.2:1b", ("llama3.2", "1b")), ("ollama.com/someone/model", ("someone/model", "latest")), ("registry.ollama.ai/library/llama3.2", ("llama3.2", "latest")),
            ("hf.co/someone", null), ("hf.co/a/b:Q4_K_M", null), ("https://example.org/library/x", null), ("../secrets", null), ("a/../b", null), ("a b", null), ("a:b:c", null), ("a:..", null), ("a?b", null), ("llama3.2:1b\n", null), ("", null) })
            Check(OllamaRegistry.Split(name) == means, $"'{name.ReplaceLineEndings("(line)")}' is {(means is { } m ? $"{m.Item1} with the tag {m.Item2}" : "no name of Ollama's")}");

        using (var web = new HttpClient())
        {
            var real = new OllamaRegistry(web);
            var llama = await real.FindAsync("llama3.2:1b");
            Check(llama is { Name: "llama3.2:1b", SizeBytes: > 1_000_000_000, Digest.Length: 71 }, $"the real registry: {llama}");
            var header = await real.HeaderAsync(llama!);
            var support = GgufSupport.Of(header, llama!.SizeBytes);
            Check(support is { Kind: "llama", Runs: true } && header.ContextLength == 131_072 && ModelRegistry.KnowsTools(header), $"its header: {support.Text} {header.ContextLength:N0} tokens");
            Check(await real.FindAsync("no-such-model-7f3a") == null && await real.FindAsync("llama3.2:77b") == null, "a model and a tag that are not there");
        }

        var folder = Directory.CreateTempSubdirectory("ollama-registry-test").FullName;
        try
        {
            using var plain = new HttpClient();
            var toy = await plain.GetByteArrayAsync("https://huggingface.co/ggml-org/models/resolve/main/tinyllamas/stories260K.gguf");
            var host = new Host { Files = { ["library/toy:1b"] = toy, ["library/toy:latest"] = toy, ["library/apple:latest"] = null, ["library/page:latest"] = Encoding.ASCII.GetBytes("<html>no model at all, whatever the registry says</html>"), ["library/short:latest"] = toy[..1000] } };
            using var web = new HttpClient(host);
            var store = new FileModelStore(folder);
            HubModelProvider Provider(OllamaRegistry? registry = null) => new(new HttpClientModelSource(web, store), web, [new("ours", "a/b", "ours.gguf", 1000)]) { Ollama = registry ?? new(web) { RetryDelay = TimeSpan.FromMilliseconds(20), StallTimeout = TimeSpan.FromSeconds(1) } };
            var provider = Provider();
            var found = new List<HubModelOption>();
            provider.OnFound = found.Add;
            var told = new List<AiPullProgress>();
            async Task<string> PullAsync(string name, CancellationToken ct = default) { told.Clear(); try { await provider.PullAsync(name, p => { told.Add(p); return Task.CompletedTask; }, ct); return ""; } catch (Exception ex) when (ex is not NullReferenceException) { return $"{ex.GetType().Name}: {ex.Message}"; } }
            async Task<bool> IsHereAsync(string name) => await provider.InstalledAsync(name) != null;
            string Entry(string tag) => Path.Combine(folder, $"ollama_toy_{tag}_model");

            var headers = new OllamaRegistry(web);
            foreach (var (name, what) in new[] { ("page", "no GGUF file"), ("short", "a GGUF file that ends in its header") })
                try { await headers.HeaderAsync((await headers.FindAsync(name))!); Check(false, what); }
                catch (Exception ex) { Check(ex is InvalidDataException && ex.Message.Contains($"{name}:latest"), $"{what} is told apart from a bad connection: {ex.GetType().Name} {ex.Message}"); }
            Check((await headers.HeaderAsync((await headers.FindAsync("toy:1b"))!)).Architecture == "llama", "the header of the toy");
            host.Asked.Clear();

            var off = new HubModelProvider(new HttpClientModelSource(web, store), web, []);
            try { await off.PullAsync("toy:1b", _ => Task.CompletedTask); Check(false, "off by default"); } catch (FileNotFoundException ex) { Check(host.Asked.Count == 0, $"off by default: {ex.Message}"); }
            Check((await PullAsync("nothing:1b")).Contains("Ollama has no model 'nothing:1b'") && (await PullAsync("apple")).Contains("not as a GGUF file") && found.Count == 0, "what is not there, or not as a GGUF file, is not added");
            provider.RefusePull = (m, bytes, _) => Task.FromResult<string?>($"no room for {bytes} bytes of {m.Name}");
            Check((await PullAsync("toy:1b")).Contains($"no room for {toy.Length} bytes of toy:1b") && !host.Asked.Any(a => a.Contains("/blobs/")), "the host of the server can refuse it, before anything is downloaded");
            provider.RefusePull = null;

            // The connection breaks off again and again, and each time it goes on from there
            host.Asked.Clear();
            host.Breaks = 300_000;
            var broken = await PullAsync("toy:1b");
            Check(broken == "" && host.Asked.Count(a => a.Contains("/blobs ")) == 4 && host.Asked.Contains("/v2/library/toy/blobs from 900000"), $"a download that breaks off goes on: {broken}{string.Join(", ", host.Asked)}");
            host.Breaks = 0;
            Check(found is [_, { Name: "toy:1b", OllamaModel: "toy", OllamaTag: "1b", ApproxSizeBytes: 1_185_376 }] or [{ Name: "toy:1b", OllamaModel: "toy", OllamaTag: "1b", ApproxSizeBytes: 1_185_376 }], $"the host is told: {string.Join(", ", found.Select(f => f.Name))}");
            Check(await provider.InstalledAsync("TOY:1b") is { SizeBytes: 1_185_376, Digest: { } digest } && digest == Convert.ToHexStringLower(SHA256.HashData(toy)) && File.ReadAllBytes(Entry("1b")).SequenceEqual(toy) && await provider.CachedFractionAsync("toy:1b") == 1, "it is here, whole and with its digest");
            host.Asked.Clear();
            Check(await PullAsync("toy:1b") == "" && host.Asked.Count == 0, "another pull asks nobody");

            // Whether there is a newer version: the manifest alone says it
            var same = await provider.CheckUpdateAsync("toy:1b");
            Check(same is { Name: "toy:1b", State: AiUpdateState.Same, Bytes: 0, Why: null } && await provider.CheckUpdateAsync("ours") == null && await provider.CheckUpdateAsync("toy:9b") == null, $"what is here is what the registry has: {same}");
            host.Files["library/toy:1b"] = [.. toy, 0];
            var changed = await provider.CheckUpdateAsync("toy:1b");
            Check(changed is { State: AiUpdateState.Newer, Bytes: 1_185_377, PublishedAt: null, Files: [{ Name: "toy:1b" }] } && File.ReadAllBytes(Entry("1b")).SequenceEqual(toy), $"the tag means another file now, and what is here stays: {changed}");
            host.Files["library/toy:1b"] = null;
            var form = await provider.CheckUpdateAsync("toy:1b");
            host.Files.Remove("library/toy:1b");
            var gone = await provider.CheckUpdateAsync("toy:1b");
            Check(form is { State: AiUpdateState.Unknown, Why: { } w1 } && w1.Contains("another form") && gone is { State: AiUpdateState.Unknown, Bytes: 0, Why: { } w2 } && w2.Contains("does not offer"), $"no file for this engine: {form?.Why} No model at all: {gone?.Why}");
            host.Files["library/toy:1b"] = toy;
            host.Down = true;
            var silent = await provider.CheckUpdateAsync("toy:1b");
            Check(silent is { State: AiUpdateState.Unknown, Why: "Ollama did not answer.", CanBeChecked: false }, $"no connection is no answer: {silent?.Why}");
            host.Down = false;
            Check(!host.Asked.Any(a => a.Contains("/blobs")), $"none of that downloads anything: {string.Join(", ", host.Asked)}");
            host.Asked.Clear();

            // It answers, also when the registry cannot be reached
            using (var context = MLContext.Create().ToContext())
            using (var accelerator = MLContext.CreateCpuAccelerator(context))
            {
                host.Down = true;
                await using var registry = new ModelRegistry(provider, accelerator, 512);
                var text = (await new AiChatEngine(registry).ChatAsync(new AiChatRequest { Model = "toy:1b", Messages = [new("user", "Once upon a time")], Options = new() { Temperature = 0, MaxOutputTokens = 24 } })).Text;
                Check(text.Length > 20 && host.Asked.Count == 0, $"it answers without the registry: {text.ReplaceLineEndings(" ")}");
                host.Down = false;
            }

            // Stopped, and continued by another start of the program
            host.Breaks = 500_000; host.Hangs = true;
            using (var stop = new CancellationTokenSource())
            {
                var pulling = PullAsync("toy", stop.Token);
                for (var i = 0; i < 100 && await provider.CachedFractionAsync("toy") is not > 0.4 || !told.Any(p => p.CompletedBytes == 500_000) && i < 100; i++) await Task.Delay(20);
                var part = await provider.CachedFractionAsync("toy");
                var here = await IsHereAsync("toy");
                string refused;
                try { await provider.DeleteAsync("toy"); refused = "no"; } catch (InvalidOperationException ex) { refused = ex.Message; }
                Check(refused.Contains("is being downloaded right now"), $"what is being downloaded cannot be deleted: {refused}");
                stop.Cancel();
                Check((await pulling).Contains("Canceled") && part is > 0.4 and < 0.5 && !here && told.Any(p => p.CompletedBytes == 500_000 && p.TotalBytes == toy.Length), $"a pull tells how far it is and can be stopped: {part:P0}, {told.Count} times");
            }
            (host.Breaks, host.Hangs) = (0, false);
            provider = Provider();
            provider.Add(HubModelOption.FromOllama("toy:latest", "toy", "latest", toy.Length));
            host.Asked.Clear();
            Check(await provider.CachedFractionAsync("toy:latest") is > 0.4 and < 0.5 && await PullAsync("toy") == "" && host.Asked.Contains("/v2/library/toy/blobs from 500000") && File.ReadAllBytes(Entry("latest")).SequenceEqual(toy), $"the next start goes on from there: {string.Join(", ", host.Asked)}");
            var (called, isHere) = (await provider.ResolveAsync("toy"), await IsHereAsync("toy"));
            var deleted = await provider.DeleteAsync("toy");
            Check(called == "toy:latest" && isHere && deleted && !File.Exists(Entry("latest")) && !await IsHereAsync("toy:latest"), $"without a tag it is the latest, also when it is deleted: {called}, {isHere}, {deleted}");

            // A connection that sends nothing more is given up
            host.Breaks = 700_000; host.Hangs = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var pull = PullAsync("toy");
            for (var i = 0; i < 100 && await provider.CachedFractionAsync("toy") is not > 0.5; i++) await Task.Delay(20);
            host.Hangs = false; host.Breaks = 0;
            Check(await pull == "" && clock.Elapsed.TotalSeconds is > 0.9 and < 10 && File.ReadAllBytes(Entry("latest")).SequenceEqual(toy), $"a connection that sends nothing more is given up: {clock.Elapsed.TotalSeconds:F1} s");
            await provider.DeleteAsync("toy");

            // The tag means another file by the time it goes on
            host.Breaks = 400_000; host.BreaksForEver = true;
            Check((await PullAsync("toy")).Contains("after 400,000 of 1,185,376 bytes") && await provider.CachedFractionAsync("toy") is > 0.3 and < 0.4, "a registry that never sends more is given up, and what is here is kept");
            (host.Breaks, host.BreaksForEver) = (0, false);
            var newer = (byte[])toy.Clone(); newer[^1] ^= 1;
            host.Files["library/toy:latest"] = newer;
            host.Asked.Clear();
            Check(await PullAsync("toy") == "" && host.Asked.Contains("/v2/library/toy/blobs from 0") && File.ReadAllBytes(Entry("latest")).SequenceEqual(newer), $"another file under the same tag is begun anew: {string.Join(", ", host.Asked)}");
            await provider.DeleteAsync("toy");

            // Damaged on its way
            host.Damages = true;
            var damaged = await PullAsync("toy");
            Check(damaged.Contains("damaged on its way") && !await IsHereAsync("toy") && !File.Exists(Entry("latest")), $"a damaged file is no model, and not kept: {damaged}");
            host.Damages = false;
            Check(await PullAsync("toy") == "" && await IsHereAsync("toy"), "and it can be downloaded again");

            // The program ended after the last byte and before the check
            var bad = (byte[])newer.Clone(); bad[600_000] ^= 1;
            File.WriteAllBytes(Entry("latest"), bad);
            await store.SetStateAsync("ollama_toy_latest_model", host.UrlOf(newer), bad.Length, bad.Length, true, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(newer)));
            using (var context = MLContext.Create().ToContext())
            using (var accelerator = MLContext.CreateCpuAccelerator(context))
                try { (await provider.LoadAsync("toy", accelerator, 128, false)).Dispose(); Check(false, "a file that was never checked is checked when it is used"); }
                catch (IOException ex) { Check(ex.Message.Contains("damaged"), $"a file that was never checked is checked when it is used: {ex.Message}"); }
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine(failures == 0 ? "ollama-registry-test: all passed" : $"ollama-registry-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>A registry with small files that behaves as badly as it is told to.</summary>
    sealed class Host : HttpMessageHandler
    {
        public Dictionary<string, byte[]?> Files { get; } = [];
        public List<string> Asked { get; } = [];
        /// <summary>After so many bytes the connection ends.</summary>
        public int Breaks;
        public bool Hangs, BreaksForEver, Damages, Down;

        static string DigestOf(byte[] file) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(file));
        public string UrlOf(byte[] file) => "https://registry.ollama.ai/v2/library/toy/blobs/" + DigestOf(file);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (path, from) = (request.RequestUri!.AbsolutePath, request.Headers.Range?.Ranges.Single().From ?? 0);
            lock (Asked) Asked.Add(path.Contains("/blobs/") ? $"{path[..path.LastIndexOf('/')]} from {from}" : path);
            if (Down) throw new HttpRequestException("no network");
            var parts = path.Split('/');
            if (request.RequestUri.Host != "registry.ollama.ai" || parts is not [_, "v2", var owner, var model, var what, var last]) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (what == "manifests")
            {
                if (!Files.TryGetValue($"{owner}/{model}:{last}", out var file)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                var text = JsonSerializer.Serialize(new { schemaVersion = 2, config = new { mediaType = "application/vnd.docker.container.image.v1+json", digest = "sha256:" + new string('0', 64), size = 10 },
                    layers = new[] { new { mediaType = file == null ? "application/vnd.ollama.image.tensor" : "application/vnd.ollama.image.model", digest = DigestOf(file ?? []), size = file?.Length ?? 0 } } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") });
            }
            if (Files.Values.FirstOrDefault(f => f != null && DigestOf(f) == last) is not { } blob) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var rest = blob[(int)from..(int)Math.Min(blob.Length, (request.Headers.Range?.Ranges.Single().To ?? blob.Length) + 1)];
            if (Damages) rest[^500] ^= 1;
            Stream body = Breaks > 0 && (BreaksForEver ? from > 0 : false) ? new MemoryStream([]) : Breaks > 0 && Breaks < rest.Length ? new Broken(rest[..Breaks], () => Hangs) : new MemoryStream(rest);
            var answer = new HttpResponseMessage(request.Headers.Range != null ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(body) };
            if (request.Headers.Range != null) answer.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + rest.Length - 1, blob.Length);
            return Task.FromResult(answer);
        }
    }

    sealed class Broken(byte[] bytes, Func<bool> hangs) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var got = await base.ReadAsync(buffer, ct);
            if (got == 0 && hangs()) await Task.Delay(Timeout.Infinite, ct);
            return got == 0 ? throw new IOException("the connection was closed") : got;
        }
    }
}
