import { createPrivateKey, createPublicKey, verify } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import { memoryJsonFiles } from '../system/files.ts';
import { commonNameOid, csrPem, ecdsaWithSha256, generateWorkstationKey, keyMatches, subjectName } from './csr.ts';
import { readDer, readOid, type DerNode } from './der.ts';
import { issue, testCa } from './testCertificates.ts';
import {
  normaliseCode,
  unverifiedWorkstationName,
  Workstation,
  WorkstationStore,
  type PostJson,
} from './Workstation.ts';

const at = (nodes: DerNode[], index: number): DerNode => {
  const node = nodes[index];
  if (node === undefined) {
    throw new Error(`missing element ${String(index)}`);
  }
  return node;
};

describe('workstation key and CSR', () => {
  it('DSK-U-030 generates a P-256 key and a PKCS#10 request signed with it', () => {
    const key = generateWorkstationKey('OPS-PC-01');
    const [request] = readDer(key.csr);
    expect(request?.tag).toBe(0x30);
    const [info, algorithm, signature] = readDer(request?.content ?? Buffer.alloc(0));
    if (info === undefined || algorithm === undefined || signature === undefined) {
      throw new Error('incomplete request');
    }

    // CertificationRequestInfo: version 0, subject CN, the public key, no attributes.
    const fields = readDer(info.content);
    expect(fields).toHaveLength(4);
    expect(at(fields, 0).raw).toEqual(Buffer.from([0x02, 0x01, 0x00]));
    const rdn = readDer(at(readDer(at(readDer(at(fields, 1).content), 0).content), 0).content);
    expect(readOid(at(rdn, 0).content)).toBe(commonNameOid);
    expect(at(rdn, 1).tag).toBe(0x0c);
    expect(at(rdn, 1).content.toString('utf8')).toBe('OPS-PC-01');
    expect(at(fields, 2).raw).toEqual(key.publicKey);
    expect(at(fields, 3).raw).toEqual(Buffer.from([0xa0, 0x00]));

    const publicKey = createPublicKey({ key: key.publicKey, format: 'der', type: 'spki' });
    expect(publicKey.asymmetricKeyDetails?.namedCurve).toBe('prime256v1');

    // ecdsa-with-SHA256 over the exact CertificationRequestInfo bytes.
    expect(readOid(at(readDer(algorithm.content), 0).content)).toBe(ecdsaWithSha256);
    expect(signature.tag).toBe(0x03);
    expect(signature.content[0]).toBe(0);
    const der = signature.content.subarray(1);
    expect(verify('sha256', info.raw, { key: publicKey, dsaEncoding: 'der' }, der)).toBe(true);
    expect(verify('sha256', Buffer.concat([info.raw, Buffer.from([0])]), publicKey, der)).toBe(false);

    // The private key belongs to the request and never appears in it.
    expect(keyMatches(key.privateKey, key.publicKey)).toBe(true);
    expect(keyMatches(generateWorkstationKey('other').privateKey, key.publicKey)).toBe(false);
    const scalar = createPrivateKey({ key: key.privateKey, format: 'der', type: 'pkcs8' }).export({ format: 'jwk' }).d;
    expect(key.csr.includes(Buffer.from(scalar ?? '', 'base64url'))).toBe(false);
  });

  it('DSK-U-036 the name of the computer is sent as a short plain text, or not at all', () => {
    expect(unverifiedWorkstationName('OPS-PC-01')).toBe('OPS-PC-01');
    expect(unverifiedWorkstationName(' a\u202Eb\u200B\nc\u2028 ')).toBe('abc');
    expect(unverifiedWorkstationName('x'.repeat(300))).toHaveLength(100);
    expect(unverifiedWorkstationName('x'.repeat(99) + '\u{1F5A5}')).toBe('x'.repeat(99));
    expect(unverifiedWorkstationName(' \u200B')).toBeUndefined();
  });

  it('DSK-U-030 each enrolment gets a new key; the subject is a clean, bounded machine name', () => {
    expect(generateWorkstationKey('a').publicKey.equals(generateWorkstationKey('a').publicKey)).toBe(false);
    expect(subjectName('  OPS\u0000-PC\n ')).toBe('OPS-PC');
    expect(subjectName('')).toBe('workstation');
    expect(subjectName('x'.repeat(100))).toHaveLength(64);
    const pem = csrPem(generateWorkstationKey('é-ü').csr);
    expect(pem).toMatch(
      /^-----BEGIN CERTIFICATE REQUEST-----\n[A-Za-z0-9+/=\n]+\n-----END CERTIFICATE REQUEST-----\n$/,
    );
  });
});

/** safeStorage stand-in: reversible, and visibly not the plain text. */
const fakeSafeStorage = {
  isEncryptionAvailable: () => true,
  encryptString: (text: string) => Buffer.from(`enc:${text}`).reverse(),
  decryptString: (data: Buffer) => {
    const text = Buffer.from(data).reverse().toString();
    if (!text.startsWith('enc:')) {
      throw new Error('not ours');
    }
    return text.slice(4);
  },
};

const file = '/user/workstation.json';
const origin = 'https://wp1.site:8443';
const profile = { id: 'p1' };

function enrolment(
  options: {
    available?: boolean;
    answer?: (body: Record<string, unknown>, key: Buffer) => { status: number; body: unknown } | Error;
  } = {},
) {
  const files = memoryJsonFiles();
  const ca = testCa();
  const store = new WorkstationStore({
    safeStorage: fakeSafeStorage,
    files,
    file,
    available: options.available ?? true,
  });
  const requests: Array<{ url: string; body: Record<string, unknown> }> = [];
  let lastKey: Buffer = Buffer.alloc(0);
  const post: PostJson = (url, body) => {
    requests.push({ url, body: body as Record<string, unknown> });
    const answer = (options.answer ?? defaultAnswer)(body as Record<string, unknown>, lastKey);
    return answer instanceof Error ? Promise.reject(answer) : Promise.resolve(answer);
  };
  const defaultAnswer = (_body: Record<string, unknown>, key: Buffer) => ({
    status: 201,
    body: {
      workstationId: 'WKS-7',
      certificatePem: issue({ subject: 'WKS-7', publicKey: key, issuer: ca }),
      notAfter: '2028-12-10T00:00:00Z',
    },
  });
  const workstation = new Workstation({
    store,
    post,
    machine: { name: 'OPS-PC-01', os: 'linux', osVersion: 'Ubuntu 24.04' },
    shellVersion: '1.2.3',
    clientInstanceId: '6f1b0c1e-3b0e-4a51-9f1c-2b8d1a9b7c11',
    generateKey: (name) => {
      const key = generateWorkstationKey(name);
      lastKey = key.publicKey;
      return key;
    },
  });
  return { workstation, store, files, requests, ca };
}

describe('workstation enrolment', () => {
  it('DSK-U-031 enrols with a code: CSR sent to the node, certificate and encrypted key stored', async () => {
    const { workstation, store, files, requests } = enrolment();
    expect(workstation.status('p1')).toEqual({ state: 'notEnrolled' });

    const status = await workstation.enroll(profile, origin, 'abcd-efgh-jk0o');
    expect(status).toMatchObject({ state: 'enrolled', workstationId: 'WKS-7', expired: false });
    expect(status.error).toBeUndefined();

    expect(requests).toHaveLength(1);
    const [request] = requests;
    expect(request?.url).toBe('https://wp1.site:8443/api/v1/workstations/enroll');
    expect(request?.body).toMatchObject({
      code: 'ABCDEFGHJK00',
      name: 'OPS-PC-01',
      os: 'linux',
      osVersion: 'Ubuntu 24.04',
      shellVersion: '1.2.3',
      clientInstanceId: '6f1b0c1e-3b0e-4a51-9f1c-2b8d1a9b7c11',
    });
    expect(request?.body['csr']).toMatch(/^-----BEGIN CERTIFICATE REQUEST-----/);
    expect(JSON.stringify(request?.body)).not.toContain('PRIVATE KEY');

    // Stored per profile; the key is encrypted at rest and decrypts to the key of the certificate.
    const raw = JSON.stringify(files.read(file));
    expect(raw).toContain('WKS-7');
    const entry = store.get('p1');
    expect(entry?.certificatePem).toContain('BEGIN CERTIFICATE');
    expect(raw).not.toContain(entry?.key.toString('base64') ?? 'missing');
    expect(workstation.workstationId('p1')).toBe('WKS-7');
    expect(workstation.identity('p1')?.workstationId).toBe('WKS-7');
    expect(workstation.status('p2')).toEqual({ state: 'notEnrolled' });
  });

  it('DSK-U-031 a certificate that is not for the generated key, not from the pinned CA, or a CA is refused', async () => {
    const other = generateWorkstationKey('x').publicKey;
    const cases: Array<(key: Buffer, ca: ReturnType<typeof testCa>) => string> = [
      (_key, ca) => issue({ subject: 'WKS-7', publicKey: other, issuer: ca }),
      (key) => issue({ subject: 'WKS-7', publicKey: key, issuer: testCa('Other CA') }),
      (key, ca) => issue({ subject: 'WKS-8', publicKey: key, issuer: ca }),
      (key, ca) => issue({ subject: 'WKS-7', publicKey: key, issuer: ca, ca: true }),
      () => 'not a certificate',
    ];
    for (const make of cases) {
      const holder: { ca?: ReturnType<typeof testCa> } = {};
      const { workstation, store, ca } = enrolment({
        answer: (_body, key) => ({
          status: 201,
          body: {
            workstationId: 'WKS-7',
            certificatePem: make(key, holder.ca as ReturnType<typeof testCa>),
            notAfter: 'x',
          },
        }),
      });
      holder.ca = ca;
      const status = await workstation.enroll(
        { id: 'p1', caCertificatePem: ca.certificatePem },
        origin,
        'ABCDEFGHJK00',
      );
      expect(status).toEqual({ state: 'notEnrolled', error: 'invalidCertificate' });
      expect(store.get('p1')).toBeUndefined();
    }
  });

  it('DSK-U-031 errors: malformed or refused code, node unreachable, no secure storage', async () => {
    const malformed = enrolment();
    expect(await malformed.workstation.enroll(profile, origin, 'ABC')).toEqual({
      state: 'notEnrolled',
      error: 'invalidCode',
    });
    expect(await malformed.workstation.enroll(profile, origin, 'ABCDEFGHJKUU')).toMatchObject({ error: 'invalidCode' });
    expect(malformed.requests).toHaveLength(0);

    const refused = enrolment({ answer: () => ({ status: 400, body: { code: 'workstation.enrol.invalid_code' } }) });
    expect(await refused.workstation.enroll(profile, origin, 'ABCDEFGHJK00')).toMatchObject({ error: 'invalidCode' });
    const csr = enrolment({ answer: () => ({ status: 400, body: { code: 'workstation.enrol.invalid_csr' } }) });
    expect(await csr.workstation.enroll(profile, origin, 'ABCDEFGHJK00')).toMatchObject({ error: 'rejected' });
    const down = enrolment({ answer: () => new Error('ECONNREFUSED') });
    expect(await down.workstation.enroll(profile, origin, 'ABCDEFGHJK00')).toMatchObject({ error: 'unreachable' });
    const failing = enrolment({ answer: () => ({ status: 503, body: {} }) });
    expect(await failing.workstation.enroll(profile, origin, 'ABCDEFGHJK00')).toMatchObject({ error: 'unreachable' });

    const noStorage = enrolment({ available: false });
    expect(noStorage.workstation.status('p1')).toEqual({ state: 'unavailable' });
    expect(await noStorage.workstation.enroll(profile, origin, 'ABCDEFGHJK00')).toEqual({
      state: 'unavailable',
      error: 'unavailable',
    });
    expect(noStorage.requests).toHaveLength(0);
  });

  it('DSK-U-031 re-enrolment replaces the identity; an expired one is reported and not used', async () => {
    const { workstation, store } = enrolment();
    await workstation.enroll(profile, origin, 'ABCDEFGHJK00');
    const first = store.get('p1')?.key;
    await workstation.enroll(profile, origin, 'ABCDEFGHJK01');
    expect(store.get('p1')?.key.equals(first ?? Buffer.alloc(0))).toBe(false);

    const entry = store.get('p1');
    if (entry === undefined) {
      throw new Error('not enrolled');
    }
    store.save('p1', { ...entry, notAfter: '2020-01-01T00:00:00.000Z' });
    expect(workstation.status('p1')).toMatchObject({ state: 'enrolled', expired: true });
    expect(workstation.workstationId('p1')).toBeUndefined();
    expect(workstation.identity('p1')).toBeUndefined();

    workstation.remove('p1');
    expect(workstation.status('p1')).toEqual({ state: 'notEnrolled' });
  });

  it('DSK-U-031 a key that no longer decrypts is forgotten', () => {
    const files = memoryJsonFiles({
      [file]: {
        version: 1,
        entries: { p1: { workstationId: 'W', certificatePem: 'c', key: 'AAAA', notAfter: 'x', enrolledAt: 'y' } },
      },
    });
    const warnings: string[] = [];
    const store = new WorkstationStore({
      safeStorage: fakeSafeStorage,
      files,
      file,
      available: true,
      warn: (m) => warnings.push(m),
    });
    expect(store.get('p1')).toBeUndefined();
    expect(warnings).toHaveLength(1);
    expect(JSON.stringify(files.read(file))).not.toContain('"W"');
  });

  it('DSK-U-031 codes are normalised the Crockford way', () => {
    expect(normaliseCode(' abcd efgh-jkmn ')).toBe('ABCDEFGHJKMN');
    expect(normaliseCode('ILo0-0000-0000')).toBe('110000000000');
    expect(normaliseCode('ABCD-EFGH-JKM')).toBeUndefined();
    expect(normaliseCode('ABCD-EFGH-JKMU')).toBeUndefined();
  });
});
