const mask = '***';

/** The names of src/service/Watchpoint.Health/Internal/Bundle/SecretNames.cs: a part of a name, or a whole word of it. */
const fragments =
  /password|passwd|pwd|passphrase|secret|token|apikey|authorization|authkey|privkey|privatekey|credential|cookie|community|connectionstring|bearer|sessionid|sessionkey/;
const wholeWords = ['pin', 'sid'];

/** The value is only looked at: it can hold another pair. */
const jsonMember = /"(?<name>[^"\\]{1,128})"\s*:\s*(?=(?<value>"(?:[^"\\]|\\.)*"|-?\d[\d.eE+-]*|true|false))/g;
const pair = /(?<![\w.-])(?<name>[A-Za-z_][\w.-]{0,80})\s*[=:]\s*(?=(?<value>"(?:[^"\\]|\\.)*"|[^\s&;,"]+))/g;

/**
 * Everybody can read the log of a CI job. This masks what the diagnostic bundle of the product masks (Redactor.MaskSecrets), and a
 * signed token without a name.
 */
export function maskSecrets(text: string): string {
  let result = text.replace(
    /(-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----)[\s\S]*?(-----END [A-Z0-9 ]*PRIVATE KEY-----|$)/g,
    `$1${mask}$2`,
  );
  result = maskValues(result, jsonMember, `"${mask}"`)
    .replace(
      /(\bAuthorization\s*:\s*)(?:(?:Bearer|Basic|Digest|Negotiate|NTLM|Token|ApiKey)\s+)?[^\s"]+/gi,
      `$1${mask}`,
    )
    .replace(/(\bBearer\s+)[\w.~+/=-]+/gi, `$1${mask}`)
    .replace(/\beyJ[\w-]+\.[\w-]+\.[\w-]*/g, mask);
  return maskValues(result, pair, mask).replace(/(\b[a-z][a-z0-9+.-]*:\/\/)[^/\s:@"]+:[^/\s@"]*@/gi, `$1${mask}@`);
}

/**
 * Masks what is typed into the fields of a page as Playwright writes it (`ariaSnapshot`): it shows a password as it is, and the name
 * of the field is in the language of the page.
 */
export function maskTyped(page: string): string {
  let field = -1;
  return page
    .split('\n')
    .map((line) => {
      const indent = line.search(/\S/);
      if (indent > field && field >= 0) {
        // The value is a line of its own when the field has a placeholder too.
        return /^\s*- \/placeholder:/.test(line) ? line : `${line.slice(0, indent)}${mask}`;
      }
      const typed = /^\s*- '?textbox(?: "(?:[^"\\]|\\.)*")?(?: \[[^\]]*\])*'?:/.exec(line);
      field = typed ? indent : -1;
      return typed && line.length > typed[0].length ? `${typed[0]} ${mask}` : line;
    })
    .join('\n');
}

function maskValues(text: string, pattern: RegExp, masked: string): string {
  let result = '';
  let position = 0;
  for (const match of text.matchAll(pattern)) {
    const { name = '', value = '' } = match.groups ?? {};
    if (match.index < position || !isSecret(name)) {
      continue;
    }
    const start = match.index + match[0].length;
    result += text.slice(position, start) + masked;
    position = start + value.length;
  }
  return result + text.slice(position);
}

function isSecret(name: string): boolean {
  const words = (name.match(/[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+/g) ?? []).map((word) => word.toLowerCase());
  return fragments.test(words.join('')) || wholeWords.some((word) => words.includes(word));
}
