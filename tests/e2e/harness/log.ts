import { jetstreamManager } from '@nats-io/jetstream';
import { connect } from '@nats-io/transport-node';
import { infra } from './infra.ts';

/** A record of the event log (PIP §5.2): JSON envelope plus the headers the pipeline writes. */
export interface LogRecord {
  seq: number;
  subject: string;
  /** `Nats-Msg-Id`: the record id (deduplication key). */
  id: string;
  /** `Wp-Kind`. */
  kind: string;
  envelope: Record<string, unknown>;
}

/**
 * Reads the whole `WP_LOG` stream of the scenario's NATS store (fresh per scenario, so no prefix): E-004 checks
 * that events delivered by catch-up are present exactly once.
 */
export async function readEventLog(stream = 'WP_LOG'): Promise<LogRecord[]> {
  const nc = await connect({ servers: infra.nats.url, token: infra.nats.token });
  try {
    const jsm = await jetstreamManager(nc);
    const info = await jsm.streams.info(stream);
    const records: LogRecord[] = [];
    for (let seq = info.state.first_seq; seq <= info.state.last_seq && info.state.messages > 0; seq++) {
      const message = await jsm.streams.getMessage(stream, { seq });
      if (!message) {
        continue;
      }
      records.push({
        seq,
        subject: message.subject,
        id: message.header.get('Nats-Msg-Id'),
        kind: message.header.get('Wp-Kind'),
        envelope: message.json<Record<string, unknown>>(),
      });
    }
    return records;
  } finally {
    await nc.close();
  }
}
