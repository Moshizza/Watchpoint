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

/** A mark at the end of a quiet stream (PIP §5.4, `LogNaming.IsMark`): no record. Any other message without a record is a fault and must fail here. */
const isMark = (subject: string) => subject.endsWith('._end');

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
      if (!message || isMark(message.subject)) {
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

/** Property observation body of a `property` record (PIP §5.2). */
interface PropertyBody {
  path: string;
  value: { k: string; v: unknown } | null;
}

/**
 * Last acknowledged value of every (device, property) whose last change in the log happened before `before`:
 * the ground truth a node must recover after a crash (E-003 step 5). Key `<deviceId>/<path>`.
 */
export function lastPropertyValues(
  records: readonly LogRecord[],
  before: number,
): Map<string, { value: unknown; src: string }> {
  const last = new Map<string, { value: unknown; src: string; at: number }>();
  for (const record of records) {
    if (record.kind !== 'property') {
      continue;
    }
    const envelope = record.envelope as { dev?: string; src?: string; ts?: string; body?: PropertyBody };
    if (!envelope.dev || !envelope.body) {
      continue;
    }
    const src = envelope.src ?? envelope.ts ?? '';
    last.set(`${envelope.dev}/${envelope.body.path}`, {
      value: envelope.body.value?.v ?? null,
      src,
      at: Date.parse(src),
    });
  }
  const result = new Map<string, { value: unknown; src: string }>();
  for (const [key, entry] of last) {
    if (entry.at < before) {
      result.set(key, { value: entry.value, src: entry.src });
    }
  }
  return result;
}
