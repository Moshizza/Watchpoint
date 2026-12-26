import { createHmac } from 'node:crypto';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { nodeUrl } from './node.ts';

export interface Sms {
  id: string;
  to: string;
  text: string;
}

const signingSecret = 'e2e-signing-value';

/** An SMS provider on a loopback port: takes every message, keeps it and can report it as delivered (NOT §9.1). */
export class SmsProvider {
  readonly taken: Sms[] = [];
  private readonly server: Server;

  private constructor(server: Server) {
    this.server = server;
  }

  static async start(): Promise<SmsProvider> {
    const server = createServer((request, response) => {
      let body = '';
      request.on('data', (chunk: Buffer) => (body += chunk.toString('utf8')));
      request.on('end', () => {
        provider.taken.push(JSON.parse(body) as Sms);
        response.setHeader('content-type', 'application/json');
        response.end('{"status":"queued"}');
      });
    });
    const provider = new SmsProvider(server);
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    return provider;
  }

  /** The body of `POST /notification-channels` for this provider. */
  channel(quota?: Record<string, number>) {
    return {
      document: {
        instanceId: 'sms-1',
        kind: 'sms',
        sms: {
          provider: 'generic',
          url: `http://127.0.0.1:${(this.server.address() as AddressInfo).port}/send`,
          allowHttp: true,
          authentication: 'none',
          bodyTemplate: '{"to":"{{to}}","text":"{{text}}","id":"{{id}}"}',
          successPath: 'status',
          successValues: ['queued'],
          callbackUrl: 'https://site.test',
        },
        ...(quota === undefined ? {} : { quota }),
      },
      secrets: { '/sms/signingSecret': signingSecret },
    };
  }

  to(phone: string): Sms[] {
    return this.taken.filter((sms) => sms.to === phone);
  }

  /** Reports a message as delivered, signed. */
  async delivered(sms: Sms): Promise<number> {
    const body = JSON.stringify({ messageId: sms.id, status: 'delivered' });
    const time = Math.floor(Date.now() / 1000);
    const signature = createHmac('sha256', signingSecret).update(`${time}.${body}`).digest('hex');
    const response = await fetch(`${nodeUrl}/api/v1/notifications/callbacks/generic?instance=sms-1`, {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'x-watchpoint-signature': `t=${time},v1=${signature}` },
      body,
    });
    return response.status;
  }

  stop(): Promise<void> {
    return new Promise((resolve) => {
      this.server.closeAllConnections();
      this.server.close(() => resolve());
    });
  }
}
