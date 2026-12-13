"""Nakli relay (HarkPhone relay ka protocol) + jaan-boojhkar jawab girana.

Asli PC par naap: bada HTTP jawab 1,369 byte ke gunaank par beech me katta
tha (IncompleteRead). Ye relay wahi karta hai: jawab > 1,369 B ho to DROP_P
sambhavna se Content-Length poora batakar sirf k*1,369 byte bhej kar judav
band. Likhne wale command ka jawab WRITE_LOSS_P sambhavna se kaam hone ke
BAAD gira deta hai (duplicate-rok ki parakh). RELAY_PIECES=1 par naya relay
raasta: bada jawab relay par rakho, helper /result/piece se kheenche.
"""
import asyncio, base64, gzip, hashlib, json, os, random, uuid
from aiohttp import web

SEG = 1369
DROP_P = float(os.environ.get("DROP_P", "0.5"))
WRITE_LOSS_P = float(os.environ.get("WRITE_LOSS_P", "0.2"))
RELAY_PIECES = os.environ.get("RELAY_PIECES", "0") == "1"
STATS = {"responses": 0, "big_responses": 0, "dropped": 0, "write_replies_lost": 0, "max_inflight": 0}
state = {"ws": None, "pending": {}, "inflight": 0, "store": {}}
rng = random.Random(int(os.environ.get("SEED", "7")))


async def send_maybe_cut(request, status, obj, allow_loss=False):
    body = json.dumps(obj).encode()
    STATS["responses"] += 1
    cut = None
    if len(body) > SEG:
        STATS["big_responses"] += 1
        if rng.random() < DROP_P:
            cut = SEG * rng.randint(0, (len(body) - 1) // SEG)
    if cut is None and allow_loss and rng.random() < WRITE_LOSS_P:
        cut = 0
        STATS["write_replies_lost"] += 1
    if cut is None:
        return web.Response(status=status, body=body, content_type="application/json")
    STATS["dropped"] += 1
    resp = web.StreamResponse(status=status, headers={"Content-Type": "application/json"})
    resp.content_length = len(body)
    await resp.prepare(request)
    if cut:
        await resp.write(body[:cut])
    request.transport.close()  # beech me judav band -> helper ko IncompleteRead
    return resp


async def health(request):
    feats = ["result-pieces"] if RELAY_PIECES else []
    return web.json_response({"ok": True, "service": "harkphone-relay", "features": feats})


async def device(request):
    ws = web.WebSocketResponse(max_msg_size=8 * 1024 * 1024)
    await ws.prepare(request)
    async for msg in ws:
        data = json.loads(msg.data)
        if data.get("type") == "hello":
            state["ws"] = ws
            await ws.send_json({"type": "hello_ok"})
        elif data.get("type") == "ping":
            await ws.send_json({"type": "pong"})
        elif data.get("id") in state["pending"]:
            fut = state["pending"].pop(data["id"])
            if not fut.done():
                fut.set_result(data)
    return ws


WRITES = {"shell", "type", "tap", "batch", "key"}


async def command(request):
    body = await request.json()
    ws = state["ws"]
    if ws is None:
        return web.json_response({"ok": False, "code": "phone_offline", "error": "offline"}, status=409)
    cid = str(uuid.uuid4())
    fut = asyncio.get_running_loop().create_future()
    state["pending"][cid] = fut
    state["inflight"] += 1
    STATS["max_inflight"] = max(STATS["max_inflight"], state["inflight"])
    try:
        await ws.send_json({"id": cid, "cmd": body["cmd"], "args": body.get("args", {})})
        reply = await asyncio.wait_for(fut, timeout=(body.get("timeout_ms") or 30000) / 1000)
    except asyncio.TimeoutError:
        state["pending"].pop(cid, None)
        return web.json_response({"ok": False, "code": "command_timeout", "error": "timeout"}, status=504)
    finally:
        state["inflight"] -= 1
    write = body["cmd"] in WRITES
    if not reply.get("ok"):
        return await send_maybe_cut(request, 502, {"ok": False, "code": "phone_error", "error": reply.get("error"),
                                                   "result": reply.get("result")})
    result = reply.get("result")
    if RELAY_PIECES and body.get("pieces"):
        raw = json.dumps(result).encode()
        if len(raw) > 900:
            data = gzip.compress(raw)
            bid = uuid.uuid4().hex[:16]
            state["store"][bid] = data
            chunk = 3072
            result = {"_rbig": bid, "v": 2, "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest(),
                      "chunk": chunk, "chunks": max(1, -(-len(data) // chunk)), "enc": "gzip"}
    return await send_maybe_cut(request, 200, {"ok": True, "id": cid, "result": result}, allow_loss=write)


async def result_piece(request):
    body = await request.json()
    data = state["store"].get(body.get("id"))
    if data is None:
        return web.json_response({"ok": False, "code": "big_expired", "error": "big_expired"}, status=404)
    chunk = 3072
    seq = int(body["seq"])
    off = seq * chunk + int(body.get("sub", 0))
    end = min((seq + 1) * chunk, len(data))
    if "len" in body:
        end = min(end, off + int(body["len"]))
    part = data[off:end]
    return await send_maybe_cut(request, 200, {"ok": True, "id": body["id"], "seq": seq, "offset": off, "len": len(part),
                                               "sha256": hashlib.sha256(part).hexdigest(),
                                               "b64": base64.b64encode(part).decode()})


async def stats(request):
    return web.json_response(STATS)


def app():
    a = web.Application()
    a.router.add_get("/health", health)
    a.router.add_get("/device", device)
    a.router.add_post("/command", command)
    a.router.add_post("/result/piece", result_piece)
    a.router.add_get("/stats", stats)
    return a


if __name__ == "__main__":
    web.run_app(app(), host="127.0.0.1", port=int(os.environ.get("PORT", "8787")), print=None)
