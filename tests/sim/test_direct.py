"""v0.6.6 route test: direct (Tailscale) by default, automatic relay fallback.

Runs the real helper (helper/harkdesktop.py) as a subprocess against a fake
relay and a fake direct PC endpoint (stdlib only). Checks:
  1. auto-discovery: helper asks the PC (direct_info over the relay) and then
     sends commands over the direct route
  2. direct down: falls back to the relay, and the next helper process skips
     the dead direct route at once (cached down state)
  3. direct slow on a read-only command: gives up after the direct timeout
     and gets the answer over the relay
  4. direct reply lost AFTER a write ran: relay with the same _rid, the write
     runs exactly once
Prints a JSON report; exit code = number of failed checks.
"""
import json, os, subprocess, sys, tempfile, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HELPER = os.path.join(os.path.dirname(__file__), "..", "..", "helper", "harkdesktop.py")
RELAY_TOKEN, DIRECT_TOKEN = "relay-tok", "direct-tok"


class FakePc:
    def __init__(self):
        self.lock = threading.Lock()
        self.rids = {}
        self.taps = 0
        self.direct_mode = "ok"  # ok | slow | drop_after_exec
        self.direct_url = None
        self.calls = {"direct": [], "relay": []}

    def run(self, body, route):
        cmd, args = body.get("cmd"), body.get("args") or {}
        self.calls[route].append(cmd)
        if cmd == "direct_info":
            return {"mode": "auto", "listening": True, "url": self.direct_url, "token": DIRECT_TOKEN, "tailscale": "up"}
        if cmd == "outcome":
            with self.lock:
                e = self.rids.get(args.get("rid"))
            return {"outcome": "sent", "result": e} if e else {"outcome": "not_sent"}
        if cmd == "screenshot":
            return {"format": "jpeg", "width": 10, "height": 10, "route_seen": args.get("_route")}
        if cmd == "tap":
            rid = args.get("_rid")
            with self.lock:
                if rid in self.rids:
                    return {"duplicate": True, "outcome": "sent", "result": self.rids[rid]}
                self.taps += 1
                res = {"verified": True, "tap_no": self.taps, "route_seen": args.get("_route")}
                self.rids[rid] = res
            return res
        return {"echo": cmd}


PC = FakePc()


def make_handler(route, token):
    class H(BaseHTTPRequestHandler):
        def log_message(self, *a):
            pass

        def _send(self, code, obj):
            raw = json.dumps(obj).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def do_GET(self):
            if self.headers.get("Authorization") != f"Bearer {token}":
                return self._send(401, {"ok": False})
            self._send(200, {"ok": True, "features": []})

        def do_POST(self):
            if self.headers.get("Authorization") != f"Bearer {token}":
                return self._send(401, {"ok": False, "error": "token"})
            body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
            if route == "direct" and PC.direct_mode == "slow" and body.get("cmd") == "screenshot":
                time.sleep(6)
            res = PC.run(body, route)
            if route == "direct" and PC.direct_mode == "drop_after_exec" and body.get("cmd") == "tap":
                self.close_connection = True
                self.connection.shutdown(2)  # reply lost after the write ran
                return
            self._send(200, {"ok": True, "result": res})
    return H


def serve(route, token):
    srv = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(route, token))
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    return srv


def helper(home, *argv):
    env = {k: v for k, v in os.environ.items() if "PROXY" not in k.upper()}
    env.update(HARKDESKTOP_RELAY=RELAY_URL, HARKDESKTOP_TOKEN=RELAY_TOKEN, HARKDESKTOP_HOME=home,
               HARKDESKTOP_DIRECT_TIMEOUT="3", HARKDESKTOP_RELAY_PIECES="off")
    env.pop("HARKDESKTOP_DIRECT", None)
    t = time.time()
    p = subprocess.run([sys.executable, HELPER, *argv], capture_output=True, text=True, env=env, timeout=90)
    return p.returncode, p.stdout, p.stderr, round(time.time() - t, 2)


relay = serve("relay", RELAY_TOKEN)
direct = serve("direct", DIRECT_TOKEN)
RELAY_URL = f"http://127.0.0.1:{relay.server_address[1]}"
PC.direct_url = f"http://127.0.0.1:{direct.server_address[1]}"
home = tempfile.mkdtemp()
checks = []


def check(name, ok, detail):
    checks.append({"test": name, "status": "pass" if ok else "fail", "detail": detail})


# 1. auto-discovery + direct used
code, out, err, secs = helper(home, "cmd", "pc1", "screenshot", "{}")
res = json.loads(out) if code == 0 else {}
check("auto-discovery then direct route", code == 0 and res.get("route_seen") == "direct"
      and PC.calls["relay"] == ["direct_info"] and "screenshot" in PC.calls["direct"],
      f"exit={code} {secs}s relay calls={PC.calls['relay']} direct calls={PC.calls['direct']}")

# 2. direct down -> relay; next process skips direct immediately
direct.shutdown(); direct.server_close()
code, out, err, secs = helper(home, "cmd", "pc1", "screenshot", "{}")
res = json.loads(out) if code == 0 else {}
code2, out2, _, secs2 = helper(home, "cmd", "pc1", "screenshot", "{}")
res2 = json.loads(out2) if code2 == 0 else {}
check("direct down -> relay fallback, then skipped (cached)", code == 0 and res.get("route_seen") == "relay"
      and code2 == 0 and res2.get("route_seen") == "relay" and secs2 < 2.5,
      f"first {secs}s route={res.get('route_seen')}, next process {secs2}s route={res2.get('route_seen')}; stderr: {err.strip()[:120]}")

# 3. slow direct read -> relay after the direct timeout (3 s here)
direct = serve("direct", DIRECT_TOKEN)
PC.direct_url = f"http://127.0.0.1:{direct.server_address[1]}"
home3 = tempfile.mkdtemp()
PC.direct_mode = "slow"
code, out, err, secs = helper(home3, "cmd", "pc1", "screenshot", "{}")
res = json.loads(out) if code == 0 else {}
check("slow direct read-only -> relay answer", code == 0 and res.get("route_seen") == "relay" and secs < 6,
      f"exit={code}, {secs}s, route={res.get('route_seen')}")

# 4. direct reply lost after a write ran -> relay with same rid, runs once
home4 = tempfile.mkdtemp()
PC.direct_mode = "drop_after_exec"
before = PC.taps
code, out, err, secs = helper(home4, "cmd", "pc1", "tap", '{"text":"Settings"}')
res = json.loads(out) if code == 0 else {}
check("write reply lost on direct -> same rid via relay, executed exactly once",
      code == 0 and PC.taps == before + 1 and res.get("tap_no") == PC.taps,
      f"exit={code}, taps {before}->{PC.taps}, result={res}, stderr: {err.strip()[:160]}")

fails = sum(c["status"] == "fail" for c in checks)
print(json.dumps({"failures": fails, "checks": checks}, indent=2))
sys.exit(fails)
