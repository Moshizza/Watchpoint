import { createPrivateKey, createPublicKey, generateKeyPairSync, sign, type KeyObject } from 'node:crypto';
import { bitString, context, integer, oid, sequence, set, utf8 } from './der.ts';

/** ecdsa-with-SHA256 (RFC 5758). */
export const ecdsaWithSha256 = '1.2.840.10045.4.3.2';
/** id-at-commonName. */
export const commonNameOid = '2.5.4.3';

/** A workstation key pair and its certificate signing request (spec DSK §11, DSK-U-030). */
export interface WorkstationKey {
  /** PKCS#8 DER: stays on the workstation, encrypted at rest. */
  privateKey: Buffer;
  /** SubjectPublicKeyInfo DER. */
  publicKey: Buffer;
  /** PKCS#10 DER, signed with the private key. */
  csr: Buffer;
}

/**
 * Generates an ECDSA P-256 key pair and a PKCS#10 request for it. The subject is only the machine name
 * as a hint (`CN=<name>`): the node chooses the certificate's subject (the workstation id). The request
 * carries no attributes or extensions; the enrolment code travels beside it, not inside.
 */
export function generateWorkstationKey(machineName: string): WorkstationKey {
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const publicDer = publicKey.export({ type: 'spki', format: 'der' });
  return {
    privateKey: privateKey.export({ type: 'pkcs8', format: 'der' }),
    publicKey: publicDer,
    csr: certificationRequest(privateKey, publicDer, machineName),
  };
}

function certificationRequest(privateKey: KeyObject, publicKey: Buffer, machineName: string): Buffer {
  const subject = sequence(set(sequence(oid(commonNameOid), utf8(subjectName(machineName)))));
  const info = sequence(integer(0), subject, publicKey, context(0, Buffer.alloc(0)));
  const signature = sign('sha256', info, { key: privateKey, dsaEncoding: 'der' });
  return sequence(info, sequence(oid(ecdsaWithSha256)), bitString(signature));
}

/** The machine name as a common name: printable, at most 64 characters (X.520 ub-common-name). */
export function subjectName(machineName: string): string {
  // eslint-disable-next-line no-control-regex -- control characters are exactly what is removed.
  const clean = machineName.replace(/[\u0000-\u001f\u007f]/g, '').trim();
  return (clean === '' ? 'workstation' : clean).slice(0, 64);
}

export function csrPem(csr: Buffer): string {
  const lines = csr.toString('base64').match(/.{1,64}/g) ?? [];
  return `-----BEGIN CERTIFICATE REQUEST-----\n${lines.join('\n')}\n-----END CERTIFICATE REQUEST-----\n`;
}

/** Re-reads a stored PKCS#8 key (to sign in) and checks it belongs to a certificate's public key. */
export function keyMatches(privateKey: Buffer, publicKeySpki: Buffer): boolean {
  const derived = createPublicKey(createPrivateKey({ key: privateKey, format: 'der', type: 'pkcs8' }));
  return derived.export({ type: 'spki', format: 'der' }).equals(publicKeySpki);
}
