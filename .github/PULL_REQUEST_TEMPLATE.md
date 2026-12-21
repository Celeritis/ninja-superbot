## Qué y por qué
<!-- 1–3 líneas. Issue: #N -->

**Área:** `area:` · **Fase:** F1c / F1a / F1b / F1d / F2 / F3 / F4

## Definition of Done (`/dod`)
- [ ] Tests y linters del componente en verde (resumen abajo)
- [ ] CI `ci-ok` en verde
- [ ] Cumple `bus_schema/` y esquema SQL (`contract-guardian` si aplica)
- [ ] `risk-reviewer` si toca `nt8/`, parámetros, watchdog o ATI
- [ ] `security-reviewer` si toca `orchestrator/`, API, auth, scripts o `.github/`
- [ ] Sin secretos ni datos reales (repo público)
- [ ] `docs/` actualizado; versión incrementada si cambió un contrato; ADR si hubo decisión nueva

## Requiere aprobación explícita
- [ ] No aplica
- [ ] Cambia contrato (`bus_schema/`, `db/migrations/`)
- [ ] Cambia parámetros de riesgo o de la estrategia
- [ ] Cambia CI, protección o `.claude/settings.json`

## Evidencia
```
<resumen de tests / lint / informes de subagentes>
```
