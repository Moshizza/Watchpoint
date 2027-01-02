import { expect, it } from 'vitest';
import { maskSecrets, maskTyped } from '../../../tests/e2e/harness/mask.ts';

// In pieces, so that no scanner takes the examples for real ones.
const keyBegin = '-----BEGIN ' + 'PRIVATE KEY-----';
const keyEnd = '-----END ' + 'PRIVATE KEY-----';
const signedToken = ['eyJhbGciOiJIUzI1NiJ9', 'eyJzdWIiOiJIaWRkZW4ifQ', 'Hidden-signature'].join('.');

it.each([
  [
    'connection string',
    'Database Host=db;Username=wp;Password=Hidden-1;Port=5432',
    'Database Host=db;Username=wp;Password=***;Port=5432',
  ],
  ['authorization header', 'Request with Authorization: Bearer Hidden-2', 'Request with Authorization: ***'],
  ['bearer token without its header', 'sent Bearer Hidden-2 to it', 'sent Bearer *** to it'],
  ['address with a password', 'Camera rtsp://admin:Hidden-3@camera/1', 'Camera rtsp://***@camera/1'],
  [
    'JSON members',
    '{"clientSecret":"Hidden-4","pin":1234,"name":"kept"}',
    '{"clientSecret":"***","pin":"***","name":"kept"}',
  ],
  ['exception', 'InvalidOperationException: token=Hidden-5 refused', 'InvalidOperationException: token=*** refused'],
  ['private key', `${keyBegin}\nHidden\nHidden\n${keyEnd}\nnext line`, `${keyBegin}***${keyEnd}\nnext line`],
  ['private key that is cut off', `first\n${keyBegin}\nHidden\nHidden`, `first\n${keyBegin}***`],
  ['signed token without a name', `got ${signedToken} back`, 'got *** back'],
])('TST-U-022 the log of a failed scenario shows no secret: %s', (_, line, masked) => {
  expect(maskSecrets(line)).toBe(masked);
});

it('TST-U-022 the log of a failed scenario keeps what is no secret', () => {
  const line = '[12:00:01 INF] Listening on http://127.0.0.1:5000, spinning=no, 3 of 4 copies';
  expect(maskSecrets(line)).toBe(line);
});

it('TST-U-026 the log of a failed scenario shows a page without what is typed into its fields', () => {
  const page = [
    '- heading "Connexion" [level=1]',
    '- textbox "Identifiant": Hidden-login',
    '- textbox "Mot de passe" [active] [ref=e3]: Hidden-1',
    '- textbox: Hidden-2',
    '- \'textbox "Code: 6 chiffres"\': "12 34: 56"',
    '- group:',
    '  - textbox "كلمة المرور":',
    '    - /placeholder: Not hidden',
    '    - text: Hidden-3',
    '  - textbox "Empty"',
    '  - button "Se connecter"',
  ];
  expect(maskTyped(page.join('\n')).split('\n')).toEqual([
    '- heading "Connexion" [level=1]',
    '- textbox "Identifiant": ***',
    '- textbox "Mot de passe" [active] [ref=e3]: ***',
    '- textbox: ***',
    '- \'textbox "Code: 6 chiffres"\': ***',
    '- group:',
    '  - textbox "كلمة المرور":',
    '    - /placeholder: Not hidden',
    '    ***',
    '  - textbox "Empty"',
    '  - button "Se connecter"',
  ]);
});
