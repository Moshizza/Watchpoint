import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { existsSync, globSync, readFileSync } from 'node:fs';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { CustomerPages } from './customers/CustomerPages.tsx';
import { startLanguage } from './shared/language.ts';
import { fakePortal, show } from './test/fakePortal.tsx';

beforeEach(() => localStorage.clear());
afterEach(cleanup);

const root = `${import.meta.dirname}/../`;
const languages = ['en', 'fr', 'ar'] as const;
type Texts = { [key: string]: string | Texts };
const flat = (texts: Texts, before = ''): Record<string, string> =>
  Object.fromEntries(
    Object.entries(texts).flatMap(([key, text]) =>
      typeof text === 'string' ? [[before + key, text]] : Object.entries(flat(text, `${before}${key}.`)),
    ),
  );
const read = (language: string, file: string) =>
  flat(JSON.parse(readFileSync(`${root}locales/${language}/${file}.json`, 'utf8')) as Texts);

describe('texts', () => {
  it('LPT-U-113 every text is there in en, fr and ar, with the same values in it', () => {
    for (const file of ['app', 'errors']) {
      const english = read('en', file);
      for (const language of languages) {
        const texts = read(language, file);
        expect(Object.keys(texts), `${language} ${file}`).toEqual(Object.keys(english));
        for (const [key, text] of Object.entries(texts)) {
          expect(text.trim(), `${language} ${key}`).not.toBe('');
          expect(text.match(/\{\w+/g), `${language} ${key}`).toEqual(english[key]?.match(/\{\w+/g) ?? null);
        }
      }
    }
  });

  it('LPT-U-113 every text that a page names exists, and every refusal of the portal is explained', () => {
    const texts = read('en', 'app');
    const sources = globSync(`${root}src/**/*.tsx`).filter((file) => !/\.test\.|\/test\//.test(file));
    const named = sources.flatMap((file) =>
      [
        ...readFileSync(file, 'utf8').matchAll(
          /['"`]((?:frame|menu|start|sites|licence|requests|comments|upload|orders|queue|review|checks|licences|revoke|flags|siteWork|signIn|secondFactor|password|account|people|staff|notFound|role|codes|orderNew|orderImport|orderCancel|codeReplace|wrongLine|products|organisations|programs|audit|reports)\.[\w.]+)['"`]/g,
        ),
      ].map((match) => match[1] ?? ''),
    );
    expect(named.length).toBeGreaterThan(250);
    // `staff.sales` and the like are roles, which have their texts below `role`.
    expect(named.filter((key) => !(key in texts) && !(`role.${key}` in texts))).toEqual([]);

    // Words that the portal answers with, which have a text each.
    const schemas = (
      JSON.parse(readFileSync(`${root}openapi/v1.json`, 'utf8')) as {
        components: { schemas: Record<string, { enum?: (string | null)[] }> };
      }
    ).components.schemas;
    const editions = readFileSync(`${root}../../service/Watchpoint.Licensing.Format/Editions.cs`, 'utf8');
    const words = [
      ...[...editions.matchAll(/^ +\["(\w+)"\] = new EditionDefaults/gm)].map(
        (match) => `licence.editions.${match[1]}`,
      ),
      ...Object.entries({
        RequestStatus: ['requests.status', 'requests.next'],
        RequestKind: ['requests.kinds'],
        LicenceModelKind: ['licence.models'],
        ItemKind: ['licence.items'],
        LicenceType: ['review.types'],
        CheckKind: ['checks'],
        FlagKind: ['flags.kinds'],
        OrganisationKind: ['organisations.kinds'],
      }).flatMap(([name, places]) =>
        places.flatMap((place) =>
          (schemas[name]?.enum ?? []).filter((word) => word !== null).map((word) => `${place}.${word}`),
        ),
      ),
    ];
    expect(words.length).toBeGreaterThan(25);
    expect(words.filter((key) => !(key in texts))).toEqual([]);

    // What the portal writes into its record, and the fields that it finds wrong in an order.
    const portal = globSync(`${root}../Watchpoint.Portal/*/**/*.cs`)
      .filter((file) => !/[\\/](?:bin|obj)[\\/]/.test(file))
      .map((file) => readFileSync(file, 'utf8'))
      .join('');
    const actions = [
      ...portal.matchAll(
        /"((?:account|flag|installation|licence|order|organisation|partner|product|request|serviceAccount)\.[a-zA-Z]+)"/g,
      ),
    ]
      .filter((match) => !/^partner\.(?:admin|user)$/.test(match[1] ?? '')) // roles
      .map((match) => `audit.actions.${match[1]}`);
    expect(actions.length).toBeGreaterThan(25);
    expect(actions.filter((key) => !(key in texts))).toEqual([]);
    const wrong = [...portal.matchAll(/(?:new\((?:line|line\.Line|header\.Line|0)|Check\(.*), "(\w+)"\)/g)].map(
      (match) => `wrongLine.${match[1]}`,
    );
    expect(wrong.length).toBeGreaterThan(15);
    expect(wrong.filter((key) => !(key in texts))).toEqual([]);

    const outcomes = `${root}../Watchpoint.Portal/Web/Outcome.cs`;
    expect(existsSync(outcomes)).toBe(true);
    const codes = [...readFileSync(outcomes, 'utf8').matchAll(/"(portal\.[\w.]+)"/g)].map((match) => match[1] ?? '');
    expect(codes.length).toBeGreaterThan(30);
    const errors = read('en', 'errors');
    // A site hears these at its check-in, and never a person on a page.
    expect(codes.filter((code) => !(code in errors) && !code.startsWith('portal.checkIn.'))).toEqual([]);
  });

  it('LPT-U-113 a person changes the language: the texts, the direction, and the next visit', async () => {
    await show(<CustomerPages />, fakePortal());
    await screen.findByLabelText('Password'); // before, the page asks who is signed in
    await userEvent.selectOptions(screen.getByLabelText('Language'), 'العربية');
    expect(await screen.findByRole('heading', { name: 'تسجيل الدخول' })).toBeTruthy();
    expect(document.documentElement.dir).toBe('rtl');
    expect(document.documentElement.lang).toBe('ar');
    expect(document.title).toContain('تسجيل الدخول');
    expect(startLanguage()).toBe('ar');
  });
});
