# 0001 · Estructura del repo y testeo de NinjaScript

**Estado:** Propuesto · **Fecha:** 2026-12-20

## Contexto
El repo se creó con un layout genérico (`trading-bot/ rpa/ data/ dashboard/ contracts/`) que no coincide con la especificación (`docs/04` §7) ni con las skills, que usan `nt8/ orchestrator/ core/ core/web/ db/ bus_schema/`. Además, NinjaScript solo compila dentro de NinjaTrader 8, por lo que la lógica de la estrategia no se puede verificar en CI.

## Decisión
1. Adoptar el layout de la especificación. Tests dentro de cada componente; sin `tests/` raíz.
2. Separar los módulos de `nt8/Strategies/Modules/` en **puros** (sin `using NinjaTrader.*`) y **dependientes de NT8**. Toda regla de la spec vive en módulos puros.
3. `nt8/tests/SuperBot.Tests.csproj` (xUnit, `net48`, `LangVersion 7.3`) **vincula** los `.cs` puros con `<Compile Include … Link …>`. No se distribuye DLL a NT8: NT8 compila las mismas fuentes.
4. `scripts/deploy-nt8.ps1` copia `nt8/Strategies/` a la carpeta Custom de NT8 para compilar y probar en un hilo local.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Mantener layout genérico | Ya existe | Contradice spec y skills; cada hilo lee rutas distintas |
| DLL `netstandard2.0` referenciada desde NT8 | Separación fuerte | Despliegue y versionado de DLL en NT8; fricción al depurar |
| Sin tests fuera de NT8 | Simple | Lógica de riesgo sin verificación automática |

## Consecuencias
- (+) CI verifica la lógica de la estrategia en cada PR; `LangVersion 7.3` garantiza compatibilidad de sintaxis con NT8.
- (+) Una sola fuente de rutas para docs, skills, CLAUDE.md y CI.
- (−) Disciplina de diseño: los módulos puros no pueden tocar APIs de NT8.
- Riesgo: diferencias de `TimeZoneInfo` entre runtime de tests y NT8 ⇒ CI corre en Windows.
