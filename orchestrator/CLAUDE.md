# orchestrator/ — Bot RPA (Python 3.12)

Skill obligatoria: `.claude/skills/rpa-orchestrator/SKILL.md`. Spec: `docs/03_ARQUITECTURA_DOBLE_BOT.md` §2–§5.

## Proyecto
- Gestor: **uv** (`pyproject.toml` + `uv.lock` versionado). Python 3.12.
- Dependencias dev obligatorias: `ruff`, `mypy`, `pytest`, `pytest-asyncio`.
- Módulos según la skill: `main.py`, `scheduler.py`, `premarket.py`, `nt_control.py`, `recovery.py`, `lock.py`, `review.py`, `watchdog.py`, `ati.py`, `notifier.py`, `bus.py`, `events.py`.
- Modelos del bus con `pydantic`, **generados o validados contra `bus_schema/`**, nunca redefinidos a mano con otros campos.

## Reglas del componente
- Nunca envía órdenes de entrada. Única acción de mercado: `FLATTENEVERYTHING` por ATI.
- Acciones destructivas: evento + Telegram **antes y después**.
- Jobs idempotentes; reintentos con backoff y tope ⇒ `LOCKED` + alerta.
- Secretos por `keyring`. `config.example.yaml` sin secretos; `config.yaml` real fuera del repo.
- pywinauto: backend `uia`, localizar por `auto_id` de la lista permitida (`docs/03` §4.2), timeouts explícitos, captura en `logs/screens/` (nunca con el inicio de sesión abierto).
- Código que depende de Windows (`pywinauto`, `win32*`) aislado detrás de interfaces para poder testear el resto con dobles.

## Verificación
`cd orchestrator && uv sync && uv run ruff check . && uv run mypy --strict . && uv run pytest`
CI corre en `windows-latest`.

## Antes de pedir merge
Subagente `security-reviewer` (Telegram, secretos, privilegios) y, si toca watchdog/ATI, `risk-reviewer`.
