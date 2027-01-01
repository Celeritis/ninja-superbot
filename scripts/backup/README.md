# Respaldo y restauración de NinjaTrader 8

Copia cifrada de la instalación completa, sin cerrar NinjaTrader. Requiere Windows PowerShell 5.1, consola de administrador y 7-Zip.

**El respaldo contiene tokens de sesión y datos de cuentas: nunca va al repositorio.**

| Paso | Comando (desde la raíz del repo, con `powershell -ExecutionPolicy Bypass -File`) |
|---|---|
| Guardar la clave, una vez | `scripts\backup\Respaldar.ps1 -ConfigurarClave` |
| Respaldar | `scripts\backup\Respaldar.ps1 -Destinos <carpeta1>,<carpeta2>` |
| Ensayar sin tocar nada | `scripts\backup\Restaurar.ps1 -Archivo <x.7z> -Carpeta <carpeta vacía>` |
| Restaurar | `scripts\backup\Restaurar.ps1 -Archivo <x.7z> -EnLugar` |
| Restaurar para otro usuario | lo mismo, con `-SinTokens` |

## Qué incluye
- `Documents\NinjaTrader 8`: código, plantillas, espacios de trabajo, configuración, base de datos e historial. Sin cachés ni navegador embebido. Reproducción (`db\replay`), solo con `-ConReproduccion`.
- `C:\SuperBot`, `config` y todas las carpetas de `work` (sin `.venv`, `venv`, `respaldos` ni `backup-nt8`), volcado de PostgreSQL, tareas programadas `SuperBot*` y accesos del Escritorio.
- `-Extras` agrega archivos sueltos, como el instalador de NinjaTrader de la misma versión.

## Qué no incluye
- La clave del respaldo y las credenciales `superbot/*` de Credential Manager: se vuelven a cargar a mano.
- El programa NinjaTrader: instalar la misma versión antes de restaurar.

## Restaurar
1. Sin posiciones abiertas y con las estrategias apagadas, cerrar NinjaTrader.
2. Ejecutar `Restaurar.ps1 -EnLugar`. Restaura `nt8`; lo demás se elige con `-Componentes nt8,superbot,work\cartera-demo` o `-Componentes todo`.
3. Abrir NinjaTrader, tildar "Modo de simulación global" y revisar cuentas simuladas, estrategias y parámetros antes de conectar.
4. PostgreSQL, si hace falta: crear la base `superbot` vacía y los roles, `pg_restore -h 127.0.0.1 -U postgres -d superbot superbot.dump` y después `migrate ... force <n>`, con `<n>` la última migración aplicada. El volcado no trae `schema_migrations`, porque el usuario `ingest` no puede leerla.

Para volver atrás: cerrar NinjaTrader y devolver el contenido de `work\backup-nt8\previo_*`.

La carpeta de ensayo y `previo_*` contienen tokens en claro: borrarlas al terminar de verificar.
