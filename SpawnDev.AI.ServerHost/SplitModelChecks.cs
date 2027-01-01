using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ILGPU.Runtime;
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

    const string RealName = "hf.co/Qwen/Qwen2.5-7B-Instruct-GGUF:Q4_K_M";

    sealed class NoNetwork : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Asked); throw new HttpRequestException("no network in this check: " + request.RequestUri); }
    }

    /// <summary>`split-model-test real [cuda|opencl|cpu] [folder]`: Qwen2.5 7B, two files of 4.7 GB in all, is pulled from Hugging Face, answers without a network, and is deleted. The folder keeps the download until then.</summary>
    public static async Task<int> RealAsync(string which, string? folder)
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        folder = folder is { Length: > 0 } ? Directory.CreateDirectory(folder).FullName : Directory.CreateTempSubdirectory("split-model-real-").FullName;
        var store = new FileModelStore(folder);
        using var web = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var size = 0L;
        HubModelOption? found = null;
        {
            var hub = new HuggingFaceModels(web);
            var file = await hub.FindAsync(RealName);
            size = file?.SizeBytes ?? 0;
            Check(file is { Parts: 2, SizeBytes: > 4_600_000_000 }, $"{RealName} is {file?.File}, {size:N0} bytes in {file?.Parts} files");
            var provider = new HubModelProvider(new HttpClientModelSource(web, store), web, []) { HuggingFace = hub, OnFound = m => found = m };
            AiPullProgress last = default; var back = 0;
            await provider.PullAsync(RealName, p => { if (p.CompletedBytes < last.CompletedBytes) back++; last = p; return Task.CompletedTask; });
            Check(last.CompletedBytes == size && last.TotalBytes == size && back == 0, $"pulled: {last.CompletedBytes:N0} of {last.TotalBytes:N0}, {back} times back");
            Check(await provider.InstalledAsync(RealName) != null, "it is installed");
        }
        using var none = new NoNetwork();
        using var offline = new HttpClient(none);
        // As after a restart: the program has written down what OnFound told it, and nothing is looked for in the network.
        var local = new HubModelProvider(new HttpClientModelSource(offline, store), offline, [found!]);
        using (var context = MLContext.Create().ToContext())
        using (var acc = which switch
        {
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            "cpu" => MLContext.CreateCpuAccelerator(context),
            _ => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
        })
        await using (var registry = new ModelRegistry(local, acc))
        {
            var chat = new AiChatEngine(registry);
            foreach (var (question, word) in new[] { ("What is the capital of France? Answer with one word.", "Paris"), ("What is 17 + 25? Answer with the number only.", "42"), ("Which planet is known as the Red Planet? Answer with one word.", "Mars") })
            {
                var answer = await chat.ChatAsync(new AiChatRequest { Model = RealName, Messages = [new AiChatMessage("user", question)], Options = new AiGenerationOptions { Strategy = "greedy", Temperature = 0, MaxOutputTokens = 32 } });
                Check(answer.Text.Contains(word) && answer.Text.Length < 40, $"{question} '{answer.Text.Trim()}'");
            }
            Check(none.Asked == 0, $"without a network ({none.Asked} requests)");
        }
        await local.DeleteAsync(RealName);
        var left = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        Check(await local.InstalledAsync(RealName) == null && left < 1_000_000, $"deleted: {left:N0} bytes are left");
        Console.WriteLine($"RESULTS: {failures} failed");
        return failures == 0 ? 0 : 1;
    }

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        await NamesAsync(Check);
        await VisionAsync(Check);
        await DraftsAsync(Check);
        await NotSavedAsync(Check);
        var host = new Host { [First] = Bytes(300_000, 1), [Second] = Bytes(200_000, 2), [Third] = Bytes(100_000, 3), ["toy-Q8_0.gguf"] = Bytes(50_000, 4), ["toy-F16-00001-of-00001.gguf"] = Bytes(60_000, 5),
            ["toy-Q5_K_M-00001-of-00002.gguf"] = Bytes(1000, 6), ["toy-Q6_K-00002-of-00002.gguf"] = Bytes(1000, 7), ["mmproj-toy-F16.gguf"] = Bytes(1000, 8), ["MTP/mtp-toy-Q8_0.gguf"] = Bytes(1100, 11), ["toy-dflash2-Q4_K_M.gguf"] = Bytes(1200, 12), ["draft-toy-F16.gguf"] = Bytes(1300, 13), ["imatrix.gguf"] = Bytes(1400, 14), ["other-Q8_0-00001-of-00002.gguf"] = Bytes(40_000, 9), ["other-Q8_0-00002-of-00002.gguf"] = Bytes(41_000, 10) };
        using var web = new HttpClient(host);
        var hub = new HuggingFaceModels(web);

        var files = await hub.FilesAsync(Repo);
        Check(files.Select(f => (f.Name, f.SizeBytes, f.Parts)).SequenceEqual([($"hf.co/{Repo}:Q8_0", 50_000L, 1), ($"hf.co/{Repo}:F16", 60_000L, 1), ($"hf.co/{Repo}:other-Q8_0", 81_000L, 2), (Name, 600_000L, 3)]),
            $"each model is told once, with the size of all its files, and one that is not complete not at all: {string.Join("; ", files.Select(f => $"{f.Name} {f.SizeBytes:N0} in {f.Parts}"))}");
        // A helper is no model: ":Q8_0" was the smallest file with that quantization, and so the helper. Whole models that have such a word in their names stay.
        string[] helpers = ["mtp-gemma-4-E4B-it-Q8_0", "MTP_x", "draft-x-Q4_0", "imatrix", "imatrix.x", "x-mmproj", "gemma-4-E4B-it-mmproj-BF16", "x-dflash", "dflash2-x-Q8_0", "x.DFlash-F16",
            "dspark-Inkling-2-Mini-Q8_0", "dspark-Inkling-2-Mini-Q8_0_Old", "LFM3-1.7B-DSpark-Q4_K_M", "Qwen3.6-35B-A3B-speculator.dspark-BF16", "Spark-X2.6-4B-DSpark", "dspark_qwen3_8b_block7.q4_k_m"],
            models = ["x-MTP-Q4_K_M", "x-NoMTP", "x-Q2_K-imatrix", "x-draft-Q8_0", "drafter-x-Q8_0", "mtpx-Q8_0", "x-dflashy-Q8_0", "imatrixed-x", "LFM2.5-1.2B-DSpark-5L-f16", "Spark-X2.6-4B-Q8_0", "x-dsparkle-Q8_0"];
        Check((await hub.FindAsync($"hf.co/{Repo}:Q8_0"))?.File == "toy-Q8_0.gguf" && helpers.All(LocalModels.IsHelper) && !models.Any(LocalModels.IsHelper),
            $"a helper is no model: {string.Join(", ", helpers.Where(h => !LocalModels.IsHelper(h)).Concat(models.Where(LocalModels.IsHelper)))}");
        Check(files[^1].File == First && files[^1].Sha256 == null && files[0].Sha256 != null, "it goes by its first file");
        foreach (var (name, file) in new[] { (Name, First), ($"hf.co/{Repo}:toy-Q4_K_M", First), ($"hf.co/{Repo}", First), ($"hf.co/{Repo}:Q5_K_M", null) })
            Check((await hub.FindAsync(name))?.File == file, $"{name} is {file ?? "nothing"}");

        var listed = await hub.SearchAsync("cut");
        Check(listed is [{ Id: Repo, Quantizations: var formats }, _] && formats.Order().SequenceEqual(["F16", "Q4_K_M", "Q8_0"]), $"a search tells the quantizations, each once and only of complete models: {string.Join(", ", listed.SelectMany(r => r.Quantizations))}");

        Check(host.Searched.Contains("sort=downloads&") && listed is [{ Created: { } made, TrendingScore: 221.9, License: "apache-2.0", HasVisionPart: true, Updated: { } changed }, { Created: null, TrendingScore: 0, License: null, HasVisionPart: false }]
            && made == new DateTime(2026, 12, 3, 4, 11, 31, DateTimeKind.Utc) && changed.Day == 28, $"what a search tells about a repository, and about one that says nothing: {string.Join("; ", listed)}");
        var orders = new List<string>();
        foreach (var first in Enum.GetValues<HubSort>()) { await hub.SearchAsync("", first, 5); orders.Add(host.Searched.Split("sort=")[1].Split('&')[0]); }
        Check(orders.SequenceEqual(["downloads", "likes", "trendingScore", "createdAt", "lastModified"]) && host.Searched.Contains("search=&") && host.Searched.Contains("limit=5"), $"Hugging Face is asked for the order: {string.Join(", ", orders)}");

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
            // (with the 1,000 bytes of the file that sees and the 1,100 of the one that drafts: whether the model has a use for them is known when it is here)
            Check(asked is [602_100, 402_100], $"the host of the server is asked about what is still missing: {string.Join(", ", asked)}");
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

    /// <summary>No two models of a repository have the same name, and each name leads back to its own file: on Hugging Face, and later among those that are here. All of these are cases from there.</summary>
    static async Task NamesAsync(Action<bool, string> check)
    {
        const string Of = "hf.co/" + Repo + ":";
        var host = new Host
        {
            // the same quantization in one piece and in two (Qwen2.5-Coder), the one in two is the smaller one
            ["coder-q2_k.gguf"] = Bytes(9000, 1), ["coder-q2_k-00001-of-00002.gguf"] = Bytes(2000, 2), ["coder-q2_k-00002-of-00002.gguf"] = Bytes(2500, 3),
            // the same files in two folders, and they are two models (Huihui-Qwen3.8)
            ["UD-Q4_K_XL/flash-UD-Q4_K_XL-00001-of-00002.gguf"] = Bytes(3000, 4), ["UD-Q4_K_XL/flash-UD-Q4_K_XL-00002-of-00002.gguf"] = Bytes(3100, 5),
            ["UD-Q4_K_XL-V2/flash-UD-Q4_K_XL-00001-of-00002.gguf"] = Bytes(3200, 6), ["UD-Q4_K_XL-V2/flash-UD-Q4_K_XL-00002-of-00002.gguf"] = Bytes(3300, 7),
            // names that only upper and lower case tell apart (mradermacher)
            ["Toy.Q6_K.gguf"] = Bytes(4000, 8), ["toy.Q6_K.gguf"] = Bytes(4032, 9),
            // two in one piece, with names of their own
            ["toy-Q8_0.gguf"] = Bytes(5000, 10), ["other-Q8_0.gguf"] = Bytes(5100, 11),
            // digits of another script, and a number that would make 99,999 names
            ["x-\u0660\u0660\u0660\u0660\u0661-of-\u0660\u0660\u0660\u0660\u0662.gguf"] = Bytes(100, 12), ["many-00001-of-99999.gguf"] = Bytes(100, 13),
        };
        using var web = new HttpClient(host);
        var hub = new HuggingFaceModels(web);
        IReadOnlyList<HubRepo> listed = [];
        try { listed = await hub.SearchAsync("cut"); } catch (FormatException ex) { Console.WriteLine(ex.Message); }
        check(listed is [{ Quantizations: var formats }, _] && formats.Order().SequenceEqual(["", "Q2_K", "Q4_K_XL", "Q6_K", "Q8_0"]), $"a strange file name does not end a search: {string.Join(", ", listed.SelectMany(r => r.Quantizations))}");

        var files = await hub.FilesAsync(Repo);
        var names = files.ToDictionary(f => f.File, f => f.Name[Of.Length..]);
        Console.WriteLine(string.Join("\n", names.Select(n => $"  {n.Value} is {n.Key}")));
        check(files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == files.Count && files.Count == 8, $"every model has a name of its own: {files.Count}");
        check(names["coder-q2_k.gguf"] == "Q2_K" && names["coder-q2_k-00001-of-00002.gguf"] == "coder-q2_k-00001-of-00002", "the quantization is the one's in one piece, the other goes by its path");
        check(names["UD-Q4_K_XL/flash-UD-Q4_K_XL-00001-of-00002.gguf"] == "UD-Q4_K_XL/flash-UD-Q4_K_XL-00001-of-00002" && names["UD-Q4_K_XL-V2/flash-UD-Q4_K_XL-00001-of-00002.gguf"] == "UD-Q4_K_XL-V2/flash-UD-Q4_K_XL-00001-of-00002",
            "the same file name in two folders: both go by their path");
        check(names.GetValueOrDefault("Toy.Q6_K.gguf") == "Q6_K" && !names.ContainsKey("toy.Q6_K.gguf"), "of two that would overwrite each other in a store there is one");
        check(names["toy-Q8_0.gguf"] == "toy-Q8_0" && names["other-Q8_0.gguf"] == "other-Q8_0", "two in one piece go by their file names");

        var astray = new List<string>();
        foreach (var f in files) foreach (var name in new[] { f.Name, f.Name.ToUpperInvariant().Replace("HF.CO/SOMEONE/CUT", "hf.co/" + Repo), f.Name + ".gguf" })
            if ((await hub.FindAsync(name))?.File != f.File) astray.Add(name);
        check(astray.Count == 0, $"each name leads to its own file{(astray.Count == 0 ? "" : ", but not " + string.Join(", ", astray))}");
        check((await hub.FindAsync(Of + "coder-q2_k"))?.File == "coder-q2_k.gguf" && (await hub.FindAsync(Of + "Q4_K_XL"))?.File == "UD-Q4_K_XL/flash-UD-Q4_K_XL-00001-of-00002.gguf", "what several have is the one in one piece, or else the smallest");

        var folder = Directory.CreateTempSubdirectory("split-model-test").FullName;
        try
        {
            var provider = new HubModelProvider(new HttpClientModelSource(web, new FileModelStore(folder)), web, []) { HuggingFace = hub };
            // Only the one in two is here. The name of the one in one piece must not mean it.
            await provider.PullAsync(Of + "coder-q2_k-00001-of-00002", _ => Task.CompletedTask);
            check(await provider.ResolveAsync(Of + "Q2_K") == null && await provider.ResolveAsync(Of + "coder-q2_k") == null && await provider.ResolveAsync(Of + "coder-q2_k-00001-of-00002.gguf") == Of + "coder-q2_k-00001-of-00002",
                $"one that is here does not answer to the name of another: {await provider.ResolveAsync(Of + "Q2_K") ?? "nothing"}");
            foreach (var f in files.Where(f => f.Quantization.Length > 0)) await provider.PullAsync(f.Name, _ => Task.CompletedTask);
            astray.Clear();
            foreach (var f in files.Where(f => f.Quantization.Length > 0)) if (await provider.ResolveAsync(f.Name) != f.Name || (await provider.InstalledAsync(f.Name))?.SizeBytes != f.SizeBytes) astray.Add(f.Name);
            check(provider.Models.Count == 7 && astray.Count == 0, $"all are here side by side, each with its own size: {provider.Models.Count}{(astray.Count == 0 ? "" : ", but not " + string.Join(", ", astray))}");
            check(await provider.ResolveAsync("huggingface.co/someone/cut:coder-Q2_K") == Of + "Q2_K", "a file's name still finds the one that has the quantization");
        }
        finally { Directory.Delete(folder, true); }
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

    /// <summary>A browser's storage is full: the source gives the model straight from the network and keeps nothing.</summary>
    static async Task NotSavedAsync(Action<bool, string> check)
    {
        var host = new Host { ["toy.gguf"] = new byte[1000] };
        using var web = new HttpClient(host);
        var folder = Directory.CreateTempSubdirectory("split-model-test").FullName;
        try
        {
            var source = new FullStorage(new HttpClientModelSource(web, new FileModelStore(folder)));
            var provider = new HubModelProvider(source, web, [new("toy", Repo, "toy.gguf", 1000)]);
            async Task<string> Pull() { try { await provider.PullAsync("toy", _ => Task.CompletedTask); return ""; } catch (IOException ex) { return ex.Message; } }
            var full = await Pull();
            check(full.Contains("was not saved") && await provider.InstalledAsync("toy") == null, $"a pull that could not save the model fails: {full}");
            source.Full = false;
            check(await Pull() == "" && await provider.InstalledAsync("toy") != null, "and with room it can be repeated");
        }
        finally { Directory.Delete(folder, true); }
    }

    sealed class FullStorage(HttpClientModelSource inner) : ICachingModelSource
    {
        public bool Full = true;
        public IModelStore Store => inner.Store;
        public string CacheKey(string repoId, string filePath) => inner.CacheKey(repoId, filePath);
        public IReadOnlyList<ActiveModelDownload> ActiveDownloads => inner.ActiveDownloads;
        public Task<Stream> OpenAsync(string repoId, string filePath, CancellationToken cancellationToken = default) => Full ? Task.FromResult<Stream>(new MemoryStream(new byte[1000])) : inner.OpenAsync(repoId, filePath, cancellationToken);
        public Task<byte[]> FetchBytesAsync(string repoId, string filePath, CancellationToken cancellationToken = default) => inner.FetchBytesAsync(repoId, filePath, cancellationToken);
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

    /// <summary>The file with the part of a model that sees: when it is fetched, who shares it, and when it goes.</summary>
    static async Task VisionAsync(Action<bool, string> check)
    {
        const string Eye = "mmproj-F16.gguf", Small = "seer-Q4_K_M.gguf", Large = "seer-Q8_0.gguf", Reader = "reader-Q6_K.gguf";
        // Gemma 4 takes pictures, Qwen2 does not (a "llama" may be a Mistral, which does). Headers are all that is looked at.
        var host = new Host { [Small] = Header("gemma4", 1), [Large] = Header("gemma4", 2), [Reader] = Header("qwen2", 3), [Eye] = Bytes(9000, 21), ["mmproj-BF16.gguf"] = Bytes(9001, 22), ["mmproj-F32.gguf"] = Bytes(18_000, 23) };
        using var web = new HttpClient(host);
        var hub = new HuggingFaceModels(web) { BaseUrl = "https://hub.test" };
        var files = await hub.FilesAsync(Repo);
        check(files.Count == 3 && files.All(f => f is { VisionFile: Eye, VisionBytes: 9000 }) && files.All(f => f.SizeBytes < 9000), $"every model of the repository names the file that sees, F16 first: {string.Join(", ", files.Select(f => f.VisionFile))}");
        var folder = Directory.CreateTempSubdirectory("split-model-test-vision").FullName;
        try
        {
            var store = new FileModelStore(folder);
            var source = new HttpClientModelSource(web, store);
            List<HubModelOption> told = [];
            // the second one as a host remembers it from before there were such files
            var provider = new HubModelProvider(source, web, [new($"hf.co/{Repo}:Q8_0", Repo, Large, 100)]) { HuggingFace = hub, OnFound = told.Add };
            async Task<bool> Here(string file) => await store.GetStateAsync(source.CacheKey(Repo, file)) is { Exists: true, Complete: true };
            async Task<List<string>> Pull(string tag)
            {
                lock (host.Asked) host.Asked.Clear();
                await provider.PullAsync($"hf.co/{Repo}:{tag}", _ => Task.CompletedTask);
                lock (host.Asked) return [.. host.Asked.Distinct()];
            }
            var first = await Pull("Q4_K_M");
            check(first.SequenceEqual([Small, Eye]) && await Here(Small) && await Here(Eye), $"a pull brings the model and then the file that sees: {string.Join(", ", first)}");
            check((await Pull("Q4_K_M")).Count == 0, "a second pull brings nothing");
            var older = await Pull("Q8_0");
            check(older.SequenceEqual([Large]) && told.Exists(o => o is { File: Large, VisionFile: Eye, VisionBytes: 9000 }), $"another quantization shares that file, and the host is told of it: {string.Join(", ", older)}");
            await store.RemoveAsync(source.CacheKey(Repo, Eye));
            var text = await Pull("Q6_K");
            check(text.SequenceEqual([Reader]), $"a model that takes no pictures leaves it: {string.Join(", ", text)}");
            int refused = 0;
            provider.RefusePull = (_, _, _) => { refused++; return Task.FromResult<string?>("full"); };
            check((await Pull("Q6_K")).Count == 0 && refused == 0, "and pulled again it needs no room");
            provider.RefusePull = null;
            check(await provider.InstalledAsync($"hf.co/{Repo}:Q8_0") != null, "a model without that file is complete all the same");
            var missing = await Pull("Q8_0");
            check(missing.SequenceEqual([Eye]) && await Here(Eye), $"pulled again, only that file comes: {string.Join(", ", missing)}");
            check(await provider.DeleteAsync($"hf.co/{Repo}:Q4_K_M") && !await Here(Small) && await Here(Eye), "deleting one model leaves the file to the other");
            check(await provider.DeleteAsync($"hf.co/{Repo}:Q8_0") && !await Here(Large) && await Here(Reader) && !await Here(Eye), "with the last one that uses it, it goes");
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>The small model that drafts for a large one: which file a model names, when it is fetched, and when it goes. As in Unsloth's repositories of Gemma 4.</summary>
    static async Task DraftsAsync(Action<bool, string> check)
    {
        const string Small = "gem-Q4_K_M.gguf", Large = "gem-Q8_0.gguf", Other = "reader-Q6_K.gguf", Eye = "mmproj-F16.gguf", Draft = "MTP/mtp-gem-Q8_0.gguf";
        var host = new Host { [Small] = Header("gemma4", 1), [Large] = Header("gemma4", 2), [Other] = Header("qwen2", 3), [Eye] = Bytes(9000, 21), [Draft] = Bytes(4000, 24), ["MTP/mtp-gem-BF16.gguf"] = Bytes(7000, 25), ["mtp-gem.gguf"] = Bytes(4000, 26) };
        using var web = new HttpClient(host);
        var hub = new HuggingFaceModels(web) { BaseUrl = "https://hub.test" };
        var files = await hub.FilesAsync(Repo);
        check(files.Count == 3 && files.All(f => f is { DraftFile: Draft, DraftBytes: 4000, VisionFile: Eye }), $"draft models are no models of the list, and the one in Q8_0 comes first: {string.Join(", ", files.Select(f => $"{f.File} {f.DraftFile}"))}");
        var folder = Directory.CreateTempSubdirectory("split-model-test-drafts").FullName;
        try
        {
            var store = new FileModelStore(folder);
            var source = new HttpClientModelSource(web, store);
            List<HubModelOption> told = [];
            // As a host remembers a model from the time when a pull knew the part that sees, and not this file
            var provider = new HubModelProvider(source, web, [new($"hf.co/{Repo}:Q8_0", Repo, Large, 100) { VisionFile = Eye, VisionBytes = 9000 }]) { HuggingFace = hub, OnFound = told.Add, BringsDraftModels = false };
            async Task<bool> Here(string file) => await store.GetStateAsync(source.CacheKey(Repo, file)) is { Exists: true, Complete: true };
            async Task<List<string>> Pull(string tag)
            {
                lock (host.Asked) host.Asked.Clear();
                await provider.PullAsync($"hf.co/{Repo}:{tag}", _ => Task.CompletedTask);
                lock (host.Asked) return [.. host.Asked.Distinct()];
            }
            var without = await Pull("Q8_0");
            check(without.SequenceEqual([Large, Eye]), $"a host whose device has no use for drafts does not get the file: {string.Join(", ", without)}");
            provider.BringsDraftModels = true;
            provider.DraftsServe = _ => false;
            check((await Pull("Q8_0")).Count == 0 && !await Here(Draft), "nor for a model that its device does not make faster with drafts");
            provider.DraftsServe = m => m.Architecture == "gemma4";
            var later = await Pull("Q8_0");
            check(later.SequenceEqual([Draft]) && await Here(Draft) && told.Exists(o => o is { File: Large, DraftFile: Draft, DraftBytes: 4000, VisionFile: Eye }), $"for a model that is here, another pull brings that file alone, and the host is told: {string.Join(", ", later)}");
            check((await Pull("Q8_0")).Count == 0, "and the next one nothing");
            var all = await Pull("Q4_K_M");
            check(all.SequenceEqual([Small]), $"another quantization shares it: {string.Join(", ", all)}");
            var other = await Pull("Q6_K");
            check(other.SequenceEqual([Other]), $"a model of another kind leaves it: {string.Join(", ", other)}");
            check(await provider.DeleteAsync($"hf.co/{Repo}:Q4_K_M") && await Here(Draft), "deleting one model leaves it to the other");
            check(await provider.DeleteAsync($"hf.co/{Repo}:Q8_0") && !await Here(Draft) && !await Here(Eye) && await Here(Other), "with the last one that uses it, it goes");
            var whole = await Pull("Q4_K_M");
            check(whole.SequenceEqual([Small, Eye, Draft]), $"a new model comes with both: {string.Join(", ", whole)}");
        }
        finally { Directory.Delete(folder, true); }

        // The same choice on the local disk: beside the model, in the folder MTP under it, in the folder above, and in the folder MTP of that one
        var disk = Directory.CreateTempSubdirectory("split-model-test-beside").FullName;
        try
        {
            void Put(string file) { var path = Path.Combine(disk, file); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, Header("gemma4", 1)); }
            foreach (var file in new[] { "a/one-Q4_K_M.gguf", "a/mtp-two-Q8_0.gguf", "a/mtp-one-BF16.gguf", "a/mtp-one-Q8_0.gguf", "b/three-Q4_K_M.gguf", "b/MTP/mtp-three-Q8_0.gguf", "c/Q4/four-Q4_K_M.gguf", "c/mtp-four.gguf", "d/five-Q4_K_M.gguf", "e/Q4/six-Q4_K_M.gguf", "e/MTP/mtp-six-Q8_0.gguf" }) Put(file);
            var found = LocalModels.FindFolder(disk).ToDictionary(m => m.Name, m => string.Join(", ", m.DraftFiles.Select(Path.GetFileName)));
            check(found.Count == 5 && found.Values.Order(StringComparer.Ordinal).SequenceEqual(["", "mtp-four.gguf", "mtp-one-Q8_0.gguf, mtp-one-BF16.gguf, mtp-two-Q8_0.gguf", "mtp-six-Q8_0.gguf", "mtp-three-Q8_0.gguf"]),
                $"files beside a model on the disk: {string.Join("; ", found.Select(f => $"{f.Key}: {f.Value}"))}");
        }
        finally { Directory.Delete(disk, true); }
    }

    /// <summary>A GGUF file without tensors, or one of several files of such a model.</summary>
    internal static byte[] Header(string architecture, int seed, int part = 0, int parts = 1)
    {
        using var to = new MemoryStream(); using var w = new BinaryWriter(to);
        void Text(string text) { var bytes = System.Text.Encoding.UTF8.GetBytes(text); w.Write((ulong)bytes.Length); w.Write(bytes); }
        w.Write("GGUF"u8); w.Write(3u); w.Write(0ul); w.Write(parts > 1 ? 5ul : 2ul);
        Text("general.architecture"); w.Write(8u); Text(architecture);
        Text("general.name"); w.Write(8u); Text($"seed {seed}");
        if (parts > 1) { Text("split.no"); w.Write(2u); w.Write((ushort)part); Text("split.count"); w.Write(2u); w.Write((ushort)parts); Text("split.tensors.count"); w.Write(5u); w.Write(0); }
        while (to.Length % 32 != 0) w.Write((byte)0);
        return to.ToArray();
    }

    internal static byte[] Bytes(int length, int seed) { var bytes = new byte[length]; new Random(seed).NextBytes(bytes); return bytes; }

    /// <summary>As Hugging Face answers: the list of a repository, and its files, also from somewhere in the middle.</summary>
    sealed class Host : HttpMessageHandler, System.Collections.IEnumerable
    {
        readonly Dictionary<string, byte[]> _files = [];
        public byte[] this[string file] { set => _files[file] = value; }
        public List<string> Asked { get; } = [];
        public string? Broken { get; set; }
        public string Searched { get; private set; } = "";
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _files.GetEnumerator();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            HttpResponseMessage Answer(HttpStatusCode code, byte[]? body = null) => new(code) { RequestMessage = request, Content = new ByteArrayContent(body ?? []) };
            if (path == "/api/models")
            {
                Searched = Uri.UnescapeDataString(request.RequestUri.Query);
                return Task.FromResult(Answer(HttpStatusCode.OK, JsonSerializer.SerializeToUtf8Bytes(new object[] { new { id = Repo, downloads = 7, siblings = _files.Keys.Append("README.md").Select(f => new { rfilename = f }),
                    createdAt = "2026-12-03T04:11:31.000Z", lastModified = "2026-12-28T15:43:36.000Z", trendingScore = 221.9, tags = new[] { "gguf", "license:apache-2.0", "region:us" } }, new { id = "no/more" } })));
            }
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
