package daystate

import (
	"context"
	"errors"
	"fmt"
	"io/fs"
	"os"
	"path/filepath"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

// heartbeatFresh: por debajo de esta edad la estrategia sigue corriendo
// (mismo umbral que el watchdog, docs/03 §4).
const heartbeatFresh = 60 * time.Second

// ErrStrategyRunning: el ack no llega a un LOCKED en memoria de NT8.
var ErrStrategyRunning = errors.New("la estrategia sigue activa con EQUITY_FLOOR: deshabilitala en NT8, esperá 60 s, repetí el comando y volvé a habilitarla")

// AckStore registra el RISK_ACK (internal/db).
type AckStore interface {
	// AckEquityFloor levanta el EQUITY_FLOOR vigente. false si no había.
	AckEquityFloor(ctx context.Context, now time.Time) (bool, error)
}

// Ack levanta EQUITY_FLOOR tras la revisión manual (docs/02 §7). Devuelve
// false si no había ninguno vigente. Ante un heartbeat que no se puede
// interpretar falla: no se puede afirmar que la estrategia esté detenida.
func Ack(ctx context.Context, busDir string, reg *ingest.Registry, store AckStore, now time.Time) (bool, error) {
	raw, err := os.ReadFile(filepath.Join(busDir, "heartbeat.json"))
	switch {
	case errors.Is(err, fs.ErrNotExist):
	case err != nil:
		return false, err
	default:
		row, err := reg.ReadJSON(ingest.KindHeartbeat, "heartbeat.json", raw)
		if err != nil {
			return false, err
		}
		ts, err := time.Parse(time.RFC3339Nano, fmt.Sprint(row.Values["ts"]))
		if err != nil {
			return false, fmt.Errorf("heartbeat.json: %w", err)
		}
		if row.Values["state_reason"] == "EQUITY_FLOOR" && now.Sub(ts) < heartbeatFresh {
			return false, ErrStrategyRunning
		}
	}
	return store.AckEquityFloor(ctx, now)
}
