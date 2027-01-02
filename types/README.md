# types — standard type library v0

Capabilities, device/server types, symbols and translations embedded into the model module.
See [spec SCM §6](../Architecture/specs/SCM-schemas-and-types.md#6-standard-type-library-v0-types).

```
capabilities/<capId>.json        17 capabilities (health, doorPosition, lockable, …)
device-types/<typeId>.json       10 types (generic.server, ac.door, ac.reader, …)
symbols/<typeId>/<state>.svg     one SVG per overall state + default.svg (48×48, colours from CSS variables)
i18n/en.json, fr.json, ar.json   derived translation keys (SCM §3.2); fr/ar machine-assisted, needs-review
rules/<templateKey>.json         12 alarm rule templates (ALM §4.4), named by `defaultAlarmRules`
script-api/watchpoint.d.ts       what scripts may call (SCR §7); schemas.json is made from it by tools/script-api-schemas
```

Check every change with:

```bash
dotnet run --project tools/wptypes -- validate types --strict-i18n
```

A `defaultAlarmRules` id that no `rules/` file of the library or its dependencies defines is reported as a warning.
