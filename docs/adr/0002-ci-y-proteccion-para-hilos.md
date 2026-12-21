# 0002 · CI obligatorio y protección de `main` para trabajo con hilos

**Estado:** Propuesto · **Fecha:** 2026-12-20

## Contexto
El desarrollo se hace con hilos de Claude Code que actúan con la identidad GitHub de René (`Celeritis`), único dueño del repo. Con la protección inicial:
- "Revisión de code owners" no se puede satisfacer: GitHub no permite aprobar el propio PR, así que cada merge exige saltear la regla.
- `enforce_admins = false` permite que cualquier sesión con la identidad del admin empuje directo a `main`.
- En hilos cloud **no** se ejecutan los hooks ni los permisos de `.claude/settings.json`; no pueden ser la barrera de seguridad.

## Decisión
1. Un único workflow `ci.yml` con filtro por rutas y un job agregador **`ci-ok`**; es el único check obligatorio.
2. Protección de `main`: PR obligatorio (0 aprobaciones), `ci-ok` obligatorio y actualizado con `main` (strict), historial lineal, sin force-push ni borrado, **`enforce_admins = true`**.
3. CODEOWNERS se mantiene para documentar responsabilidad y pedir revisión automática, sin requerir su aprobación.
4. El merge es manual y lo hace René. Las instrucciones del proyecto prohíben a los hilos hacer merge.
5. `.claude/settings.json` deniega force-push, push a `main` y `gh pr merge` en sesiones locales (defensa en profundidad).

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Mantener revisión de code owners | Parece más estricto | Impracticable con un solo dueño; se saltea en cada merge |
| Segunda cuenta revisora | Revisión real | Gestión de otra identidad; overhead para un solo desarrollador |
| Workflows separados por componente como checks obligatorios | Simple | Un workflow omitido por filtro de rutas bloquea el merge |

## Consecuencias
- (+) Nada entra a `main` sin CI verde, tampoco desde una sesión con identidad de admin.
- (+) Un solo check obligatorio, estable aunque se agreguen componentes.
- (−) René también necesita PR para cambios triviales (incluida documentación).
- Riesgo residual: un hilo con tu identidad podría mergear un PR con CI verde. Mitigado por las instrucciones, la denegación local de `gh pr merge` y la revisión de René.
