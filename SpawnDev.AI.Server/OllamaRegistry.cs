using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpawnDev.ILGPU.ML.GGUF;
using SpawnDev.ILGPU.ML.Hub;

namespace SpawnDev.AI.Server;

/// <summary>A model in Ollama's registry. It is one GGUF file there.</summary>
/// <param name="Name">As Ollama writes it: <c>llama3.2:1b</c>, <c>someone/model:latest</c>.</param>
/// <param name="Model"><c>llama3.2</c> or <c>someone/model</c>.</param>
/// <param name="Tag"><c>1b</c>, or <c>latest</c>. What a tag means can change.</param>
/// <param name="Digest">Of the file: <c>sha256:</c> and 64 digits.</param>
/// <param name="SizeBytes">Of the file.</param>
public sealed record OllamaFile(string Name, string Model, string Tag, string Digest, long SizeBytes);

/// <summary>
/// Models by the names they have in Ollama's registry, for a server with a store of its own: what a name means, what the start of the file says, and the download, which goes on where it broke off and is checked
/// at its end. (<see cref="OllamaModelInstaller"/> fills a folder in Ollama's own layout instead.) The registry has no search and no list of a model's tags, and it does not answer web pages, so only a program
/// can ask it. The names go to registry.ollama.ai: ask only when the user does.
/// </summary>
public sealed partial class OllamaRegistry(HttpClient http)
{
    private const int Checkpoint = 64 << 20;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<string, ActiveModelDownload> _active = new();

    /// <summary>Where the models come from. Default: registry.ollama.ai, without an account.</summary>
    public OllamaModelSource Source { get; init; } = OllamaModelSource.Registry;

    /// <summary>A connection that delivers nothing for so long is given up, and the download goes on with a new one.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Before the second attempt. It doubles with each one after which nothing more has come; the third of those is the last.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>What is being downloaded or checked at the moment. Until it is gone from here, a file is not a model yet.</summary>
    public IReadOnlyCollection<ActiveModelDownload> ActiveDownloads => [.. _active.Values];

    /// <summary>
    /// The model and the tag of a name as Ollama understands it: <c>llama3.2</c> (which means latest), <c>llama3.2:1b</c>, <c>someone/model:tag</c>, or the address of its page. Null when it is no such name.
    /// </summary>
    public static (string Model, string Tag)? Split(string name)
    {
        if (Names().Match(name) is not { Success: true } m || m.Groups["owner"].Value.ToLowerInvariant() is "hf.co" or "huggingface.co") return null;
        var (owner, model, tag) = (m.Groups["owner"].Value, m.Groups["model"].Value, m.Groups["tag"] is { Success: true } t ? t.Value : "latest");
        return (owner is "" or "library" ? model.ToLowerInvariant() : $"{owner}/{model}", tag);
    }

    [GeneratedRegex(@"\A(?:(?:https?://)?(?:registry\.ollama\.ai|ollama\.com)/)?(?:(?<owner>[A-Za-z0-9][A-Za-z0-9._-]*)/)?(?<model>[A-Za-z0-9][A-Za-z0-9._-]*)(?::(?<tag>[A-Za-z0-9_][A-Za-z0-9._-]*))?\z")]
    private static partial Regex Names();

    /// <summary>The model that a name means now. Null when there is none, or it is not open to everyone. An <see cref="InvalidDataException"/> when it is there, but not as a GGUF file.</summary>
    public async Task<OllamaFile?> FindAsync(string name, CancellationToken ct = default)
    {
        if (Split(name) is not (var model, var tag)) return null;
        var (owner, its) = OwnerOf(model);
        using var ask = new HttpRequestMessage(HttpMethod.Get, Source.ManifestUrl(owner, its, tag));
        ask.Headers.Accept.ParseAdd(OllamaModelInstaller.ManifestAccept);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var answer = await http.SendAsync(ask, stall.Token).ConfigureAwait(false);
            if (answer.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
            answer.EnsureSuccessStatusCode();
            var file = OllamaModelInstaller.ParseBlobs(await answer.Content.ReadAsByteArrayAsync(stall.Token).ConfigureAwait(false)).First(b => b.Media == OllamaModelInstaller.ModelLayer);
            return new($"{model}:{tag}", model, tag, file.Digest, file.Size);
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or JsonException) { throw new InvalidDataException($"Ollama has '{model}:{tag}', but not as a GGUF file.", ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"{Source.Name} did not answer for {StallTimeout.TotalSeconds:F0} s."); }
    }

    /// <summary>The complete header of a model, without a download: a few megabytes, nearly all of it the vocabulary. <see cref="GgufSupport.Of"/> says from it whether the engine runs the model. An <see cref="InvalidDataException"/> when it is no GGUF file.</summary>
    public async Task<GGUFModel> HeaderAsync(OllamaFile file, CancellationToken ct = default)
    {
        await using var start = new BufferedStream(new HttpRangeStream(http, UrlOf(file).AbsoluteUri, file.SizeBytes), 1 << 20); // the header is read number by number, and each read would be a request
        return await HuggingFaceModels.HeaderOfAsync(start, file.Name, ct).ConfigureAwait(false);
    }

    /// <summary>The file of a model from the store, after a download when it is not there or not complete. When it is there, nobody is asked.</summary>
    /// <param name="key">Of the entry in the store.</param>
    internal async Task<Stream> OpenAsync(string model, string tag, IResumableModelStore store, string key, CancellationToken ct = default)
    {
        var gate = _gates.GetOrAdd(key, _ => new(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await store.GetStateAsync(key, ct).ConfigureAwait(false);
            var isNew = !state.Complete;
            if (isNew)
            {
                await DownloadAsync(await FindAsync($"{model}:{tag}", ct).ConfigureAwait(false) ?? throw new FileNotFoundException($"Ollama has no model '{model}:{tag}', or it is not open to everyone."), store, key, ct).ConfigureAwait(false);
                state = await store.GetStateAsync(key, ct).ConfigureAwait(false);
            }
            // The program can end between the last byte and the check. Then the check is made the next time.
            var ids = store as IContentIdStore;
            if (isNew || ids != null && await ids.GetContentIdAsync(key, ct).ConfigureAwait(false) == null) await CheckAsync(state, store, ids, key, ct).ConfigureAwait(false);
            return await store.OpenReadAsync(key, ct).ConfigureAwait(false) ?? throw new IOException($"The store has no '{key}' after its download.");
        }
        finally
        {
            _active.TryRemove(key, out _);
            gate.Release();
        }
    }

    private async Task DownloadAsync(OllamaFile file, IResumableModelStore store, string key, CancellationToken ct)
    {
        var url = UrlOf(file).AbsoluteUri; // it has the digest in it, so another file under the same tag is begun anew
        async Task<long> HereAsync() => await store.GetStateAsync(key, ct).ConfigureAwait(false) is { Complete: false } s && s.SourceRef == url && s.BytesWritten <= file.SizeBytes ? s.BytesWritten : 0;
        for (var failed = 0; ;)
        {
            var from = await HereAsync().ConfigureAwait(false);
            try
            {
                if (from < file.SizeBytes) await FetchAsync(file, url, from, store, key, ct).ConfigureAwait(false);
                await store.SetStateAsync(key, url, file.SizeBytes, file.SizeBytes, true, file.Digest, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException && !ct.IsCancellationRequested)
            {
                failed = await HereAsync().ConfigureAwait(false) > from ? 1 : failed + 1;
                if (failed >= 3) throw;
                await Task.Delay(RetryDelay * (1 << failed - 1), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task FetchAsync(OllamaFile file, string url, long from, IResumableModelStore store, string key, CancellationToken ct)
    {
        using var ask = new HttpRequestMessage(HttpMethod.Get, url);
        if (from > 0) ask.Headers.Range = new RangeHeaderValue(from, null);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var answer = await http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            answer.EnsureSuccessStatusCode();
            if (from > 0 && answer.StatusCode != HttpStatusCode.PartialContent) from = 0; // all of it comes again
            var (written, safe, clock, resumed) = (from, from, Stopwatch.StartNew(), from > 0);
            await store.SetStateAsync(key, url, file.SizeBytes, from, false, file.Digest, ct).ConfigureAwait(false);
            _active[key] = new(key, url, from, file.SizeBytes, resumed, 0);
            await using var body = await answer.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var to = await store.OpenWriteAsync(key, from, ct).ConfigureAwait(false);
            try
            {
                var buffer = new byte[1 << 20];
                while (true)
                {
                    stall.CancelAfter(StallTimeout);
                    var got = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    if (got == 0) break;
                    if (written + got > file.SizeBytes) throw new InvalidDataException($"{Source.Name} sends more than the {file.SizeBytes:N0} bytes that '{file.Name}' has.");
                    await to.WriteAsync(buffer.AsMemory(0, got), ct).ConfigureAwait(false);
                    written += got;
                    _active[key] = new(key, url, written, file.SizeBytes, resumed, (written - from) / Math.Max(0.25, clock.Elapsed.TotalSeconds));
                    if (written - safe < Checkpoint) continue;
                    await to.FlushAsync(ct).ConfigureAwait(false);
                    await store.SetStateAsync(key, url, file.SizeBytes, written, false, file.Digest, ct).ConfigureAwait(false);
                    safe = written;
                }
            }
            finally
            {
                // also when it was stopped: what is here need not come again
                await to.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                await store.SetStateAsync(key, url, file.SizeBytes, written, false, file.Digest, CancellationToken.None).ConfigureAwait(false);
            }
            if (written < file.SizeBytes) throw new IOException($"{Source.Name} ended '{file.Name}' after {written:N0} of {file.SizeBytes:N0} bytes. What is here is kept.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"{Source.Name} sent nothing for {StallTimeout.TotalSeconds:F0} s."); }
    }

    private async Task CheckAsync(ModelStoreState state, IResumableModelStore store, IContentIdStore? ids, string key, CancellationToken ct)
    {
        if (state.ETag is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal)) return; // somebody else has put it there
        _active[key] = new(key, state.SourceRef ?? "", state.BytesWritten, state.TotalBytes, false, 0);
        string sum;
        await using (var file = await store.OpenReadAsync(key, ct).ConfigureAwait(false) ?? throw new IOException($"The store has no '{key}' after its download."))
            sum = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        if ("sha256:" + sum != digest)
        {
            await store.RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);
            throw new IOException("The file was damaged on its way here, so it is not kept. Download it again.");
        }
        if (ids != null) await ids.SetContentIdAsync(key, new(sum, null), ct).ConfigureAwait(false);
    }

    private Uri UrlOf(OllamaFile file)
    {
        var (owner, its) = OwnerOf(file.Model);
        return Source.BlobUrl(owner, its, file.Digest);
    }

    private static (string Owner, string Model) OwnerOf(string model) => model.Split('/') is [var owner, var its] ? (owner, its) : ("library", model);
}
