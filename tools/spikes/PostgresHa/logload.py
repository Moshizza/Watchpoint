#!/usr/bin/env python3
"""Load on the event log while the same JetStream servers keep Patroni's lock: logload.py <server> <records per second> <seconds>.
Records of 420 bytes with the headers of the product over 64 partitions, three copies, at most 1,024 without an answer."""
import asyncio, json, sys, time, uuid
import nats
from nats.js.api import StreamConfig, StorageType, DiscardPolicy


async def main(server, rate, seconds):
    nc = await nats.connect(f"nats://{server}:4222", max_reconnect_attempts=-1, reconnect_time_wait=0.2, ping_interval=2, pending_size=64 << 20)
    js = nc.jetstream(timeout=10)
    try:
        await js.add_stream(StreamConfig(name="WP_LOG", subjects=["wp.log.>"], num_replicas=3, storage=StorageType.FILE, max_bytes=3 << 30, discard=DiscardPolicy.OLD))
    except Exception:
        pass
    inbox, sent, late, done, failed = nc.new_inbox(), {}, [], 0, 0

    async def answer(m):
        nonlocal done, failed
        t = sent.pop(m.subject, None)
        if t:
            late.append(time.monotonic() - t); done += 1
        failed += b'"error"' in m.data
    await nc.subscribe(inbox + ".*", cb=answer)
    body, start, n = b"x" * 420, time.monotonic(), 0
    while (now := time.monotonic()) < start + seconds:
        due = min(int((now - start) * rate) - n, 200)
        if due > 0 and len(sent) < 1024:
            for _ in range(due):
                n += 1
                r = f"{inbox}.{n}"; sent[r] = time.monotonic()
                await nc.publish(f"wp.log.{n % 64:02}.property", body, reply=r, headers={"Nats-Msg-Id": str(uuid.uuid4()), "Wp-Kind": "property", "Wp-Schema": "1"})
        else:
            if len(sent) >= 1024 and min(sent.values()) < now - 10:
                sent.clear()
            await asyncio.sleep(0.002)
    late.sort()
    print(json.dumps({"asked": rate, "answered_per_s": round(done / seconds), "failed": failed, "p50_ms": round(late[len(late) // 2] * 1e3, 1), "p99_ms": round(late[int(len(late) * .99)] * 1e3, 1), "max_s": round(late[-1], 2)}))

asyncio.run(main(sys.argv[1], int(sys.argv[2]), float(sys.argv[3])))
