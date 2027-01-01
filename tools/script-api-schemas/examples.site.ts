// With the names of a site filled in, as the editor does it: a wrong name, place, property or value is an error.
/// <reference path="../../types/script-api/watchpoint.d.ts" />
import { devices } from "watchpoint";
declare module "watchpoint" {
  interface SiteTypes {
    devices: { "Main entrance": "ac.door"; "Cam 1": "video.camera" };
    properties: { "ac.door": { "doorPosition.position": "open" | "closed" }; "video.camera": { "x.y": number } };
    locations: "Building A";
  }
}
const door = await devices.get("Main entrance");
const p: "open" | "closed" | null = await door.prop("doorPosition.position");
// @ts-expect-error unknown path
await door.prop("x.y");
// @ts-expect-error unknown value
if (p === "broken") {}
// @ts-expect-error unknown name
await devices.get("Main entrnce");
// @ts-expect-error unknown place
await devices.find({ locations: ["Building B"] });
await devices.get("0190f3f0-0000-7000-8000-000000000001");
for (const d of await devices.find({ locations: ["Building A"] })) await d.prop("any.thing");
export {};
