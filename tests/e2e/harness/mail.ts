import { expect } from '@playwright/test';
import { infra } from './infra.ts';

export interface Mail {
  subject: string;
  text: string;
  html: string;
  attachments: string[];
}

interface Summary {
  ID: string;
  Subject: string;
  To: { Address: string }[];
}

async function get<T>(path: string): Promise<T> {
  const response = await fetch(`${infra.mailpit.api}${path}`);
  if (!response.ok) {
    throw new Error(`mailpit ${path}: ${response.status}`);
  }
  return (await response.json()) as T;
}

/** Forgets the e-mails of the scenario before. */
export async function clearMail(): Promise<void> {
  await fetch(`${infra.mailpit.api}/messages`, { method: 'DELETE' });
}

/** Waits for the newest e-mail to `address` whose subject holds `subject`. */
export async function mailTo(address: string, subject: string, timeout = 60_000): Promise<Mail> {
  let found: Summary | undefined;
  await expect
    .poll(
      async () => {
        const { messages } = await get<{ messages: Summary[] }>('/messages?limit=200');
        found = messages.find((m) => m.To.some((to) => to.Address === address) && m.Subject.includes(subject));
        return found !== undefined;
      },
      { timeout, message: `"${subject}" reaches ${address}` },
    )
    .toBe(true);
  const mail = await get<{ Subject: string; Text: string; HTML: string; Attachments: { FileName: string }[] }>(
    `/message/${found?.ID ?? ''}`,
  );
  return {
    subject: mail.Subject,
    text: mail.Text,
    html: mail.HTML,
    attachments: mail.Attachments.map((a) => a.FileName),
  };
}

/** The document of an e-mail channel that delivers to the test server. */
export const testMailChannel = {
  instanceId: 'email-default',
  kind: 'email',
  email: {
    host: infra.mailpit.host,
    port: infra.mailpit.smtpPort,
    from: 'watchpoint@site.test',
    security: 'none',
    allowInsecure: true,
  },
};
