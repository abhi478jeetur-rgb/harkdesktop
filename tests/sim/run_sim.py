"""Relay chunk-drop + 5-agent parallel simulation.

Asli helper (helper/harkdesktop.py) + asli PC transport code (FakePc: app/Core
ka RelayClient/Pipeline/BigStore/Outcomes/Lease) + nakli relay jo jawab
1,369 B ke gunaank par girata hai. Chalao:
  python3 tests/sim/run_sim.py --fakepc <FakePc.dll> [--relay-pieces] [--drop 0.5]
Nateeja JSON stdout par; exit 0 = sab pass.
"""
import argparse, base64, hashlib, json, os, subprocess, sys, threading, time, urllib.request, http.client

os.environ["NO_PROXY"] = os.environ["no_proxy"] = "127.0.0.1,localhost"
HERE = os.path.dirname(os.path.abspath(__file__))
HELPER = os.path.join(HERE, "..", "..", "helper", "harkdesktop.py")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--fakepc", required=True)
    ap.add_argument("--relay-pieces", action="store_true")
    ap.add_argument("--drop", type=float, default=0.5)
    ap.add_argument("--write-loss", type=float, default=0.2)
    ap.add_argument("--port", type=int, default=8787)
    ap.add_argument("--agents", type=int, default=5)
    a = ap.parse_args()
    base = f"http://127.0.0.1:{a.port}"
    env = dict(os.environ, PORT=str(a.port), DROP_P=str(a.drop), WRITE_LOSS_P=str(a.write_loss),
               RELAY_PIECES="1" if a.relay_pieces else "0")
    relay = subprocess.Popen([sys.executable, os.path.join(HERE, "fake_relay.py")], env=env)
    stopf = os.path.join(os.environ.get("TMPDIR", "/tmp"), "fakepc.stop")
    if os.path.exists(stopf): os.remove(stopf)
    pc = subprocess.Popen(["dotnet", a.fakepc, base], stdout=subprocess.PIPE, text=True)
    report = {"mode": "relay-pieces" if a.relay_pieces else "pc-pieces", "drop_p": a.drop,
              "write_loss_p": a.write_loss, "agents": a.agents}
    hel_env = dict(os.environ, HARKDESKTOP_RELAY=base, HARKDESKTOP_TOKEN="t")
    try:
        # PC jude tab tak
        for _ in range(100):
            try:
                body = json.dumps({"device": "fakepc", "cmd": "status", "args": {}}).encode()
                r = urllib.request.urlopen(urllib.request.Request(base + "/command", body, {"Content-Type": "application/json"}), timeout=3)
                if json.load(r).get("ok"): break
            except Exception:
                time.sleep(0.2)
        # PEHLE (v0.5 jaisa): bada jawab seedha, bina tukdon ke
        before = {"tries": 0, "broken": 0}
        for i in range(20):
            before["tries"] += 1
            body = json.dumps({"device": "fakepc", "cmd": "screenshot", "args": {"size": 19288}}).encode()
            try:
                r = urllib.request.urlopen(urllib.request.Request(base + "/command", body, {"Content-Type": "application/json"}), timeout=20)
                json.loads(r.read())
            except (http.client.HTTPException, ConnectionError, ValueError, OSError):
                before["broken"] += 1
        report["before_direct_19kb"] = before

        results = {"ok": 0, "fail": 0, "errors": [], "shots": 0, "bytes": 0}
        lock = threading.Lock()

        def h(agent, *args):
            e = dict(hel_env, HARKDESKTOP_AGENT=agent)
            p = subprocess.run([sys.executable, HELPER, *args], env=e, capture_output=True, text=True, timeout=180)
            return p.returncode, p.stdout, p.stderr

        def agent_work(n):
            agent = f"Agent{n}"
            def ok(cond, what, err=""):
                with lock:
                    if cond: results["ok"] += 1
                    else:
                        results["fail"] += 1
                        results["errors"].append(f"{agent} {what}: {err[-300:]}")
            for size in (19288, 33000, 62000, 250000):
                rc, out, err = h(agent, "cmd", "fakepc", "screenshot", json.dumps({"size": size}))
                good = False
                if rc == 0:
                    r = json.loads(out)
                    raw = base64.b64decode(r["base64"])
                    good = len(raw) == size and hashlib.sha256(raw).hexdigest() == r["sha256"]
                    with lock: results["shots"] += 1; results["bytes"] += len(raw)
                ok(good, f"screenshot {size}", err)
            rc, out, err = h(agent, "cmd", "fakepc", "screen", json.dumps({"lines": 300}))
            ok(rc == 0 and len(json.loads(out)["lines"]) == 300, "screen 300 lines", err)
            for i in range(3):
                rc, out, err = h(agent, "cmd", "fakepc", "shell", json.dumps({"command": f"{agent}-shell-{i}", "size": 16000, "window": f"win-{agent}"}))
                ok(rc == 0 and len(json.loads(out)["stdout"]) == 16000, f"shell {i}", err)
            for i in range(2):
                rc, out, err = h(agent, "cmd", "fakepc", "type", json.dumps({"text": f"{agent}-type-{i}", "window": f"win-{agent}", "size": 10}))
                ok(rc == 0, f"type {i}", err)
            steps = [{"cmd": "screen", "args": {"lines": 80}}, {"cmd": "shell", "args": {"command": f"{agent}-batch", "size": 4000, "window": f"win-{agent}"}}]
            rc, out, err = h(agent, "cmd", "fakepc", "batch", json.dumps({"steps": steps}))
            good = False
            if rc == 0:
                rr = json.loads(out)["results"]
                good = len(rr[0]["result"]["lines"]) == 80 and len(rr[1]["result"]["stdout"]) == 4000
            ok(good, "batch full results", err)

        t0 = time.time()
        threads = [threading.Thread(target=agent_work, args=(i,)) for i in range(a.agents)]
        for t in threads: t.start()
        for t in threads: t.join()
        report["parallel_seconds"] = round(time.time() - t0, 1)

        # Har likhne wala kaam THEEK ek baar (na dohra, na chhoota)
        rc, out, err = h("Checker", "cmd", "fakepc", "doc")
        lines = json.loads(out)["lines"] if rc == 0 else []
        dup = {}
        for l in lines:
            dup[l] = dup.get(l, 0) + 1
        expected = set()
        for n in range(a.agents):
            ag = f"Agent{n}"
            expected |= {f"{ag}|shell|{ag}-shell-{i}" for i in range(3)} | {f"{ag}|type|{ag}-type-{i}" for i in range(2)} | {f"{ag}|shell|{ag}-batch"}
        report["writes_expected"] = len(expected)
        report["writes_done_once"] = sum(1 for e in expected if dup.get(e) == 1)
        report["writes_duplicated"] = sum(1 for v in dup.values() if v > 1)
        report["writes_missing"] = sum(1 for e in expected if e not in dup)

        # Lease: A ek window par lamba likh raha, B usi par likhe = saaf mana
        holder = threading.Thread(target=lambda: h("LeaseA", "cmd", "fakepc", "shell", json.dumps({"command": "hold", "window": "shared", "delay_ms": 3000, "size": 10})))
        h("LeaseA", "cmd", "fakepc", "shell", json.dumps({"command": "claim", "window": "shared", "size": 10}))
        holder.start(); time.sleep(0.5)
        rc, out, err = h("LeaseB", "cmd", "fakepc", "type", json.dumps({"text": "x", "window": "shared"}))
        holder.join()
        report["lease_busy_clear_error"] = rc != 0 and "lease dusre ke paas hai" in err

        report["results"] = results
        report["relay_stats"] = json.load(urllib.request.urlopen(base + "/stats"))
    finally:
        open(stopf, "w").close()
        try:
            out, _ = pc.communicate(timeout=10)
            report["fakepc_max_parallel_commands"] = int(next((l.split()[1] for l in out.splitlines() if l.startswith("max_parallel")), "0"))
        except Exception:
            pc.kill()
        relay.terminate()
    passed = (results["fail"] == 0 and report["writes_done_once"] == report["writes_expected"]
              and report["writes_duplicated"] == 0 and report["lease_busy_clear_error"])
    report["PASS"] = passed
    print(json.dumps(report, indent=2))
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
