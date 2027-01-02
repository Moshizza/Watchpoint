"""Spike T9.04, candidate B: Patroni keeps its decisions in the JetStream servers of Watchpoint instead of etcd.

Two rules differ from what one would write first:
- No time limit of the server on the lock. JetStream measures it with the wall clock of whichever server leads the stream. Here
  everybody measures alone, with a clock that only runs forward: a lock whose revision did not change for `ttl` seconds is free.
- Every change of the lock says which revision it replaces. A change without an answer, or refused, is settled by reading the key: servers
  without a majority keep what they were asked and carry it out when they have one again, so the newest lock can be an earlier try of ours."""
import asyncio
import base64
import json
import logging
import threading
import time
import uuid
from typing import Any, Callable, Dict, List, Optional, Tuple

import nats
from nats.js.api import RetentionPolicy, StorageType, StreamConfig
from nats.js.errors import APIError, NotFoundError

from ..exceptions import DCSError
from . import AbstractDCS, Cluster, ClusterConfig, Failover, Leader, Member, Status, SyncState, TimelineHistory

logger = logging.getLogger(__name__)
WRONG_REVISION = (10071, 10164)


class NatsError(DCSError):
    pass


class Nats(AbstractDCS):
    def __init__(self, config: Dict[str, Any], mpp: Any) -> None:
        super().__init__(config, mpp)
        self._servers = config["servers"]
        self._replicas = int(config.get("replicas", 3))
        self._bucket = config.get("bucket", "wp_postgres")
        self._ttl = int(config.get("ttl") or 30)
        self._retry_timeout = float(config["retry_timeout"])
        self._seen: Dict[str, Tuple[int, float]] = {}       # key -> revision, when this machine saw it first
        self._heard: Tuple[str, float] = ("", 0)            # the last message about the lock, and when it came
        self._lock: Optional[Tuple[int, str]] = None        # revision and mark of the lock that is ours
        self._tried: List[str] = []                         # marks that had no answer since the last one that had
        self._good = (0.0, 0.0)                             # the last reading of the keys, and the first one after the servers were away
        self._nc: Any = None
        self._loop = asyncio.new_event_loop()
        threading.Thread(target=self._loop.run_forever, daemon=True).start()
        while not self._ctl:
            try:
                self._call(self._ready)
                break
            except DCSError:
                logger.info("waiting on nats")
                time.sleep(2)

    # --- the connection ---------------------------------------------------------------------------------------------------
    async def _connect(self) -> Any:
        if self._nc is None:
            self._nc = await nats.connect(self._servers, connect_timeout=1, max_reconnect_attempts=-1, reconnect_time_wait=0.2, ping_interval=2,
                                          max_outstanding_pings=2, error_cb=self._quiet, allow_reconnect=True)
            await self._nc.subscribe(self._subject(self.leader_path), cb=self._lock_changed)
        return self._nc

    async def _other_server(self) -> None:
        """A server that does not answer may be alone behind a cut: the next try takes any other one (the client mixes the list)."""
        nc, self._nc = self._nc, None
        if nc is not None:
            await asyncio.wait_for(nc.close(), 2)

    async def _quiet(self, e: Exception) -> None:
        logger.debug("nats: %r", e)

    async def _lock_changed(self, msg: Any) -> None:
        # Only hints, a message can be one that was refused: look earlier when the lock was given back, and remember when a renewal
        # passed by, so that its age is right when it can be read only after the servers chose another leader.
        if not msg.data:
            self.event.set()
        self._heard = (msg.data.decode(), time.monotonic())

    async def _ready(self) -> None:
        js = (await self._connect()).jetstream(timeout=2)
        try:
            await js.stream_info("KV_" + self._bucket)
        except NotFoundError:
            await js.add_stream(StreamConfig(name="KV_" + self._bucket, subjects=[f"$KV.{self._bucket}.>"], max_msgs_per_subject=1, num_replicas=self._replicas,
                                             storage=StorageType.FILE, retention=RetentionPolicy.LIMITS, allow_direct=False))

    def _subject(self, path: str) -> str:
        return f"$KV.{self._bucket}.{path.strip('/')}"

    def _call(self, method: Callable[..., Any], *args: Any) -> Any:
        """Repeats until `retry_timeout` what had no answer. What is repeated must be safe to repeat."""
        end = time.monotonic() + self._retry_timeout
        while True:
            left = end - time.monotonic()
            future = asyncio.run_coroutine_threadsafe(asyncio.wait_for(method(*args), max(0.1, min(left, 2))), self._loop)
            try:
                return future.result(max(0.5, min(left, 2) + 0.5))
            except NatsError:
                raise
            except Exception as e:
                future.cancel()
                asyncio.run_coroutine_threadsafe(self._other_server(), self._loop)
                if time.monotonic() + 0.3 >= end:
                    raise NatsError(f"nats does not answer: {e!r}")
                time.sleep(0.2)

    # --- keys -------------------------------------------------------------------------------------------------------------
    async def _read(self, path: str) -> Tuple[int, str]:
        """The revision and value; (0, "") without a key. Asks the leader of the stream."""
        nc = await self._connect()
        r = json.loads((await nc.request(f"$JS.API.STREAM.MSG.GET.KV_{self._bucket}", json.dumps({"last_by_subj": self._subject(path)}).encode(), timeout=1)).data)
        if "error" in r:
            if r["error"].get("err_code") == 10037:
                return 0, ""
            raise NatsError(str(r["error"]))
        return r["message"]["seq"], base64.b64decode(r["message"].get("data") or "").decode()

    async def _write(self, path: str, value: str, revision: Optional[int] = None) -> Optional[int]:
        """The new revision, or None when the key is not at `revision` any more."""
        js = (await self._connect()).jetstream(timeout=1)
        headers = None if revision is None else {"Nats-Expected-Last-Subject-Sequence": str(revision)}
        try:
            return (await js.publish(self._subject(path), value.encode(), headers=headers, stream="KV_" + self._bucket)).seq
        except APIError as e:
            if e.err_code in WRONG_REVISION:
                return None
            raise

    async def _replace(self, path: str, value: str, revision: int) -> Optional[int]:
        """`_write` that knows its own earlier try: the value must be unlike every other one."""
        done = await self._write(path, value, revision)
        if done is None:
            now, have = await self._read(path)
            if have == value:
                return now
            if now == revision:
                raise TimeoutError("refused although the revision is right: a change of the leader of the stream")
        return done

    def _simple(self, path: str, value: str, revision: Optional[Any] = None) -> Any:
        try:
            return self._call(self._write if revision is None else self._replace, path, value, *([] if revision is None else [int(revision)])) or False
        except DCSError as e:
            logger.error("%s: %s", path, e)
            return False

    # --- reading the cluster ----------------------------------------------------------------------------------------------
    def _age(self, path: str, revision: int, value: str = "") -> float:
        now = time.monotonic()
        if self._seen.get(path, (0, 0))[0] != revision:
            text, heard = self._heard
            self._seen[path] = (revision, heard if value and text == value else now)
        return now - self._seen[path][1]

    async def _read_all(self, path: str) -> Dict[str, Tuple[int, str]]:
        nc = await self._connect()
        prefix = self._subject(path)
        info = json.loads((await nc.request(f"$JS.API.STREAM.INFO.KV_{self._bucket}", json.dumps({"subjects_filter": f"$KV.{self._bucket}.>"}).encode(), timeout=1)).data)
        if "error" in info:
            raise NatsError(str(info["error"]))
        names = [s[len(prefix):].lstrip("/") for s in info["state"].get("subjects") or {} if s.startswith(prefix)]
        values = await asyncio.gather(*[self._read(f"{path.rstrip('/')}/{n}") for n in names])
        return {n: v for n, v in zip(names, values) if v[1] or n == self._SYNC}

    def _postgresql_cluster_loader(self, path: str) -> Cluster:
        nodes = self._call(self._read_all, path)
        now = time.monotonic()
        self._good = (now, now if now - self._good[0] > self._loop_wait + 2 else self._good[1])
        value = lambda k: nodes.get(k, (0, None))[1]
        members = [Member.from_node(r, n[len(self._MEMBERS):], None, v) for n, (r, v) in nodes.items()
                   if n.startswith(self._MEMBERS) and self._age(n, r) < self._ttl]
        leader = None
        if self._LEADER in nodes:
            revision, text = nodes[self._LEADER]
            name = json.loads(text)["name"]
            if name == self._name or not self._free(revision, text):
                leader = Leader(revision, None, next((m for m in members if m.name == name), Member(-1, name, None, {})))
        get = lambda k, t: t.from_node(nodes[k][0], nodes[k][1]) if k in nodes else None
        failsafe, initialize = value(self._FAILSAFE), value(self._INITIALIZE)
        return Cluster("" if initialize and initialize[0] == "?" else initialize, get(self._CONFIG, ClusterConfig), leader, Status.from_node(value(self._STATUS) or value(self._LEADER_OPTIME)), members,
                       get(self._FAILOVER, Failover), SyncState.from_node(*nodes.get(self._SYNC, (0, None))), get(self._HISTORY, TimelineHistory),
                       json.loads(failsafe) if failsafe else None)

    def _mpp_cluster_loader(self, path: str) -> Dict[int, Cluster]:
        raise NotImplementedError

    def _load_cluster(self, path: str, loader: Callable[[Any], Any]) -> Any:
        try:
            return loader(path)
        except DCSError:
            raise
        except Exception as e:
            logger.exception("get_cluster")
            raise NatsError("nats is not responding properly") from e

    # --- the lock ---------------------------------------------------------------------------------------------------------
    def _free(self, revision: int, value: str) -> bool:
        """Nobody renewed the lock for `ttl`. While the servers were away nobody could: then its holder gets time for one more try."""
        back = time.monotonic() - self._good[1]
        return not value or (self._age(self._LEADER, revision, value) >= self._ttl and back >= self._loop_wait + self._retry_timeout / 2)

    def _take(self, revision: int) -> bool:
        mark = json.dumps({"name": self._name, "mark": uuid.uuid4().hex})
        self._tried = [*self._tried[-100:], mark]
        done = self._call(self._replace, self.leader_path, mark, revision)
        if not done:
            now, have = self._call(self._read, self.leader_path)
            done = self._call(self._replace, self.leader_path, mark, now) if have in self._tried else None
        if done:
            self._tried = []
        self._lock = (done, mark) if done else None
        return bool(done)

    def attempt_to_acquire_leader(self) -> bool:
        revision, value = self._call(self._read, self.leader_path)
        if not self._free(revision, value) and json.loads(value)["name"] != self._name:
            return False
        if not self._take(revision):
            logger.info("Could not take out TTL lock")
            return False
        return True

    def take_leader(self) -> bool:
        return self._take(self._call(self._read, self.leader_path)[0])

    def _update_leader(self, leader: Leader) -> bool:
        # The revision is ours, or, after a start of Patroni, that of a lock with our name. Never read again here: another one may have it by now.
        return self._take(self._lock[0] if self._lock else leader.version)

    def _delete_leader(self, leader: Leader) -> bool:
        revision = self._lock[0] if self._lock else leader.version
        self._lock = None
        try:
            return bool(self._call(self._write, self.leader_path, "", revision))
        except DCSError:
            return False

    # --- the rest ---------------------------------------------------------------------------------------------------------
    def touch_member(self, data: Dict[str, Any]) -> bool:
        return bool(self._simple(self.member_path, json.dumps(data, separators=(",", ":"))))

    def set_failover_value(self, value: str, version: Optional[Any] = None) -> bool:
        return bool(self._simple(self.failover_path, value, version))

    def set_config_value(self, value: str, version: Optional[Any] = None) -> bool:
        return bool(self._simple(self.config_path, value, version))

    def _write_leader_optime(self, last_lsn: str) -> bool:
        return bool(self._simple(self.leader_optime_path, last_lsn))

    def _write_status(self, value: str) -> bool:
        return bool(self._simple(self.status_path, value))

    def _write_failsafe(self, value: str) -> bool:
        return bool(self._simple(self.failsafe_path, value))

    def initialize(self, create_new: bool = True, sysid: str = "") -> bool:
        if not create_new:
            return bool(self._simple(self.initialize_path, sysid))
        revision, value = self._call(self._read, self.initialize_path)
        # "?…": somebody is making the database. An empty value: nobody.
        return not value and bool(self._call(self._replace, self.initialize_path, sysid or f"?{self._name}-{uuid.uuid4().hex}", revision))

    def cancel_initialization(self) -> bool:
        return bool(self._simple(self.initialize_path, ""))

    def delete_cluster(self) -> bool:
        raise NotImplementedError

    def set_history_value(self, value: str) -> bool:
        return bool(self._simple(self.history_path, value))

    def set_sync_state_value(self, value: str, version: Optional[Any] = None) -> Any:
        return self._simple(self.sync_path, value, version or 0)

    def delete_sync_state(self, version: Optional[Any] = None) -> bool:
        return bool(self._simple(self.sync_path, "", version))

    # --- settings ---------------------------------------------------------------------------------------------------------
    def set_ttl(self, ttl: int) -> Optional[bool]:
        self._ttl = ttl
        return None

    @property
    def ttl(self) -> int:
        return self._ttl

    def set_retry_timeout(self, retry_timeout: int) -> None:
        self._retry_timeout = float(retry_timeout)

    def watch(self, leader_version: Optional[Any], timeout: float) -> bool:
        # Nobody tells us that a lock got too old: look again just when it does.
        cluster = self.cluster
        if cluster and cluster.leader and cluster.leader.name != self._name and self._LEADER in self._seen:
            timeout = min(timeout, max(0.05, self._seen[self._LEADER][1] + self._ttl - time.monotonic() + 0.05))
        try:
            return super().watch(None, timeout)
        finally:
            self.event.clear()
