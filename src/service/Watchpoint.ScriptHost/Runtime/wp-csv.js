// @wp/csv (SCR §5): RFC 4180 CSV parsing and formatting.
export function parse(text, options = {}) {
  const delimiter = options.delimiter ?? ',';
  const rows = [];
  let row = [];
  let field = '';
  let quoted = false;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quoted) {
      if (c === '"') {
        if (text[i + 1] === '"') { field += '"'; i++; } else { quoted = false; }
      } else {
        field += c;
      }
    } else if (c === '"' && field.length === 0) {
      quoted = true;
    } else if (c === delimiter) {
      row.push(field); field = '';
    } else if (c === '\n' || c === '\r') {
      if (c === '\r' && text[i + 1] === '\n') i++;
      row.push(field); rows.push(row); row = []; field = '';
    } else {
      field += c;
    }
  }
  if (field.length > 0 || row.length > 0) { row.push(field); rows.push(row); }
  if (options.header !== true || rows.length === 0) return rows;
  const [names, ...data] = rows;
  return data.map((r) => Object.fromEntries(names.map((n, i) => [n, r[i] ?? ''])));
}

export function stringify(rows, options = {}) {
  const delimiter = options.delimiter ?? ',';
  const cell = (v) => {
    const s = v === null || v === undefined ? '' : String(v);
    return /["\r\n]/.test(s) || s.includes(delimiter) ? '"' + s.replace(/"/g, '""') + '"' : s;
  };
  return rows.map((r) => r.map(cell).join(delimiter)).join('\r\n');
}
