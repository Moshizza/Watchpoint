import { X509Certificate } from 'node:crypto';
import { z } from 'zod';
import type { JsonFiles } from '../system/files.ts';
import type { SafeStorageLike } from '../tokens/TokenVault.ts';
import { csrPem, generateWorkstationKey, keyMatches, type WorkstationKey } from './csr.ts';

/** What `workstation.status()` / `enroll()` answer (spec DSK §7, §11.1). */
export interface WorkstationStatus {
  state: 'notEnrolled' | 'enrolled' | 'unavailable';
  workstationId?: string;
  notAfter?: string;
  expired?: boolean;
  /** Why the last `enroll` failed (absent on success and from `status()`). */
  error?: EnrolError;
}

export type EnrolError = 'invalidCode' | 'unavailable' | 'unreachable' | 'rejected' | 'invalidCertificate';

/**
 * The computer's name as the node accepts it (IDN §12): at most 100 characters, without control, formatting (text
 * direction, zero width) and separator characters. Undefined when nothing is left: the sign-in goes without a name.
 */
export function unverifiedWorkstationName(computer: string): string | undefined {
  const clean = computer
    .normalize('NFC')
    .replace(/[\p{Cc}\p{Cf}\p{Cs}\p{Zl}\p{Zp}]/gu, '')
    .slice(0, 100)
    .replace(/\p{Cs}$/u, '')
    .trim();
  return clean === '' ? undefined : clean;
}

/** One enrolment, decrypted (the key only lives in memory while used). */
export interface WorkstationEntry {
  workstationId: string;
  certificatePem: string;
  /** PKCS#8 DER. */
  key: Buffer;
  notAfter: string;
  enrolledAt: string;
}

const storedEntry = z.object({
  workstationId: z.string().min(1).max(100),
  certificatePem: z.string().min(1).max(16_384),
  key: z.string().min(1).max(8_192),
  notAfter: z.string(),
  enrolledAt: z.string(),
});
const storeFile = z.object({ version: z.literal(1), entries: z.record(z.string(), storedEntry) });

/**
 * `userData/workstation.json`: one enrolment per profile, the PKCS#8 key encrypted with `safeStorage`
 * (spec DSK §11.1). Without real secure storage nothing is stored (`available` false).
 */
export class WorkstationStore {
  private readonly options: {
    safeStorage: SafeStorageLike;
    files: JsonFiles;
    file: string;
    available: boolean;
    warn?: ((message: string) => void) | undefined;
  };

  constructor(options: WorkstationStore['options']) {
    this.options = options;
  }

  get available(): boolean {
    return this.options.available;
  }

  get(profileId: string): WorkstationEntry | undefined {
    const stored = this.read()[profileId];
    if (stored === undefined || !this.available) {
      return undefined;
    }
    try {
      const key = Buffer.from(this.options.safeStorage.decryptString(Buffer.from(stored.key, 'base64')), 'base64');
      return { ...stored, key };
    } catch {
      this.options.warn?.('workstation: a stored key could not be decrypted; the enrolment was removed');
      this.remove(profileId);
      return undefined;
    }
  }

  save(profileId: string, entry: WorkstationEntry): void {
    if (!this.available) {
      throw new Error('no secure storage');
    }
    const key = this.options.safeStorage.encryptString(entry.key.toString('base64')).toString('base64');
    this.options.files.write(this.options.file, {
      version: 1,
      entries: { ...this.read(), [profileId]: { ...entry, key } },
    });
  }

  remove(profileId: string): void {
    const entries = Object.fromEntries(Object.entries(this.read()).filter(([id]) => id !== profileId));
    this.options.files.write(this.options.file, { version: 1, entries });
  }

  private read(): Record<string, z.infer<typeof storedEntry>> {
    const parsed = storeFile.safeParse(this.options.files.read(this.options.file));
    return parsed.success ? parsed.data.entries : {};
  }
}

/** An enrolment code as typed: Crockford base32, separators and case ignored → 12 canonical characters. */
export function normaliseCode(code: string): string | undefined {
  const canonical = code.toUpperCase().replace(/[\s-]/g, '').replace(/O/g, '0').replace(/[IL]/g, '1');
  return /^[0-9A-HJKMNP-TV-Z]{12}$/.test(canonical) ? canonical : undefined;
}

/** POST through the UI session (pins apply); a network failure rejects. */
export type PostJson = (url: string, body: unknown) => Promise<{ status: number; body: unknown }>;

export const enrolPath = '/api/v1/workstations/enroll';

const enrolResponse = z.object({
  workstationId: z.string().regex(/^[A-Za-z0-9._-]{1,100}$/),
  certificatePem: z.string().min(1).max(16_384),
  notAfter: z.string(),
});

export interface WorkstationOptions {
  store: WorkstationStore;
  post: PostJson;
  machine: { name: string; os: 'win32' | 'linux' | 'darwin'; osVersion?: string | undefined };
  shellVersion: string;
  clientInstanceId: string;
  generateKey?: (machineName: string) => WorkstationKey;
  now?: () => Date;
  log?: (message: string) => void;
}

/**
 * Workstation identity on the shell side (spec DSK §11, DSK-U-031): enrolment with a one-time code (key
 * and CSR generated here, certificate issued by the node), status, and the stored identity used by the
 * certificate sign-in. Electron-free.
 */
export class Workstation {
  private readonly options: WorkstationOptions;
  private readonly now: () => Date;

  constructor(options: WorkstationOptions) {
    this.options = options;
    this.now = options.now ?? (() => new Date());
  }

  status(profileId: string): WorkstationStatus {
    if (!this.options.store.available) {
      return { state: 'unavailable' };
    }
    const entry = this.options.store.get(profileId);
    if (entry === undefined) {
      return { state: 'notEnrolled' };
    }
    return {
      state: 'enrolled',
      workstationId: entry.workstationId,
      notAfter: entry.notAfter,
      expired: Date.parse(entry.notAfter) <= this.now().getTime(),
    };
  }

  /** The id sent with ordinary sign-ins (`getInfo().workstationId`): enrolled and not expired only. */
  workstationId(profileId: string): string | undefined {
    const status = this.status(profileId);
    return status.state === 'enrolled' && status.expired !== true ? status.workstationId : undefined;
  }

  /** The stored identity for the certificate sign-in (enrolled and not expired). */
  identity(profileId: string): WorkstationEntry | undefined {
    const entry = this.options.store.get(profileId);
    return entry !== undefined && Date.parse(entry.notAfter) > this.now().getTime() ? entry : undefined;
  }

  /**
   * Enrols this workstation for the profile on the node at `origin`. The certificate is kept only when its
   * public key is the one just generated and, for a pinned profile, when it chains to the pinned CA.
   */
  async enroll(
    profile: { id: string; caCertificatePem?: string | undefined },
    origin: string,
    code: string,
  ): Promise<WorkstationStatus> {
    const fail = (error: EnrolError): WorkstationStatus => ({ ...this.status(profile.id), error });
    if (!this.options.store.available) {
      return fail('unavailable');
    }
    const canonical = normaliseCode(code);
    if (canonical === undefined) {
      return fail('invalidCode');
    }
    const machine = this.options.machine;
    const key = (this.options.generateKey ?? generateWorkstationKey)(machine.name);
    let answer: { status: number; body: unknown };
    try {
      answer = await this.options.post(new URL(enrolPath, origin).toString(), {
        code: canonical,
        csr: csrPem(key.csr),
        name: machine.name.slice(0, 100),
        os: machine.os,
        ...(machine.osVersion === undefined ? {} : { osVersion: machine.osVersion.slice(0, 100) }),
        shellVersion: this.options.shellVersion,
        clientInstanceId: this.options.clientInstanceId,
      });
    } catch {
      this.options.log?.('workstation: enrolment failed (node unreachable)');
      return fail('unreachable');
    }
    if (answer.status !== 201) {
      const invalidCode = answer.status === 400 && problemCode(answer.body) === 'workstation.enrol.invalid_code';
      this.options.log?.(`workstation: enrolment refused (${String(answer.status)})`);
      return fail(invalidCode ? 'invalidCode' : answer.status >= 500 ? 'unreachable' : 'rejected');
    }
    const parsed = enrolResponse.safeParse(answer.body);
    const certificate = parsed.success ? acceptCertificate(parsed.data, key, profile.caCertificatePem) : undefined;
    if (!parsed.success || certificate === undefined) {
      this.options.log?.('workstation: the issued certificate was not accepted');
      return fail('invalidCertificate');
    }
    this.options.store.save(profile.id, {
      workstationId: parsed.data.workstationId,
      certificatePem: certificate.toString(),
      key: key.privateKey,
      notAfter: certificate.validToDate.toISOString(),
      enrolledAt: this.now().toISOString(),
    });
    this.options.log?.(`workstation: enrolled as ${parsed.data.workstationId} for profile ${profile.id}`);
    return this.status(profile.id);
  }

  /** Forgets the profile's enrolment (profile removed). */
  remove(profileId: string): void {
    this.options.store.remove(profileId);
  }
}

function acceptCertificate(
  answer: z.infer<typeof enrolResponse>,
  key: WorkstationKey,
  caPem: string | undefined,
): X509Certificate | undefined {
  try {
    const certificate = new X509Certificate(answer.certificatePem);
    const publicKey = certificate.publicKey.export({ type: 'spki', format: 'der' });
    if (certificate.ca || !publicKey.equals(key.publicKey) || !keyMatches(key.privateKey, publicKey)) {
      return undefined;
    }
    if (!certificate.subject.split('\n').includes(`CN=${answer.workstationId}`)) {
      return undefined;
    }
    if (caPem !== undefined) {
      const ca = new X509Certificate(caPem);
      if (certificate.checkIssued(ca) === false || !certificate.verify(ca.publicKey)) {
        return undefined;
      }
    }
    return certificate;
  } catch {
    return undefined;
  }
}

function problemCode(body: unknown): string | undefined {
  const parsed = z.object({ code: z.string() }).safeParse(body);
  return parsed.success ? parsed.data.code : undefined;
}
