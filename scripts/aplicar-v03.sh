#!/usr/bin/env bash
# Aplica el overlay v0.3 sobre el repo: elimina el layout viejo y commitea la nueva estructura.
# Uso (Git Bash, desde la raíz del repo, DESPUÉS de descomprimir el overlay encima):
#   bash scripts/aplicar-v03.sh
set -euo pipefail

git rev-parse --is-inside-work-tree >/dev/null
git remote get-url origin | grep -q 'Celeritis/ninja-superbot' || { echo "No es el repo ninja-superbot"; exit 1; }
[ "$(git branch --show-current)" = "main" ] || { echo "Ejecutar en la rama main"; exit 1; }
[ -f CLAUDE.md ] && grep -q 'Mapa del repo' CLAUDE.md || { echo "El overlay no está descomprimido en la raíz"; exit 1; }

git pull --ff-only

echo "== Eliminando layout viejo"
for d in trading-bot rpa data dashboard contracts infra; do
  if git ls-files --error-unmatch "$d" >/dev/null 2>&1; then git rm -r -q "$d"; fi
  rm -rf "$d"
done

echo "== Quitando .gitkeep de carpetas que ya tienen contenido"
for k in .claude/agents .claude/skills .claude/commands .github/workflows .github/ISSUE_TEMPLATE docs/adr scripts; do
  if [ -f "$k/.gitkeep" ]; then git rm -q --cached "$k/.gitkeep" 2>/dev/null || true; rm -f "$k/.gitkeep"; fi
done

git add -A
git add --renormalize .
git status --short

git commit -m "refactor: layout v0.3 alineado a la spec, capa Claude Code y CI

- Layout nt8/ orchestrator/ core/ db/ bus_schema/ (docs/04 §7)
- CLAUDE.md raíz y por componente; skills en .claude/skills
- Subagentes risk-reviewer, security-reviewer, contract-guardian
- Comandos /dod /adr /gate-check
- CI con filtro por rutas y check agregador ci-ok; gitleaks
- Docs 00–05 versionados; gates con fuente única en docs/05
- ADR 0001 y 0002; decisiones D10–D12"

git push
echo "== Listo. Siguiente: bash scripts/github-config.sh"
