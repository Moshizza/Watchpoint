// Test only: issues small X.509 v3 certificates at run time, so no private key is ever committed.
import { generateKeyPairSync, randomBytes, sign, X509Certificate, type KeyObject } from 'node:crypto';
import { bitString, context, oid, sequence, set, tlv, utf8 } from './der.ts';
import { ecdsaWithSha256 } from './csr.ts';

export interface TestIssuer {
  name: string;
  key: KeyObject;
  certificatePem: string;
}

const time = (date: Date) => tlv(0x18, Buffer.from(`${date.toISOString().slice(0, 19).replace(/[-:T]/g, '')}Z`));
const name = (cn: string) => sequence(set(sequence(oid('2.5.4.3'), utf8(cn))));
const boolTrue = tlv(0x01, Buffer.from([0xff]));

function extension(id: string, critical: boolean, value: Buffer): Buffer {
  return sequence(oid(id), ...(critical ? [boolTrue] : []), tlv(0x04, value));
}

function pem(der: Buffer): string {
  const lines = der.toString('base64').match(/.{1,64}/g) ?? [];
  return `-----BEGIN CERTIFICATE-----\n${lines.join('\n')}\n-----END CERTIFICATE-----\n`;
}

export function issue(options: {
  subject: string;
  publicKey: Buffer;
  issuer?: TestIssuer;
  ca?: boolean;
  /** Subject alternative DNS names (servers). */
  dns?: string[];
  notBefore?: Date;
  notAfter?: Date;
  /** Signs with this key instead of the issuer's (a forged certificate). */
  signWith?: KeyObject;
}): string {
  const serial = randomBytes(12);
  serial[0] = ((serial[0] ?? 0) & 0x7f) | 0x01; // Positive, no leading zero byte (DER).
  const extensions = [
    extension('2.5.29.19', true, options.ca ? sequence(boolTrue) : sequence()),
    ...(options.dns === undefined
      ? []
      : [extension('2.5.29.17', false, sequence(...options.dns.map((dns) => tlv(0x82, Buffer.from(dns)))))]),
  ];
  const tbs = sequence(
    context(0, tlv(0x02, Buffer.from([2]))),
    tlv(0x02, serial),
    sequence(oid(ecdsaWithSha256)),
    name(options.issuer?.name ?? options.subject),
    sequence(
      time(options.notBefore ?? new Date(Date.now() - 3_600_000)),
      time(options.notAfter ?? new Date(Date.now() + 86_400_000 * 365)),
    ),
    name(options.subject),
    options.publicKey,
    context(3, sequence(...extensions)),
  );
  const key = options.signWith ?? options.issuer?.key;
  if (key === undefined) {
    throw new Error('self-signed certificates need signWith');
  }
  const signature = sign('sha256', tbs, { key, dsaEncoding: 'der' });
  return pem(sequence(tbs, sequence(oid(ecdsaWithSha256)), bitString(signature)));
}

/** A root CA with its key (test only). */
export function testCa(cn = 'Watchpoint Site CA'): TestIssuer {
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const certificatePem = issue({
    subject: cn,
    publicKey: publicKey.export({ type: 'spki', format: 'der' }),
    ca: true,
    signWith: privateKey,
  });
  new X509Certificate(certificatePem); // Fails loudly if the encoding is wrong.
  return { name: cn, key: privateKey, certificatePem };
}

/** A server certificate and key for `dns` names, issued by `ca` (test TLS servers). */
export function testServer(ca: TestIssuer, dns: string[]): { certificatePem: string; keyPem: string } {
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  return {
    certificatePem: issue({
      subject: dns[0] ?? 'server',
      publicKey: publicKey.export({ type: 'spki', format: 'der' }),
      issuer: ca,
      dns,
    }),
    keyPem: privateKey.export({ type: 'pkcs8', format: 'pem' }).toString(),
  };
}
