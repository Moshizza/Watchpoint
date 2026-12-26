import { createHmac } from 'node:crypto';

const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
const period = 30_000;

/** An authenticator application (RFC 6238: SHA-1, 6 digits, 30 s). */
export class Authenticator {
  private readonly key: Buffer;
  private lastStep = 0;

  /** @param key the key as the page shows it to who cannot scan the QR code (UIO §4.1.1). */
  constructor(key: string) {
    const bits = [...key.replace(/\s/g, '')]
      .map((letter) => alphabet.indexOf(letter).toString(2).padStart(5, '0'))
      .join('');
    this.key = Buffer.from((bits.match(/.{8}/g) ?? []).map((byte) => parseInt(byte, 2)));
  }

  /**
   * A code not used before: the server takes each only once, and one step (30 s) before or after its own time. So the
   * next one may be used up to 30 s early, and the one after it has to be waited for.
   */
  async nextCode(): Promise<string> {
    this.lastStep = Math.max(Math.floor(Date.now() / period), this.lastStep + 1);
    // Half a second inside the step, for the two clocks.
    const wait = (this.lastStep - 1) * period + 500 - Date.now();
    if (wait > 0) {
      await new Promise((resolve) => setTimeout(resolve, wait));
    }
    return this.code(this.lastStep);
  }

  /** A code of the right form that is not valid now. */
  wrongCode(): string {
    const now = Math.floor(Date.now() / period);
    const valid = [-2, -1, 0, 1, 2].map((offset) => this.code(now + offset));
    return ['000000', '111111', '222222', '333333', '444444', '555555'].find((code) => !valid.includes(code))!;
  }

  private code(step: number): string {
    const counter = Buffer.alloc(8);
    counter.writeBigUInt64BE(BigInt(step));
    const hash = createHmac('sha1', this.key).update(counter).digest();
    const number = hash.readUInt32BE(hash[hash.length - 1]! & 0xf) & 0x7fffffff;
    return String(number % 1_000_000).padStart(6, '0');
  }
}
