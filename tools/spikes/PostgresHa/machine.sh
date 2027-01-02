#!/bin/bash
# What runs on one machine. ROLE=db: the majority program and Patroni with PostgreSQL. ROLE=witness: the majority program only.
# NAME, IP (cluster network), DCS (etcd or nats), TTL, LOOP, RETRY, WP_SKEW come from measure.py.
set -u
rm -f /tmp/*.pid /tmp/stopping
# Starts a program again 5 s after it died, as a service manager does.
keep() { local name=$1; shift; while [ ! -e /tmp/stopping ]; do gosu postgres "$@" & echo $! > "/tmp/$name.pid"; wait $!; sleep 5 & wait $!; done; }
mkdir -p /data && chown postgres /data && chmod 700 /data
if [ "$DCS" = etcd ]; then
  keep major etcd --name "$NAME" --data-dir /data/etcd --listen-client-urls "http://$IP:2379,http://127.0.0.1:2379" --advertise-client-urls "http://$IP:2379" \
    --listen-peer-urls "http://$IP:2380" --initial-advertise-peer-urls "http://$IP:2380" --initial-cluster "$PEERS" --initial-cluster-state new --log-level warn &
  store="etcd3: {hosts: [$HOSTS]}"
else
  cat > /data/nats.conf <<N
server_name: $NAME
listen: 0.0.0.0:4222
http: 0.0.0.0:8222
jetstream: {store_dir: /data/nats, max_file: 20G, max_mem: 256M}
cluster: {name: wp, listen: 0.0.0.0:6222, no_advertise: true, routes: [${ROUTES//,/, }]}
N
  keep major nats-server -c /data/nats.conf &
  store="nats: {servers: ['${SERVERS//,/\',\'}']}"
fi
# The database first: Patroni gives the lock back while the majority program of this machine still runs.
stop() {
  touch /tmp/stopping
  if [ -e /tmp/patroni.pid ]; then p=$(cat /tmp/patroni.pid); kill -TERM "$p"; while kill -0 "$p" 2>/dev/null; do sleep 0.1; done; fi
  kill -TERM "$(cat /tmp/major.pid)"; exit 0
}
trap stop TERM INT
if [ "$ROLE" = db ]; then
  cat > /data/patroni.yml <<Y
scope: wp
name: $NAME
restapi: {listen: "$IP:8008", connect_address: "$IP:8008"}
$store
bootstrap:
  dcs:
    ttl: $TTL
    loop_wait: $LOOP
    retry_timeout: $RETRY
    maximum_lag_on_failover: 1048576
    synchronous_mode: true
    failsafe_mode: $FAILSAFE
    postgresql:
      use_pg_rewind: true
      parameters: {wal_level: replica, max_connections: 100, wal_log_hints: "on", wal_sender_timeout: 5s, wal_receiver_timeout: 5s, shared_preload_libraries: timescaledb, timescaledb.telemetry_level: "off"}
  initdb: [{encoding: UTF8}, data-checksums]
postgresql:
  listen: 0.0.0.0:5432
  connect_address: $IP:5432
  data_dir: /data/pg
  pgpass: /tmp/pgpass
  pg_hba: [local all all trust, host all all 0.0.0.0/0 trust, host replication all 0.0.0.0/0 trust]
  authentication: {superuser: {username: postgres}, replication: {username: replicator}, rewind: {username: postgres}}
Y
  keep patroni /opt/patroni/bin/patroni /data/patroni.yml &
fi
while :; do wait; done
