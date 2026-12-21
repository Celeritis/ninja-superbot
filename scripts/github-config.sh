#!/usr/bin/env bash
# Alinea la configuración de GitHub con la v0.3: labels, milestones, merge, seguridad y protección de main.
# Uso (Git Bash): bash scripts/github-config.sh
set -euo pipefail
R=Celeritis/ninja-superbot

echo "== Labels"
for l in area:trading-bot area:rpa area:data area:dashboard area:contracts; do
  gh label delete "$l" -R "$R" --yes 2>/dev/null || true
done
for l in area:nt8 area:orchestrator area:core area:web area:db area:bus-schema area:infra area:docs \
         type:feature type:bug type:adr type:spec risk:high agent-ready local-thread; do
  gh label create "$l" -R "$R" --force >/dev/null
done

echo "== Milestones (fases del roadmap)"
for t in "G0 Infra base" "G1 Backtest" "G2 Paper trading" "G3 Live validación"; do
  n=$(gh api "repos/$R/milestones?state=all" --jq ".[] | select(.title==\"$t\" and .open_issues==0 and .closed_issues==0) | .number")
  [ -n "$n" ] && gh api -X DELETE "repos/$R/milestones/$n" >/dev/null && echo "  borrado: $t"
done
existing=$(gh api "repos/$R/milestones?state=all" --jq '.[].title')
for t in "F1c Core Go + ingesta" "F1a Estrategia + BusIO" "F1b RPA básico" "F1d Dashboard 1-3" \
         "F2 Backtest y validación" "F3 Sim 24/7" "F4 Vivo"; do
  echo "$existing" | grep -qxF "$t" || { gh api "repos/$R/milestones" -f title="$t" >/dev/null; echo "  creado: $t"; }
done

echo "== Merge: solo squash, borrar rama al mergear"
gh repo edit "$R" --enable-squash-merge --enable-merge-commit=false --enable-rebase-merge=false \
  --delete-branch-on-merge --enable-auto-merge=false

echo "== Seguridad: reporte privado de vulnerabilidades y CodeQL (default setup)"
gh api -X PUT "repos/$R/private-vulnerability-reporting" >/dev/null || echo "  (no se pudo activar el reporte privado)"
gh api -X PATCH "repos/$R/code-scanning/default-setup" -f state=configured >/dev/null \
  || echo "  (CodeQL default setup: activalo en Settings → Code security si falla)"

echo "== Protección de main (ADR 0002)"
gh api -X PUT "repos/$R/branches/main/protection" --input - >/dev/null <<'JSON'
{
  "required_status_checks": { "strict": true, "contexts": ["ci-ok"] },
  "enforce_admins": true,
  "required_pull_request_reviews": { "required_approving_review_count": 0, "require_code_owner_reviews": false },
  "restrictions": null,
  "required_linear_history": true,
  "allow_force_pushes": false,
  "allow_deletions": false,
  "required_conversation_resolution": true
}
JSON

echo "== Verificación"
gh api "repos/$R/branches/main/protection" --jq '{checks: .required_status_checks.contexts, strict: .required_status_checks.strict, enforce_admins: .enforce_admins.enabled, linear: .required_linear_history.enabled}'
gh api "repos/$R/milestones" --jq '.[].title'
echo "== Listo"
