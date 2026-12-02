using SpawnDev.SpawnJS;
using SpawnDev.SpawnJS.JSObjects;

namespace SpawnDev.AI.Hive;

/// <summary>
/// Browser only: the small blobs a browser hive member keeps across tabs and restarts (the hive's root and id, the tracker, the owner-signed registry, the
/// trust state), in IndexedDB (database <see cref="DatabaseName"/>, store <see cref="StoreName"/>, keyed by name). Same origin = same store, so the tab that
/// becomes the leader next is the same member: the same registry and trust state, next to the device key SpawnDev.SpawnJS.Cryptography keeps in its own
/// IndexedDB store (SwarmKey.LoadOrCreateAsync, non-extractable). Each blob is a few hundred bytes to a few KB, written whole.
/// </summary>
public sealed class HiveBrowserStore
{
    /// <summary>The IndexedDB database.</summary>
    public const string DatabaseName = "SpawnDev.AI.Hive";
    /// <summary>The object store in <see cref="DatabaseName"/>.</summary>
    public const string StoreName = "membership";

    private readonly SpawnJSRuntime _js;

    /// <summary>A store over this origin's IndexedDB.</summary>
    public HiveBrowserStore(SpawnJSRuntime? js = null) => _js = js ?? SpawnJSRuntime.Instance;

    /// <summary>The blob saved under <paramref name="name"/>, or null.</summary>
    public async Task<byte[]?> GetAsync(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        using var db = await OpenAsync().ConfigureAwait(false);
        try
        {
            using var tx = db.Transaction(StoreName, "readonly");
            using var store = tx.ObjectStore<string, Uint8Array?>(StoreName);
            using var value = await store.GetAsync(name).ConfigureAwait(false);
            return value?.ReadBytes();
        }
        finally { db.Close(); }
    }

    /// <summary>Saves <paramref name="bytes"/> under <paramref name="name"/>, replacing what was there; completes when the transaction committed.</summary>
    public async Task PutAsync(string name, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(bytes);
        using var db = await OpenAsync().ConfigureAwait(false);
        try
        {
            using var tx = db.Transaction(StoreName, "readwrite", new IDBDatabaseTransactionOptions { Durability = "strict" });
            var committed = Committed(tx);
            // Issued before any await: an IndexedDB transaction commits as soon as control returns to the event loop with nothing pending.
            using (var store = tx.ObjectStore<string, Uint8Array>(StoreName))
            using (var value = new Uint8Array(bytes))
            using (var put = store.Put(value, name)) { }
            await committed.ConfigureAwait(false);
        }
        finally { db.Close(); }
    }

    /// <summary>Deletes the blob saved under <paramref name="name"/> (nothing when there is none).</summary>
    public async Task DeleteAsync(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        using var db = await OpenAsync().ConfigureAwait(false);
        try
        {
            using var tx = db.Transaction(StoreName, "readwrite");
            var committed = Committed(tx);
            using (var store = tx.ObjectStore<string, Uint8Array>(StoreName))
            using (var del = store.Delete(name)) { }
            await committed.ConfigureAwait(false);
        }
        finally { db.Close(); }
    }

    private async Task<IDBDatabase> OpenAsync()
    {
        if (!_js.Has("indexedDB")) throw new NotSupportedException("IndexedDB is not available here: a browser hive member cannot keep its membership.");
        using var factory = _js.Get<IDBFactory>("indexedDB");
        var db = await factory.OpenAsync(DatabaseName, OnUpgrade).ConfigureAwait(false);
        if (db.ObjectStoreNames.Contains(StoreName)) return db;
        // The database exists without the store (made by something else under this name): add it one version up.
        var version = db.Version;
        db.Close();
        db.Dispose();
        return await factory.OpenAsync(DatabaseName, version + 1, OnUpgrade).ConfigureAwait(false);
    }

    private static void OnUpgrade(IDBVersionChangeEvent evt)
    {
        using var request = evt.Target;
        using var db = request.Result;
        if (!db.ObjectStoreNames.Contains(StoreName))
        {
            using var store = db.CreateObjectStore<string, Uint8Array>(StoreName);
        }
    }

    // Completes when the transaction commits; faults when it aborts. Attach before issuing requests.
    private static Task Committed(IDBTransaction tx)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? onComplete = null, onAbort = null;
        void Detach() { tx.OnComplete -= onComplete!; tx.OnAbort -= onAbort!; }
        onComplete = () => { Detach(); tcs.TrySetResult(); };
        onAbort = () =>
        {
            using var error = tx.Error;
            Detach();
            tcs.TrySetException(error?.ToException() ?? new Exception("The IndexedDB transaction was aborted."));
        };
        tx.OnComplete += onComplete;
        tx.OnAbort += onAbort;
        return tcs.Task;
    }
}
