---
name: superbot-core-go
description: Construir superbot-core en Go (ingesta del bus, esquema PostgreSQL, noticias, métricas, API y dashboard SvelteKit embebido) del proyecto Ninja SuperBot.
---

# superbot-core (Go + PostgreSQL + SvelteKit) — reglas

## Estructura (`core/`)
```
cmd/superbot-core/main.go
internal/config  internal/db (pgx pool)  internal/ingest (fsnotify)
internal/news    internal/metrics        internal/api (chi/net/http)
internal/svc     (servicio Windows: golang.org/x/sys/windows/svc)
web/             (SvelteKit adapter-static → build embebido con embed.FS)
```

## Base
1. PostgreSQL 17, migraciones `golang-migrate` en `/db/migrations` (`NNNN_desc.up.sql` / `.down.sql`).
2. Esquema según `docs/04_CAPA_DATOS.md`; todo `timestamptz` UTC; `numeric` para precios y dinero.
3. Roles: `ingest` (RW), `app_ro` (RO), `admin`. El core usa `ingest`; el dashboard lee por la API con `app_ro`.
4. Índices: PK compuestas indicadas, BRIN en `bars_1m.ts`, B-tree en `trades.entry_ts`, `signals.ts`.

## Ingesta
1. Único escritor de la base.
2. `fsnotify` + barrido periódico de respaldo (por si se pierde un evento).
3. Validar contra `bus_schema`; inválido ⇒ `bus/rejected/` + `system_events`.
4. Upsert idempotente en transacción; mover a `bus/archive/AAAA-MM-DD/` solo tras commit.
5. Test obligatorio: reprocesar el mismo lote dos veces ⇒ 0 duplicados.

## API
- Escucha solo `127.0.0.1:8080`. `POST /api/events` con token local (Credential Manager).
- SSE en `/api/live` leyendo `heartbeat.json`. Cada cambio de `state_reason` a no nulo ⇒ fila en `system_events` (`docs/04` §2).
- Endpoints según `docs/04_CAPA_DATOS.md` §4; JSON con `ts` UTC.

## Dashboard (SvelteKit)
- `adapter-static`, sin SSR; gráficos con una librería liviana (uPlot o ECharts).
- Mostrar horas en ET y ART; vistas 1–6 de la spec.

## Calidad
`go vet`, `staticcheck`, tests con `testcontainers` o una base de test local; `make build` produce un solo `.exe`.

## Entrega
Código completo por archivo, migraciones up/down, `Makefile`, instrucciones de instalación del servicio y de Postgres.
