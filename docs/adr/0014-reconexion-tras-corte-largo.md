# 0014 · Reconexión tras un corte largo

**Estado:** Propuesto · **Fecha:** 2026-12-23

## Contexto
Pruebas del ADR 0011 en la VM (Sim101, datos en vivo, NT8 8.1.9.3), con una regla de firewall solo para NinjaTrader:

| Corte sin posición | Resultado |
|---|---|
| 20 s | Precios y órdenes vuelven a los 7 y 10 s de terminado; rearme a los 48 s; sin huecos de velas |
| 180 s | A los 105 s NT8 registra `Panic`, cierra la conexión y deshabilita la estrategia. La red volvió 77 s después y no se reconectó |

Del segundo salen tres problemas:
1. Nadie reconecta ni reactiva. `docs/02` §7.1 supone que la estrategia sigue viva durante todo el corte.
2. Al reactivarla a mano quedaron 13 velas de 1 min sin enviar al core.
3. El watchdog de `docs/03` §4 haría FLATTEN a los 60 s de heartbeat detenido, sin enlace para ejecutarlo.

Además, cada corte real sumó dos al conteo de cortes: NT8 informa la caída de precios ~2 s antes que la de órdenes. Dos cortes breves en la ventana de entrada bloqueaban el día.

No se encontró un ajuste de NT8 para alargar los reintentos. `Connection.Connect` es [pública y documentada](https://docs.ninjatrader.com/ninjascript/connect); lo que habilita una estrategia desde la grilla es interno.

## Decisión
La regla completa está en `docs/03` §4.1 y `docs/02` §7.1.
- **Reconecta** un AddOn (`SuperBotLink`); **reactiva** el RPA por UI y comprueba el heartbeat (elegido por René, 23/12/2026).
- `link.json` lleva el estado del enlace y la posición real de la cuenta: con la estrategia deshabilitada no hay heartbeat que los informe. Es un cambio de contrato (v1.4.0): `bus_schema/` se modifica en su propio PR, una vez aprobado este.
- Precios y órdenes del mismo incidente cuentan como un corte. El tope sigue en 3.
- Tras cada arranque se reenvían las velas de la sesión.

## Alternativas consideradas
| Alternativa | Pros | Contras |
|---|---|---|
| Todo desde el RPA, por UI | Sin código nuevo en NT8 | Más lento y frágil: hay que cerrar el aviso de error y elegir la conexión en un menú |
| Todo dentro de NT8 | Más rápido | Reactivar usa funciones internas sin documentar, que una actualización puede romper |
| Reiniciar NT8 | Estado limpio | Tarda más, pide iniciar sesión y apaga el modo de simulación global |

## Consecuencias
- (+) Un corte de cualquier duración se recupera sin intervención, si la sesión de NT8 sigue vigente.
- (−) Hasta que exista el RPA (F1b) la reactivación es manual. **Sin esto no se opera en vivo.**
- (−) Con posición y un corte largo, solo protege el stop del bróker. En simulación no hay ninguno.
- (−) La estrategia reactivada arranca con el conteo de cortes en cero; lo acota el tope de 3 reactivaciones por día.

## Por comprobar
- El tiempo hasta el `Panic` cuando la red no responde en lugar de rechazar (failover del router).
- Que la sesión de NT8 permita reconectar después de su renovación horaria.
- Que cerrar el aviso de error no sea necesario para que `Connect` funcione.
- Un corte de 180 s con el AddOn: sin posición y con posición.

## Referencias
`docs/02` §7.1 · `docs/03` §4.1 · ADR 0010, 0011.
