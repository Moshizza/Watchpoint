/**
 * The few DER (ASN.1) encodings a PKCS#10 request needs (spec DSK §11). Encoding only, plus a reader
 * used to check what the shell sends; no dependency.
 */

function length(value: number): Buffer {
  if (value < 0x80) {
    return Buffer.from([value]);
  }
  const bytes: number[] = [];
  for (let rest = value; rest > 0; rest = Math.floor(rest / 256)) {
    bytes.unshift(rest % 256);
  }
  return Buffer.from([0x80 | bytes.length, ...bytes]);
}

export function tlv(tag: number, content: Buffer): Buffer {
  return Buffer.concat([Buffer.from([tag]), length(content.length), content]);
}

export const sequence = (...items: Buffer[]) => tlv(0x30, Buffer.concat(items));
export const set = (...items: Buffer[]) => tlv(0x31, Buffer.concat(items));
export const utf8 = (text: string) => tlv(0x0c, Buffer.from(text, 'utf8'));
/** A non-negative small integer. */
export const integer = (value: number) => tlv(0x02, Buffer.from([value]));
/** A BIT STRING without unused bits. */
export const bitString = (content: Buffer) => tlv(0x03, Buffer.concat([Buffer.from([0]), content]));
/** Context-specific constructed tag `[n]`. */
export const context = (n: number, content: Buffer) => tlv(0xa0 | n, content);

export function oid(dotted: string): Buffer {
  const [first = 0, second = 0, ...rest] = dotted.split('.').map(Number);
  const bytes = [first * 40 + second];
  for (const arc of rest) {
    const chunk: number[] = [arc & 0x7f];
    for (let value = Math.floor(arc / 128); value > 0; value = Math.floor(value / 128)) {
      chunk.unshift((value & 0x7f) | 0x80);
    }
    bytes.push(...chunk);
  }
  return tlv(0x06, Buffer.from(bytes));
}

/** One decoded element: tag, content and the whole encoding (for signatures over it). */
export interface DerNode {
  tag: number;
  content: Buffer;
  raw: Buffer;
}

/** Reads the elements found one after another in `data` (strict: lengths must fit). */
export function readDer(data: Buffer): DerNode[] {
  const nodes: DerNode[] = [];
  let offset = 0;
  while (offset < data.length) {
    const tag = data[offset] ?? 0;
    let size = data[offset + 1] ?? 0;
    let header = 2;
    if (size & 0x80) {
      const count = size & 0x7f;
      if (count === 0 || count > 4) {
        throw new Error('unsupported DER length');
      }
      size = 0;
      for (let i = 0; i < count; i++) {
        size = size * 256 + (data[offset + 2 + i] ?? 0);
      }
      header += count;
    }
    const end = offset + header + size;
    if (end > data.length) {
      throw new Error('truncated DER');
    }
    nodes.push({ tag, content: data.subarray(offset + header, end), raw: data.subarray(offset, end) });
    offset = end;
  }
  return nodes;
}

/** Decodes an OBJECT IDENTIFIER's content. */
export function readOid(content: Buffer): string {
  const first = content[0] ?? 0;
  const arcs = [Math.floor(first / 40), first % 40];
  let value = 0;
  for (const byte of content.subarray(1)) {
    value = value * 128 + (byte & 0x7f);
    if ((byte & 0x80) === 0) {
      arcs.push(value);
      value = 0;
    }
  }
  return arcs.join('.');
}
