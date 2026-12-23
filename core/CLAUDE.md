# core/ — superbot-core (Go) + dashboard (core/web, SvelteKit)

Skill obligatoria: `.claude/skills/superbot-core-go/SKILL.md`. Spec: `docs/04_CAPA_DATOS.md`.

## Estructura
```
core/
├─ cmd/superbot-core/main.go
├─ internal/{config,credman,pgcred,token,db,ingest,daystate,live,news,metrics,api,svc}
├─ web/                 # SvelteKit adapter-static; build embebido con embed.FS
├─ go.mod
└─ Makefile             # make build ⇒ un solo .exe (build web + go build)
```

## Reglas del componente
- Go 1.23+, `pgx`, `golang-migrate`. **Único escritor** de PostgreSQL (rol `ingest`).
- Ingesta: `fsnotify` + barrido de respaldo; validar contra `bus_schema/`; upsert idempotente en transacción; mover a `bus/archive/AAAA-MM-DD/` solo tras el commit.
- Test obligatorio: reprocesar el mismo lote 2 veces ⇒ 0 duplicados (gate F1c).
- API solo en loopback (`--listen`, por defecto `127.0.0.1:8080`); `POST /api/events` con token local de Credential Manager (`superbot-core token init|rotate`, `internal/token`); SSE en `/api/live` (`internal/live`). Reglas en `docs/04` §4 y `docs/adr/0007`.
- Contraseña de PostgreSQL en Credential Manager (`superbot/postgres`): `superbot-core db rotate`, `internal/pgcred` (`docs/04` §6). Nunca por flag ni en logs.
- `internal/daystate` publica `bus/day_state.json` (`docs/04` §2, `docs/adr/0010`): ante cualquier error no se reescribe y NT8 no opera. `superbot-core risk ack` levanta `EQUITY_FLOOR`.
- Tests de integración sin Docker: `SUPERBOT_TEST_PG_ADMIN_URL` apunta a una base vacía y descartable con superusuario.
- Dinero y precios: `numeric` en SQL, decimal en Go (nunca `float64` para dinero).
- `embed`: para que `go vet` no falle sin build del front, el directorio embebido debe existir siempre (`web/build/.gitkeep` + `//go:embed all:web/build`).

## Verificación
```
cd core/web && npm ci && npm run check && npm run build   # si existe package.json
cd core && go vet ./... && go run honnef.co/go/tools/cmd/staticcheck@latest ./... && go test ./...
```

## Antes de pedir merge
`contract-guardian` si toca ingesta, API o modelos; `security-reviewer` si toca `internal/api` o auth.
