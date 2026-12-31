// Where the time of one recorded token goes on the card, program by program.
//
// SpawnDev.AI.TestRunner --probe serves this file behind webgpuDispatchPlan.js (elsewhere: append it in a COPY of a published page, never in the
// package): then it is there before the first kernel is built, in the window, in a dedicated and in a shared worker alike, and no library has to be changed or rebuilt. It works for every engine that
// replays a recorded plan through ilgpuWebGPUPlan.replay (SpawnDev.ILGPU.ML's BatchDecoder and Generator).
//
//   1. let the page write an answer (a second one, so that the warm-up is over)
//   2. in the scope that owns the device:  await ilgpuTokenTimes({ rounds: 20, timed: 5 })
//
// ⚠️ Each replay runs the last token again and overwrites its row of the K/V store: only after an answer, never between two tokens.
// ⚠️ Chrome rounds timestamps to 100 us unless it is started with --enable-webgpu-developer-features. `quantized` in the result says so.
// ⚠️ With timestamps every program has a pass of its own. `splitMs` against `floorMs` shows what that costs by itself.
// ⚠️ `largestMB` and `gbPerS` go by the largest buffer that a program has bound, whether it reads or writes it (ILGPU declares every view as writable). For a matrix
// product that is the matrix. For attention it is the whole store of keys or values, for a lookup the whole table: far more than was read.
(() => {
    const api = globalThis.ilgpuWebGPUPlan;
    if (!api || api._tokenTimes) return;
    api._tokenTimes = true;
    const codes = new WeakMap(), access = new WeakMap(), groups = new WeakMap(), seen = new Map();

    // Which bindings of group 0 are storage buffers. Only that is kept, not the WGSL.
    const storage = code => {
        const found = new Map();
        for (const m of code.matchAll(/@group\(0\)\s*@binding\((\d+)\)\s*var<\s*(storage|uniform)\s*(?:,\s*(read|read_write|write))?\s*>/g))
            found.set(+m[1], m[2] === 'storage');
        return found;
    };
    const wrap = (name, note) => {
        const create = GPUDevice.prototype[name];
        GPUDevice.prototype[name] = function (d) {
            const made = create.call(this, d);
            if (made && typeof made.then === 'function') return made.then(x => { note(x, d); return x; });
            note(made, d);
            return made;
        };
    };
    const notePipeline = (p, d) => access.set(p, codes.get(d.compute.module));
    wrap('createShaderModule', (m, d) => codes.set(m, storage(d.code)));
    wrap('createComputePipeline', notePipeline);
    wrap('createComputePipelineAsync', notePipeline);
    wrap('createBindGroup', (g, d) => groups.set(g, Array.from(d.entries, e => {
        const r = e.resource, b = r.buffer ?? r;
        return { binding: e.binding, size: r.buffer ? (r.size ?? r.buffer.size - (r.offset ?? 0)) : (b.size ?? 0) };
    })));

    const replay = api.replay;
    api.replay = function (device, plan, cap, single) {
        const s = seen.get(plan) ?? { replays: 0 };
        s.replays++; s.device = device; s.cap = cap; s.single = single; s.last = performance.now();
        seen.set(plan, s);
        return replay.call(api, device, plan, cap, single);
    };

    // The clock of an RTX 4070 in Chrome moves in steps of 65.536 us (seen 2026-12-30): one time of a short program is 0 or a whole step, and so is the median of any number of them. Only their mean is right.
    const mean = v => v.reduce((a, b) => a + b, 0) / v.length;
    const median = v => { const s = [...v].sort((a, b) => a - b); return s.length % 2 ? s[s.length >> 1] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2; };

    // For callers that take a text.
    globalThis.ilgpuTokenTimesText = async (rounds, timed) => JSON.stringify(await globalThis.ilgpuTokenTimes({ rounds, timed }));

    // The plan of the newest token by default; `most: true` takes the one that was replayed most often.
    globalThis.ilgpuTokenTimes = async ({ rounds = 20, timed = 5, most = false } = {}) => {
        if (seen.size === 0) return { error: 'no plan has been replayed yet' };
        const [plan, s] = [...seen].sort((a, b) => most ? b[1].replays - a[1].replays : b[1].last - a[1].last)[0];
        const { device, cap } = s, queue = device.queue;
        // Tokens one behind the other, and one wait at the end: the wait itself is not part of a token.
        const run = async single => {
            await queue.onSubmittedWorkDone();
            const t0 = performance.now();
            let host = 0;
            for (let r = 0; r < rounds; r++) { const h0 = performance.now(); replay.call(api, device, plan, cap, single); host += performance.now() - h0; }
            await queue.onSubmittedWorkDone();
            return { ms: (performance.now() - t0) / rounds, host: host / rounds };
        };
        // One token and its wait: what a caller sees that reads each result.
        const alone = [];
        await run(s.single);
        for (let r = 0; r < rounds; r++) { const t0 = performance.now(); replay.call(api, device, plan, cap, s.single); await queue.onSubmittedWorkDone(); alone.push(performance.now() - t0); }
        const floor = [], split = [];
        for (let k = 0; k < 3; k++) { floor.push(await run(true)); split.push(await run(false)); }

        const runs = [];
        for (let k = 0; k < Math.max(timed, 60); k++) {
            const r = JSON.parse(await api.replayTimed(device, plan));
            if (!r.supported) return { error: r.reason };
            runs.push(r);
        }
        const rows = new Map();
        let unknown = 0, at = -1, unrounded = 0, offStep = 0;
        for (let i = 0; i < plan.length; i += 7) {
            if (plan[i] !== 0) continue;
            at++;
            const times = runs.map(r => r.dispatches[at]?.ms).filter(t => t !== null && t !== undefined);
            if (times.length === 0) continue;
            if (times.some(t => Math.abs(t * 10 - Math.round(t * 10)) > 1e-3)) unrounded++;
            if (times.some(t => { const n = t / 0.065536; return Math.abs(n - Math.round(n)) > 1e-3; })) offStep++;
            const stores = access.get(plan[i + 1]), entries = groups.get(plan[i + 2]);
            let largest = 0;
            if (stores === undefined || entries === undefined) unknown++;
            else for (const e of entries) if (stores.get(e.binding) === true) largest = Math.max(largest, e.size);
            const label = plan[i + 1].label || '(unlabeled)', wg = [plan[i + 3], plan[i + 4], plan[i + 5]].join('x');
            const key = label + '|' + wg + '|' + largest;
            const row = rows.get(key) ?? { label, wg, count: 0, ms: 0, largestMB: largest / 1e6 };
            row.count++; row.ms += mean(times);
            rows.set(key, row);
        }
        const table = [...rows.values()].sort((a, b) => b.ms - a.ms);
        const copies = { copies: 0, clears: 0 };
        for (let i = 0; i < plan.length; i += 7) if (plan[i] === 1) copies.copies++; else if (plan[i] === 2) copies.clears++;
        return {
            adapter: device.adapterInfo ? `${device.adapterInfo.vendor} ${device.adapterInfo.architecture} ${device.adapterInfo.description}`.trim() : '',
            plans: seen.size, replays: s.replays, dispatches: at + 1, ...copies, singlePass: s.single !== false, passesPerSubmit: cap,
            floorMs: median(floor.map(r => r.ms)), hostMs: median(floor.map(r => r.host)), splitMs: median(split.map(r => r.ms)), aloneMs: median(alone),
            timedMs: median(runs.map(r => r.totalMs)), quantized: unrounded === 0, stepOf65us: offStep === 0, unknownBindings: unknown,
            rows: table.map(r => ({ ...r, ms: +r.ms.toFixed(4), usEach: +(1000 * r.ms / r.count).toFixed(1), largestMB: +r.largestMB.toFixed(3), gbPerS: r.ms > 0 ? +(r.largestMB * r.count / r.ms).toFixed(1) : null })),
        };
    };
})();
