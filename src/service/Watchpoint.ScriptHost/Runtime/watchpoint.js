// The "watchpoint" module (SCR §7): the runtime built by bootstrap.js, handed over through import.meta (never a global).
const api = import.meta.wp;
export const on = api.on;
export const log = api.log;
export const time = api.time;
export const devices = api.devices;
export const commands = api.commands;
export const alarms = api.alarms;
export const events = api.events;
export const notify = api.notify;
export const http = api.http;
export const storage = api.storage;
export const automations = api.automations;
export const virtual = api.virtual;
export const messages = api.messages;
export const WatchpointError = api.WatchpointError;
