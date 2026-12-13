#!/usr/bin/env python3
"""HarkDesktop helper — relay se Windows PC ko command bhejta hai.

HarkPhone ka judwaan hai: relay wahi hai (ek hi relay phone aur PC dono
sambhalta hai, har device ke saath kind: phone/desktop aata hai).

Config env se:
  HARKDESKTOP_RELAY   relay ka https URL, jaise https://harkphone-relay.<account>.workers.dev
  HARKDESKTOP_TOKEN   relay ka ADMIN_TOKEN (wahi jo wrangler secret me diya tha)
  Dono na hon to HARKPHONE_RELAY / HARKPHONE_TOKEN par gir jata hai,
  taaki ek hi relay wala setup bina dohari config ke chale.

Commands:
  devices [--all]                  jude PC (sirf desktop; --all par phone bhi)
  claim <code>                     PC par dikha 6-ank jodi-code pakka karo
  unpair <pc>                      jodi todo
  screen <pc> [--window <title> | --process <naam>]
                                   window ka dhacha (@e12 ref wali lines);
                                   naam do to background window, bina focus chhine
  tap <pc> @e12                    ref se click
  tap <pc> --text "Save"           label se click
  tap <pc> <x> <y>                 coordinate se click (aakhri raasta)
  type <pc> [--ref @e3] [--append] <text...>
  key <pc> ctrl+s                  key combo (enter, esc, alt+tab, ctrl+shift+t...)
  scroll <pc> [up|down] [--ref @e3]
  screenshot <pc> <outfile> [--window <title> | --process <naam>]
                                   JPEG tasveer file me (800px, tukdon me + sha256 jaanch)
  open <pc> [--background] <app-naam...>
                                   naam se app kholo (path do to path se);
                                   --background = focus chhine bina kholne ki koshish
  ls <pc> [path]                   folder ki suchi
  shell <pc> <command...> [--cmd] [--timeout ms]
                                   PowerShell (default) ya cmd; PC par
                                   shell toggle band ho to error aayega
  wait <pc> --text "..." | --gone "..." | --window "..." [--timeout ms]
  batch <pc> '<json steps>' | batch <pc> @steps.json
  map <pc> [--window <title> | --process <naam>] [--no-ocr]
                                   teesra raasta: app dhacha na de to PC par hi
                                   screen nichod kar text-naksha (@o/@w ref),
                                   tasveer nahi. screen khaali ho to apne aap aata hai
  board <pc> [--note "..."]        saare agent ki haalat (kaun, kis window, kya) +
                                   saajha note; takraav se pehle dekho
  windows <pc>                     khuli windowon ki suchi
  focus <pc> <title...> | focus <pc> --process <naam>
  status <pc>                      PC ki haalat (window, shell toggle, aadi)
  plan <pc> [--goal ..] [--doing ..] [--not-doing ..] [--next ..] [--using ..] [--clear]
                                   Live panel par agent ki soch dikhao
  ask <pc> "<sawaal>"              malik se panel par Haan/Na poochho
  outcome <pc> <rid>               likhne wale command ka nateeja: sent/running/failed/not_sent
  put <pc> <local-file> [pc-path]  file PC par bhejo (resume, Downloads/HarkDesktop default)
  get <pc> <pc-file> <local-file>  PC se file lao (resume)
  route save <pc> <naam> @steps.json | route run <pc> <naam> [--confirm] | route list <pc>
                                   safal raasta yaad rakho, dobara chalao
  cmd <pc> <cmd> [json-args]       koi bhi desktop command seedha

Outcome pakka: har likhne wale command (tap/type/key/shell/open/batch...)
ke saath helper ek _rid bhejta hai. Judav toote to helper dobara NAHI
bhejta — "outcome" se poochh kar batata hai: sent / not_sent / unknown.

Screen jawab: {window, process, lines: ["@e12 [button] \\"Save\\" tap"],
diff: {added, removed}, settled}. Har action ke jawab me settled flag +
screen diff aata hai, isliye alag se screen maangne ka chakkkar nahi.
Ref purani screen ka ho to error ke saath taaza screen/candidates aate
hain — andha click kabhi nahi hota.

Batch steps jaise:
  [{"cmd":"open_app","args":{"name":"Notepad"}},
   {"cmd":"wait_for","args":{"text":"Untitled","timeout_ms":10000}},
   {"cmd":"type","args":{"text":"hello"}},
   {"cmd":"key","args":{"keys":"ctrl+s"}}]
Step par if_text / if_not_text (shart) aur on_error ("stop"|"continue")
bhi de sakte ho.

<pc> PC ka naam ya device_id, dono chalega.
Sirf Python stdlib istemal hota hai.
Exit code: 0 theek, 1 galti, 2 istemal/config ki galti,
3 wait/batch ka ummeed wala natija nahi mila.
"""

import base64
import hashlib
import uuid
import http.client
import json
import os
import sys
import time
import urllib.error
import urllib.request

USAGE = __doc__.strip()


def fail(message, code=1):
    print(f"galti: {message}", file=sys.stderr)
    raise SystemExit(code)


def config():
    relay = (
        os.environ.get("HARKDESKTOP_RELAY", "").strip()
        or os.environ.get("HARKPHONE_RELAY", "").strip()
    ).rstrip("/")
    token = (
        os.environ.get("HARKDESKTOP_TOKEN", "").strip()
        or os.environ.get("HARKPHONE_TOKEN", "").strip()
    )
    if not relay:
        fail(
            "HARKDESKTOP_RELAY env set karo (relay ka https URL); "
            "HARKPHONE_RELAY bhi chalega",
            2,
        )
    if not token:
        fail(
            "HARKDESKTOP_TOKEN env set karo (relay ka ADMIN_TOKEN); "
            "HARKPHONE_TOKEN bhi chalega",
            2,
        )
    if relay.startswith("http://") and not (
        relay.startswith("http://localhost") or relay.startswith("http://127.0.0.1")
    ):
        print(
            "chetaavni: relay http par hai, token khule me jayega — https istemal karo",
            file=sys.stderr,
        )
    return relay, token


class TransportError(Exception):
    """Relay se judav beech me toota — jawab aaya hi nahi."""


def request(method, path, body=None, timeout_s=45, retries=0):
    attempt = 0
    while True:
        try:
            return _request_once(method, path, body, timeout_s)
        except TransportError as e:
            if attempt >= retries:
                fail(str(e))
            attempt += 1
            print(
                f"judav toota, dobara koshish {attempt}/{retries}...",
                file=sys.stderr,
            )
            time.sleep(0.6 * attempt)


def _request_once(method, path, body=None, timeout_s=45):
    relay, token = config()
    data = None
    headers = {"Authorization": f"Bearer {token}", "User-Agent": "HarkDesktopHelper/0.5.0"}
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(relay + path, data=data, headers=headers, method=method)
    try:
        # Relay command ka jawab timeout_ms tak rokta hai, isliye thoda zyada.
        with urllib.request.urlopen(req, timeout=timeout_s) as resp:
            raw = resp.read().decode("utf-8", "replace")
            return resp.status, _parse_json(raw, resp.status)
    except urllib.error.HTTPError as e:
        try:
            raw = e.read().decode("utf-8", "replace")
        except (http.client.RemoteDisconnected, http.client.IncompleteRead,
                ConnectionResetError, BrokenPipeError) as cut:
            raise TransportError(f"relay ka jawab beech me toota: {cut}")
        return e.code, _parse_json(raw, e.code, fallback_error=e.reason)
    except (http.client.RemoteDisconnected, http.client.IncompleteRead,
            ConnectionResetError, BrokenPipeError) as e:
        raise TransportError(f"relay ka jawab beech me toota: {e}")
    except urllib.error.URLError as e:
        raise TransportError(f"relay tak nahi pahunche ({relay}): {e.reason}")
    except TimeoutError:
        fail("relay ne samay par jawab nahi diya")


def _parse_json(raw, status, fallback_error=None):
    try:
        data = json.loads(raw) if raw.strip() else {}
    except json.JSONDecodeError:
        data = {"ok": False, "error": raw.strip() or fallback_error or f"HTTP {status}"}
    return data if isinstance(data, dict) else {"ok": True, "result": data}


def ensure_ok(status, data):
    if not data.get("ok"):
        message = data.get("error") or f"relay ne HTTP {status} diya"
        # PC ke error ke saath taaza screen/candidates aaye hon to woh bhi dikhao.
        if isinstance(data.get("result"), (dict, list)):
            print(
                json.dumps(data["result"], ensure_ascii=False, indent=2),
                file=sys.stderr,
            )
        hint = ""
        text = str(message).lower()
        if "shell" in text and ("band" in text or "disabled" in text or "off" in text):
            hint = (
                "\nPC par shell toggle band hai — user khud tray app se chalu kare, "
                "tabhi shell chalega."
            )
        fail(f"{message} (HTTP {status}){hint}")
    return data


def print_json(value):
    print(json.dumps(value, ensure_ascii=False, indent=2))


# Sirf padhne wale command dobara bhejne par nuksaan nahi hota.
# type/shell/click/key dohra bhejne se dohra kaam ho sakta hai — kabhi nahi.
READ_ONLY_CMDS = {"screen", "windows", "status", "screenshot", "list_files"}


READ_ONLY_CMDS |= {"screenshot_chunk", "outcome", "wait_for", "plan", "file_info", "map", "piece", "board"}
AGENT = os.environ.get("HARKDESKTOP_AGENT", "Hark")


def fetch_big(device, env):
    """PC par rakha bada jawab chhote tukdon me kheencho. Har tukda alag
    request (padhna, dobara surakshit). Toote to wahi tukda chhota karke
    dobara; chale to agla thoda bada. Aakhir me sha256 + gunzip."""
    total = int(env["bytes"])
    buf = bytearray()
    size, fails = 6144, 0
    while len(buf) < total:
        body = {"device": device, "cmd": "piece",
                "args": {"id": env["_big"], "offset": len(buf), "len": size}}
        try:
            status, data = _request_once("POST", "/command", body, 30)
        except TransportError:
            fails += 1
            if fails > 12:
                fail(f"bada jawab {len(buf)}/{total} byte par atka — 12 tukde-koshish fail")
            size = max(512, size // 2)
            time.sleep(0.3)
            continue
        ensure_ok(status, data)
        part = base64.b64decode(data["result"]["b64"], validate=True)
        if int(data["result"]["offset"]) != len(buf) or not part:
            fail("tukde ka offset mel nahi khaya")
        buf += part
        size = min(16384, int(size * 1.5))
    if hashlib.sha256(bytes(buf)).hexdigest() != env["sha256"]:
        fail("bada jawab jodne par sha256 nahi mila — command dobara padho")
    import gzip
    return json.loads(gzip.decompress(bytes(buf)).decode("utf-8"))


def _unwrap(device, res):
    if isinstance(res, dict) and res.get("_big") and "sha256" in res:
        return fetch_big(device, res)
    return res


def send_command(device, cmd, args, timeout_ms=None):
    return _unwrap(device, _send_command(device, cmd, args, timeout_ms))


def _send_command(device, cmd, args, timeout_ms=None):
    args = dict(args or {})
    args.setdefault("_agent", AGENT)
    args.setdefault("_pieces", True)
    write = cmd not in READ_ONLY_CMDS and cmd not in ("status", "ask")
    rid = None
    if write:
        rid = args.setdefault("_rid", uuid.uuid4().hex[:20])
    body = {"device": device, "cmd": cmd, "args": args}
    timeout_s = 45
    if timeout_ms:
        body["timeout_ms"] = int(timeout_ms)
        timeout_s = int(timeout_ms) / 1000 + 15
    if not write:
        status, data = request("POST", "/command", body, timeout_s=timeout_s,
                               retries=2 if cmd in READ_ONLY_CMDS else 0)
        ensure_ok(status, data)
        return data.get("result")
    # Likhne wala: kabhi andha dobara nahi. Judav toote to PC se poochho.
    try:
        status, data = _request_once("POST", "/command", body, timeout_s)
    except TransportError as e:
        print(f"judav toota ({e}) — PC se poochh raha hoon ki command chala ya nahi...",
              file=sys.stderr)
        verdict = check_outcome(device, rid)
        print_json(verdict)
        raise SystemExit(4 if verdict.get("outcome") == "unknown" else 1)
    ensure_ok(status, data)
    return data.get("result")


def check_outcome(device, rid):
    for attempt in range(4):
        try:
            status, data = _request_once(
                "POST", "/command",
                {"device": device, "cmd": "outcome", "args": {"rid": rid}}, 30)
            if data.get("ok"):
                res = data.get("result") or {}
                if res.get("outcome") != "running":
                    return res
        except TransportError:
            pass
        time.sleep(1.5 * (attempt + 1))
    return {"rid": rid, "outcome": "unknown",
            "note": "PC se pakka jawab nahi mila — dobara mat bhejo, pehle screen dekho"}


def need(args, count, usage):
    if len(args) < count:
        fail(f"istemal: harkdesktop.py {usage}", 2)


def parse_timeout(value, flag="--timeout"):
    try:
        timeout_ms = int(value)
    except (TypeError, ValueError):
        fail(f"{flag} ke baad ms me ank chahiye, mila: {value!r}", 2)
    if timeout_ms <= 0:
        fail(f"{flag} 0 se bada hona chahiye", 2)
    return timeout_ms


# ---------------------------------------------------------------------------
# Jodi / suchi
# ---------------------------------------------------------------------------

def cmd_devices(args):
    show_all = "--all" in args
    unknown = [a for a in args if a != "--all"]
    if unknown:
        fail(f"devices ka anjaan hissa: {' '.join(unknown)}", 2)
    status, data = request("GET", "/devices", retries=2)
    ensure_ok(status, data)
    devices = data.get("devices", [])
    shown = [d for d in devices if show_all or d.get("kind") == "desktop"]
    hidden = len(devices) - len(shown)
    if not shown:
        print("koi paired PC nahi hai" if not show_all else "koi paired device nahi hai")
    for d in shown:
        state = "ONLINE " if d.get("online") else "offline"
        kind = f"  kind={d.get('kind')}" if show_all else ""
        os_text = d.get("os") or "-"
        print(
            f"{state}  {d.get('name')}  id={d.get('device_id')}{kind}  "
            f"os={os_text}  aakhri baar={d.get('last_seen') or '-'}"
        )
    if hidden:
        print(f"({hidden} phone chhupaye hain — sab dekhne ke liye devices --all)")
    for p in data.get("pending", []):
        # Pending me kind na ho to dikha do: jodi ke intezaar wala PC chhupna
        # nahi chahiye.
        if not show_all and p.get("kind") not in (None, "desktop"):
            continue
        print(
            f"PENDING  {p.get('name')}  id={p.get('device_id')}  "
            f"kind={p.get('kind') or '?'}  "
            f"code {p.get('expires_at')} tak valid hai"
        )


def cmd_claim(args):
    need(args, 1, "claim <code>")
    code = args[0].strip()
    if len(code) != 6 or not code.isdigit():
        fail("code 6 ank ka hona chahiye", 2)
    status, data = request("POST", "/pair/claim", {"code": code})
    ensure_ok(status, data)
    kind = data.get("kind")
    kind_text = f", kind={kind}" if kind else ""
    print(f"jud gaya: {data.get('name')} (id={data.get('device_id')}{kind_text})")
    if kind and kind != "desktop":
        print(
            "chetaavni: ye desktop nahi hai — phone ke liye harkphone.py istemal karo",
            file=sys.stderr,
        )


def cmd_unpair(args):
    need(args, 1, "unpair <pc>")
    status, data = request("POST", "/unpair", {"device": args[0]})
    ensure_ok(status, data)
    print(f"jodi tod di: {data.get('name')} (id={data.get('device_id')})")


# ---------------------------------------------------------------------------
# Screen / click / type / key / scroll
# ---------------------------------------------------------------------------

def extract_target(args):
    """--window <title> / --process <naam> / --allow-foreground nikalo.

    Baaki args wapas; target dict command args me mil jata hai.
    """
    target = {}
    rest = []
    i = 0
    while i < len(args):
        flag = args[i]
        if flag in ("--window", "--process") and i + 1 < len(args):
            target[flag[2:]] = args[i + 1]
            i += 2
        elif flag == "--allow-foreground":
            target["allow_foreground"] = True
            i += 1
        else:
            rest.append(flag)
            i += 1
    return target, rest

def cmd_screen(args):
    need(args, 1, "screen <pc> [--window <title> | --process <naam>]")
    target, rest = extract_target(args[1:])
    if rest:
        fail(f"screen ka anjaan hissa: {' '.join(rest)}", 2)
    print_json(send_command(args[0], "screen", target))


def cmd_tap(args):
    need(args, 2, 'tap <pc> @e12 | tap <pc> --text "Save" | tap <pc> <x> <y>')
    device = args[0]
    target, rest = extract_target(args[1:])
    if not rest:
        fail('tap ke liye @e12, --text "Save", ya x y chahiye', 2)
    if rest[0] == "--text":
        need(rest, 2, 'tap <pc> --text "Save"')
        print_json(send_command(device, "tap",
                                {**target, "text": " ".join(rest[1:])}))
        return
    if rest[0].startswith("@") or (rest[0].startswith("e") and rest[0][1:].isdigit()):
        ref = rest[0] if rest[0].startswith("@") else "@" + rest[0]
        print_json(send_command(device, "tap", {**target, "ref": ref}))
        return
    need(rest, 2, "tap <pc> <x> <y>")
    try:
        x, y = int(rest[0]), int(rest[1])
    except ValueError:
        fail("tap ke liye @e12 jaisa ref, --text, ya x y ank chahiye", 2)
    print_json(send_command(device, "tap", {**target, "x": x, "y": y}))


def cmd_type(args):
    need(args, 2, "type <pc> [--ref @e3] [--append] <text...>")
    device = args[0]
    target, rest = extract_target(list(args[1:]))
    type_args = dict(target)
    while rest:
        if rest[0] == "--ref":
            need(rest, 2, "type <pc> --ref @e3 <text...>")
            ref = rest[1]
            type_args["ref"] = ref if ref.startswith("@") else "@" + ref
            rest = rest[2:]
        elif rest[0] == "--append":
            type_args["append"] = True
            rest = rest[1:]
        elif rest[0] == "--":
            rest = rest[1:]
            break
        else:
            break
    if not rest:
        fail("type ke liye text chahiye", 2)
    type_args["text"] = " ".join(rest)
    print_json(send_command(device, "type", type_args))


def cmd_key(args):
    need(args, 2, "key <pc> ctrl+s")
    target, rest = extract_target(args[1:])
    keys = " ".join(rest).strip()
    if not keys:
        fail("key ke liye combo chahiye, jaise enter ya ctrl+s", 2)
    print_json(send_command(args[0], "key", {**target, "keys": keys}))


def cmd_scroll(args):
    need(args, 1, "scroll <pc> [up|down] [--ref @e3]")
    device = args[0]
    target, rest = extract_target(list(args[1:]))
    scroll_args = {**target, "direction": "down"}
    while rest:
        if rest[0] == "--ref":
            need(rest, 2, "scroll <pc> [up|down] --ref @e3")
            ref = rest[1]
            scroll_args["ref"] = ref if ref.startswith("@") else "@" + ref
            rest = rest[2:]
        elif rest[0] in ("up", "down", "left", "right"):
            scroll_args["direction"] = rest[0]
            rest = rest[1:]
        else:
            fail(f"scroll ka anjaan hissa: {rest[0]} (up|down chahiye)", 2)
    print_json(send_command(device, "scroll", scroll_args))


def cmd_screenshot(args):
    need(args, 2, "screenshot <pc> <outfile> [--window <title> | --process <naam>]")
    target, rest = extract_target(args[1:])
    if not rest:
        fail("screenshot ke liye outfile chahiye", 2)
    result = send_command(args[0], "screenshot", target, timeout_ms=30000)
    encoded = None
    if isinstance(result, dict):
        for key in ("base64", "image_base64", "screenshot_base64", "data"):
            if isinstance(result.get(key), str):
                encoded = result[key]
                break
    elif isinstance(result, str):
        encoded = result
    if not encoded:
        fail(f"PC ke jawab me screenshot base64 nahi mila: {result!r}")
    if encoded.startswith("data:") and "," in encoded:
        encoded = encoded.split(",", 1)[1]
    try:
        raw = base64.b64decode(encoded, validate=True)
    except (ValueError, base64.binascii.Error) as e:
        fail(f"screenshot base64 theek nahi hai: {e}")
    # v0.4+: tasveer tukdon me — baaki tukde alag (retry surakshit) mangao.
    if isinstance(result, dict) and result.get("shot_id") and int(result.get("chunks", 1)) > 1:
        parts = [raw]
        for i in range(1, int(result["chunks"])):
            chunk = send_command(args[0], "screenshot_chunk",
                                 {"shot_id": result["shot_id"], "index": i})
            parts.append(base64.b64decode(chunk["base64"], validate=True))
        raw = b"".join(parts)
    if isinstance(result, dict) and result.get("sha256"):
        if hashlib.sha256(raw).hexdigest() != result["sha256"]:
            fail("screenshot ke tukde jode par sha256 nahi mila — dobara lo")
    outfile = rest[0]
    parent = os.path.dirname(os.path.abspath(outfile))
    os.makedirs(parent, exist_ok=True)
    with open(outfile, "wb") as f:
        f.write(raw)
    print(f"screenshot likh diya: {outfile} ({len(raw)} bytes)")
    if isinstance(result, dict) and result.get("format"):
        print(
            f"format={result['format']} tasveer={result.get('width')}x"
            f"{result.get('height')}"
        )
        ext = os.path.splitext(outfile)[1].lower().lstrip(".")
        fmt = str(result["format"]).lower()
        if ext and ext != fmt and not (ext == "jpg" and fmt == "jpeg"):
            print(
                f"chetaavni: file ka extension .{ext} hai par tasveer {fmt} hai",
                file=sys.stderr,
            )


# ---------------------------------------------------------------------------
# App / file / shell / window
# ---------------------------------------------------------------------------

def cmd_open(args):
    need(args, 2, "open <pc> [--background] <app-naam...> | open <pc> --path <path>")
    device, rest = args[0], list(args[1:])
    background = "--background" in rest
    rest = [a for a in rest if a != "--background"]
    if not rest:
        fail("open ke liye app ka naam ya --path chahiye", 2)
    if rest[0] == "--path":
        need(rest, 2, "open <pc> --path <path>")
        open_args = {"path": " ".join(rest[1:])}
    else:
        target = " ".join(rest)
        # Path jaisa dikhe (drive, slash, .exe) to path se kholo, warna naam se.
        if "\\" in target or "/" in target or target.lower().endswith(".exe"):
            open_args = {"path": target}
        else:
            open_args = {"name": target}
    if background:
        open_args["background"] = True
    print_json(send_command(device, "open_app", open_args, timeout_ms=30000))


def cmd_ls(args):
    need(args, 1, "ls <pc> [path]")
    ls_args = {"path": " ".join(args[1:])} if len(args) > 1 else {}
    print_json(send_command(args[0], "list_files", ls_args))


def cmd_shell(args):
    need(args, 2, "shell <pc> <command...> [--cmd] [--timeout ms]")
    device, rest = args[0], list(args[1:])
    shell_name = "powershell"
    timeout_ms = 30000
    # --cmd / --timeout aage ya peeche, dono jagah chalenge; beech wala
    # hissa command hai, use chhedo mat (command ke apne flag ho sakte hain).
    while rest and rest[0] in ("--cmd", "--powershell") or (
        rest and (rest[0] == "--timeout" or rest[0].startswith("--timeout="))
    ):
        if rest[0] == "--cmd":
            shell_name = "cmd"
            rest = rest[1:]
        elif rest[0] == "--powershell":
            shell_name = "powershell"
            rest = rest[1:]
        elif rest[0] == "--timeout":
            need(rest, 2, "shell <pc> --timeout <ms> <command...>")
            timeout_ms = parse_timeout(rest[1])
            rest = rest[2:]
        else:
            timeout_ms = parse_timeout(rest[0].split("=", 1)[1])
            rest = rest[1:]
    while rest:
        if rest[-1] == "--cmd":
            shell_name = "cmd"
            rest = rest[:-1]
        elif rest[-1] == "--powershell":
            shell_name = "powershell"
            rest = rest[:-1]
        elif len(rest) >= 2 and rest[-2] == "--timeout":
            timeout_ms = parse_timeout(rest[-1])
            rest = rest[:-2]
        elif rest[-1].startswith("--timeout="):
            timeout_ms = parse_timeout(rest[-1].split("=", 1)[1])
            rest = rest[:-1]
        else:
            break
    if not rest:
        fail("shell ke liye command chahiye", 2)
    shell_args = {
        "command": " ".join(rest),
        "shell": shell_name,
        "timeout_ms": timeout_ms,
    }
    # Relay ko command se zyada samay do, warna jawab aane se pehle katega.
    print_json(
        send_command(device, "shell", shell_args, timeout_ms=timeout_ms + 10000)
    )


def cmd_windows(args):
    need(args, 1, "windows <pc>")
    print_json(send_command(args[0], "windows", {}))


def cmd_focus(args):
    need(args, 2, "focus <pc> <title...> | focus <pc> --process <naam>")
    device, rest = args[0], list(args[1:])
    if rest[0] == "--process":
        need(rest, 2, "focus <pc> --process <naam>")
        focus_args = {"process": " ".join(rest[1:])}
    else:
        focus_args = {"title": " ".join(rest)}
    print_json(send_command(device, "focus_window", focus_args))


def cmd_status(args):
    need(args, 1, "status <pc>")
    print_json(send_command(args[0], "status", {}))


def cmd_plan(args):
    need(args, 2, 'plan <pc> --doing "..." [--goal/--not-doing/--next/--using "..."] [--clear]')
    device, rest = args[0], list(args[1:])
    flags = {"--goal": "goal", "--doing": "doing", "--not-doing": "not_doing",
             "--next": "next", "--using": "using"}
    body = {}
    i = 0
    while i < len(rest):
        flag = rest[i]
        if flag in ("--clear", "--done", "--stuck"):
            body[flag[2:]] = True
            i += 1
        elif flag in flags and i + 1 < len(rest):
            body[flags[flag]] = rest[i + 1]
            i += 2
        else:
            fail(f"plan: anjaan ya adhoora flag: {flag}", 2)
    if not body:
        fail("plan: kam se kam ek flag do (--doing ...)", 2)
    print_json(send_command(device, "plan", body))


# ---------------------------------------------------------------------------
# Wait / batch / seedha cmd
# ---------------------------------------------------------------------------

def cmd_wait(args):
    need(
        args,
        3,
        'wait <pc> --text "..." | --gone "..." | --window "..." [--timeout ms]',
    )
    device, rest = args[0], list(args[1:])
    wait_args = {}
    timeout_ms = 15000
    i = 0
    while i < len(rest):
        flag = rest[i]
        if flag in ("--text", "--gone", "--window", "--timeout") and i + 1 < len(rest):
            value = rest[i + 1]
            if flag == "--text":
                wait_args["text"] = value
            elif flag == "--gone":
                wait_args["text_gone"] = value
            elif flag == "--window":
                wait_args["window"] = value
            else:
                timeout_ms = parse_timeout(value)
            i += 2
        else:
            fail(f"wait ka anjaan hissa: {flag}", 2)
    if not any(k in wait_args for k in ("text", "text_gone", "window")):
        fail("wait ke liye --text, --gone ya --window chahiye", 2)
    wait_args["timeout_ms"] = timeout_ms
    result = send_command(
        device, "wait_for", wait_args, timeout_ms=timeout_ms + 10000
    )
    print_json(result)
    if isinstance(result, dict) and not result.get("matched"):
        raise SystemExit(3)


def cmd_batch(args):
    need(args, 2, "batch <pc> '<json steps>' | batch <pc> @steps.json")
    raw = args[1]
    if raw.startswith("@"):
        try:
            with open(raw[1:], encoding="utf-8") as f:
                raw = f.read()
        except OSError as e:
            fail(f"batch file padhi nahi gayi ({raw[1:]}): {e}", 2)
    try:
        parsed = json.loads(raw)
    except json.JSONDecodeError as e:
        fail(f"batch steps JSON theek nahi hai: {e}", 2)
    steps = parsed.get("steps") if isinstance(parsed, dict) else parsed
    if not isinstance(steps, list) or not steps:
        fail("batch steps ek khali-na-hone wali suchi honi chahiye", 2)
    for index, step in enumerate(steps):
        if not isinstance(step, dict) or not step.get("cmd"):
            fail(f"batch step {index} me cmd nahi hai: {step!r}", 2)
    # Relay timeout steps ke hisaab se: har step ka apna timeout_ms (wait_for,
    # shell aadi) + settle ka samay. Relay ki seema ke andar rakho.
    budget_ms = 5000
    for step in steps:
        step_args = step.get("args", {}) if isinstance(step, dict) else {}
        if not isinstance(step_args, dict):
            step_args = {}
        try:
            step_timeout = int(step_args.get("timeout_ms", 0) or 0)
        except (TypeError, ValueError):
            step_timeout = 0
        budget_ms += step_timeout + 6000
    result = send_command(
        args[0], "batch", {"steps": steps}, timeout_ms=min(budget_ms, 110000)
    )
    print_json(result)
    if isinstance(result, dict) and result.get("ok") is False:
        raise SystemExit(3)


def cmd_map(args):
    need(args, 1, "map <pc> [--window <title> | --process <naam>] [--no-ocr]")
    rest = [a for a in args[1:] if a != "--no-ocr"]
    target, _ = extract_target(rest)
    if "--no-ocr" in args:
        target["ocr"] = False
    print_json(send_command(args[0], "map", target, timeout_ms=30000))


def cmd_board(args):
    need(args, 1, "board <pc> [--note \"...\"]")
    a = {}
    if "--note" in args:
        i = args.index("--note")
        if i + 1 >= len(args):
            fail("--note ke baad text chahiye", 2)
        a["note"] = args[i + 1]
    print_json(send_command(args[0], "board", a))


def cmd_ask(args):
    need(args, 2, 'ask <pc> "<sawaal>"')
    print_json(send_command(args[0], "ask", {"question": " ".join(args[1:])}, timeout_ms=60000))


def cmd_outcome(args):
    need(args, 2, "outcome <pc> <rid>")
    print_json(send_command(args[0], "outcome", {"rid": args[1]}))


def _file_sign(op, **extra):
    status, data = request("POST", "/files/sign", {"op": op, **extra}, retries=2)
    ensure_ok(status, data)
    return data


def _http(method, url, data=None, timeout=300):
    req = urllib.request.Request(url, data=data, method=method,
                                 headers={"User-Agent": "HarkDesktopHelper/0.4"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read()


def cmd_put(args):
    need(args, 2, "put <pc> <local-file> [pc-path]")
    local = args[1]
    if not os.path.isfile(local):
        fail(f"file nahi mili: {local}", 2)
    size = os.path.getsize(local)
    sign = _file_sign("put", size=size)
    chunk = int(sign["chunk_size"])
    have = {}
    try:
        st = json.loads(_http("GET", sign["status_url"]))
        have = {p["index"]: p["size"] for p in st.get("parts", [])}
    except Exception:
        pass
    shas = []
    with open(local, "rb") as f:
        for i in range(int(sign["chunks"])):
            data = f.read(chunk)
            shas.append(hashlib.sha256(data).hexdigest())
            if have.get(i) == len(data):
                continue
            for attempt in range(4):
                try:
                    _http("PUT", sign["url_template"].replace("{index}", str(i)), data)
                    break
                except Exception as e:
                    if attempt == 3:
                        fail(f"tukda {i} nahi chadha: {e} — dobara chalao, wahin se shuru hoga")
                    time.sleep(1 + attempt)
    token = sign["complete_url"].split("t=", 1)[1]
    body = json.dumps({"key": sign["key"], "token": urllib.request.unquote(token), "size": size,
                       "chunks": sign["chunks"], "chunk_size": chunk,
                       "filename": os.path.basename(local), "chunk_sha256": shas}).encode()
    req = urllib.request.Request(sign["complete_url"], data=body, method="POST",
                                 headers={"Content-Type": "application/json"})
    urllib.request.urlopen(req, timeout=60).read()
    get = _file_sign("get", key=sign["key"])
    pc_args = {"url_template": get["url_template"], "manifest_url": get["manifest_url"],
               "name": os.path.basename(local)}
    if len(args) > 2:
        pc_args["path"] = " ".join(args[2:])
    print_json(send_command(args[0], "file_get", pc_args, timeout_ms=110000))
    try:
        request("POST", "/files/delete", {"key": sign["key"]})
    except SystemExit:
        pass


def cmd_get(args):
    need(args, 3, "get <pc> <pc-file> <local-file>")
    # Asli aakar ke liye PC se list karo.
    pc_file, local = args[1], args[2]
    info = send_command(args[0], "file_info", {"path": pc_file})
    size = info.get("size") if isinstance(info, dict) else None
    if size is None:
        fail("PC par file ka aakar nahi mila — raasta jaancho", 2)
    sign = _file_sign("put", size=int(size))
    res = send_command(args[0], "file_put", {
        "path": pc_file, "url_template": sign["url_template"], "status_url": sign["status_url"],
        "complete_url": sign["complete_url"], "key": sign["key"], "chunk_size": sign["chunk_size"],
    }, timeout_ms=110000)
    get = _file_sign("get", key=sign["key"])
    manifest = json.loads(_http("GET", get["manifest_url"]))
    m = manifest.get("manifest", manifest)
    tmp = local + ".part"
    with open(tmp, "wb") as f:
        for i in range(int(m["chunks"])):
            f.write(_http("GET", get["url_template"].replace("{index}", str(i))))
    os.replace(tmp, local)
    print_json({"outcome": "sent", "file": local, "bytes": os.path.getsize(local), "pc": res})
    try:
        request("POST", "/files/delete", {"key": sign["key"]})
    except SystemExit:
        pass


RISKY_WORDS = ("send", "bhejo", "pay", "payment", "delete", "remove", "hatao", "buy", "order", "submit")


def cmd_route(args):
    need(args, 2, "route save|run|list <pc> ...")
    sub, device = args[0], args[1]
    if sub == "list":
        status, data = request("GET", f"/routes?device={urllib.request.quote(device)}", retries=2)
        print_json(ensure_ok(status, data))
        return
    need(args, 3, f"route {sub} <pc> <naam>")
    name = args[2]
    if sub == "save":
        need(args, 4, "route save <pc> <naam> @steps.json")
        raw = args[3]
        if raw.startswith("@"):
            with open(raw[1:], encoding="utf-8") as f:
                raw = f.read()
        steps = json.loads(raw)
        steps = steps.get("steps", steps) if isinstance(steps, dict) else steps
        status, data = request("POST", "/routes/put",
                               {"device": device, "name": name, "route": {"steps": steps}})
        print_json(ensure_ok(status, data))
        return
    if sub == "run":
        status, data = request(
            "GET", f"/routes/get?device={urllib.request.quote(device)}&name={urllib.request.quote(name)}",
            retries=2)
        route = ensure_ok(status, data).get("route", {})
        steps = route.get("steps", [])
        risky = [s for s in steps if any(w in json.dumps(s).lower() for w in RISKY_WORDS)]
        if risky and "--confirm" not in args:
            print_json({"needs_confirm": True, "risky_steps": risky})
            fail("is raaste me Send/Pay/Delete jaisa kadam hai — malik se poochh kar --confirm ke saath chalao", 3)
        result = send_command(device, "batch", {"steps": steps}, timeout_ms=110000)
        print_json(result)
        if isinstance(result, dict) and result.get("ok") is False:
            raise SystemExit(3)
        return
    fail(f"route: anjaan sub-command {sub}", 2)


def cmd_cmd(args):
    need(args, 2, "cmd <pc> <cmd> [json-args]")
    cmd_args = {}
    if len(args) >= 3:
        try:
            cmd_args = json.loads(args[2])
        except json.JSONDecodeError as e:
            fail(f"json-args theek nahi hai: {e}", 2)
        if not isinstance(cmd_args, dict):
            fail("json-args ek object hona chahiye, jaise '{\"text\":\"Save\"}'", 2)
    # Args me timeout_ms ho (wait_for/shell) to relay ko usse zyada samay do.
    timeout_ms = None
    if isinstance(cmd_args.get("timeout_ms"), (int, float)):
        timeout_ms = int(cmd_args["timeout_ms"]) + 10000
    print_json(send_command(args[0], args[1], cmd_args, timeout_ms=timeout_ms))


COMMANDS = {
    "devices": cmd_devices,
    "claim": cmd_claim,
    "unpair": cmd_unpair,
    "screen": cmd_screen,
    "tap": cmd_tap,
    "type": cmd_type,
    "key": cmd_key,
    "scroll": cmd_scroll,
    "screenshot": cmd_screenshot,
    "open": cmd_open,
    "ls": cmd_ls,
    "shell": cmd_shell,
    "wait": cmd_wait,
    "batch": cmd_batch,
    "windows": cmd_windows,
    "focus": cmd_focus,
    "status": cmd_status,
    "plan": cmd_plan,
    "ask": cmd_ask,
    "map": cmd_map,
    "board": cmd_board,
    "outcome": cmd_outcome,
    "put": cmd_put,
    "get": cmd_get,
    "route": cmd_route,
    "cmd": cmd_cmd,
}


def main(argv):
    if not argv or argv[0] in ("-h", "--help", "help"):
        print(USAGE)
        return 0 if argv else 2
    handler = COMMANDS.get(argv[0])
    if handler is None:
        print(f"galti: anjaan command: {argv[0]}", file=sys.stderr)
        print(
            "commands: " + ", ".join(sorted(COMMANDS)) + "  (madad: --help)",
            file=sys.stderr,
        )
        return 2
    handler(argv[1:])
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
