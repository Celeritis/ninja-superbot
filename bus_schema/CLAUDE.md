# bus_schema/ — Contrato del bus (JSON Schema)

Spec: `docs/03_ARQUITECTURA_DOBLE_BOT.md` §3. **Es contrato: todo cambio requiere aprobación de René.**

- Un archivo por mensaje: `day_config.schema.json`, `day_state.schema.json`, `control.schema.json`, `heartbeat.schema.json`, `link.schema.json`, `trades.schema.json`, `signals.schema.json`, `bars_1m.schema.json` (los CSV se describen como esquema de **una fila**). `api_event.schema.json` (v1.2.0) no es un archivo del bus: es el cuerpo de `POST /api/events` (RPA → core, `docs/04` §4) y sigue las mismas convenciones.
- Draft 2020-12, `$id` estable, `additionalProperties: false`, `required` con todos los campos de la tabla §3.
- Campo `version` (semver) en cada esquema. Cambio compatible ⇒ minor; incompatible ⇒ major + plan de migración en el PR. Única excepción: si ningún productor ni consumidor del mensaje está implementado en `main`, un cambio incompatible puede ir como minor, con aprobación explícita y dicho en el ADR (caso 1.1.0, `docs/adr/0006`).
- Ejemplos válidos en `bus_schema/examples/<mensaje>/*.json`; CI valida esquemas y ejemplos.
- Productores y consumidores (C#, Python, Go) se adaptan **después** de mergeado el esquema, en PRs separados.

## Convenciones v1.0.0 (ver `docs/adr/0003`); v1.1.0 suma `heartbeat.state_reason/state_detail` (`docs/adr/0006`); v1.2.0 suma `api_event` (`docs/adr/0007`); v1.3.0 suma `day_state` (`docs/adr/0010`); v1.4.0 suma `link` (`docs/adr/0014`)
- `ts`: `format: date-time` + patrón solo con sufijo `Z` y **como máximo milisegundos**. Formatos de referencia: C# `ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ")`, Python `dt.astimezone(UTC).isoformat(timespec="milliseconds").replace("+00:00", "Z")`, Go `t.UTC().Format("2006-01-02T15:04:05.000Z07:00")`. `ToString("o")`, `isoformat()` y `RFC3339Nano` por defecto **no** cumplen. `bars_1m.ts` = inicio de vela, minuto exacto; `signals.ts` = cierre de vela 5m.
- Precios MES: `number`, `exclusiveMinimum: 0`, `multipleOf: 0.25`. USD: `number` sin `multipleOf`.
- UUID v4 en minúsculas (`format: uuid` + patrón). Semver con patrón explícito.
- CSV: UTF-8 sin BOM, `,`, punto decimal, encabezado = orden de `required`, vacío = `null`. El esquema valida la fila **ya tipada**; `filters_json` se parsea a objeto antes de validar.
- Reglas entre campos expresables (`avg_px` null ⇔ flat; `reject_reason` null ⇔ `taken`) van con `if/then/else`. Las no expresables las valida el consumidor y se documentan en `description`.
- `$ref` solo internos (`#/$defs/...`); nada de referencias entre archivos, para que CI no resuelva URLs remotas.
