import { createPrivateKey, createPublicKey, verify } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import { commonNameOid, csrPem, ecdsaWithSha256, generateWorkstationKey, keyMatches, subjectName } from './csr.ts';
import { readDer, readOid, type DerNode } from './der.ts';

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
