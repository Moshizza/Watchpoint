import { compose } from './infra.ts';

const profile = ['--profile', 'mqtt'] as const;
/** Sends one message and waits until the broker has it; a sensor that cannot reach the broker tries the same one again. */
const send = 'send() { until mosquitto_pub -h mosquitto -q 1 -t "$1" -m "$2" 2>/dev/null; do sleep 0.1; done; }; ';

/** A Mosquitto broker on loopback and the sensors that send to it, from a container of their own (compose/e2e.yml). */
export const mqtt = {
  port: 11_883,

  async start(): Promise<void> {
    await compose(...profile, 'up', '-d', '--wait', 'mosquitto', 'sensors');
  },

  /** With what the broker kept. */
  async remove(): Promise<void> {
    await compose(...profile, 'rm', '-sfv', 'mosquitto', 'sensors');
  },

  /** Sends each message once, in order. */
  async send(messages: readonly { topic: string; payload: string }[]): Promise<void> {
    const all = messages.flatMap(({ topic, payload }) => [topic, payload]);
    const script = `${send} while [ $# -gt 0 ]; do send "$1" "$2"; shift 2; done`;
    await compose(...profile, 'exec', '-T', 'sensors', 'sh', '-c', script, 'sensors', ...all);
  },

  /** A sensor that sends the same value about every second, until the containers are removed. */
  async keepSending(topic: string, payload: string): Promise<void> {
    const script = `${send} while :; do send "$1" "$2"; sleep 1; done`;
    await compose(...profile, 'exec', '-d', 'sensors', 'sh', '-c', script, 'sensor', topic, payload);
  },

  /** Stops the broker as an administrator does; it keeps what waits for a session. */
  async stopBroker(): Promise<void> {
    await compose(...profile, 'stop', 'mosquitto');
  },

  async startBroker(): Promise<void> {
    await compose(...profile, 'start', 'mosquitto');
  },
};
