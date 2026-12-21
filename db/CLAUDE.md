# db/ — Migraciones PostgreSQL 17

Spec: `docs/04_CAPA_DATOS.md` §1, §2 y §6.

- Herramienta: `golang-migrate`. Archivos `db/migrations/NNNN_descripcion.up.sql` y `.down.sql`, numeración correlativa de 4 dígitos.
- **Una migración mergeada no se edita nunca.** Los cambios van en una migración nueva.
- Todo `timestamptz` en UTC; `numeric` para precios y dinero; PK e índices según la spec (BRIN en `bars_1m.ts`).
- Roles `ingest` (RW), `app_ro` (RO) y `admin` creados por migración, **sin contraseñas** en el SQL (se asignan fuera, desde Credential Manager).
- Cada `down` revierte exactamente su `up`. CI verifica `up` → `down -all` → `up` sobre Postgres 17 vacío.
- Cambios de esquema ⇒ actualizar `docs/04` en el mismo PR y pasar por `contract-guardian`. Requieren aprobación de René.
