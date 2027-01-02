using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ILGPU.Runtime;
using SpawnDev.AI;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML;
using SpawnDev.ILGPU.ML.Hub;

/// <summary>
/// Models that other programs keep on this computer, with real files: a 1 MB model in the folders of Hugging Face and LM Studio, and in one that Ollama's own program made
/// (with its path as the last argument). They answer from where they lie, and nothing of theirs is changed.
/// </summary>
static class LocalModelChecks
{
    const string Toy = "tinystories:260k";

    public static async Task<int> RunAsync(string[] args)
    {
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}"); if (!ok) failures++; }
        var folder = Directory.CreateTempSubdirectory("local-models-test").FullName;
        using var context = MLContext.Create().ToContext();
        using var accelerator = args.ElementAtOrDefault(1) switch
        {
            "cuda" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.Cuda).CreateAccelerator(context),
            "opencl" => context.Devices.First(d => d.AcceleratorType == AcceleratorType.OpenCL).CreateAccelerator(context),
            _ => MLContext.CreateCpuAccelerator(context),
        };

        // Our own copy, downloaded as an app does it
        using var web = new HttpClient();
        var store = new FileModelStore(Path.Combine(folder, "own"));
        var own = new HubModelProvider(new HttpClientModelSource(web, store), web, [new(Toy, "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376, "A toy.")]);
        await own.PullAsync(Toy, _ => Task.CompletedTask);
        var toy = Directory.EnumerateFiles(store.RootDirectory).Single(f => !f.EndsWith(".meta"));
        string Copy(params string[] parts)
        {
            var to = Path.Combine([folder, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(toy, to);
            return to;
        }
        // The same model in three files, as llama.cpp's gguf-split writes them
        var pieces = Cut(await File.ReadAllBytesAsync(toy), 3);
        string Piece(int no, params string[] parts)
        {
            var to = Path.Combine([folder, .. parts]) + $"-{no:D5}-of-00003.gguf";
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.WriteAllBytes(to, pieces[no - 1]);
            return to;
        }

        // Hugging Face: a link into its blobs where the system allows links, a copy where it does not (Windows without developer mode), as its own library does it
        var blob = Copy("hf", "models--Some-One--Toy--Model-GGUF", "blobs", "abc");
        var link = Path.Combine(folder, "hf", "models--Some-One--Toy--Model-GGUF", "snapshots", "0123abc", "toy-model-Q4_K_M.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        bool linked = true;
        try { File.CreateSymbolicLink(link, blob); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { File.Copy(toy, link); linked = false; }
        Copy("hf", "models--Some-One--Toy--Model-GGUF", "snapshots", "0123abc", "mmproj-toy-model-f16.gguf");
        Copy("hf", "models--Some-One--Toy--Model-GGUF", "snapshots", "0123abc", "MTP", "mtp-toy-model-Q8_0.gguf"); Copy("hf", "models--Some-One--Toy--Model-GGUF", "snapshots", "0123abc", "imatrix.gguf");
        Copy("hf", "models--Big--Cut-GGUF", "snapshots", "1", "cut-Q8_0-00001-of-00002.gguf"); // the second one is still on its way
        foreach (var no in new[] { 1, 2, 3 })
        {
            // its blobs have names that say nothing, so each link has to be followed
            var part = Piece(no, "hf", "models--Big--Cut-GGUF", "snapshots", "1", "Q6_K", "cut-Q6_K");
            var bytes = Path.Combine(folder, "hf", "models--Big--Cut-GGUF", "blobs", "f" + (9 - no));
            if (linked) { Directory.CreateDirectory(Path.GetDirectoryName(bytes)!); File.Move(part, bytes); File.CreateSymbolicLink(part, bytes); }
        }
        Copy("hf", "models--Big--Cut-GGUF", "snapshots", "1", "MTP", "mtp-cut-Q8_0.gguf");
        var hf = LocalModels.FindHuggingFace(Path.Combine(folder, "hf"));
        Check(hf is [{ Name: "hf.co/Big/Cut-GGUF:Q6_K", Parts.Count: 3, Owner: "Hugging Face" } cut, { Name: "hf.co/Some-One/Toy--Model-GGUF:Q4_K_M", SizeBytes: 1_185_376, Parts.Count: 1, Owner: "Hugging Face" }] && cut.SizeBytes == pieces.Sum(p => (long)p.Length) && cut.Path == cut.Parts[0],
            $"Hugging Face ({(linked ? "links" : "copies")}), without helpers and models with a missing file: {string.Join(", ", hf.Select(m => m.Name))}");
        Check(hf.All(m => m.DraftFiles.Count == 1), $"the small model that drafts is found beside each, also from a quantization's own folder: {string.Join(", ", hf.Select(m => m.DraftFiles.Count))}");

        Copy("lms", "bartowski", "Toy-GGUF", "Toy-IQ3_XS.gguf"); Copy("lms", "bartowski", "Toy-GGUF", "Toy-bf16.gguf"); Copy("lms", "bartowski", "Toy-GGUF", "toy-of-qwen3.gguf");
        var lms = LocalModels.FindLmStudio(Path.Combine(folder, "lms"));
        Check(lms.Select(m => m.Name).SequenceEqual(["hf.co/bartowski/Toy-GGUF:BF16", "hf.co/bartowski/Toy-GGUF:IQ3_XS", "hf.co/bartowski/Toy-GGUF:toy-of-qwen3"]), $"LM Studio: {string.Join(", ", lms.Select(m => m.Name))}");

        foreach (var no in new[] { 3, 1, 2 }) Piece(no, "mine", "a cut toy");
        Piece(2, "mine", "without its first"); Piece(1, "mine", "without its last"); Piece(2, "mine", "without its last");
        Copy("mine", "deep", "er", "my toy.gguf"); File.WriteAllBytes(Path.Combine(folder, "mine", "empty.gguf"), []); File.WriteAllText(Path.Combine(folder, "mine", "notes.txt"), "no model");
        var mine = LocalModels.FindFolder(Path.Combine(folder, "mine"));
        Check(mine is [{ Name: "a cut toy", Parts.Count: 3 }, { Name: "my toy" }], $"any folder: {string.Join(", ", mine.Select(m => m.Name))}");
        Check(LocalModels.FindFolder(Path.Combine(folder, "nowhere")).Count + LocalModels.FindOllama(Path.Combine(folder, "nowhere")).Count + LocalModels.FindHuggingFace(Path.Combine(folder, "nowhere")).Count
            + LocalModels.FindLmStudio(Path.Combine(folder, "nowhere")).Count == 0, "folders that are not there have none");
        _ = LocalModels.FindAll();   // whatever this computer has: it must not throw

        // Unsloth's program: where its user has moved the models to, and a folder that was added, from a database like its own. In WAL mode, closed and while it is open and written to; nothing is left beside it, and nothing in it changes
        if (SystemSqlite.There)
        {
            var studio = Path.Combine(folder, "un sloth #1 %20", "studio.db"); Directory.CreateDirectory(Path.GetDirectoryName(studio)!); string Sql(string path) => path.Replace("'", "''"); string Json(string text) => System.Text.Json.JsonSerializer.Serialize(text);
            var moved = Path.Combine(folder, "moved"); var inMoved = Copy("moved", "hub", "models--unsloth--Toy-GGUF", "snapshots", "1", "Toy-Q4_K_M.gguf"); var added = Copy("added", "My-Toy-Q8_0.gguf"); var later = Copy("later", "Later-Q8_0.gguf");
            using (var made = SystemSqlite.Create(studio)!)
                foreach (var sql in new[] { "PRAGMA journal_mode=WAL", "CREATE TABLE app_settings (key TEXT NOT NULL PRIMARY KEY, value_json TEXT NOT NULL, updated_at TEXT NOT NULL)", "CREATE TABLE scan_folders (id INTEGER PRIMARY KEY AUTOINCREMENT, path TEXT NOT NULL UNIQUE COLLATE NOCASE, created_at TEXT NOT NULL, recursive INTEGER NOT NULL DEFAULT 0)",
                    $"INSERT INTO app_settings VALUES ('hugging_face_cache_home', '{Sql(Json(moved))}', '')", $"INSERT INTO scan_folders (path, created_at) VALUES ('{Sql(Path.Combine(folder, "added"))}', '')", $"INSERT INTO scan_folders (path, created_at) VALUES ('{Sql(moved)}', '')" }) made.Texts(sql);
            var bytes = File.ReadAllBytes(studio); string[] Beside() => [.. Directory.GetFiles(Path.GetDirectoryName(studio)!).Select(f => Path.GetFileName(f)!).Order()];
            Check(Beside() is ["studio.db"], $"Unsloth's program is closed: {string.Join(", ", Beside())}");
            var theirs = LocalModels.FindUnsloth(studio);
            Check(theirs.Count == 2 && theirs.All(m => m.Owner == "Unsloth") && theirs.Any(m => m.Name == "hf.co/unsloth/Toy-GGUF:Q4_K_M" && m.Path == inMoved) && theirs.Any(m => m.Name == "My-Toy-Q8_0" && m.Path == added), $"its moved folder and the added one: {string.Join(", ", theirs.Select(m => m.Name))}");
            var two = new[] { theirs[0] with { Name = "one:latest", Owner = "Ollama" }, theirs[0] with { Name = "two:latest", Owner = "Ollama" } }; var joined = LocalModels.WithUnsloth(two, theirs);
            Check(joined.Select(m => m.Name).SequenceEqual(["one:latest", "two:latest", theirs[1].Name]), $"Ollama's two names for one file stay, Unsloth's for the same file goes: {string.Join(", ", joined.Select(m => m.Name))}");
            Check(Beside() is ["studio.db"] && File.ReadAllBytes(studio).AsSpan().SequenceEqual(bytes), $"the database is as it was: {string.Join(", ", Beside())}");
            using (var open = SystemSqlite.Create(studio)!)
            {
                open.Texts($"INSERT INTO scan_folders (path, created_at) VALUES ('{Sql(Path.Combine(folder, "later"))}', '')");
                var now = LocalModels.FindUnsloth(studio); Check(now.Count == 3 && now.Any(m => m.Path == later), $"while the program runs, what it wrote last counts: {string.Join(", ", now.Select(m => m.Name))}");
            }
            File.WriteAllText(studio, "not a database"); Check(LocalModels.FindUnsloth(studio).Count == 0, "a file that is no database has none");
        }
        else Console.WriteLine("no SQLite on this system: Unsloth's folders are not looked up");
        Check(LocalModels.FindUnsloth(Path.Combine(folder, "nowhere", "studio.db")).Count == 0, "without Unsloth's program there are none");

        IReadOnlyList<LocalModel> ollama = [];
        if (args.ElementAtOrDefault(2) is { } program)
        {
            await CreateWithOllamaAsync(program, folder, toy);
            ollama = LocalModels.FindOllama(Path.Combine(folder, "ollama"));
            Check(ollama is [{ Name: "my-toy:latest", SizeBytes: 1_185_376, Owner: "Ollama", Digest.Length: 64 } made] && made.DefaultOptionsJson!.Contains("0.25"), $"Ollama, made by its own program: {string.Join(", ", ollama)}");
        }

        if (ollama.Count == 1)
        {
            // Ollama writes to manifests-v2 (0.40.25) or to manifests (0.34.4): the other one is where a computer that has seen both keeps some too.
            // The same manifest there, under Hugging Face's host, and as a list: named by its digest (a current Ollama keeps every manifest as a blob too), after one for Macs
            bool current = Directory.Exists(Path.Combine(folder, "ollama", "manifests-v2"));
            var written = Directory.EnumerateFiles(Path.Combine(folder, "ollama", current ? "manifests-v2" : "manifests"), "latest", SearchOption.AllDirectories).Single();
            string Manifest(string root, params string[] name) { var to = Path.Combine([folder, "ollama", root, .. name]); Directory.CreateDirectory(Path.GetDirectoryName(to)!); return to; }
            File.Copy(written, Manifest(current ? "manifests" : "manifests-v2", "registry.ollama.ai", "library", "my-toy", "latest")); // in both: one model
            File.Copy(written, Manifest("manifests", "registry.ollama.ai", "library", "old-toy", "1b"));
            File.Copy(written, Manifest("manifests-v2", "hf.co", "bartowski", "Toy-GGUF", "Q8_0"));
            var asBlob = Path.Combine(folder, "ollama", "blobs", "sha256-" + ollama[0].Digest);
            if (!current && !File.Exists(asBlob)) File.Copy(written, asBlob);
            File.WriteAllText(Manifest("manifests-v2", "ollama.com", "someone", "listed", "latest"), $$"""
                {"schemaVersion":2,"mediaType":"application/vnd.ollama.manifest.list.v2+json","manifests":[
                {"mediaType":"application/vnd.docker.distribution.manifest.v2+json","runner":"mlx","format":"safetensors","digest":"sha256:{{new string('0', 64)}}"},
                {"mediaType":"application/vnd.docker.distribution.manifest.v2+json","runner":"llamacpp","format":"gguf","digest":"sha256:{{ollama[0].Digest}}"}]}
                """);
            File.WriteAllText(Manifest("manifests-v2", "ollama.com", "library", "broken", "latest"), "{ not a manifest");
            ollama = LocalModels.FindOllama(Path.Combine(folder, "ollama"));
            Check(ollama.Select(m => m.Name).SequenceEqual(["hf.co/bartowski/Toy-GGUF:Q8_0", "my-toy:latest", "old-toy:1b", "someone/listed:latest"]), $"Ollama's old folder, another host, and a list: {string.Join(", ", ollama.Select(m => m.Name))}");
            var cache = new OllamaModelStore(Path.Combine(folder, "ollama"));
            Check(cache.Resolve("bartowski/Toy-GGUF:Q8_0")?.Name == ollama[0].Name && cache.Resolve("old-toy") == null && cache.Resolve("MY-TOY")?.Name == "my-toy:latest", "a host can be left out, a tag other than latest cannot");
        }

        // The same folders as a browser shows them: a list of files, and no path. What is found has to be the same.
        foreach (var (name, want) in new[] { ("hf", hf), ("mine", mine), ("ollama", ollama) })
        {
            var root = Path.Combine(folder, name); if (!Directory.Exists(root)) continue;
            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => new FileInfo(f)).Select(f => (f.FullName, Real: f.LinkTarget != null ? (FileInfo)f.ResolveLinkTarget(true)! : f))
                .Select(f => new ChosenFile(Path.GetRelativePath(folder, f.FullName).Replace('\\', '/'), f.Real.Length, f.Real.LastWriteTimeUtc)).ToList();
            long read = 0;
            Func<ChosenFile, CancellationToken, Task<byte[]>> From(string chosen) => async (f, ct) => { read += f.SizeBytes; return await File.ReadAllBytesAsync(Path.Combine(chosen, f.Path), ct); };
            // chosen from above, and the folder itself
            var above = await LocalModels.FindInAsync("somewhere", files, From(folder)); long readAbove = read;
            var itself = await LocalModels.FindInAsync(name, [.. files.Select(f => f with { Path = f.Path[(name.Length + 1)..] })], From(root));
            string Say(LocalModel m, string before) => $"{m.Name} {m.SizeBytes} {m.ModifiedUtc.Ticks} {m.Digest} {m.DefaultOptionsJson} {m.Repo} {m.Parts.Count} {m.VisionFiles.Count} {m.DraftFiles.Count} {string.Join('|', linked && name == "hf" ? [] : m.Parts.Concat(m.VisionFiles).Concat(m.DraftFiles).Select(p => Path.GetRelativePath(before, Path.Combine(before, p)).Replace('\\', '/')))}";
            var wanted = want.Select(m => Say(m, root)).ToList();
            Check(want.Count > 0 && itself.Select(m => Say(m, root)).SequenceEqual(wanted), $"{name} as a chosen folder: {string.Join(", ", itself.Select(m => m.Name))}");
            Check(above.Select(m => m.Name).SequenceEqual(want.Select(m => m.Name)) && readAbove < 20_000 && (name == "ollama") == (readAbove > 0), $"{name} in a chosen folder, {readAbove} bytes read");
            foreach (var model in above)
            {
                var chosen = LocalModels.Choose(model, "user-file:1"); var hidden = LocalModels.Choose(model, "user-file:1", true);
                Check(chosen.Files.Count == model.Parts.Count + Math.Min(1, model.VisionFiles.Count) + Math.Min(1, model.DraftFiles.Count) && chosen.Files.All(f => files.Any(x => x.Path == f.Path)) && chosen.Model.Parts.SequenceEqual(chosen.Files.Take(model.Parts.Count).Select(f => f.File))
                    && (model.Repo == null ? chosen.Model.Repo == "user-file:1" : chosen.Model.Repo == model.Repo && !chosen.Files.Any(f => f.File.Contains("snapshots"))) && hidden.Files.All(f => f.Repo == "user-file:1"), $"{model.Name} is {chosen.Model.Repo} {chosen.Model.File}, {chosen.Files.Count} files");
            }
        }
        // Hugging Face's cache where a page sees no links: blobs without names, and the list of the repository's files, or only their headers
        {
            string Sha(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(); var bytesOf = new Dictionary<string, byte[]>(); DateTime when = DateTime.UnixEpoch.AddDays(9);
            string Part(int no, string name) => Piece(no, "blobs-of", name); string toyHash = Sha(toy); var cutParts = new[] { 1, 2, 3 }.Select(no => Part(no, "cut")).ToArray(); var cutHashes = cutParts.Select(Sha).ToArray();
            const string Repo = "hub/models--Big--Cut-GGUF/";
            void Put(string path, byte[] what) => bytesOf[path] = what;
            Put(Repo + "blobs/" + toyHash, File.ReadAllBytes(toy)); for (int i = 0; i < 3; i++) Put(Repo + "blobs/" + cutHashes[i], File.ReadAllBytes(cutParts[i])); Put(Repo + "blobs/" + new string('a', 40), "{}"u8.ToArray()); Put(Repo + "blobs/" + new string('b', 64), "no GGUF, but large enough to be looked at"u8.ToArray());
            string Entry(string name, string hash, long size) => $"\"{name}\":{{\"size\":{size},\"blob_id\":\"{new string('c', 40)}\",\"lfs_sha256\":\"{hash}\"}}"; long toySize = new FileInfo(toy).Length; long PartSize(int i) => new FileInfo(cutParts[i]).Length;
            // two quantizations share the blobs of their second and third part, as Unsloth's Qwen4 does; one is not there whole, one has another size
            string tree = "{\"format_version\":1,\"files\":{" + string.Join(",", new[] { "Q6_K", "Q8_0" }.SelectMany(q => Enumerable.Range(0, 3).Select(i => Entry($"{q}/cut-{q}-0000{i + 1}-of-00003.gguf", cutHashes[i], PartSize(i))))
                .Append(Entry("cut-Q4_K_M.gguf", new string('d', 64), 5)).Append(Entry("cut-Q5_K_M.gguf", toyHash, toySize + 1)).Append(Entry("mmproj-F16.gguf", toyHash, toySize)).Append(Entry("../cut-Q2_K.gguf", toyHash, toySize))) + "}}";
            async Task<(IReadOnlyList<LocalModel> Found, long Read)> Look(string folder, bool headers)
            {
                long read = 0; string inside = folder == "models--Big--Cut-GGUF" ? Repo : ""; var files = bytesOf.Select(b => new ChosenFile(b.Key[inside.Length..], b.Value.Length, when)).ToList();
                return (await LocalModels.FindInAsync(folder, files, (f, _) => { read += f.SizeBytes; return Task.FromResult(bytesOf[inside + f.Path]); }, default, headers ? (f, at, count, _) => { read += count; return Task.FromResult(bytesOf[inside + f.Path].AsSpan((int)at, count).ToArray()); } : null), read);
            }
            Put(Repo + "refs/main", "0123abc\n"u8.ToArray()); Put(Repo + "trees/0123abc.json", System.Text.Encoding.UTF8.GetBytes(tree)); Put(Repo + "trees/old.json", "{ damaged"u8.ToArray());
            foreach (var chosenFolder in new[] { "somewhere", "models--Big--Cut-GGUF" })
            {
                var (seen, read) = await Look(chosenFolder, false); string inside = chosenFolder == "somewhere" ? Repo : "";
                Check(seen is [{ Name: "hf.co/Big/Cut-GGUF:Q6_K", Repo: "Big/Cut-GGUF", Owner: "Hugging Face", Parts.Count: 3, VisionFiles.Count: 1 } six, { Name: "hf.co/Big/Cut-GGUF:Q8_0", Parts.Count: 3 }] && six.Parts.SequenceEqual(cutHashes.Select(h => inside + "blobs/" + h)) && read < 5000,
                    $"blobs and a list, in {chosenFolder}: {string.Join(", ", seen.Select(m => m.Name))}, {read} bytes read");
                foreach (var model in seen)
                {
                    var q = model.Name.Split(':')[1]; var chosen = LocalModels.Choose(model, "user-file:1"); var hidden = LocalModels.Choose(model, "user-file:1", true);
                    Check(chosen.Model.Repo == "Big/Cut-GGUF" && chosen.Files.Select(f => f.File).SequenceEqual([$"{q}/cut-{q}-00001-of-00003.gguf", $"{q}/cut-{q}-00002-of-00003.gguf", $"{q}/cut-{q}-00003-of-00003.gguf", "mmproj-F16.gguf"]) && chosen.Files.Select(f => f.Path).Take(3).SequenceEqual(model.Parts)
                        && chosen.Model.Parts.SequenceEqual(chosen.Files.Take(3).Select(f => f.File)) && hidden.Files.All(f => f.Repo == "user-file:1" && f.File.EndsWith(".gguf")), $"{model.Name}: its files have the repository's names, {string.Join(", ", chosen.Files.Select(f => f.File))}");
                }
            }
            foreach (var t in bytesOf.Keys.Where(k => k.Contains("/trees/")).ToList()) bytesOf.Remove(t);
            var (silent, none) = await Look("somewhere", false); Check(silent.Count == 0 && none < 100, $"no list and nobody to read headers: none, {none} bytes read");
            var (lone, some) = await Look("somewhere", true);
            Check(lone.Count == 2 && lone[0].Name != lone[1].Name && lone.All(m => m.Repo == null && m.Owner == "Hugging Face") && lone.Any(m => m.Parts.Count == 3 && m.Parts.SequenceEqual(cutHashes.Select(h => Repo + "blobs/" + h))) && lone.Any(m => m.Path == Repo + "blobs/" + toyHash), $"named by their headers: {string.Join(", ", lone.Select(m => $"{m.Name} ({m.Parts.Count})"))}, {some} bytes read");
            Check(lone.All(m => LocalModels.Choose(m, "user-file:1") is var c && c.Model.Repo == "user-file:1" && c.Model.Parts.Count == m.Parts.Count && c.Files.All(f => f.File.EndsWith(".gguf"))), "and nobody is asked about such names");

            // huggingface_hub 2.9 and newer: one store for all repositories beside them, by other hashes, and each repository's blobs are links to it
            bytesOf.Clear(); string Xet(string sha) => new([.. sha.Reverse()]); string InStore(string sha) => $"hub/blobs/{Xet(sha)[..2]}/{Xet(sha)}";
            void Shared(string sha, byte[] what, params string[] repos) { Put(InStore(sha), what); Put(InStore(sha) + ".refs", System.Text.Encoding.UTF8.GetBytes(string.Concat(repos.Select(r => $"{r}/blobs/{sha}\n")))); }
            Put("hub/blobs/.huggingface-shared-blobs", "1\n"u8.ToArray()); Put(Repo + "refs/main", "0123abc"u8.ToArray()); Shared(toyHash, File.ReadAllBytes(toy), "not a repository", "models--Big--Cut-GGUF"); for (int i = 0; i < 3; i++) Shared(cutHashes[i], File.ReadAllBytes(cutParts[i]), "models--Big--Cut-GGUF", "models--Other--Same");
            Shared(new string('b', 64), "no GGUF, but large enough to be looked at"u8.ToArray(), "models--Big--Cut-GGUF"); Put(InStore(new string('e', 64)), File.ReadAllBytes(toy));      // (the last one belongs to nobody)
            string withXet = tree; foreach (var hash in cutHashes.Append(toyHash)) withXet = withXet.Replace($"\"lfs_sha256\":\"{hash}\"", $"\"lfs_sha256\":\"{hash}\",\"xet_hash\":\"{Xet(hash)}\"");
            Put(Repo + "trees/0123abc.json", System.Text.Encoding.UTF8.GetBytes(withXet));
            foreach (bool headers in new[] { false, true })
            {
                var (seen, read) = await Look("somewhere", headers);
                Check(seen is [{ Name: "hf.co/Big/Cut-GGUF:Q6_K", Repo: "Big/Cut-GGUF", Parts.Count: 3, VisionFiles.Count: 1 } six, { Name: "hf.co/Big/Cut-GGUF:Q8_0" }] && six.Parts.SequenceEqual(cutHashes.Select(InStore)) && read < 7000, $"one store for all repositories, with a list (headers {headers}): {string.Join(", ", seen.Select(m => m.Name))}, {read} bytes read");
            }
            Check(bytesOf.Keys.Where(k => k.StartsWith(Repo)).Select(k => new ChosenFile(k[Repo.Length..], 9, when)).ToList() is var only && LocalModels.IsInFolderAbove("models--Big--Cut-GGUF", only) && !LocalModels.IsInFolderAbove("hub", only) && !LocalModels.IsInFolderAbove("models--Big--Cut-GGUF", [.. only, new("blobs/" + toyHash, 9, when)])
                && (await Look("models--Big--Cut-GGUF", true)).Found.Count == 0, "only the repository was chosen: its files are in the folder above");
            bytesOf.Remove(Repo + "trees/0123abc.json"); Check((await Look("somewhere", false)).Found.Count == 0, "without a list and nobody to read headers: none");
            var (hinted, hints) = await Look("somewhere", true);
            Check(hinted.Count == 2 && hinted.All(m => m.Repo == null && m.Owner == "Hugging Face") && hinted.Any(m => m.Parts.SequenceEqual(cutHashes.Select(InStore))) && hinted.Any(m => m.Path == InStore(toyHash)) && hinted.All(m => m.Name.StartsWith("Cut-")), $"by the store's own notes and the headers: {string.Join(", ", hinted.Select(m => $"{m.Name} ({m.Parts.Count})"))}, {hints} bytes read");
            foreach (var refs in bytesOf.Keys.Where(k => k.EndsWith(".refs")).ToList()) Put(refs, System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(bytesOf[refs]).Replace("models--Big--Cut-GGUF", "models--some-org--things")));
            var (other, _) = await Look("somewhere", true); Check(other.Count == 2 && other.Any(m => m.Path == InStore(toyHash) && m.Name.Contains("some-org-things")), $"a header's name that says nothing of the repository has its name too: {string.Join(", ", other.Select(m => m.Name))}");
        }
        ChosenFile Gguf(string path) => new(path, 5, DateTime.UnixEpoch);
        var guesses = await LocalModels.FindInAsync("models", [Gguf("private/project/secret.gguf"), Gguf(".lmstudio/models/owner/repo/file-Q8_0.gguf"), Gguf("top.gguf"), Gguf("mmproj.gguf")], (_, _) => throw new InvalidOperationException("nothing is to be read"));
        Check(guesses.Select(m => (m.Name, m.Repo)).SequenceEqual([("hf.co/owner/repo:Q8_0", "owner/repo"), ("secret", null), ("top", null)]) && guesses[2].VisionFiles.Count == 1, $"no repository is guessed: {string.Join(", ", guesses.Select(m => m.Name))}");

        // They answer, word for word like our own copy
        var before = Hashes(folder);
        var local = new LocalModelProvider(() => [.. hf, .. lms, .. mine, .. ollama]);
        await using (var registry = new ModelRegistry(new CombinedModelProvider(own, local), accelerator, 512))
        {
            var engine = new AiChatEngine(registry);
            async Task<string> Ask(string model) => (await engine.ChatAsync(new AiChatRequest { Model = model, Messages = [new("user", "Once upon a time")], Options = new() { Temperature = 0, MaxOutputTokens = 24 } })).Text;
            var expected = await Ask(Toy);
            foreach (var model in local.Models.Select(m => m.Name).Append("MY-TOY").Where(m => m != "MY-TOY" || ollama.Count > 0))
                Check(expected.Length > 20 && await Ask(model) == expected, $"{model} answers like our own copy");
            foreach (var (model, format) in new[] { (hf[0], "Q6_K"), (hf[1], "Q4_K_M") })
            {
                var shown = await registry.Provider.ShowAsync(model.Name);
                Check(shown is { Family: "llama", ContextLength: > 0 } && shown.QuantizationLevel == format && shown.SizeBytes == model.SizeBytes && await registry.Provider.EstimateDeviceBytesAsync(model.Name, 512) > model.SizeBytes, $"show reads the header: {shown}");
            }
            // The header is read once for all requests, and again when the file is another one
            var headerRouter = new AiApiRouter(engine); var headerAsk = new { model = hf[0].Name, stream = false, messages = new[] { new { role = "user", content = "Once upon a time" } }, options = new { num_predict = 2 } };
            async Task<int> ReadsOf(Func<Task> what) { int reads = GgufFiles.HeadersRead; await what(); return GgufFiles.HeadersRead - reads; }
            async Task ChatAsync() { var headerSaid = new Recorder(); await headerRouter.TryHandleAsync("POST", "/api/chat", System.Text.Json.JsonSerializer.SerializeToElement(headerAsk), headerSaid); Check(headerSaid.Status == 200, $"a chat request: {headerSaid.Status} {headerSaid.Body}"); }
            await ChatAsync(); Check(await ReadsOf(async () => { await ChatAsync(); await ChatAsync(); }) == 0, "two more chat requests do not read the header again");
            var anotherFile = Path.Combine(folder, "another.gguf"); File.Copy(hf[0].Path, anotherFile); var alone = new LocalModelProvider(() => [new LocalModel("another", anotherFile, new FileInfo(anotherFile).Length, File.GetLastWriteTimeUtc(anotherFile), "a check")]);
            int firstReads = await ReadsOf(() => alone.ShowAsync("another")), againReads = await ReadsOf(() => alone.ShowAsync("another")); File.SetLastWriteTimeUtc(anotherFile, File.GetLastWriteTimeUtc(anotherFile).AddMinutes(1)); int changedReads = await ReadsOf(() => alone.ShowAsync("another"));
            File.WriteAllText(anotherFile, "no model"); var brokenFile = await alone.ShowAsync("another"); Check((firstReads, againReads, changedReads) == (1, 0, 1) && brokenFile is { Family: "gguf", ContextLength: 0 }, $"a file is read once ({firstReads}, {againReads}), again after a change ({changedReads}), and what is broken is not remembered: {brokenFile}"); File.Delete(anotherFile);
            var listed = await registry.Provider.ListAsync();
            Check(listed.Count == 1 + local.Models.Count && listed[0].Name == Toy, $"all are listed, ours first: {listed.Count}");

            var router = new AiApiRouter(engine) { AllowModelChanges = true, InstalledModelsOnly = true };
            var refused = new Recorder();
            await router.TryHandleAsync("DELETE", "/api/delete", System.Text.Json.JsonSerializer.SerializeToElement(new { model = hf[0].Name }), refused);
            Check(refused.Status == 403 && refused.Body.Contains("belongs to another program"), $"deleting another program's model: {refused.Status} {refused.Body}");
            // A model that is not offered: as if it were not there, also while it is loaded, and whatever way its name is written.
            var secret = hf[0].Name;
            var choosy = new AiApiRouter(engine) { AllowModelChanges = true, InstalledModelsOnly = true, Offers = name => name != secret };
            async Task<Recorder> Tell(string method, string path, object? body = null, AiApiRouter? by = null)
            {
                var told = new Recorder();
                await (by ?? choosy).TryHandleAsync(method, path, body is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(body), told);
                return told;
            }
            var question = new[] { new { role = "user", content = "Once upon a time" } };
            await Ask(secret);
            var lists = new List<(string Path, bool All, bool Choosy)>();
            foreach (var path in new[] { "/api/tags", "/v1/models", "/api/ps" }) lists.Add((path, (await Tell("GET", path, by: router)).Body.Contains(secret), (await Tell("GET", path)).Body.Contains(secret)));
            Check(lists.TrueForAll(l => l is { All: true, Choosy: false }), $"a model that is not offered is on no list: {string.Join(", ", lists)}");
            var asked = new List<int>();
            foreach (var name in new[] { secret, secret.ToUpperInvariant() })
                foreach (var (method, path, body) in new (string, string, object)[] { ("POST", "/api/chat", new { model = name, messages = question, stream = false }), ("POST", "/api/generate", new { model = name, prompt = "Once", stream = false }), ("POST", "/api/show", new { model = name }), ("DELETE", "/api/delete", new { model = name }),
                    ("POST", "/v1/chat/completions", new { model = name, messages = question }), ("POST", "/v1/messages", new { model = name, max_tokens = 8, messages = question }), ("POST", "/v1/messages/count_tokens", new { model = name, messages = question }) }) asked.Add((await Tell(method, path, body)).Status);
            Check(asked.TrueForAll(s => s == 404), $"and a question about it is a 404: {string.Join(" ", asked)}");
            // Nor does a pull or a question with an adapter tell that it exists: word for word what a name gets that nobody has.
            foreach (var (path, body) in new (string, Func<string, object>)[] { ("/api/pull", m => new { model = m, stream = false }), ("/api/pull", m => new { model = m }), ("/api/chat", m => new { model = m, messages = question, stream = false, adapter = new { name = "none" } }) })
            {
                var (hiddenOne, noOne) = (await Tell("POST", path, body(secret)), await Tell("POST", path, body("nobody-has-this")));
                Check(hiddenOne.Status == noOne.Status && hiddenOne.Body.Replace(secret, "?") == noOne.Body.Replace("nobody-has-this", "?") && hiddenOne.Body.Contains("not found"), $"{path} says the same of it as of an unknown one: {hiddenOne.Status} {hiddenOne.Body.ReplaceLineEndings(" ")}");
            }
            await SettingsPerModelAsync(accelerator, new LocalModelProvider(() => mine), "my toy", Check);
            await OnlyChatModelsChatAsync(accelerator, new HttpClientModelSource(web, store), web, Check);
            OneClosedThinkBlock(Check);
            // The catalogue of what can be downloaded leaves it out, too.
            foreach (var (hide, offeredHere) in new[] { (true, false), (false, true) })
            {
                var catalogue = await Tell("GET", "/ai/models", null, new AiApiRouter(engine) { HubModels = own, Offers = name => !hide || name != Toy });
                Check(catalogue.Status == 200 && catalogue.Body.Contains(Toy) == offeredHere, $"/ai/models {(offeredHere ? "lists a model that is offered" : "does not list one that is not")}: {catalogue.Body}");
            }
            Check((await Tell("POST", "/api/chat", new { model = Toy, messages = question, stream = false, options = new { num_predict = 4 } })).Status == 200, "the others answer");
            Check(before.SequenceEqual(Hashes(folder)), "no file has been changed or removed");

            // The other program removes a model that is loaded here
            foreach (var model in mine)
            {
                await Ask(model.Name);
                foreach (var part in model.Parts) File.Delete(part);
                Check(!model.Parts.Any(File.Exists) && await Ask(model.Name) == expected, $"its owner can delete a model that is loaded here, and it answers until it is unloaded: {model.Parts.Count} files");
            }
        }

        // The same name twice: the one that is on the disk
        var twice = new HubModelProvider(new HttpClientModelSource(web, new FileModelStore(Path.Combine(folder, "empty"))), web, [new("my toy", "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376), new("only there:1b", "a/b", "c.gguf")]);
        var there = Copy("again", "my toy.gguf");
        var both = new CombinedModelProvider(twice, new LocalModelProvider(() => LocalModels.FindFolder(Path.Combine(folder, "again"))));
        List<AiPullProgress> pulled = [];
        await both.PullAsync("my toy", p => { pulled.Add(p); return Task.CompletedTask; });
        Check((await both.InstalledAsync("my toy"))?.SizeBytes == 1_185_376 && pulled is [{ CompletedBytes: 1_185_376 }] && !Directory.EnumerateFiles(Path.Combine(folder, "empty")).Any(), "a model that is here under that name is used, not downloaded");
        Check(await both.InstalledAsync("only there:1b") == null && await both.ResolveAsync("only there:1b") == "only there:1b" && await both.ResolveAsync("nonsense") == null, "one that is not here can still be downloaded, an unknown one is unknown");

        Directory.Delete(folder, true);
        Console.WriteLine(failures == 0 ? "local-models-test: all passed" : $"local-models-test: {failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>What gguf-split makes of a model: files with a header each. The first one has all that is said about the model, and each one its share of the tensors.</summary>
    static List<byte[]> Cut(byte[] model, int count)
    {
        const int Aligned = 32;
        using var read = new BinaryReader(new MemoryStream(model));
        read.ReadUInt32();
        var (version, tensors, pairs) = (read.ReadUInt32(), (int)read.ReadUInt64(), read.ReadUInt64());
        string Text() => System.Text.Encoding.UTF8.GetString(read.ReadBytes((int)read.ReadUInt64()));
        void Skip(uint type)
        {
            if (type == 8) { Text(); return; }
            if (type == 9) { var of = read.ReadUInt32(); for (var left = read.ReadUInt64(); left > 0; left--) Skip(of); return; }
            read.BaseStream.Position += type switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 10 or 11 or 12 => 8, _ => 4 };
        }
        var from = (int)read.BaseStream.Position;
        for (var i = 0ul; i < pairs; i++) { Text(); Skip(read.ReadUInt32()); }
        var said = model[from..(int)read.BaseStream.Position];
        var all = Enumerable.Range(0, tensors).Select(_ => (Name: Text(), Sizes: Enumerable.Range(0, (int)read.ReadUInt32()).Select(_ => read.ReadUInt64()).ToArray(), Type: read.ReadUInt32(), At: (int)read.ReadUInt64())).OrderBy(t => t.At).ToList();
        static int Up(long at) => (int)((at + Aligned - 1) / Aligned * Aligned);
        var data = Up(read.BaseStream.Position);
        var made = new List<byte[]>();
        foreach (var share in all.Chunk((tensors + count - 1) / count))
        {
            using var file = new MemoryStream();
            using var write = new BinaryWriter(file);
            void Say(string text) { var bytes = System.Text.Encoding.UTF8.GetBytes(text); write.Write((ulong)bytes.Length); write.Write(bytes); }
            void Pad() { while (file.Position % Aligned != 0) write.Write((byte)0); }
            write.Write("GGUF"u8); write.Write(version); write.Write((ulong)share.Length); write.Write((made.Count == 0 ? pairs : 0) + 3);
            if (made.Count == 0) write.Write(said);
            Say("split.no"); write.Write(2u); write.Write((ushort)made.Count);
            Say("split.count"); write.Write(2u); write.Write((ushort)count);
            Say("split.tensors.count"); write.Write(5u); write.Write(tensors);
            var bytes = share.Select(t => { var i = all.IndexOf(t); return model[(data + t.At)..(i + 1 < all.Count ? data + all[i + 1].At : model.Length)]; }).ToList();
            var at = 0;
            foreach (var (t, own) in share.Zip(bytes))
            {
                Say(t.Name); write.Write((uint)t.Sizes.Length); foreach (var size in t.Sizes) write.Write(size); write.Write(t.Type); write.Write((ulong)at);
                at = Up(at + own.Length);
            }
            Pad();
            foreach (var own in bytes) { write.Write(own); Pad(); }
            made.Add(file.ToArray());
        }
        return made;
    }

    static string[] Hashes(string folder) => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order().Select(f => { using var s = File.OpenRead(f); return f + Convert.ToHexString(SHA256.HashData(s)); })];

    /// <summary>"ollama create" from our file, with a setting of its own, into a folder of its own.</summary>
    static async Task CreateWithOllamaAsync(string program, string folder, string toy)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Process Start(params string[] arguments)
        {
            var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var (name, value) in new[] { ("OLLAMA_HOST", $"127.0.0.1:{port}"), ("OLLAMA_MODELS", Path.Combine(folder, "ollama")), ("USERPROFILE", Path.Combine(folder, "home")), ("HOME", Path.Combine(folder, "home")) }) start.Environment[name] = value;
            var process = Process.Start(start)!;
            process.OutputDataReceived += (_, _) => { }; process.BeginOutputReadLine();
            return process;
        }
        Directory.CreateDirectory(Path.Combine(folder, "home"));
        var modelfile = Path.Combine(folder, "home", "Modelfile");
        await File.WriteAllTextAsync(modelfile, $"FROM {toy}\nPARAMETER temperature 0.25\n");
        using var server = Start("serve");
        server.ErrorDataReceived += (_, _) => { }; server.BeginErrorReadLine();
        try
        {
            using var web = new HttpClient();
            for (var clock = Stopwatch.StartNew(); ; await Task.Delay(100))
                try { await web.GetStringAsync($"http://127.0.0.1:{port}/"); break; }
                catch (HttpRequestException) when (clock.Elapsed < TimeSpan.FromSeconds(20)) { }
            using var create = Start("create", "my-toy", "-f", modelfile);
            var errors = create.StandardError.ReadToEndAsync();
            await create.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (create.ExitCode != 0) throw new InvalidOperationException("ollama create: " + await errors);
        }
        finally { server.Kill(true); await server.WaitForExitAsync(); }
        File.Delete(modelfile);
    }

    /// <summary>With the reasoning off, a prompt ends in one empty think block, whatever the model's template wrote.</summary>
    static void OneClosedThinkBlock(Action<bool, string> check)
    {
        const int Word = 0, Open = 1, Close = 2, Line = 3, Lines = 4;
        var tokens = new SpawnDev.ILGPU.ML.Preprocessing.SentencePieceTokenizer(["x", "<think>", "</think>", "\u010A", "\u010A\u010A"], new float[5], [1, 4, 4, 1, 1], byteLevelBpe: true, merges: ["\u010A \u010A"]);
        void Is(string what, int[] prompt, params int[] expected)
        {
            var got = AiChatEngine.WithThinkingSuppressed(prompt, tokens, out var how);
            check(got.SequenceEqual(expected), $"{what}: {string.Join(" ", got)} ({how})");
        }
        int[] block = [Open, Lines, Close, Lines];
        Is("a template that writes no think block", [Word, Line], [Word, Line, .. block]);
        Is("a template that opens it", [Word, Open], [Word, .. block]);
        Is("a template that opens it, and a line", [Word, Open, Line], [Word, .. block]);
        Is("a template that closes it", [Word, .. block], [Word, .. block]);
        Is("a template that closes it without lines", [Word, Open, Close], [Word, Open, Close]);
        Is("an open tag that a message quotes", [Word, Open, Word, Line], [Word, Open, Word, Line, .. block]);
        Is("an earlier answer's block, then the open one", [Word, .. block, Word, Open, Line], [Word, .. block, Word, .. block]);
    }

    /// <summary>What models of Ollama on this computer are expected to need and what they hold, after the load and after an answer to a prompt that fills half of their context.</summary>
    public static async Task<int> RunSizesAsync(string[] args)
    {
        using var context = MLContext.Create().ToContext();
        using var accelerator = context.Devices.First(d => d.AcceleratorType == (args.ElementAtOrDefault(1) == "opencl" ? AcceleratorType.OpenCL : AcceleratorType.Cuda)).CreateAccelerator(context);
        long Free() => accelerator is ILGPU.Runtime.Cuda.CudaAccelerator cuda ? cuda.GetFreeMemory() : 0;
        int failures = 0;
        var provider = new LocalModelProvider(LocalModels.FindAll);
        foreach (var model in args.Skip(2).Where(m => provider.Models.All(l => l.Name != m))) Console.WriteLine($"{model} is not here, but {string.Join(", ", provider.Models.Select(l => l.Name))}");
        foreach (var model in args.Skip(2))
            foreach (var settings in new ModelSettings[] { new() { ContextLength = 2048 }, new() { ContextLength = 8192 }, new() { ContextLength = 8192, KvPrecision = SpawnDev.ILGPU.ML.Kernels.KVCachePrecision.F32 } })
            {
                try
                {
                    long before = Free(), estimate = await provider.EstimateDeviceBytesAsync(model, settings.ContextLength!.Value, settings);
                    await using var registry = new ModelRegistry(provider, accelerator, 2048) { SettingsFor = _ => settings };
                    var engine = new AiChatEngine(registry);
                    async Task<long> Ask(string text)
                    {
                        await engine.ChatAsync(new AiChatRequest { Model = model, Messages = [new("user", text)], Options = new() { Temperature = 0, MaxOutputTokens = 8 } });
                        return registry.Loaded().Single().Bytes;
                    }
                    long loaded = await Ask("Hello"), used = await Ask(string.Join(" ", Enumerable.Repeat("one two three four", settings.ContextLength.Value / 8)) + ". What comes next?");
                    var run = registry.RunInfo(model)!;
                    // The part that sees is expected from the start, and comes with the first picture
                    if (run.Pictures)
                    {
                        await engine.ChatAsync(new AiChatRequest { Model = model, Messages = [new("user", "Which colour?") { Pictures = [AiChatPicture.FromFile(VisionChecks.Circle(255, 0, 0))] }], Options = new() { Temperature = 0, MaxOutputTokens = 8 } });
                        used = registry.Loaded().Single().Bytes;
                    }
                    long taken = before - Free();
                    // Of a mixture of experts the device holds what has room: at least what it cannot run without, at most all
                    long least = await provider.ReadHeaderAsync(model) is var (header, file) ? ModelSize.Least(header, file, settings.ContextLength.Value, settings) : estimate; bool inPart = least < 0.8 * estimate && used < 0.8 * estimate;
                    bool ok = estimate >= 0.8 * used && (inPart ? used >= 0.8 * least : estimate <= 1.35 * used + (100 << 20));
                    if (!ok) failures++;
                    Console.WriteLine($"TEST: {model}, {run.Engine}, {run.ContextLength} tokens, {run.KvPrecision}: expected {estimate / 1048576.0:F0} MB{(inPart ? $" in whole, {least / 1048576.0:F0} at least" : "")}, holds {loaded / 1048576.0:F0} after a short answer, {used / 1048576.0:F0} after a long prompt{(run.Pictures ? " and a picture" : "")}; the device has {taken / 1048576.0:F0} MB less free|{(ok ? "PASS" : "FAIL")}");
                }
                catch (Exception ex) { failures++; Console.WriteLine($"TEST: {model}, {settings.ContextLength} tokens, {settings.KvPrecision}: {ex.GetType().Name}: {ex.Message}|FAIL"); }
            }
        Console.WriteLine(failures == 0 ? "model-size-test: all passed" : $"model-size-test: {failures} FAILED");
        return failures;
    }

    /// <summary>A host chooses how a model is loaded, changes its mind, and can read what came of it.</summary>
    static async Task SettingsPerModelAsync(Accelerator accelerator, IAiModelProvider provider, string model, Action<bool, string> check)
    {
        ModelSettings? wanted = null;
        await using var registry = new ModelRegistry(provider, accelerator, 256) { ContextLengthFor = _ => 200, SettingsFor = _ => wanted };
        var engine = new AiChatEngine(registry);
        async Task<(ModelRunInfo Run, long Bytes, long Load, string Text)> Ask()
        {
            var text = (await engine.ChatAsync(new AiChatRequest { Model = model, Messages = [new("user", "Once upon a time")], Options = new() { Temperature = 0, MaxOutputTokens = 12 } })).Text;
            return (registry.RunInfo(model)!, registry.Loaded().Single().Bytes, registry.LoadGeneration, text);
        }
        check(registry.RunInfo(model) == null, "nothing runs before the first request");
        var first = await Ask(); var again = await Ask();
        check(first.Run is { ContextLength: 200, Drafts: false, LastDrafts: null } && again.Load == first.Load && registry.RunInfo("nobody") == null, $"without settings: {first.Run}");
        wanted = new() { ContextLength = 100 };
        var shorter = await Ask();
        wanted = new() { ContextLength = 100, KvPrecision = SpawnDev.ILGPU.ML.Kernels.KVCachePrecision.F32 };
        var exact = await Ask(); var same = await Ask();
        check(shorter.Run.ContextLength == 100 && shorter.Load > first.Load && shorter.Bytes < first.Bytes && shorter.Text == first.Text, $"a shorter context: loaded again, {first.Bytes:N0} -> {shorter.Bytes:N0} bytes");
        check(exact.Load > shorter.Load && same.Load == exact.Load && exact.Run.KvPrecision == wanted.KvPrecision && exact.Bytes > shorter.Bytes, $"32 bits: {exact.Run}, {exact.Bytes:N0} bytes, and the same settings load nothing");
        wanted = new() { ContextLength = 100, ExpertCacheBytes = 1 << 20, Drafts = true };
        var nothing = await Ask();
        check(nothing.Run is { ContextLength: 100, Drafts: false, ExpertMemoryBytes: null, ExpertMisses: null, ExpertsStayInFile: false } && nothing.Text == first.Text, $"settings a model has no use for change nothing: {nothing.Run}");
        // The estimate before a first load, against what the model holds then. It counts what a model works with, too, of which this one of a megabyte needs next to nothing (real ones: `model-size-test`)
        var estimates = new List<long>();
        foreach (var settings in new ModelSettings?[] { null, new() { KvPrecision = SpawnDev.ILGPU.ML.Kernels.KVCachePrecision.F32 } })
        {
            long estimate = await provider.EstimateDeviceBytesAsync(model, 100, settings);
            long held = settings == null ? shorter.Bytes : exact.Bytes;
            estimates.Add(estimate);
            check(estimate >= held && estimate < 1.3 * held + (100 << 20), $"the estimate for {settings?.KvPrecision?.ToString() ?? "the defaults"}: {estimate:N0} bytes, it holds {held:N0}");
        }
        check(exact.Bytes - shorter.Bytes == estimates[1] - estimates[0], $"32 bits a value: {estimates[1] - estimates[0]:N0} bytes more expected, {exact.Bytes - shorter.Bytes:N0} more held");
        await SettingsOverTheRouteAsync(accelerator, provider, model, check);
    }

    /// <summary>A client chooses (<c>/ai/models/settings</c>, as the page of a worker does): before each question, the same again and again.</summary>
    static async Task SettingsOverTheRouteAsync(Accelerator accelerator, IAiModelProvider provider, string model, Action<bool, string> check)
    {
        var table = new ModelSettingsTable(); var asked = new List<(string Model, long Bytes)>();
        await using var registry = new ModelRegistry(provider, accelerator, 256) { SettingsFor = name => table[name], BeforeLoad = (name, bytes, _) => { asked.Add((name, bytes)); return Task.CompletedTask; } };
        var router = new AiApiRouter(new AiChatEngine(registry));
        async Task<(int Status, string Body)> Tell(string method, string path, object? body = null)
        {
            var told = new Recorder();
            bool known = await router.TryHandleAsync(method, path, body is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(body), told);
            return known ? (told.Status, told.Body) : (0, "");
        }
        const string Path = "/ai/models/settings"; string mine = $"{Path}?name={Uri.EscapeDataString(model)}";
        check((await Tell("POST", Path, new { name = model, contextLength = 100 })).Status == 0 && (await Tell("GET", mine)).Status == 0, "there is no such route where the host did not make one");
        router.Settings = table;
        async Task<long> Chat() { var r = await Tell("POST", "/api/chat", new { model, messages = new[] { new { role = "user", content = "Once upon a time" } }, stream = false, options = new { num_predict = 4 } }); return r.Status == 200 ? registry.LoadGeneration : -1; }
        System.Text.Json.JsonElement Json(string s) => System.Text.Json.JsonDocument.Parse(s).RootElement;
        var before = Json((await Tell("GET", mine)).Body);
        check(before.GetProperty("running").ValueKind == System.Text.Json.JsonValueKind.Null && before.GetProperty("settings").GetProperty("contextLength").ValueKind == System.Text.Json.JsonValueKind.Null, $"before anything: {before}");
        long loads = await Chat();
        var own = new { name = model, contextLength = 100, kvPrecision = "F32", drafts = (bool?)null };
        bool taken = (await Tell("POST", Path, own)).Status == 200 && registry.LoadGeneration == loads;
        long second = await Chat();
        check(taken && second > loads, "new settings load nothing themselves, but the next question does");
        for (int i = 0; i < 3; i++) await Tell("POST", Path, own);
        check(await Chat() == second && asked.Count == 2 && asked.TrueForAll(a => a.Model == model && a.Bytes > 0), $"the same ones again load nothing; before each load the host was asked, and only then: {string.Join(", ", asked)}");
        var now = Json((await Tell("GET", mine)).Body);
        check(now.GetProperty("running").GetProperty("contextLength").GetInt32() == 100 && now.GetProperty("running").GetProperty("kvPrecision").GetString() == "F32" && now.GetProperty("settings").GetProperty("kvPrecision").GetString() == "F32", $"what it runs with: {now}");
        var refused = new List<int>();
        foreach (var body in new object[] { new { contextLength = 5 }, new { name = model, contextLength = 0 }, new { name = model, expertCacheBytes = -1 }, new { name = model, kvPrecision = "F7" }, new { name = model, contextLength = "long" } }) refused.Add((await Tell("POST", Path, body)).Status);
        check(refused.TrueForAll(s => s == 400) && (await Tell("POST", Path, new { name = "nobody", contextLength = 5 })).Status == 404 && await Chat() == second, $"what is no setting is refused, and changes nothing: {string.Join(" ", refused)}");
        check((await Tell("POST", Path, new { name = model })).Status == 200 && table[model] == null && await Chat() > second && registry.RunInfo(model)!.ContextLength == 256, "the name alone makes all of it automatic again");
        router.Offers = name => name != model;
        check((await Tell("POST", Path, own)).Status == 404 && (await Tell("GET", mine)).Status == 404, "a model that is not offered has no settings either");
    }

    /// <summary>Every model this library brings that is no chat model: on no list to be asked, and a question for it is refused before the loaded model has to go.</summary>
    static async Task OnlyChatModelsChatAsync(Accelerator accelerator, HttpClientModelSource source, HttpClient web, Action<bool, string> check)
    {
        // All of them, also those that are added after this was written.
        const System.Reflection.BindingFlags Statics = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
        var makers = typeof(HubModelOption).Assembly.GetTypes().SelectMany(t => t.GetProperties(Statics).Where(p => p.PropertyType == typeof(HubModelOption)).Select(p => (HubModelOption)p.GetValue(null)!)
            .Concat(t.GetFields(Statics).Where(f => f.FieldType == typeof(HubModelOption)).Select(f => (HubModelOption)f.GetValue(null)!))).ToList();
        check(makers.Count >= 8 && makers.Contains(AiMeshEngine.Trellis2) && makers.Contains(AiVideoEngine.LtxVideo), $"models that are for something else: {string.Join(", ", makers.Select(m => m.Name))}");
        var looped = new HubModelOption("looped", "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376) { Passes = 2 };
        var provider = new HubModelProvider(source, web, [new(Toy, "ggml-org/models", "tinyllamas/stories260K.gguf", 1_185_376), .. makers]);
        try { using var wrong = await new HubModelProvider(source, web, [looped]).LoadAsync("looped", accelerator, 256, false); check(false, "a number of passes for a model without loops"); }
        catch (NotSupportedException ex) { check(ex.Message.Contains("passes"), $"a number of passes for a model without loops: {ex.Message}"); }
        using (var file = await provider.OpenAsync(Toy))
        {
            var header = await SpawnDev.ILGPU.ML.GGUF.GGUFParser.ParseHeaderAsync(file);
            var exact = ModelRegistry.EstimateKvBytes(header, 100);
            header.Tensors = [];
            check(exact > 0 && exact == ModelRegistry.EstimateKvBytes(header, 100), $"the complete header and the numbers alone say the same of an ordinary model: {exact:N0} bytes for 100 tokens");
        }
        // Their files are on the disk, as after a pull: with InstalledModelsOnly a model is on the lists only then, and ListCachedAsync never names one without them. A few bytes each: nothing may read them.
        var files = makers.SelectMany(m => m.Others.Append((m.Repo, m.File))).Select(f => source.CacheKey(f.Repo, f.File)).Distinct().ToList();
        foreach (var file in files) await source.Store.PutAsync(file, new MemoryStream([1, 2, 3, 4]));
        foreach (var maker in makers) if (await provider.CachedFractionAsync(maker.Name) != 1d) check(false, $"the test has not put all files of {maker.Name} on the disk");
        var othersDropped = 0;
        await using var registry = new ModelRegistry(new CombinedModelProvider(provider), accelerator, maxSeqLen: 512) { EvictOtherKind = () => { othersDropped++; return Task.CompletedTask; } };
        var router = new AiApiRouter(new AiChatEngine(registry));
        async Task<Recorder> Tell(string method, string path, object? body = null)
        {
            var told = new Recorder();
            await router.TryHandleAsync(method, path, body is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(body), told);
            return told;
        }
        object Chat(string model) => new { model, messages = new[] { new { role = "user", content = "Once upon a time" } }, stream = false, max_tokens = 4, options = new { num_predict = 4 } };
        check((await Tell("POST", "/api/chat", Chat(Toy))).Status == 200 && registry.GetState().Resident.Count == 1, "a chat model answers and is loaded");
        // An answer that broke off goes on where it was (another computer of a hive takes over). This vocabulary puts a space of its own before a text, and the first space of what goes on is not that one.
        async Task<string> Say(object[] messages, bool goesOn) => System.Text.Json.JsonDocument.Parse((await Tell("POST", "/api/chat", new { model = Toy, messages, stream = false, resume_final_message = goesOn, options = new { temperature = 0, num_predict = 40 } })).Body)
            .RootElement.GetProperty("message").GetProperty("content").GetString()!;
        var asked = new { role = "user", content = "Once upon a time" };
        var whole = await Say([asked], false);
        var cut = whole.IndexOf(' ', whole.Length / 3);
        var rest = await Say([asked, new { role = "assistant", content = whole[..cut] }], true);
        // Not the same words as in one go: whether the answer's first token had a space of its own is not in its text, and this model's (a quotation mark, since its prompts begin with the token for it) had none.
        check(cut > 10 && rest.Length > 10 && rest.StartsWith(' ') && rest[1] != ' ', $"an answer that broke off goes on with the space that comes next: '{whole[..cut]}' + '{rest}' ('{whole}')");
        var before = othersDropped;
        foreach (var installedOnly in new[] { false, true })
        {
            router.InstalledModelsOnly = installedOnly;
            var listed = (await Tell("GET", "/api/tags")).Body + (await Tell("GET", "/v1/models")).Body;
            check(listed.Contains(Toy), $"it is on the lists (installed models only: {installedOnly})");
            foreach (var maker in makers)
            {
                var answers = new List<string>();
                foreach (var path in new[] { "/api/chat", "/v1/chat/completions", "/v1/messages" })
                    if (await Tell("POST", path, Chat(maker.Name)) is var no && (maker.Embedding != null ? no.Status != 400 || !no.Body.Contains("does not support chat") : no.Status != 404 || !no.Body.Contains("not found")))
                        answers.Add($"{path}: {no.Status} {no.Body}");
                // The one for embeddings is on the lists, for those who want embeddings. The others are not, and what is not on the lists is not found.
                check(answers.Count == 0 && listed.Contains($"\"{maker.Name}\"") == (maker.Embedding != null), $"{maker.Name} is not offered for a chat and refuses one (installed models only: {installedOnly}) {string.Join("; ", answers).ReplaceLineEndings(" ")}");
            }
        }
        check(othersDropped == before && registry.GetState() is { Resident.Count: 1, RecentEvictions.Count: 0 }, $"nothing was dropped for them ({othersDropped - before} times the other kind, {registry.GetState().RecentEvictions.Count} chat models)");
        check((await provider.ListCachedAsync()).SequenceEqual([Toy]), "and no hive counts on them");
        foreach (var file in files) await source.Store.RemoveAsync(file);
    }

    internal sealed class Recorder : IAiServerTransport
    {
        public int Status; public string Body = "";
        public CancellationToken Aborted => default;
        public Task WriteJsonAsync(int statusCode, object payload) => WriteTextAsync(statusCode, System.Text.Json.JsonSerializer.Serialize(payload));
        public Task WriteTextAsync(int statusCode, string text) { (Status, Body) = (statusCode, text); return Task.CompletedTask; }
        public Task StartEventStreamAsync(AiEventStreamKind kind) { Status = 200; return Task.CompletedTask; }
        public Task WriteEventAsync(string? eventName, object payload) { Body += System.Text.Json.JsonSerializer.Serialize(payload) + "\n"; return Task.CompletedTask; }
        public Task WriteRawAsync(string text) => Task.CompletedTask;
    }
}
