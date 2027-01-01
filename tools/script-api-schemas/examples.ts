// Uses every part of the script API once. It has to compile (generate.mts); nothing runs it.
/// <reference path="../../types/script-api/watchpoint.d.ts" />
import { on, devices, commands, alarms, events, notify, http, storage, automations, time, log, virtual, messages, WatchpointError } from "watchpoint";
on.event({ path: "doorPosition.forced", scope: { locations: ["Building A"] } }, async (e) => {
  const door = await devices.get(e.source);
  for (const cam of await door.linked("cameraViews")) await commands.send(cam, "ptz.gotoPreset", { preset: "door" });
  const a = await alarms.raise({ title: `Forced: ${door.name}`, priority: 800, source: door });
  await alarms.close(a, { report: "x" });
});
on.property({ device: "Room 101 temperature", property: "measurement.value" }, (c) => { log.info(c.value, c.previous); });
on.alarm({ transition: "acknowledged", rule: "std.ac.door.forced" }, (c) => { log.info(c.alarm.title); });
on.commandResult({ command: "openable.open" }, (r) => { log.info(r.succeeded); });
on.schedule({ cron: "0 20 * * 1-5" }, () => {});
on.schedule({ calendar: "night", edge: "start" }, async () => {});
on.webhook<{ count: number }>("occupancy-in", { schema: {} }, async (r) => { await storage.set("n", r.body.count); return { status: 200 }; });
on.message<number>("counts", (m) => { const n: number = m.payload; log.info(n); });
export async function countPeople(zone: string): Promise<number> {
  const n = await storage.get<number>(zone);
  const door = await devices.get("Door");
  if ((await door.prop("doorPosition.position")) === "open") log.warn("x");
  const h = await door.history("a.b", { from: new Date(time.now().getTime() - 1000), bucketSeconds: 60 }); log.info(h.length);
  const r = await http.fetch("https://x.example.com/a", { method: "POST", body: { a: 1 } }); if (r.ok) log.info(await r.json());
  await events.emit("x", { a: 1 }); await notify.send({ to: { groups: ["g"] }, subject: "s", body: "b" }); await messages.publish("counts", 1);
  await automations.run("k", {}, { timeoutSeconds: 5 });
  await virtual.define({ id: "a", name: "A", type: "generic.sensor", location: "B" });
  try { await devices.find({ types: ["ac.door"] }); } catch (e) { if (e instanceof WatchpointError) log.info(e.code); }
  return n ?? 0;
}
