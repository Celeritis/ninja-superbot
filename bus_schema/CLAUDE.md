# bus_schema/ — Contrato del bus (JSON Schema)

Spec: `docs/03_ARQUITECTURA_DOBLE_BOT.md` §3. **Es contrato: todo cambio requiere aprobación de René.**

- Un archivo por mensaje: `day_config.schema.json`, `control.schema.json`, `heartbeat.schema.json`, `trades.schema.json`, `signals.schema.json`, `bars_1m.schema.json` (los CSV se describen como esquema de **una fila**).
- Draft 2020-12, `$id` estable, `additionalProperties: false`, `required` con todos los campos de la tabla §3.
- Campo `version` (semver) en cada esquema. Cambio compatible ⇒ minor; incompatible ⇒ major + plan de migración en el PR.
- Ejemplos válidos en `bus_schema/examples/<mensaje>/*.json`; CI valida esquemas y ejemplos.
- Productores y consumidores (C#, Python, Go) se adaptan **después** de mergeado el esquema, en PRs separados.
