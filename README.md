# Ninja SuperBot

Doble bot para trading intradía de futuros **MES** en **NinjaTrader 8**: estrategia ORB + VWAP (C#), orquestador RPA 24/7 en Windows (Python), núcleo de datos y API (Go + PostgreSQL 17) y dashboard SvelteKit.

> Proyecto de ingeniería en fase de validación. **No es asesoramiento financiero.** El trading de futuros con apalancamiento puede causar pérdidas superiores a lo esperado.

| Componente | Ruta | Stack |
|---|---|---|
| Bot de trading | `nt8/` | NinjaScript C# |
| Bot RPA | `orchestrator/` | Python 3.12, pywinauto, APScheduler |
| Core de datos + API | `core/` | Go 1.23+, pgx |
| Dashboard | `core/web/` | SvelteKit (embebido en Go) |
| Esquema | `db/migrations/` | PostgreSQL 17, golang-migrate |
| Contrato del bus | `bus_schema/` | JSON Schema |

**Documentación:** [`docs/`](docs/) (especificación 01–05 y ADRs). **Para Claude Code:** [`CLAUDE.md`](CLAUDE.md).

**Estado:** fase F1c (ver [`docs/05_ROADMAP_FASES.md`](docs/05_ROADMAP_FASES.md)).

Licencia MIT.
