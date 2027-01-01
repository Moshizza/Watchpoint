// Runs first in every script isolate (SCR §5). Evaluates to a function the host calls once with its bindings object (the only
// host object the isolate ever sees; it is never put on the global object). Locks the realm down, then builds the runtime the
// "watchpoint" module exposes and the entry points the host calls (invoke, resolve, fire).
(function (host) {
  'use strict';

  // ---------------------------------------------------------------- lockdown
  // No code generation from strings: eval, Function and the async/generator function constructors throw. (ClearScript has no
  // API for V8's --disallow-code-generation-from-strings, so the constructors are replaced in the realm itself.)
  const codegen = 'Code generation from strings is disabled in scripts.';
  const denied = (prototype) => {
    const fn = function () { throw new EvalError(codegen); };
    Object.defineProperty(fn, 'prototype', { value: prototype, writable: false, enumerable: false, configurable: false });
    return fn;
  };
  for (const sample of [function () {}, async function () {}, function* () {}, async function* () {}]) {
    const prototype = Object.getPrototypeOf(sample);
    Object.defineProperty(prototype, 'constructor', { value: denied(prototype), writable: false, enumerable: false, configurable: false });
  }
  Object.defineProperty(globalThis, 'Function', { value: Function.prototype.constructor, writable: false, enumerable: false, configurable: false });
  Object.defineProperty(globalThis, 'eval', {
    value: function () { throw new EvalError(codegen); },
    writable: false, enumerable: false, configurable: false,
  });
  // WebAssembly compiles code from bytes; shared memory and the engine's own console are not for scripts.
  for (const name of ['WebAssembly', 'SharedArrayBuffer', 'Atomics', 'console']) {
    delete globalThis[name];
  }

  // ---------------------------------------------------------------- runtime
  const pending = new Map();
  const handlers = new Map();
  const timers = new Map();
  const registrations = [];
  let loading = true;

  class WatchpointError extends Error {
    constructor(code, message, details = null) {
      super(message);
      this.name = 'WatchpointError';
      this.code = code;
      this.details = details;
    }
  }

  const fail = (text) => {
    // Host answers "!<code> <message>" for a refused call.
    const space = text.indexOf(' ');
    return new WatchpointError(text.substring(1, space < 0 ? text.length : space), space < 0 ? '' : text.substring(space + 1));
  };

  const errorInfo = (e) => (e instanceof Error
    ? [typeof e.code === 'string' && e.code.length > 0 ? e.code : 'scr.script.error', String(e.message), String(e.stack || '')]
    : ['scr.script.error', String(e), '']);

  const format = (args) => args.map((a) => {
    if (typeof a === 'string') return a;
    if (a instanceof Error) return String(a.stack || a.message);
    try { return JSON.stringify(a); } catch (e) { return String(a); }
  }).join(' ');

  const call = (method, args) => new Promise((resolve, reject) => {
    let json;
    try {
      json = JSON.stringify(args);
    } catch (e) {
      reject(new WatchpointError('scr.api.invalid_arguments', String(e.message)));
      return;
    }
    const id = host.Call(method, json === undefined ? '[]' : json);
    if (id.charAt(0) === '!') {
      reject(fail(id));
      return;
    }
    pending.set(id, { resolve, reject });
  });

  const area = (name, own) => new Proxy(own || {}, {
    get(target, member) {
      if (Object.prototype.hasOwnProperty.call(target, member)) return target[member];
      if (typeof member !== 'string' || member === 'then') return undefined;
      return (...args) => call(name + '.' + member, args);
    },
  });

  // A device is what the node says about it, with methods that ask again (SCR §7). JSON leaves them out when it is an argument.
  const methods = Object.freeze(Object.fromEntries(['state', 'prop', 'history', 'linked'].map((name) => [name, {
    enumerable: false,
    value(...args) {
      const answer = call('device.' + name, [this.id, ...args]);
      return name === 'linked' ? answer.then((all) => all.map(device)) : answer;
    },
  }])));
  const device = (info) => Object.freeze(Object.defineProperties(info, methods));

  const on = new Proxy({}, {
    get(_, kind) {
      if (typeof kind !== 'string' || kind === 'then') return undefined;
      return (...args) => {
        if (!loading) {
          throw new WatchpointError('scr.api.invalid_arguments', 'Handlers can only be registered by the top-level code of the script.');
        }
        const fn = args.pop();
        if (typeof fn !== 'function') {
          throw new TypeError('The last argument of on.' + kind + ' must be the handler function.');
        }
        // The id says what the handler listens to: a call that waited while another version was loaded finds the same handler or none.
        let what = '';
        try { what = JSON.stringify(args); } catch (e) { /* the node refuses it */ }
        const same = kind + ':' + host.Crypto('sha256', what, '').substring(0, 16);
        let id = same;
        for (let n = 2; handlers.has(id); n++) id = same + '.' + n;
        handlers.set(id, fn);
        registrations.push({ id, kind, args });
        return id;
      };
    },
  });

  const log = Object.freeze({
    debug: (...a) => host.Log(1, format(a)),
    info: (...a) => host.Log(2, format(a)),
    warn: (...a) => host.Log(3, format(a)),
    error: (...a) => host.Log(4, format(a)),
  });

  const timer = (repeat) => (fn, ms, ...args) => {
    if (typeof fn !== 'function') {
      throw new TypeError('Timers take a function (strings are not evaluated).');
    }
    const answer = host.SetTimer(Math.max(0, Number(ms) || 0), repeat);
    if (answer.charAt(0) === '!') throw fail(answer);
    const id = Number(answer);
    timers.set(id, () => fn(...args));
    return id;
  };
  const clearTimer = (id) => {
    if (timers.delete(id)) host.ClearTimer(id);
  };
  const setTimeout = timer(false);
  const setInterval = timer(true);
  for (const [name, value] of [['setTimeout', setTimeout], ['setInterval', setInterval], ['clearTimeout', clearTimer], ['clearInterval', clearTimer],
    ['console', Object.freeze({ log: log.info, info: log.info, debug: log.debug, warn: log.warn, error: log.error })]]) {
    Object.defineProperty(globalThis, name, { value, writable: false, enumerable: false, configurable: false });
  }

  const api = Object.freeze({
    on,
    log,
    time: area('time', { now: () => new Date(), setTimeout, setInterval, clearTimeout: clearTimer, clearInterval: clearTimer }),
    devices: area('devices', {
      get: async (...args) => device(await call('devices.get', args)),
      find: async (...args) => (await call('devices.find', args)).map(device),
    }),
    commands: area('commands'),
    alarms: area('alarms'),
    events: area('events'),
    notify: area('notify'),
    http: area('http', {
      fetch: async (...args) => {
        const { status, headers, body } = await call('http.fetch', args);
        return Object.freeze({ ok: status >= 200 && status < 300, status, headers: Object.freeze(headers), text: async () => body, json: async () => JSON.parse(body) });
      },
    }),
    storage: area('storage'),
    automations: area('automations'),
    virtual: area('virtual', { define: async (...args) => device(await call('virtual.define', args)) }),
    messages: area('messages'),
    WatchpointError,
  });

  const crypto = Object.freeze({
    sha256: (data) => host.Crypto('sha256', String(data), ''),
    hmacSha256: (key, data) => host.Crypto('hmac-sha256', String(data), String(key)),
  });

  const done = (invocation, value) => {
    let json;
    try {
      json = JSON.stringify(value === undefined ? null : value);
    } catch (e) {
      host.Done(invocation, false, '', 'scr.script.error', 'The handler result is not JSON: ' + e.message, '');
      return;
    }
    host.Done(invocation, true, json === undefined ? 'null' : json, '', '', '');
  };
  const failed = (invocation, e) => {
    const [code, message, stack] = errorInfo(e);
    host.Done(invocation, false, '', code, message, stack);
  };

  return Object.freeze({
    api,
    crypto,
    // The synthetic entry module calls it with the entry's namespace: exported functions become handlers "export:<name>".
    finishLoading(namespace) {
      loading = false;
      for (const name of Object.keys(namespace)) {
        if (typeof namespace[name] === 'function') {
          const id = 'export:' + name;
          handlers.set(id, namespace[name]);
          registrations.push({ id, kind: 'export', args: [name] });
        }
      }
    },
    registrations() {
      return registrations.map((r) => {
        try {
          return JSON.stringify(r);
        } catch (e) {
          return JSON.stringify({ id: r.id, kind: r.kind, args: [] });
        }
      });
    },
    invoke(id, payload, invocation) {
      const handler = handlers.get(id);
      if (handler === undefined) {
        host.Done(invocation, false, '', 'scr.script.no_handler', 'The script has no handler ' + id + '.', '');
        return;
      }
      let result;
      try {
        result = handler(JSON.parse(payload));
      } catch (e) {
        failed(invocation, e);
        return;
      }
      Promise.resolve(result).then((v) => done(invocation, v), (e) => failed(invocation, e));
    },
    resolve(id, ok, json, code, message, details) {
      const call = pending.get(id);
      if (call === undefined) return;
      pending.delete(id);
      if (ok) {
        call.resolve(json.length === 0 ? undefined : JSON.parse(json));
      } else {
        call.reject(new WatchpointError(code, message, details ? JSON.parse(details) : null));
      }
    },
    fire(id, last) {
      const callback = timers.get(id);
      if (callback === undefined) return;
      if (last) timers.delete(id);
      const report = (e) => {
        const [code, message, stack] = errorInfo(e);
        host.TimerFailed(id, code, message, stack);
      };
      try {
        Promise.resolve(callback()).catch(report);
      } catch (e) {
        report(e);
      }
    },
  });
})
