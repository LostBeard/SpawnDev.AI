using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;
using SpawnDev.ILGPU.ML.Preprocessing;

/// <summary>Models that llama.cpp's gguf-split cut into several files: listed as one, pulled, continued, deleted and read as one. The host is a stub, so no network is needed.</summary>
static class SplitModelChecks
{
    const string Repo = "someone/cut", Name = "hf.co/" + Repo + ":Q4_K_M", First = "Q4_K_M/toy-Q4_K_M-00001-of-00003.gguf", Second = "Q4_K_M/toy-Q4_K_M-00002-of-00003.gguf", Third = "Q4_K_M/toy-Q4_K_M-00003-of-00003.gguf";

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var host = new Host { [First] = Bytes(300_000, 1), [Second] = Bytes(200_000, 2), [Third] = Bytes(100_000, 3), ["toy-Q8_0.gguf"] = Bytes(50_000, 4), ["toy-F16-00001-of-00001.gguf"] = Bytes(60_000, 5),
            ["toy-Q5_K_M-00001-of-00002.gguf"] = Bytes(1000, 6), ["toy-Q6_K-00002-of-00002.gguf"] = Bytes(1000, 7), ["mmproj-toy-F16.gguf"] = Bytes(1000, 8), ["other-Q8_0-00001-of-00002.gguf"] = Bytes(40_000, 9), ["other-Q8_0-00002-of-00002.gguf"] = Bytes(41_000, 10) };
        using var web = new HttpClient(host);
        var hub = new HuggingFaceModels(web);

        var files = await hub.FilesAsync(Repo);
        Check(files.Select(f => (f.Name, f.SizeBytes, f.Parts)).SequenceEqual([($"hf.co/{Repo}:toy-Q8_0", 50_000L, 1), ($"hf.co/{Repo}:F16", 60_000L, 1), ($"hf.co/{Repo}:other-Q8_0", 81_000L, 2), (Name, 600_000L, 3)]),
            $"each model is told once, with the size of all its files, and one that is not complete not at all: {string.Join("; ", files.Select(f => $"{f.Name} {f.SizeBytes:N0} in {f.Parts}"))}");
        Check(files[^1].File == First && files[^1].Sha256 == null && files[0].Sha256 != null, "it goes by its first file");
        foreach (var (name, file) in new[] { (Name, First), ($"hf.co/{Repo}:toy-Q4_K_M", First), ($"hf.co/{Repo}", First), ($"hf.co/{Repo}:Q5_K_M", null) })
            Check((await hub.FindAsync(name))?.File == file, $"{name} is {file ?? "nothing"}");

        var listed = await hub.SearchAsync("cut");
        Check(listed is [{ Id: Repo, Quantizations: var formats }] && formats.Order().SequenceEqual(["F16", "Q4_K_M", "Q8_0"]), $"a search tells the quantizations, each once and only of complete models: {string.Join(", ", listed.SelectMany(r => r.Quantizations))}");

        var folder = Directory.CreateTempSubdirectory("split-model-test").FullName;
        try
        {
            var store = new FileModelStore(folder);
            var source = new HttpClientModelSource(web, store);
            var provider = new HubModelProvider(source, web, []) { HuggingFace = hub };
            HubModelOption? found = null;
            provider.OnFound = m => found = m;
            var asked = new List<long>();
            provider.RefusePull = (_, bytes, _) => { asked.Add(bytes); return Task.FromResult<string?>(null); };
            var told = new List<AiPullProgress>();
            async Task<string> PullAsync(string name) { told.Clear(); try { await provider.PullAsync(name, p => { told.Add(p); return Task.CompletedTask; }); return ""; } catch (Exception ex) when (ex is IOException or HttpRequestException) { return ex.Message; } }

            // The second file breaks off: what is there stays, and is neither the model nor nothing.
            host.Broken = Third;
            var broken = await PullAsync(Name);
            var part = await provider.CachedFractionAsync(Name);
            Check(broken.Length > 0 && await provider.InstalledAsync(Name) == null && part is > 0.3 and < 0.4 && (await provider.ListCachedAsync()).Count == 0, $"broken off after one of three files: {part:P0} are here, and it does not count as installed ({broken})");
            host.Broken = null;
            host.Asked.Clear();
            Check(await PullAsync(Name) == "" && !host.Asked.Contains(Second) && host.Asked.Contains(Third) && host.Asked.Contains(First), $"the next pull brings what is missing, and that alone: {string.Join(", ", host.Asked.Distinct())}");
            Check(asked is [600_000, 400_000], $"the host of the server is asked about what is still missing: {string.Join(", ", asked)}");
            Check(told[^1] is { CompletedBytes: 600_000, TotalBytes: 600_000 } && told.Zip(told.Skip(1)).All(p => p.First.CompletedBytes <= p.Second.CompletedBytes), $"its progress counts all files and never goes back: {string.Join(", ", told.Select(p => p.CompletedBytes).Distinct())}");
            Check(found is { ApproxSizeBytes: 600_000, Parts.Count: 3 } && (await provider.InstalledAsync(Name))?.SizeBytes == 600_000 && await provider.CachedFractionAsync(Name) == 1 && (await provider.ListCachedAsync()).SequenceEqual([Name]), "it is installed, with the size of all of them");

            await store.RemoveAsync(source.CacheKey(Repo, Second));
            part = await provider.CachedFractionAsync(Name);
            Check(await provider.InstalledAsync(Name) == null && part is > 0.6 and < 0.7, $"without its second file it is not, although the first is here: {part:P0}");
            host.Asked.Clear();
            Check(await PullAsync(Name) == "" && host.Asked.Distinct().Count(f => f.EndsWith(".gguf")) == 1 && host.Asked.Contains(Second), "and another pull brings that one");

            Check(await provider.DeleteAsync(Name) && Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length == 0 && await provider.CachedFractionAsync(Name) == null, $"a deletion leaves none of them: {Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length} files");

            Check((await PullAsync($"hf.co/{Repo}:Q5_K_M")).Contains("has no GGUF file for"), "a pull by the name of Hugging Face does not begin with a model that is not complete");
            provider.Add(new("half", Repo, "toy-Q5_K_M-00001-of-00002.gguf", 2000));
            var half = await PullAsync("half");
            Check(half.Contains("cut into 2 files") && half.Contains("toy-Q5_K_M-00002-of-00002.gguf"), $"a file that the host does not have is named: {half}");
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine(failures == 0 ? "split-model-test: all passed" : $"split-model-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>A real model of 1 MB, cut in two here, answers with the same words as in one piece.</summary>
    public static async Task AnswersAsTheWholeAsync(byte[] whole, Action<bool, string> check)
    {
        var (one, two) = Cut(whole);
        var host = new Host { ["toy.gguf"] = whole, ["toy-00001-of-00002.gguf"] = one, ["toy-00002-of-00002.gguf"] = two };
        using var web = new HttpClient(host);
        var folder = Directory.CreateTempSubdirectory("split-model-test").FullName;
        try
        {
            using var context = MLContext.Create().ToContext();
            using var accelerator = MLContext.CreateCpuAccelerator(context);
            var provider = new HubModelProvider(new HttpClientModelSource(web, new FileModelStore(folder)), web, [new("whole", Repo, "toy.gguf", whole.Length), new("cut", Repo, "toy-00001-of-00002.gguf", one.Length + two.Length)]);
            var answers = new List<string>();
            foreach (var name in new[] { "whole", "cut" })
            {
                using var model = await provider.LoadAsync(name, accelerator, 256, false);
                answers.Add((await model.Generator.GenerateAsync(model.Tokenizer.Encode("Once upon a time"), new GenerationConfig { Strategy = "greedy", Temperature = 0, MaxNewTokens = 24 }, null, null)).Text);
            }
            check(answers[0].Length > 20 && answers[0] == answers[1] && answers[1].Contains(' '), $"cut in two ({one.Length:N0} and {two.Length:N0} bytes) it answers as in one piece: \"{answers[0].Trim()}\" and \"{answers[1].Trim()}\"");
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>What gguf-split does: the first file has all entries and half of the tensors, the second three entries and the other half. Offsets count from each file's own data.</summary>
    static (byte[] One, byte[] Two) Cut(byte[] whole)
    {
        var at = 24;
        var (tensors, entries) = ((int)BinaryPrimitives.ReadUInt64LittleEndian(whole.AsSpan(8)), (int)BinaryPrimitives.ReadUInt64LittleEndian(whole.AsSpan(16)));
        uint U32() { at += 4; return BinaryPrimitives.ReadUInt32LittleEndian(whole.AsSpan(at - 4)); }
        ulong U64() { at += 8; return BinaryPrimitives.ReadUInt64LittleEndian(whole.AsSpan(at - 8)); }
        void Text() { var length = (int)U64(); at += length; } // "at += U64()" would add to where it stood before the length
        void Skip(uint type)
        {
            if (type == 8) Text();
            else if (type == 9) { var inner = U32(); for (var n = U64(); n > 0; n--) Skip(inner); }
            else at += type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, _ => 8 };
        }
        for (var i = 0; i < entries; i++) { Text(); Skip(U32()); }
        var (entriesEnd, infos) = (at, new List<(byte[] Head, long Offset)>());
        for (var i = 0; i < tensors; i++)
        {
            var from = at;
            Text();
            for (var n = U32(); n > 0; n--) U64();
            U32();
            infos.Add((whole[from..at], (long)U64()));
        }
        const int Align = 32;
        static int Up(int n) => (n + Align - 1) / Align * Align;
        var data = whole.AsSpan(Up(at)).ToArray();
        return (Write(0, whole[24..entriesEnd], entries, infos[..(tensors / 2)], infos[tensors / 2].Offset), Write(1, [], 0, infos[(tensors / 2)..], data.Length));

        byte[] Write(ushort number, byte[] kept, int count, List<(byte[] Head, long Offset)> own, long end)
        {
            var (file, start) = (new MemoryStream(), own[0].Offset);
            using var to = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
            void Entry(string key, uint type) { to.Write((ulong)key.Length); to.Write(Encoding.UTF8.GetBytes(key)); to.Write(type); }
            to.Write("GGUF"u8); to.Write(3u); to.Write((ulong)own.Count); to.Write((ulong)(count + 3)); to.Write(kept);
            Entry("split.no", 2); to.Write(number); Entry("split.count", 2); to.Write((ushort)2); Entry("split.tensors.count", 5); to.Write(tensors);
            foreach (var (head, offset) in own) { to.Write(head); to.Write((ulong)(offset - start)); }
            to.Write(new byte[Up((int)file.Length) - (int)file.Length]);
            to.Write(data, (int)start, (int)(end - start));
            return file.ToArray();
        }
    }

    static byte[] Bytes(int length, int seed) { var bytes = new byte[length]; new Random(seed).NextBytes(bytes); return bytes; }

    /// <summary>As Hugging Face answers: the list of a repository, and its files, also from somewhere in the middle.</summary>
    sealed class Host : HttpMessageHandler, System.Collections.IEnumerable
    {
        readonly Dictionary<string, byte[]> _files = [];
        public byte[] this[string file] { set => _files[file] = value; }
        public List<string> Asked { get; } = [];
        public string? Broken { get; set; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _files.GetEnumerator();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            HttpResponseMessage Answer(HttpStatusCode code, byte[]? body = null) => new(code) { RequestMessage = request, Content = new ByteArrayContent(body ?? []) };
            if (path == "/api/models")
                return Task.FromResult(Answer(HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(new[] { new { id = Repo, downloads = 7, siblings = _files.Keys.Append("README.md").Select(f => new { rfilename = f }) } })));
            if (path == $"/api/models/{Repo}/tree/main")
                return Task.FromResult(Answer(HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(_files.Select(f => new { type = "file", path = f.Key, size = f.Value.Length, lfs = new { oid = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f.Value)).ToLowerInvariant() } }))));
            var name = path.StartsWith($"/{Repo}/resolve/main/") ? path[$"/{Repo}/resolve/main/".Length..] : "";
            lock (Asked) Asked.Add(name);
            if (name == Broken) return Task.FromResult(Answer(HttpStatusCode.BadGateway));
            if (!_files.TryGetValue(name, out var bytes)) return Task.FromResult(Answer(HttpStatusCode.NotFound));
            if (request.Method == HttpMethod.Head) { var head = Answer(HttpStatusCode.OK, bytes); head.Headers.AcceptRanges.Add("bytes"); return Task.FromResult(head); }
            if (request.Headers.Range?.Ranges.FirstOrDefault() is not { } range) return Task.FromResult(Answer(HttpStatusCode.OK, bytes));
            var (from, to) = ((int)(range.From ?? 0), (int)Math.Min(range.To ?? bytes.Length - 1, bytes.Length - 1));
            var part = Answer(HttpStatusCode.PartialContent, bytes[from..(to + 1)]);
            part.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, bytes.Length);
            return Task.FromResult(part);
        }
    }
}
