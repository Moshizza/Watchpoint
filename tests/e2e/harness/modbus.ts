import { createServer, type Server, type Socket } from 'node:net';
import type { AddressInfo } from 'node:net';

const functions = { coils: [1, 5], discreteInputs: [2], holding: [3], input: [4] } as const;
type Table = keyof typeof functions;

/** One unit behind the gateway: what its addresses hold (0 where nothing was set) and which registers it does not have. */
export class ModbusUnit {
  readonly coils = new Map<number, boolean>();
  readonly discreteInputs = new Map<number, boolean>();
  readonly holding = new Map<number, number>();
  readonly input = new Map<number, number>();
  /** Input registers that are answered with exception 02, as is every request with one of them in it. */
  readonly missing = new Set<number>();
  /** Every write of a coil, in order. */
  readonly writes: { coil: number; on: boolean; at: number }[] = [];

  /** Two input registers, the high word first. */
  setFloat(address: number, value: number): void {
    const bytes = Buffer.alloc(4);
    bytes.writeFloatBE(value);
    this.input.set(address, bytes.readUInt16BE(0));
    this.input.set(address + 1, bytes.readUInt16BE(2));
  }

  answer(request: Buffer): Buffer {
    const code = request[0]!;
    const first = request.readUInt16BE(1);
    const value = request.readUInt16BE(3);
    const refuse = (exception: number) => Buffer.from([code | 0x80, exception]);
    const table = (Object.keys(functions) as Table[]).find((name) =>
      (functions[name] as readonly number[]).includes(code),
    );
    if (table === undefined) {
      return refuse(1);
    }
    if (code === 5) {
      const on = value === 0xff00;
      this.coils.set(first, on);
      this.writes.push({ coil: first, on, at: Date.now() });
      return request;
    }
    const addresses = Array.from({ length: value }, (_, n) => first + n);
    if (table === 'input' && addresses.some((address) => this.missing.has(address))) {
      return refuse(2);
    }
    if (table === 'coils' || table === 'discreteInputs') {
      const bits = Buffer.alloc(Math.ceil(value / 8));
      addresses.forEach((address, n) => (bits[n >> 3]! |= this[table].get(address) === true ? 1 << (n & 7) : 0));
      return Buffer.concat([Buffer.from([code, bits.length]), bits]);
    }
    const registers = Buffer.alloc(value * 2);
    addresses.forEach((address, n) => registers.writeUInt16BE(this[table].get(address) ?? 0, n * 2));
    return Buffer.concat([Buffer.from([code, registers.length]), registers]);
  }
}

/** A Modbus TCP gateway on a loopback port with the units a scenario reads and writes (C-MODBUS §4). */
export class ModbusGateway {
  private readonly units = new Map<number, ModbusUnit>();
  private readonly links = new Set<Socket>();
  private readonly server: Server;

  private constructor(server: Server) {
    this.server = server;
  }

  static async start(): Promise<ModbusGateway> {
    const gateway: ModbusGateway = new ModbusGateway(createServer((link) => gateway.serve(link)));
    await new Promise<void>((resolve) => gateway.server.listen(0, '127.0.0.1', resolve));
    return gateway;
  }

  get port(): number {
    return (this.server.address() as AddressInfo).port;
  }

  unit(id: number): ModbusUnit {
    const unit = this.units.get(id) ?? new ModbusUnit();
    this.units.set(id, unit);
    return unit;
  }

  stop(): Promise<void> {
    return new Promise((resolve) => {
      this.links.forEach((link) => link.destroy());
      this.server.close(() => resolve());
    });
  }

  private serve(link: Socket): void {
    this.links.add(link);
    link.on('close', () => this.links.delete(link));
    link.on('error', () => link.destroy());
    let received = Buffer.alloc(0);
    link.on('data', (chunk: Buffer) => {
      received = Buffer.concat([received, chunk]);
      // MBAP header: transaction, protocol, length of what follows, unit.
      while (received.length >= 7 && received.length >= 6 + received.readUInt16BE(4)) {
        const end = 6 + received.readUInt16BE(4);
        const answer = this.unit(received[6]!).answer(received.subarray(7, end));
        const header = Buffer.from(received.subarray(0, 7));
        header.writeUInt16BE(answer.length + 1, 4);
        link.write(Buffer.concat([header, answer]));
        received = Buffer.from(received.subarray(end));
      }
    });
  }
}
