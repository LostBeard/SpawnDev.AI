# smollm2:360m-instruct-q8_0 (386 MB, Apache 2.0) into $OLLAMA_MODELS, as Ollama keeps it
import hashlib, json, os, pathlib, urllib.request
R, M, T = "https://registry.ollama.ai/v2/library/", "smollm2", "360m-instruct-q8_0"; root = pathlib.Path(os.environ["OLLAMA_MODELS"]); blobs = root / "blobs"; blobs.mkdir(parents=True, exist_ok=True)
raw = urllib.request.urlopen(urllib.request.Request(f"{R}{M}/manifests/{T}", headers={"Accept": "application/vnd.docker.distribution.manifest.v2+json"}), timeout=60).read(); m = json.loads(raw)
for b in [m["config"], *m["layers"]]:
    h = hashlib.sha256()
    with urllib.request.urlopen(f"{R}{M}/blobs/{b['digest']}", timeout=60) as r, open(blobs / b["digest"].replace(":", "-"), "wb") as f:
        while d := r.read(1 << 20): h.update(d); f.write(d)
    assert "sha256:" + h.hexdigest() == b["digest"], b
p = root / "manifests/registry.ollama.ai/library" / M / T; p.parent.mkdir(parents=True); p.write_bytes(raw); print("there:", sum(x.stat().st_size for x in blobs.iterdir()), "bytes")
