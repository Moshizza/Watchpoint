# One "machine" of the spike: PostgreSQL with TimescaleDB, Patroni, etcd and nats-server. Never part of the product.
ARG TIMESCALEDB_IMAGE
ARG NATS_IMAGE
FROM gcr.io/etcd-development/etcd:v3.6.18@sha256:476376559da943bafe3b507f7066837a7d8e056bac011e81ccea36b1629055e3 AS etcd
FROM ${NATS_IMAGE} AS nats
FROM ${TIMESCALEDB_IMAGE}
COPY --from=etcd /usr/local/bin/etcd /usr/local/bin/etcdctl /usr/local/bin/
COPY --from=nats /usr/local/bin/nats-server /usr/local/bin/
COPY wheels /tmp/wheels
RUN python3 -m venv /opt/patroni && /opt/patroni/bin/pip install -q --no-index --find-links /tmp/wheels -r /tmp/wheels/requirements.txt && rm -r /tmp/wheels
COPY sitecustomize.py /opt/patroni/lib/python3.12/site-packages/
COPY adapter/nats.py /opt/patroni/lib/python3.12/site-packages/patroni/dcs/
COPY machine.sh /machine.sh
STOPSIGNAL SIGTERM
ENTRYPOINT ["/bin/bash", "/machine.sh"]
