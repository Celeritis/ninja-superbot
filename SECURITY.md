# Política de seguridad

## Reporte de vulnerabilidades
Usá **Security → Report a vulnerability** (reporte privado de GitHub). No abras issues públicos con detalles explotables.

## Reglas del repositorio (público)
- Prohibido versionar: credenciales, tokens, PIN, `chat_id` de Telegram, números de cuenta, `.env`, `config/live/`, exports de operaciones reales, rutas con nombres de usuario reales.
- Secretos en tiempo de ejecución: Windows Credential Manager (`keyring` / DPAPI).
- Servicios escuchando solo en `127.0.0.1`; acceso remoto únicamente por Tailscale/WireGuard.
- Escaneo de secretos con push protection y `gitleaks` en CI.

## Si se filtra un secreto
1. Revocarlo y rotarlo **de inmediato** (reescribir el historial no alcanza: el repo es público).
2. Registrar el incidente en un issue privado o nota fuera del repo.
3. Revisar logs de acceso del servicio afectado.
