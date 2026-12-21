---
description: Verificar la Definition of Done del cambio actual antes de pedir merge
---

Verificá la Definition of Done de `docs/05_ROADMAP_FASES.md` sobre los cambios de esta rama respecto de `main` (`git diff main...HEAD`). Contexto adicional: $ARGUMENTS

1. Identificá los componentes tocados y corré sus verificaciones según la tabla "Comandos por componente" de `CLAUDE.md`. Pegá el resumen.
2. Contratos: si se tocó productor/consumidor del bus, ingesta, API, modelos o migraciones, ejecutá el subagente `contract-guardian`.
3. Riesgo: si se tocó `nt8/`, parámetros, watchdog o ATI, ejecutá `risk-reviewer`.
4. Seguridad: si se tocó `orchestrator/`, `core/internal/api`, auth, scripts o `.github/`, ejecutá `security-reviewer`.
5. Buscá secretos en el diff (tokens, PIN, `chat_id`, cuentas, rutas con usuario real).
6. Docs: ¿cambió comportamiento o contrato? ⇒ `docs/` actualizado y versión incrementada. ¿Decisión nueva? ⇒ ADR + fila D#.

Salida: checklist con ✅/❌ por ítem y lista de lo que falta. No marques el PR como listo si hay algún ❌.
