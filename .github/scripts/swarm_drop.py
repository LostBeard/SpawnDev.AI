import concurrent.futures as cf, os, pathlib, re, subprocess, time
OUT = pathlib.Path("drop"); OUT.mkdir(exist_ok=True); EXE = pathlib.Path("SpawnDev.AI.Hive.Gate/bin/Release/net10.0/SpawnDev.AI.Hive.Gate" + (".exe" if os.name == "nt" else "")).resolve()
def one(a):
    log, i = a; env = dict(os.environ); start = time.time()
    if log: env["TRANSPORT_LOG"] = str((OUT / f"transport-{i}.log").resolve())
    p = subprocess.run([str(EXE), "hive-swarm-unit"], capture_output=True, timeout=300, env=env); text = p.stdout.decode("utf-8", "replace")
    if p.returncode: (OUT / f"said-{'log' if log else 'plain'}-{i}.txt").write_text(text, encoding="utf-8")
    return p.returncode, round(time.time() - start), re.findall(r"^TEST: (.*)\\|FAIL", text, re.M)
for log in (False, True):
    with cf.ThreadPoolExecutor(3) as pool: r = list(pool.map(one, [(log, i) for i in range(90)]))
    print(f"RESULTS transport log {log}: {sum(x[0] != 0 for x in r)} of {len(r)} runs failed; seconds {sorted(x[1] for x in r)[-12:]}", flush=True)
    for i, x in enumerate(r):
        if x[0]: print("   run", i, x)
