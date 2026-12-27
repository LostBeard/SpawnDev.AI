"""run_tests.py [--models]: the tests of SpawnDev.AI that need no GPU, four at a time; --models: also those with real models on the processor, one after another.
Run it in the folder of the repository after building the projects in Release. Output of each test: ci-logs/<test>.log. Exit code 1 when a test fails."""
import concurrent.futures as cf, os, pathlib, re, subprocess, sys, time

LOGS = pathlib.Path("ci-logs"); LOGS.mkdir(exist_ok=True); (LOGS / "pictures").mkdir(exist_ok=True)
HOST, GATE, EXE = "SpawnDev.AI.ServerHost", "SpawnDev.AI.Hive.Gate", ".exe" if os.name == "nt" else ""
QUICK = [(HOST, "install-test"), (HOST, "hive-unit"), (HOST, "hive-transport-unit"), (HOST, "resume-unit"), (HOST, "split-model-test"), (HOST, "hugging-face-test"), (HOST, "ollama-registry-test"), (HOST, "picture-test toy cpu"),
         (HOST, "picture-test files"), (HOST, "train-test data"), (HOST, "train-test toy cpu"), (HOST, "mesh-test none cpu"), (HOST, "video-test none cpu"), (HOST, "local-models-test"), (GATE, "hive-swarm-unit"), (GATE, "hive-failover-unit"), (GATE, "hive-m2-unit"), (GATE, "hive-browser-unit")]
MODELS = [(HOST, "embedding-test cpu"), (HOST, "speech-pull-test cpu")]


def run(test, limit):
    project, args = test; start = time.time(); log = LOGS / (args.replace(" ", "-") + ".log")
    program = pathlib.Path(project, "bin/Release/net10.0", project + EXE).resolve()
    with log.open("w", encoding="utf-8", errors="replace") as out:
        try: code = subprocess.run([str(program), *args.split()], stdout=out, stderr=subprocess.STDOUT, timeout=limit).returncode
        except subprocess.TimeoutExpired: code = "TIME LIMIT"
    text = log.read_text(encoding="utf-8", errors="replace")
    passed = len(re.findall(r"\|\s*PASS\b|^\s*PASS\b|\[PASS\]", text, re.M)); failed = re.findall(r"^.*(?:\|\s*FAIL\b|^\s*FAIL\b|\[FAIL\]).*$", text, re.M)
    good = code == 0 and not failed and passed > 0     # a test that says nothing has tested nothing
    lines = [f"{'ok    ' if good else 'FAILED'} {args:24} exit {code}, {passed} passed, {len(failed)} failed, {time.time() - start:.0f} s"]
    lines += ["      " + l.strip()[:400] for l in failed[:8]]
    if not good and not failed: lines += ["      " + l[:300] for l in text.strip().split("\n")[-20:]]
    print("\n".join(lines), flush=True)
    return good


with cf.ThreadPoolExecutor(4) as pool: results = list(pool.map(lambda t: run(t, 600), QUICK))
if "--models" in sys.argv: results += [run(t, 900) for t in MODELS]
print(f"RESULTS: {sum(results)} of {len(results)} tests passed")
sys.exit(not all(results))
