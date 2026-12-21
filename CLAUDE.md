# CLAUDE.md — Ninja SuperBot

Doble bot para trading intradía de futuros **MES** en **NinjaTrader 8**: estrategia ORB 15 min + filtro VWAP (C#), orquestador RPA 24/7 en Windows (Python), núcleo de datos y API (Go + PostgreSQL 17) y dashboard SvelteKit embebido en el binario Go.

**Repo público.** Nunca versionar credenciales, cuentas del broker, `config/live/`, `.env`, ni exports de operaciones reales.

## Mapa del repo — leé el CLAUDE.md del componente antes de tocarlo

| Ruta | Qué es | Reglas | Skill |
|---|---|---|---|
| `nt8/` | Estrategia `OrbVwapMes` + módulos + tests xUnit | `nt8/CLAUDE.md` | `ninjascript-dev` |
| `orchestrator/` | RPA Python: scheduler, watchdog, ATI, Telegram | `orchestrator/CLAUDE.md` | `rpa-orchestrator` |
| `core/` | Go: ingesta del bus, noticias, métricas, API; `core/web/` SvelteKit | `core/CLAUDE.md` | `superbot-core-go` |
| `db/migrations/` | Migraciones `golang-migrate` | `db/CLAUDE.md` | `superbot-core-go` |
| `bus_schema/` | JSON Schemas del bus (**contrato**) | `bus_schema/CLAUDE.md` | — |
| `docs/` | Especificación 00–05 + `adr/` | — | `backtest-validation` (gates) |
| `scripts/` | Deploy a NT8 y utilidades | — | — |

## Especificación (fuente de verdad)
- `docs/01_CONTEXTO_GENERAL.md`: objetivo, decisiones D1–D12, horarios.
- `docs/02_ESTRATEGIA_ORB_VWAP.md`: reglas y parámetros de la estrategia.
- `docs/03_ARQUITECTURA_DOBLE_BOT.md`: ciclo del RPA, **contrato del bus (§3)**, kill switch, seguridad.
- `docs/04_CAPA_DATOS.md`: esquema SQL, ingesta, API, dashboard.
- `docs/05_ROADMAP_FASES.md`: fases, **gates (única fuente)** y Definition of Done.

Si el código y la spec difieren, **gana la spec**. Si la spec está mal, proponé el cambio; no lo resuelvas en el código.

## Invariantes (no negociables)
1. Solo el bot de trading envía órdenes. El RPA solo enciende, vigila, apaga y, en emergencia, hace FLATTEN por ATI.
2. Go es el **único escritor** de PostgreSQL. El RPA reporta por `POST /api/events`.
3. Bus: escritura atómica (`.tmp` → rename), `ts` en UTC ISO-8601, validado contra `bus_schema/`.
4. Lógica de mercado en ET; almacenamiento en UTC; ART solo en reportes.
5. Sin look-ahead: OR y señales solo con barras cerradas.
6. Ingesta idempotente: reprocesar el mismo `bus/` ⇒ 0 duplicados.
7. Servicios en `127.0.0.1`; secretos en Windows Credential Manager (`keyring`/DPAPI).

## Comandos por componente
| Componente | Verificación local (igual que CI) |
|---|---|
| nt8 | `dotnet test nt8/tests -c Release` (Windows; `net48`, C# 7.3) |
| orchestrator | `cd orchestrator && uv sync && uv run ruff check . && uv run mypy --strict . && uv run pytest` |
| core | `cd core && go vet ./... && go test ./...` (si existe `core/web/package.json`, primero `cd web && npm ci && npm run build`) |
| web | `cd core/web && npm ci && npm run check && npm run build` |
| db | `migrate -path db/migrations -database "$PG_URL" up` → `down -all` → `up` (ida y vuelta limpia) |
| bus_schema | `pipx run check-jsonschema --check-metaschema bus_schema/*.schema.json` |

CI (`.github/workflows/ci.yml`) corre solo los componentes modificados; el check obligatorio es **`ci-ok`**.

## Flujo de trabajo
- `1 tarea = 1 rama = 1 PR`. Rama desde `main`: `feat|fix|chore|docs/<area>/<tema>`.
- Commits: Conventional Commits en español (`feat(nt8): filtro de noticias`).
- PR en draft hasta tener tests en verde; título `<area>: <cambio>`; etiqueta `area:*`; milestone de la fase (F1c…F4).
- `main` está protegida: solo PR, `ci-ok` obligatorio. **Nunca** merge, force-push ni push directo: el merge lo hace René.
- Cambios en `bus_schema/`, migraciones ya mergeadas, parámetros de riesgo, `.github/` o `.claude/settings.json`: **proponer y esperar aprobación**.
- Decisión de diseño nueva ⇒ ADR en `docs/adr/NNNN-titulo.md` (`/adr`) + fila D# en `docs/01`.

## Definition of Done
Ver `docs/05_ROADMAP_FASES.md`. Atajo: `/dod`.

## Subagentes (`.claude/agents/`)
- `risk-reviewer`: auditoría de lógica de trading y riesgo (look-ahead, RiskGuard, kill switch). Obligatorio antes de pedir merge de cambios en `nt8/` o en parámetros.
- `security-reviewer`: secretos, superficie de red, privilegios, Telegram, ACL del bus. Obligatorio para `orchestrator/`, `core/internal/api` y `.github/`.
- `contract-guardian`: verifica que un cambio respete `docs/03` §3, `bus_schema/` y `docs/04`.

## Si falta algo
Si falta un repo, secreto, herramienta, dato o decisión: decilo en el primer mensaje y detenete. No mockees, no inventes valores, no cambies la spec para que el código pase.
