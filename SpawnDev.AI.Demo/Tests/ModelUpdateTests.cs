using System.Text.Json;
using SpawnDev.AI.Server;
using SpawnDev.ILGPU.ML.Hub;

namespace SpawnDev.AI.Demo.Tests;

/// <summary>Whether a model in this browser has a newer version, asked by the page and answered by the worker. The model is a toy of 1.2 MB from Hugging Face, and goes again afterwards.</summary>
public sealed class ModelUpdateTests(AiWorkerClient client, HubModelSource source)
{
    private const string Model = "update-toy", Repo = "ggml-org/models", File = "tinyllamas/stories260K.gguf";

    [AiTest(Timeout = 120_000)]
    public async Task AModelIsTheSame_Newer_OrRead()
    {
        await client.InitAsync();
        try { await client.GetModelUpdatesAsync("nobody-has-this"); throw new Exception("a model that is not here got an answer"); }
        catch (AiRequestException ex) when ((int?)ex.StatusCode == 404) { }

        var store = source.Store; var ids = (IContentIdStore)store; var key = source.CacheKey(Repo, File);
        await client.RequestJsonAsync("POST", "/ai/models", JsonSerializer.Serialize(new { name = Model, repo = Repo, file = File, sizeBytes = 1_185_376 }));
        await client.RequestJsonAsync("POST", "/api/pull", JsonSerializer.Serialize(new { model = Model, stream = false }));
        try
        {
            async Task<AiModelUpdate> Ask() => await client.GetModelUpdatesAsync(Model) is [{ Name: Model } one] ? one : throw new Exception("not one answer for one model");
            var same = await Ask();
            if (same is not { State: AiUpdateState.Same, Why: null, CanBeChecked: false, Files: [{ Name: File, Bytes: 1_185_376 }] }) throw new Exception($"just pulled: {same}, {same.Files[0]}");

            await ids.SetContentIdAsync(key, new ModelContentId(new string('0', 64), null));
            var newer = await Ask();
            if (newer is not { State: AiUpdateState.Newer, Bytes: 1_185_376, PublishedAt: not null }) throw new Exception($"another version is recorded: {newer}, {newer.Files[0]}");

            // As from a version that recorded nothing
            var bytes = new byte[1_185_376];
            await using (var stored = (await store.OpenReadAsync(key))!) await stored.ReadExactlyAsync(bytes);
            await store.RemoveAsync(key);
            await store.PutAsync(key, new MemoryStream(bytes));
            var unknown = await Ask();
            if (unknown is not { State: AiUpdateState.Unknown, Why.Length: > 0, CanBeChecked: true }) throw new Exception($"nothing is recorded: {unknown}, {unknown.Files[0]}");
            var seen = new List<AiPullProgress>();
            var read = await client.CheckStoredModelAsync(Model, seen.Add);
            if (read is not { State: AiUpdateState.Same } || seen.Count < 2 || seen[^1] is not { Digest: File, CompletedBytes: 1_185_376, TotalBytes: 1_185_376 }) throw new Exception($"after reading it: {read}, {string.Join(", ", seen)}");
            if ((await client.GetModelUpdatesAsync()).Find(m => m.Name == Model) is not { State: AiUpdateState.Same }) throw new Exception("it is not among all models that are here");
        }
        finally { await client.RequestJsonAsync("DELETE", "/api/delete", JsonSerializer.Serialize(new { model = Model })); }
    }

    /// <summary>The same for a large model that only Hugging Face has, whose sha256 no download records: named in the address (stored=owner/repo/file.gguf), several gigabytes. keep=1 leaves it here for the next run.</summary>
    [AiTest(Heavy = true, Timeout = 1_800_000)]
    public async Task ALargeModelWithoutARecordIsRead()
    {
        if (AiTestSuiteRunner.QueryValue("stored") is not { Length: > 0 } named) throw new SkipTestException("the address names no model (stored=owner/repo/file.gguf)");
        var at = named.Split('/', 3); if (at.Length != 3) throw new Exception($"stored={named}: owner/repo/file.gguf expected");
        string repo = $"{at[0]}/{at[1]}", file = at[2]; const string name = "update-large"; var clock = System.Diagnostics.Stopwatch.StartNew();
        void Say(string what) => Console.WriteLine($"[ModelUpdateTests] {clock.Elapsed.TotalSeconds,6:F1} s  {what}");
        await client.InitAsync();
        await client.RequestJsonAsync("POST", "/ai/models", JsonSerializer.Serialize(new { name, repo, file }));
        await client.RequestJsonAsync("POST", "/api/pull", JsonSerializer.Serialize(new { model = name, stream = false }));
        var ids = (IContentIdStore)source.Store; var key = source.CacheKey(repo, file);
        try
        {
            static string Tell(AiModelUpdate? u) => u == null ? "nothing" : $"{u.State}, why: {u.Why ?? "-"}, can be checked: {u.CanBeChecked}, files: {string.Join("; ", u.Files.Select(f => $"{f.Name} {f.State} {f.Bytes:N0} {f.CanBeChecked}"))}";
            Say($"pulled; recorded: {await ids.GetContentIdAsync(key)}; {Tell((await client.GetModelUpdatesAsync(name)).FirstOrDefault())}");
            var seen = new List<AiPullProgress>();
            var read = await client.CheckStoredModelAsync(name, p => { if (seen.Count == 0 || p.CompletedBytes - seen[^1].CompletedBytes >= 250_000_000 || p.CompletedBytes == p.TotalBytes) { seen.Add(p); Say($"{p.CompletedBytes:N0} of {p.TotalBytes:N0}"); } });
            Say($"read; recorded: {await ids.GetContentIdAsync(key)}; {Tell(read)}");
            if (read is not { State: AiUpdateState.Same or AiUpdateState.Newer, CanBeChecked: false }) throw new Exception($"after reading it: {Tell(read)}");
        }
        finally { if (AiTestSuiteRunner.QueryValue("keep") != "1") await client.RequestJsonAsync("DELETE", "/api/delete", JsonSerializer.Serialize(new { model = name })); }
    }
}
