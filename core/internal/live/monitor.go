// Package live vigila bus/heartbeat.json, lo valida contra el contrato y lo
// difunde a los clientes SSE de /api/live. Además registra en system_events
// cada cambio de heartbeat.state_reason a un valor no nulo (docs/04 §2).
// heartbeat.json no se persiste fila por fila.
package live

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"sync"
	"time"
	_ "time/tzdata" // America/New_York también en Windows sin zoneinfo

	"github.com/fsnotify/fsnotify"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

const (
	// Component de los eventos de estado de la estrategia (docs/04 §2).
	componentNT8 = "nt8"
	// componentLive: errores propios del monitor.
	componentLive = "core.live"
	// maxHeartbeatBytes: el heartbeat real ronda 250 bytes.
	maxHeartbeatBytes = 64 << 10
	// DefaultMaxSubscribers: clientes SSE simultáneos.
	DefaultMaxSubscribers = 16
)

var marketTZ = mustLoadLocation("America/New_York")

func mustLoadLocation(name string) *time.Location {
	loc, err := time.LoadLocation(name)
	if err != nil {
		panic(err)
	}
	return loc
}

// ErrTooManySubscribers: se alcanzó MaxSubscribers.
var ErrTooManySubscribers = errors.New("demasiados clientes de /api/live")

// Store es lo que el monitor necesita de la base (internal/db).
type Store interface {
	RecordEvent(ctx context.Context, e ingest.SystemEvent) error
	// LastEventCode: code del último evento de component con ts en [from, to).
	LastEventCode(ctx context.Context, component string, from, to time.Time) (string, bool, error)
}

// Snapshot es el último heartbeat válido.
type Snapshot struct {
	Heartbeat  json.RawMessage // contenido del archivo, ya validado
	TS         time.Time       // heartbeat.ts
	ReceivedAt time.Time       // cuando el core lo leyó
}

// Monitor lee heartbeat.json con fsnotify más un sondeo de respaldo.
type Monitor struct {
	Path           string // ruta de heartbeat.json
	Registry       *ingest.Registry
	Store          Store
	Log            *slog.Logger
	Poll           time.Duration // sondeo de respaldo; 0 ⇒ 2 s
	MaxSubscribers int           // 0 ⇒ DefaultMaxSubscribers
	Now            func() time.Time

	mu     sync.Mutex
	latest *Snapshot
	subs   map[chan Snapshot]struct{}

	// Estado del worker (Check no es concurrente).
	lastHash    [32]byte
	haveHash    bool
	invalidSent bool   // HEARTBEAT_INVALID ya registrado en esta racha
	reasonKnown bool   // lastReason es confiable para reasonDay
	reasonDay   string // día ET (YYYY-MM-DD) de lastReason
	lastReason  string // "" = null
}

func (m *Monitor) now() time.Time {
	if m.Now != nil {
		return m.Now()
	}
	return time.Now()
}

// Run vigila el archivo hasta que ctx termine.
func (m *Monitor) Run(ctx context.Context) error {
	poll := m.Poll
	if poll <= 0 {
		poll = 2 * time.Second
	}
	w, err := fsnotify.NewWatcher()
	if err != nil {
		return err
	}
	defer w.Close()
	if err := w.Add(filepath.Dir(m.Path)); err != nil {
		return fmt.Errorf("vigilar %s: %w", filepath.Dir(m.Path), err)
	}
	name := filepath.Base(m.Path)
	t := time.NewTicker(poll)
	defer t.Stop()
	m.checkLogged(ctx)
	for {
		select {
		case <-ctx.Done():
			return nil
		case ev, ok := <-w.Events:
			if !ok {
				return errors.New("watcher cerrado")
			}
			if filepath.Base(ev.Name) == name && ev.Op&(fsnotify.Create|fsnotify.Write|fsnotify.Rename) != 0 {
				m.checkLogged(ctx)
			}
		case err, ok := <-w.Errors:
			if !ok {
				return errors.New("watcher cerrado")
			}
			m.Log.Warn("watcher heartbeat", "err", err)
		case <-t.C:
			m.checkLogged(ctx)
		}
	}
}

func (m *Monitor) checkLogged(ctx context.Context) {
	if err := m.Check(ctx); err != nil && ctx.Err() == nil {
		m.Log.Error("heartbeat", "err", err)
	}
}

// Check lee el archivo una vez. Un archivo sin cambios no se reprocesa. Si
// falla la base, el contenido no se marca como visto y se reintenta en el
// próximo sondeo.
func (m *Monitor) Check(ctx context.Context) error {
	raw, err := readLimited(m.Path)
	if errors.Is(err, os.ErrNotExist) {
		return nil // sin heartbeat todavía: /api/live lo informa como stale
	}
	if err != nil {
		return err
	}
	h := sha256.Sum256(raw)
	if m.haveHash && h == m.lastHash {
		return nil
	}
	if err := m.process(ctx, raw); err != nil {
		return err
	}
	m.lastHash, m.haveHash = h, true
	return nil
}

func readLimited(path string) ([]byte, error) {
	f, err := os.Open(path)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	raw, err := io.ReadAll(io.LimitReader(f, maxHeartbeatBytes+1))
	if err != nil {
		return nil, err
	}
	if len(raw) > maxHeartbeatBytes {
		return nil, fmt.Errorf("%s supera %d bytes", path, maxHeartbeatBytes)
	}
	return raw, nil
}

func (m *Monitor) process(ctx context.Context, raw []byte) error {
	row, err := m.Registry.ReadJSON(ingest.KindHeartbeat, filepath.Base(m.Path), raw)
	var inv *ingest.ErrInvalid
	if errors.As(err, &inv) {
		return m.invalid(ctx, inv)
	}
	if err != nil {
		return err
	}
	ts, err := time.Parse(time.RFC3339Nano, fmt.Sprint(row.Values["ts"]))
	if err != nil {
		return m.invalid(ctx, &ingest.ErrInvalid{Path: filepath.Base(m.Path),
			Errors: []ingest.ValidationError{{Line: 1, Column: "ts", Msg: err.Error()}}})
	}
	m.invalidSent = false
	m.publish(Snapshot{Heartbeat: json.RawMessage(raw), TS: ts.UTC(), ReceivedAt: m.now().UTC()})
	return m.trackReason(ctx, ts, row.Values)
}

// invalid registra un único HEARTBEAT_INVALID por racha de archivos
// inválidos; el último válido se sigue sirviendo (y se verá stale).
func (m *Monitor) invalid(ctx context.Context, inv *ingest.ErrInvalid) error {
	m.Log.Warn("heartbeat inválido", "err", inv)
	if m.invalidSent {
		return nil
	}
	if err := m.Store.RecordEvent(ctx, ingest.SystemEvent{
		TS: m.now().UTC(), Component: componentLive, Level: "ERROR", Code: "HEARTBEAT_INVALID",
		Message: inv.Error(), Payload: map[string]any{"file": inv.Path, "errors": inv.Errors},
	}); err != nil {
		return err
	}
	m.invalidSent = true
	return nil
}

// trackReason aplica docs/04 §2: cada cambio de state_reason a no nulo ⇒
// una fila en system_events. La vuelta a null observada reinicia la
// comparación (LOCK → RESUME → LOCK registra dos filas). Sin estado en
// memoria para el día ET (arranque o día nuevo) se compara con el último
// evento nt8 de ese día en la base, para no duplicar tras un reinicio.
func (m *Monitor) trackReason(ctx context.Context, ts time.Time, v map[string]any) error {
	reason, _ := v["state_reason"].(string)
	etTS := ts.In(marketTZ)
	day := etTS.Format(time.DateOnly)
	if !m.reasonKnown || m.reasonDay != day {
		if reason == "" {
			m.reasonKnown, m.reasonDay, m.lastReason = true, day, ""
			return nil
		}
		from := time.Date(etTS.Year(), etTS.Month(), etTS.Day(), 0, 0, 0, 0, marketTZ)
		code, ok, err := m.Store.LastEventCode(ctx, componentNT8, from, from.AddDate(0, 0, 1))
		if err != nil {
			return err
		}
		if ok && code == reason {
			m.reasonKnown, m.reasonDay, m.lastReason = true, day, reason
			return nil
		}
	} else if reason == m.lastReason {
		return nil
	} else if reason == "" {
		m.lastReason = ""
		return nil
	}

	detail, _ := v["state_detail"].(string)
	msg := detail
	if msg == "" {
		msg = reason
	}
	if err := m.Store.RecordEvent(ctx, ingest.SystemEvent{
		TS: ts.UTC(), Component: componentNT8, Level: ReasonLevel(reason), Code: reason,
		Message: msg, Payload: v,
	}); err != nil {
		return err
	}
	m.reasonKnown, m.reasonDay, m.lastReason = true, day, reason
	m.Log.Info("state_reason", "state", v["state"], "reason", reason)
	return nil
}

// ReasonLevel: nivel de system_events por state_reason (docs/04 §2).
func ReasonLevel(reason string) string {
	switch reason {
	case "EQUITY_FLOOR":
		return "CRITICAL"
	case "CONFIG_INVALID", "ORDER_REJECTED", "DISCONNECTED":
		return "ERROR"
	case "DAILY_LOSS", "WEEKLY_LOSS", "MANUAL_LOCK":
		return "WARN"
	default:
		return "INFO"
	}
}

func (m *Monitor) publish(s Snapshot) {
	m.mu.Lock()
	defer m.mu.Unlock()
	m.latest = &s
	for ch := range m.subs {
		select {
		case ch <- s:
		default: // cliente lento: se queda con el último
			select {
			case <-ch:
			default:
			}
			ch <- s
		}
	}
}

// Latest devuelve el último heartbeat válido, si hubo alguno.
func (m *Monitor) Latest() (Snapshot, bool) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.latest == nil {
		return Snapshot{}, false
	}
	return *m.latest, true
}

// Subscribe registra un cliente. El canal guarda solo el último snapshot
// pendiente; cancel lo da de baja.
func (m *Monitor) Subscribe() (<-chan Snapshot, func(), error) {
	limit := m.MaxSubscribers
	if limit <= 0 {
		limit = DefaultMaxSubscribers
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.subs == nil {
		m.subs = map[chan Snapshot]struct{}{}
	}
	if len(m.subs) >= limit {
		return nil, nil, ErrTooManySubscribers
	}
	ch := make(chan Snapshot, 1)
	m.subs[ch] = struct{}{}
	var once sync.Once
	return ch, func() {
		once.Do(func() {
			m.mu.Lock()
			delete(m.subs, ch)
			m.mu.Unlock()
		})
	}, nil
}
