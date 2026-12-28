/**
 * Records what a node answers to the requests of the operation UI, for compare.mts beside this file. It runs as a scenario:
 *
 *   cp tools/answer-types/record.spec.ts tests/e2e/scenarios/M6/ANSWERS-api.spec.ts
 *   WP_ANSWERS=/tmp/answers.json pnpm --filter @watchpoint/e2e run e2e ANSWERS --trace off
 *
 * and is removed there afterwards. The answers are those of a test node with false data. A request that is refused is written to the
 * output with its reason; a list that is empty here is not compared.
 */
import { writeFileSync } from "node:fs";
import { test } from "@playwright/test";
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  startNode,
  videoSettings,
} from "../../harness/index.ts";
test("ANSWERS of a node", async () => {
  test.setTimeout(150_000);
  const node = await startNode({
    seed: "m6-video.json",
    settings: await videoSettings(),
  });
  const out: Record<string, unknown> = {};
  try {
    const a = await ApiDriver.signIn(adminLogin, adminPassword);
    const rec = async (
      key: string,
      path = key.split(" ")[1] as string,
      body?: unknown,
      headers?: Record<string, string>,
    ) => {
      const method = key.split(" ")[0] as string;
      const token = await (
        a as unknown as { auth: { getAccessToken(): Promise<string> } }
      ).auth.getAccessToken();
      const r = await fetch(node.url + path, {
        method,
        headers: {
          authorization: `Bearer ${token}`,
          ...headers,
          ...(body ? { "content-type": "application/json" } : {}),
        },
        ...(body ? { body: JSON.stringify(body) } : {}),
      });
      const text = await r.text();
      if (!r.ok) {
        console.log("refused:", key, r.status, text.slice(0, 300));
        return undefined;
      }
      out[key] = text === "" ? null : JSON.parse(text);
      return out[key] as any;
    };
    const until = async (f: () => Promise<unknown>) => {
      for (let i = 0; i < 40; i++) {
        const v = await f();
        if (v) return v as any;
        await new Promise((r) => setTimeout(r, 500));
      }
      return undefined;
    };
    const door = await a.device("door-0001");
    const cam = await a.device("cam-0001");
    const ana = await a.device("ana-0001");
    await a.publish("l", [
      {
        ref: { type: "registry.link", id: crypto.randomUUID() },
        operation: "create",
        content: { from: cam.id, to: ana.id, kind: "cameraViews" },
      },
    ]);
    await a.raw("POST", "/api/v1/alarm-rules", {
      body: {
        id: crypto.randomUUID(),
        key: "e2e.recorded",
        name: { default: "R", translations: {} },
        enabled: true,
        scope: {
          devices: [ana.id],
          types: ["generic.analog-input"],
          system: false,
        },
        trigger: { type: "state", condition: "device.measurement.value > 30" },
        priority: 150,
        startDelay: "PT0S",
        endDelay: "PT0S",
        lifecycle: {
          acknowledgeRequired: true,
          reportRequired: false,
          autoCloseWhenResolvedAndAcknowledged: true,
          allowCloseWhileActive: false,
          repeat: "counter",
          maxShelve: null,
        },
        actions: [],
        escalation: [],
        version: 0,
      },
    });
    await a.setSimulatorSettings("Simulator", {
      failures: [],
      scenario: JSON.stringify({
        steps: [
          { at: "PT2S", device: "ana-0001", set: { "measurement.value": 35 } },
        ],
      }),
    });
    const alarm = await until(async () => (await a.alarms(ana.id))[0]);
    for (const p of [
      "system/info",
      "system/status",
      "locations",
      "devices",
      "servers",
      "connections",
      "site",
      "custom-fields",
      "me/permissions",
      "auth/oidc/providers",
      "alarms",
      "automations",
      "synoptics",
      "users",
      "user-groups",
      "events",
      "history/alarms",
      "commands",
      "reports/runs",
      "report-templates",
      "report-schedules",
      "report-people",
      "report-people/groups",
      "video/gateways",
    ])
      await rec(
        `GET /api/v1/${p}`,
        /^(events|history.alarms)$/.test(p)
          ? `/api/v1/${p}?from=${new Date(Date.now() - 3600_000).toISOString()}&to=${new Date(Date.now() + 60_000).toISOString()}`
          : undefined,
      );
    await rec(
      "GET /api/v1/report-schedules/recipients",
      "/api/v1/report-schedules/recipients?kind=user",
    );
    for (const s of ["", "/state", "/links", "/commands"])
      await rec(
        `GET /api/v1/devices/{}${s}`,
        `/api/v1/devices/${s === "/links" ? ana.id : door.id}${s}`,
      );
    const d = out["GET /api/v1/devices/{}"] as any;
    await rec(
      "GET /api/v1/types/{}/versions/{}",
      `/api/v1/types/${d.type.id}/versions/${d.type.version}`,
    );
    await rec(
      "GET /api/v1/video/cameras/{}/capabilities",
      `/api/v1/video/cameras/${cam.id}/capabilities`,
    );
    await rec(
      "POST /api/v1/video/cameras/{}/live",
      `/api/v1/video/cameras/${cam.id}/live`,
      { profile: "sub" },
    );
    const now = Date.now();
    const iso = (m: number) => new Date(now + m).toISOString();
    await rec(
      "POST /api/v1/video/cameras/{}/playback",
      `/api/v1/video/cameras/${cam.id}/playback`,
      { start: iso(-600_000) },
    );
    await rec(
      "GET /api/v1/video/cameras/{}/timeline",
      `/api/v1/video/cameras/${cam.id}/timeline?from=${iso(-7200_000)}&to=${iso(0)}`,
    );
    await rec(
      "GET /api/v1/synoptics/for-device/{}",
      `/api/v1/synoptics/for-device/${door.id}`,
    );
    await rec(
      "GET /api/v1/synoptics/for-location/{}",
      `/api/v1/synoptics/for-location/${door.locationId}`,
    );
    await rec("GET /api/v1/alarms/{}", `/api/v1/alarms/${alarm?.id}`);
    await rec(
      "GET /api/v1/history/alarms/{}",
      `/api/v1/history/alarms/${alarm?.id}?raisedAt=${encodeURIComponent(alarm?.raisedAt ?? "")}`,
    );
    await rec("POST /api/v1/alarms/acknowledge", undefined, {
      ids: [alarm?.id],
    });
    const accepted = await rec("POST /api/v1/commands", undefined, {
      target: { deviceIds: [door.id, (await a.device("door-0002")).id] },
      command: "doorMode.setMode",
      arguments: { mode: "unlocked" },
      reason: "x",
      clientCommandId: crypto.randomUUID(),
    });
    if (accepted) {
      await rec("GET /api/v1/commands");
      const g = (accepted as any).groupId;
      if (g)
        await rec(
          "GET /api/v1/command-groups/{}",
          `/api/v1/command-groups/${g}`,
        );
    }
    await rec("POST /api/v1/auth/step-up", undefined, {
      password: adminPassword,
    });
    await rec("POST /api/v1/events/notes", undefined, {
      text: "x",
      devices: [door.id],
    });
    const job = await rec("POST /api/v1/events/export", undefined, {
      format: "csv",
      query: { from: iso(-3600_000), to: iso(0) },
    });
    if (job) {
      await new Promise((r) => setTimeout(r, 1500));
      await rec("GET /api/v1/jobs/{}", `/api/v1/jobs/${job.jobId}`);
    }
    await new Promise((r) => setTimeout(r, 2500));
    for (const p of ["events", "history/alarms"])
      await rec(
        `GET /api/v1/${p}`,
        `/api/v1/${p}?from=${iso(-3600_000)}&to=${iso(60_000)}`,
      );
  } finally {
    writeFileSync(
      process.env["WP_ANSWERS"] ?? "answers.json",
      JSON.stringify(out, null, 1),
    );
    await node.dispose();
  }
});
