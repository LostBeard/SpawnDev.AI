using System.Text;
using SpawnDev.ILGPU.ML.Hub;
using SpawnDev.ILGPU.ML.Pipelines;

namespace SpawnDev.AI.Server;

/// <summary>What <see cref="KeptChats"/> does before an answer begins (<see cref="KeptChats.Working"/>).</summary>
/// <param name="Saving">True: the chat that was on the device is written to the store. False: a kept one is read back.</param>
/// <param name="KeepAs">That chat's name (<see cref="AiChatRequest.KeepAs"/>).</param>
/// <param name="Bytes">About how much.</param>
/// <param name="Done">False when it begins, true when it has ended, whether it worked or not.</param>
public sealed record KeptChatWork(bool Saving, string KeepAs, int Tokens, long Bytes, bool Done);

/// <summary>A chat in the store.</summary>
public sealed record KeptChat(string KeepAs, string Model, int Tokens, long Bytes, DateTime LastUsedUtc);

/// <summary>
/// Long chats that are taken up again where they were. A model has the context of ONE chat on the device; when another one takes its place, a long text has to be read again when the first comes back, which takes minutes with a large model. With this the
/// engine writes what the model computed for a chat to a store before another chat replaces it, and reads it back when a prompt begins like it.
/// <para>Only chats whose requests have a name for it are written (<see cref="AiChatRequest.KeepAs"/>). The store then holds the text of the conversation, readable for everyone who has the model: put it where only the user can read, and call
/// <see cref="ForgetAsync"/> when a chat is deleted.</para>
/// <para>What is damaged, cut off, or of another model, version or K/V precision is deleted, and the prompt is read as without it. No fault of the store fails an answer.</para>
/// </summary>
/// <param name="store">A <see cref="FileModelStore"/> over a folder of its own, or in a browser an <see cref="OpfsModelCache"/> with a <see cref="OpfsModelCache.CacheDirectoryName"/> of its own. For one program at a time. Nothing but this class' own entries is ever deleted there.</param>
public sealed class KeptChats(IResumableModelStore store)
{
    private const string Prefix = "kept-chat-", Mark = "SpawnDev.AI kept chat 1";
    private sealed class Entry { public required string Key, KeepAs, Model; public required int[] Tokens; public long Bytes; public DateTime Used; }
    private readonly SemaphoreSlim _gate = new(1, 1);
    // What was asked before its chat was deleted is never written, also when its answer ends after that, or has more rounds to go: requests and deletions have numbers from one clock. Under lock(_forgotten)
    private static long _clock;
    private readonly Dictionary<string, long> _forgotten = new(StringComparer.Ordinal); private long _allForgotten = Interlocked.Increment(ref _clock);
    /// <summary>For a request, when it comes in: before it waits for a model.</summary>
    internal static long Now => Interlocked.Read(ref _clock);
    private bool Forgotten(string keepAs, long asked) { lock (_forgotten) return asked < _allForgotten || _forgotten.TryGetValue(keepAs, out long at) && asked < at; }
    private List<Entry>? _entries;      // null: the store was not read yet; under _gate

    /// <summary>The most all kept chats may take together. The ones that were not used for longest make room; a chat that is larger by itself is not kept.</summary>
    public long MaxBytes { get; set; } = 8L << 30;
    /// <summary>What has to stay free on the drive (or of the browser's quota). Where nobody can say what is free, this has no effect.</summary>
    public long MinFreeBytes { get; set; } = 10L << 30;
    /// <summary>A chat is written, or read back, only when that saves reading at least this many tokens: for fewer it takes longer than it saves. A slow device needs fewer: what it reads in 5 seconds, as its last long enough prompt showed, but not under 512.</summary>
    public int FewestTokens { get; set; } = 4096;
    /// <summary><see cref="FewestTokens"/> for a device that reads so many tokens a second (null: not known yet).</summary>
    internal static int Fewest(int most, double? perSecond) => perSecond is { } speed && speed * 5 < most ? Math.Min(most, Math.Max(512, (int)(speed * 5))) : most;
    /// <summary>Told when an answer has to wait for a chat to be written or read, before and after. Called on the generating thread.</summary>
    public Action<KeptChatWork>? Working { get; set; }
    /// <summary>The bytes that are free where the store is. By default the drive of a <see cref="FileModelStore"/>, or what the browser says for an <see cref="OpfsModelCache"/>.</summary>
    public Func<Task<long?>>? FreeBytes { get; set; }

    /// <summary>The kept chats, the one used last first.</summary>
    public async Task<IReadOnlyList<KeptChat>> ListAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return [.. (await EntriesAsync(ct).ConfigureAwait(false)).OrderByDescending(e => e.Used).Select(e => new KeptChat(e.KeepAs, e.Model, e.Tokens.Length, e.Bytes, e.Used))]; } finally { _gate.Release(); }
    }

    /// <summary>Deletes what is kept of a chat, with every model, and does not write what may still be on the device of it, or what an answer that is not finished yet leaves there. A later request with this name begins anew. Waits for a chat that is being written.</summary>
    public async Task ForgetAsync(string keepAs, CancellationToken ct = default)
    {
        lock (_forgotten) _forgotten[keepAs] = Interlocked.Increment(ref _clock);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { foreach (var e in (await EntriesAsync(ct).ConfigureAwait(false)).Where(e => e.KeepAs == keepAs).ToList()) await RemoveAsync(e).ConfigureAwait(false); } finally { _gate.Release(); }
    }

    /// <summary>Deletes all kept chats, and what a program that ended while it wrote has left. For a host that keeps none over its end: call it at the start too.</summary>
    public async Task ForgetAllAsync(CancellationToken ct = default)
    {
        lock (_forgotten) { _allForgotten = Interlocked.Increment(ref _clock); _forgotten.Clear(); }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _entries = [];
            foreach (var e in await store.ListAsync(ct).ConfigureAwait(false)) if (e.Key.StartsWith(Prefix, StringComparison.Ordinal)) await store.RemoveAsync(e.Key, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Whose context is on the device of a model, and when it was asked for (<see cref="Now"/>).</summary>
    internal sealed record OnDevice(string? KeepAs, int[] Prompt, long Asked);

    /// <summary>For the holder of the lease: writes the chat that this prompt would replace, reads back the kept one that it goes on with, and then runs <paramref name="answer"/>.</summary>
    internal async Task<GenerationResult> AnswerAsync(LoadedModel lm, string? keepAs, long asked, int[] prompt, Action<string>? log, Func<Task<GenerationResult>> answer, CancellationToken ct)
    {
        await BeforeAsync(lm, lm.Info.Name, asked, prompt, log, ct).ConfigureAwait(false);
        try
        {
            var result = await answer().ConfigureAwait(false);
            if (result.Stats is { PrefillTokens: >= 256, PrefillTokensPerSecond: > 0 and var speed }) lm.ReadsPerSecond = speed;      // (a short prompt says too little)
            return result;
        }
        finally { After(lm, keepAs, asked, prompt); }
    }

    private async Task BeforeAsync(LoadedModel lm, string model, long asked, int[] prompt, Action<string>? log, CancellationToken ct)
    {
        if (lm.AdapterLabel != null) return;        // the rows belong to the model and its adapter, whose label says too little about it
        try { await _gate.WaitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }       // the generator ends the answer, before it changes anything
        try
        {
            int here = lm.Generator.GoesOnFrom(prompt); var entries = await EntriesAsync(ct).ConfigureAwait(false);
            // A model with states goes on from the end of what was kept or not at all
            int From(Entry e) { int p = prompt.AsSpan(0, prompt.Length - 1).CommonPrefixLength(e.Tokens); return p == e.Tokens.Length || !lm.Generator.KeepsStates ? p : 0; }
            var best = entries.Where(e => e.Model == model).MaxBy(From); int from = best == null ? 0 : From(best);
            if (from - here < Fewest(FewestTokens, lm.ReadsPerSecond)) best = null;       // not worth it: it may make room as any other
            await SaveAsync(lm, model, here, best, log, ct).ConfigureAwait(false);
            if (best == null) return;
            await LoadAsync(lm, best, asked, log, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log?.Invoke($"kept chats: {ex.GetType().Name}: {ex.Message} (the answer goes on without)"); }
        finally { _gate.Release(); }
    }

    /// <summary>For the holder of the lease: writes the chat on the device, which has to go now for something else. The next prompt that goes on with it brings it back.</summary>
    internal async Task GoesAsync(LoadedModel lm, Action<string>? log, CancellationToken ct)
    {
        if (lm.AdapterLabel != null) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await EntriesAsync(ct).ConfigureAwait(false); await SaveAsync(lm, lm.Info.Name, 0, null, log, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log?.Invoke($"kept chats: {ex.GetType().Name}: {ex.Message} (the chat is not kept)"); }
        finally { _gate.Release(); }
    }

    // After the answer, however it ended: one that was stopped before it began leaves the chat of before on the device
    private void After(LoadedModel lm, string? keepAs, long asked, int[] prompt) { if (IsOf(lm.Generator.ContextTokenIds, prompt)) lm.Context = new(keepAs, prompt, asked); }

    private static bool IsOf(int[] there, int[] prompt)
    {
        for (int i = 0; i < Math.Min(there.Length, prompt.Length); i++) if (there[i] != prompt[i] && there[i] >= 0) return false;      // (negative: a picture's place)
        return true;
    }

    // needed: the kept chat that is read back next, which makes no room
    private async Task SaveAsync(LoadedModel lm, string model, int here, Entry? needed, Action<string>? log, CancellationToken ct)
    {
        if (lm.Context is not { KeepAs: { } name } whose || Forgotten(name, whose.Asked)) return;
        // With states: to the end of the last question. The next prompt often has the answer in another form (without its reasoning), and would then not begin with what was kept
        int? upTo = lm.Generator.KeepsStates ? whose.Prompt.Length : null;
        var (tokens, bytes) = lm.Generator.PrefixToSave(upTo);
        if (tokens - here < Fewest(FewestTokens, lm.ReadsPerSecond)) return;
        var all = lm.Generator.ContextTokenIds; if (!IsOf(all, whose.Prompt)) return;       // somebody else's by now, and it must not be written under this name
        var ids = all[..tokens]; var entries = _entries!;
        var before = entries.Where(e => e.KeepAs == name && e.Model == model).ToList();
        if (before.Any(e => e.Tokens.AsSpan().SequenceEqual(ids))) return;       // as it was written
        if (bytes > MaxBytes) { log?.Invoke($"kept chats: a chat of {tokens} tokens is too large to keep ({bytes >> 20} MB)"); return; }
        foreach (var e in before) if (e != needed) await RemoveAsync(e).ConfigureAwait(false);
        foreach (var e in entries.Where(e => e != needed).OrderBy(e => e.Used).ToList())
        {
            if (entries.Sum(x => x.Bytes) + bytes <= MaxBytes && await FreeAsync().ConfigureAwait(false) is null or >= 0) break;
            await RemoveAsync(e).ConfigureAwait(false);
        }
        if (entries.Sum(x => x.Bytes) + bytes > MaxBytes || await FreeAsync().ConfigureAwait(false) is < 0) { log?.Invoke($"kept chats: no room for a chat of {tokens} tokens ({bytes >> 20} MB)"); return; }

        var clock = System.Diagnostics.Stopwatch.StartNew(); string key = Prefix + Guid.NewGuid().ToString("N"); bool whole = false;
        Working?.Invoke(new(true, name, tokens, bytes, false));
        try
        {
            long size; int saved;
            await using (var to = await store.OpenWriteAsync(key, 0, ct).ConfigureAwait(false)) { saved = await lm.Generator.SavePrefixAsync(to, upTo, ct: ct).ConfigureAwait(false); await to.FlushAsync(ct).ConfigureAwait(false); size = to.Length; }
            if (saved != tokens) throw new InvalidOperationException($"{saved} tokens were saved, {tokens} expected");
            await store.SetStateAsync(key, "", size, size, true, null, ct).ConfigureAwait(false);
            var entry = new Entry { Key = key, KeepAs = name, Model = model, Tokens = ids, Bytes = size, Used = DateTime.UtcNow };
            await WriteHeadAsync(entry, ct).ConfigureAwait(false);      // last: what has none is swept away at the next start
            entries.Add(entry); whole = true;
            log?.Invoke($"kept chats: {tokens} tokens written, {size >> 20} MB in {clock.ElapsedMilliseconds} ms");
        }
        finally
        {
            if (!whole) try { await store.RemoveAsync(key, CancellationToken.None).ConfigureAwait(false); await store.RemoveAsync(key + Head, CancellationToken.None).ConfigureAwait(false); } catch { /* the next start tries again */ }
            Working?.Invoke(new(true, name, tokens, bytes, true));
        }

        // what would be free beyond the limit after this chat is written
        async Task<long?> FreeAsync() => await (FreeBytes ?? DriveAsync)().ConfigureAwait(false) is { } free ? free - bytes - MinFreeBytes : null;
    }

    private async Task LoadAsync(LoadedModel lm, Entry entry, long asked, Action<string>? log, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew(); int came = 0;
        Working?.Invoke(new(false, entry.KeepAs, entry.Tokens.Length, entry.Bytes, false));
        try
        {
            await using (var file = await store.OpenReadAsync(entry.Key, ct).ConfigureAwait(false))
                if (file != null) came = await lm.Generator.LoadPrefixAsync(file, ct: ct).ConfigureAwait(false);
            if (came > 0)
            {
                lm.Context = new(entry.KeepAs, entry.Tokens[..came], asked); entry.Used = DateTime.UtcNow; await WriteHeadAsync(entry, ct).ConfigureAwait(false);
                log?.Invoke($"kept chats: {came} tokens came back, {entry.Bytes >> 20} MB in {clock.ElapsedMilliseconds} ms"); return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log?.Invoke($"kept chats: {ex.Message}"); }
        finally { Working?.Invoke(new(false, entry.KeepAs, entry.Tokens.Length, entry.Bytes, true)); }
        if (came > 0) return;       // it is on the device; only the time of use could not be written
        log?.Invoke($"kept chats: a chat of {entry.Tokens.Length} tokens cannot be used any more and is deleted"); await RemoveAsync(entry).ConfigureAwait(false);
    }

    private async Task RemoveAsync(Entry entry)
    {
        _entries!.Remove(entry);
        await store.RemoveAsync(entry.Key + Head).ConfigureAwait(false); await store.RemoveAsync(entry.Key).ConfigureAwait(false);
    }

    private Task<long?> DriveAsync() => store switch
    {
        FileModelStore files => Task.FromResult<long?>(Path.GetPathRoot(Path.GetFullPath(files.RootDirectory)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null),
        OpfsModelCache cache => OfBrowserAsync(cache),
        _ => Task.FromResult<long?>(null),
    };
    private static async Task<long?> OfBrowserAsync(OpfsModelCache cache) => await cache.GetStorageEstimateAsync().ConfigureAwait(false) is { HeadroomIsOpenEnded: false } e ? e.Quota - e.Usage : null;

    // The small entry beside each chat: whose it is, when it was used last, and its tokens
    private const string Head = ".ids";
    private async Task WriteHeadAsync(Entry e, CancellationToken ct)
    {
        var bytes = new MemoryStream();
        using (var w = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true)) { w.Write(Mark); w.Write(e.KeepAs); w.Write(e.Model); w.Write(e.Bytes); w.Write(e.Used.Ticks); w.Write(e.Tokens.Length); foreach (int id in e.Tokens) w.Write(id); }
        bytes.Position = 0; await store.PutAsync(e.Key + Head, bytes, null, ct).ConfigureAwait(false);
    }

    private async Task<List<Entry>> EntriesAsync(CancellationToken ct)
    {
        if (_entries != null) return _entries;
        List<Entry> found = []; var all = (await store.ListAsync(ct).ConfigureAwait(false)).Where(e => e.Key.StartsWith(Prefix, StringComparison.Ordinal)).ToDictionary(e => e.Key, StringComparer.Ordinal);
        foreach (var head in all.Keys.Where(k => k.EndsWith(Head, StringComparison.Ordinal)))
        {
            string key = head[..^Head.Length];
            try
            {
                if (!all.TryGetValue(key, out var chat) || !chat.Complete || !all[head].Complete) continue;
                var bytes = new MemoryStream(); await using (var file = await store.OpenReadAsync(head, ct).ConfigureAwait(false)) { if (file == null) continue; await file.CopyToAsync(bytes, ct).ConfigureAwait(false); }
                bytes.Position = 0; using var r = new BinaryReader(bytes, Encoding.UTF8); if (r.ReadString() != Mark) continue;
                string keepAs = r.ReadString(), model = r.ReadString(); long size = r.ReadInt64(), used = r.ReadInt64(); int count = r.ReadInt32();
                if (size != chat.SizeBytes || count < 1 || bytes.Length - bytes.Position != count * 4L) continue;
                var tokens = new int[count]; for (int i = 0; i < count; i++) tokens[i] = r.ReadInt32();
                found.Add(new() { Key = key, KeepAs = keepAs, Model = model, Bytes = size, Used = new(used, DateTimeKind.Utc), Tokens = tokens });
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* damaged: swept away below */ }
        }
        foreach (var key in all.Keys) if (!found.Any(e => key == e.Key || key == e.Key + Head)) try { await store.RemoveAsync(key, ct).ConfigureAwait(false); } catch (IOException) { /* in use: the next start tries again */ }
        return _entries = found;
    }
}
