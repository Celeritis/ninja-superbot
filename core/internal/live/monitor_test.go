package live

import (
	"context"
	"errors"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

var schemaDir = filepath.Join("..", "..", "..", "bus_schema")

type fakeStore struct {
	events []ingest.SystemEvent
	last   map[string]string // día ET → code (base previa al arranque)
	fail   error
	froms  []time.Time
}

func (f *fakeStore) RecordEvent(_ context.Context, e ingest.SystemEvent) error {
	if f.fail != nil {
		return f.fail
	}
	f.events = append(f.events, e)
	return nil
}

// RecordEquityFloor: como la base sin RISK_ACK, una sola fila.
func (f *fakeStore) RecordEquityFloor(ctx context.Context, e ingest.SystemEvent) (bool, error) {
	for _, x := range f.events {
		if x.Component == componentNT8 && x.Code == e.Code {
			return false, f.fail
		}
	}
	err := f.RecordEvent(ctx, e)
	return err == nil, err
}

func (f *fakeStore) LastEventCode(_ context.Context, comp string, from, to time.Time) (string, bool, error) {
	if f.fail != nil {
		return "", false, f.fail
	}
	f.froms = append(f.froms, from)
	if comp != componentNT8 || to.Sub(from) < 23*time.Hour {
		return "", false, errors.New("consulta inesperada")
	}
	// Primero lo registrado en esta ejecución (como la base real).
	for i := len(f.events) - 1; i >= 0; i-- {
		e := f.events[i]
		if e.Component == comp && !e.TS.Before(from) && e.TS.Before(to) {
			return e.Code, true, nil
		}
	}
	c, ok := f.last[from.In(marketTZ).Format(time.DateOnly)]
	return c, ok, nil
}

func (f *fakeStore) codes(comp string) []string {
	var out []string
	for _, e := range f.events {
		if e.Component == comp {
			out = append(out, e.Code)
		}
	}
	return out
}

func newMonitor(t *testing.T, st *fakeStore) *Monitor {
	t.Helper()
	reg, err := ingest.LoadRegistry(schemaDir)
	if err != nil {
		t.Fatal(err)
	}
	return &Monitor{
		Path: filepath.Join(t.TempDir(), "heartbeat.json"), Registry: reg, Store: st,
		Log: slog.New(slog.NewTextHandler(io.Discard, nil)),
		Now: func() time.Time { return time.Date(2027, 1, 12, 15, 0, 0, 0, time.UTC) },
	}
}

// hb arma un heartbeat válido. reason "" = null.
func hb(ts, state, reason, detail string) string {
	r, d := "null", "null"
	if reason != "" {
		r = `"` + reason + `"`
	}
	if detail != "" {
		d = `"` + detail + `"`
	}
	return `{"ts":"` + ts + `","state":"` + state + `","position":0,"avg_px":null,"daily_pnl":-12.5,` +
		`"connected":true,"strategy_version":"0.1.0","state_reason":` + r + `,"state_detail":` + d + `}`
}

func (m *Monitor) write(t *testing.T, content string) {
	t.Helper()
	tmp := m.Path + ".tmp"
	if err := os.WriteFile(tmp, []byte(content), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.Rename(tmp, m.Path); err != nil {
		t.Fatal(err)
	}
}

func (m *Monitor) step(t *testing.T, content string) {
	t.Helper()
	m.write(t, content)
	if err := m.Check(context.Background()); err != nil {
		t.Fatalf("Check: %v", err)
	}
}

func TestReasonTransitions(t *testing.T) {
	st := &fakeStore{}
	m := newMonitor(t, st)
	if err := m.Check(context.Background()); err != nil { // sin archivo
		t.Fatal(err)
	}
	if _, ok := m.Latest(); ok {
		t.Fatal("sin archivo no debe haber snapshot")
	}
	m.step(t, hb("2027-01-12T14:30:00.000Z", "ARMED", "", ""))
	m.step(t, hb("2027-01-12T14:31:00.000Z", "LOCKED", "MANUAL_LOCK", "LOCK por Telegram"))
	m.step(t, hb("2027-01-12T14:31:10.000Z", "LOCKED", "MANUAL_LOCK", "LOCK por Telegram")) // mismo motivo
	m.step(t, hb("2027-01-12T14:40:00.000Z", "ARMED", "", ""))                              // RESUME
	m.step(t, hb("2027-01-12T14:45:00.000Z", "LOCKED", "MANUAL_LOCK", ""))                  // segundo LOCK
	m.step(t, hb("2027-01-12T15:10:00.000Z", "LOCKED", "DAILY_LOSS", ""))                   // cambio directo
	m.step(t, hb("2027-01-12T15:10:00.000Z", "LOCKED", "DAILY_LOSS", ""))                   // mismo archivo

	got := strings.Join(st.codes(componentNT8), ",")
	if got != "MANUAL_LOCK,MANUAL_LOCK,DAILY_LOSS" {
		t.Fatalf("eventos nt8 = %s", got)
	}
	e := st.events[0]
	if e.Level != "WARN" || e.Message != "LOCK por Telegram" || !e.TS.Equal(time.Date(2027, 1, 12, 14, 31, 0, 0, time.UTC)) {
		t.Fatalf("primer evento %+v", e)
	}
	if e.Payload["state"] != "LOCKED" || e.Payload["strategy_version"] != "0.1.0" {
		t.Fatalf("payload debe ser el heartbeat completo: %+v", e.Payload)
	}
	if st.events[1].Message != "MANUAL_LOCK" {
		t.Fatalf("sin state_detail el message es el código: %q", st.events[1].Message)
	}
	snap, ok := m.Latest()
	if !ok || !strings.Contains(string(snap.Heartbeat), "DAILY_LOSS") || !snap.TS.Equal(time.Date(2027, 1, 12, 15, 10, 0, 0, time.UTC)) {
		t.Fatalf("snapshot %+v", snap)
	}
}

func TestNoDuplicateAfterRestart(t *testing.T) {
	// La base ya tiene DONE/WINNER de hoy: un core recién arrancado que ve
	// el mismo motivo no lo duplica; un motivo distinto sí se registra.
	st := &fakeStore{last: map[string]string{"2027-01-12": "WINNER"}}
	m := newMonitor(t, st)
	m.step(t, hb("2027-01-12T16:00:00.000Z", "DONE", "WINNER", ""))
	if len(st.events) != 0 {
		t.Fatalf("duplicado tras reinicio: %+v", st.events)
	}
	wantFrom := time.Date(2027, 1, 12, 5, 0, 0, 0, time.UTC) // 00:00 ET (EST)
	if len(st.froms) != 1 || !st.froms[0].Equal(wantFrom) {
		t.Fatalf("día ET consultado: %v", st.froms)
	}

	m2 := newMonitor(t, st)
	m2.step(t, hb("2027-01-12T16:05:00.000Z", "DONE", "WINDOW_CLOSED", ""))
	if got := strings.Join(st.codes(componentNT8), ","); got != "WINDOW_CLOSED" {
		t.Fatalf("eventos = %s", got)
	}
}

func TestNewETDayResetsComparison(t *testing.T) {
	st := &fakeStore{}
	m := newMonitor(t, st)
	// 23:30 ET del 12 (04:30Z del 13) y 09:00 ET del 13: días ET distintos.
	m.step(t, hb("2027-01-13T04:30:00.000Z", "DONE", "WINDOW_CLOSED", ""))
	m.step(t, hb("2027-01-13T14:00:00.000Z", "DONE", "WINDOW_CLOSED", ""))
	if got := strings.Join(st.codes(componentNT8), ","); got != "WINDOW_CLOSED,WINDOW_CLOSED" {
		t.Fatalf("eventos = %s", got)
	}
}

func TestEquityFloorNotRenewedAtMidnight(t *testing.T) {
	st := &fakeStore{}
	m := newMonitor(t, st)
	notified := 0
	m.OnReason = func() { notified++ }
	m.step(t, hb("2027-01-12T16:00:00.000Z", "LOCKED", "EQUITY_FLOOR", ""))
	m.step(t, hb("2027-01-13T05:00:05.000Z", "LOCKED", "EQUITY_FLOOR", "")) // día ET nuevo
	if len(st.events) != 1 || st.events[0].Level != "CRITICAL" || notified != 1 {
		t.Fatalf("eventos %+v, avisos %d", st.events, notified)
	}
}

func TestLevels(t *testing.T) {
	want := map[string]string{
		"EQUITY_FLOOR": "CRITICAL", "CONFIG_INVALID": "ERROR", "ORDER_REJECTED": "ERROR", "DISCONNECTED": "ERROR",
		"DAILY_LOSS": "WARN", "WEEKLY_LOSS": "WARN", "MANUAL_LOCK": "WARN",
		"MODE_NO_TRADE": "INFO", "FILTER_FAIL": "INFO", "WINNER": "INFO", "MAX_TRADES": "INFO", "WINDOW_CLOSED": "INFO",
	}
	for r, lvl := range want {
		if got := ReasonLevel(r); got != lvl {
			t.Errorf("%s: %s, want %s", r, got, lvl)
		}
	}
}

func TestInvalidHeartbeatOncePerStreak(t *testing.T) {
	st := &fakeStore{}
	m := newMonitor(t, st)
	m.step(t, hb("2027-01-12T14:30:00.000Z", "ARMED", "", ""))
	m.step(t, `{"ts":"x"}`)
	m.step(t, hb("2027-01-12T14:30:10.000Z", "ARMED", "WINNER", "")) // reason con ARMED: viola el if/then
	m.step(t, `no es json`)
	if got := strings.Join(st.codes(componentLive), ","); got != "HEARTBEAT_INVALID" {
		t.Fatalf("una racha = un evento: %s", got)
	}
	snap, _ := m.Latest()
	if !strings.Contains(string(snap.Heartbeat), "14:30:00") {
		t.Fatal("un heartbeat inválido no debe reemplazar al último válido")
	}
	m.step(t, hb("2027-01-12T14:31:00.000Z", "ARMED", "", ""))
	m.step(t, `{}`)
	if n := len(st.codes(componentLive)); n != 2 {
		t.Fatalf("racha nueva tras uno válido: %d eventos", n)
	}
}

func TestStoreFailureRetries(t *testing.T) {
	st := &fakeStore{fail: errors.New("pg caído")}
	m := newMonitor(t, st)
	m.write(t, hb("2027-01-12T14:31:00.000Z", "LOCKED", "DISCONNECTED", ""))
	if err := m.Check(context.Background()); err == nil {
		t.Fatal("se esperaba error de la base")
	}
	if _, ok := m.Latest(); !ok {
		t.Fatal("el SSE debe ver el heartbeat aunque la base falle")
	}
	st.fail = nil
	if err := m.Check(context.Background()); err != nil { // mismo archivo: reintenta
		t.Fatal(err)
	}
	if got := strings.Join(st.codes(componentNT8), ","); got != "DISCONNECTED" {
		t.Fatalf("reintento: %s", got)
	}
}

func TestSubscribe(t *testing.T) {
	m := newMonitor(t, &fakeStore{})
	m.MaxSubscribers = 2
	ch, cancel, err := m.Subscribe()
	if err != nil {
		t.Fatal(err)
	}
	_, cancel2, _ := m.Subscribe()
	if _, _, err := m.Subscribe(); !errors.Is(err, ErrTooManySubscribers) {
		t.Fatalf("tercer cliente: %v", err)
	}
	cancel2()
	cancel2() // idempotente
	if _, c3, err := m.Subscribe(); err != nil {
		t.Fatalf("tras baja: %v", err)
	} else {
		c3()
	}
	// Cliente lento: se queda con el último.
	m.step(t, hb("2027-01-12T14:30:00.000Z", "ARMED", "", ""))
	m.step(t, hb("2027-01-12T14:30:10.000Z", "IN_POSITION", "", ""))
	got := <-ch
	if !strings.Contains(string(got.Heartbeat), "IN_POSITION") {
		t.Fatalf("debe llegar el último: %s", got.Heartbeat)
	}
	cancel()
}

func TestRunPicksUpChanges(t *testing.T) {
	st := &fakeStore{}
	m := newMonitor(t, st)
	m.Poll = 50 * time.Millisecond
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan error, 1)
	go func() { done <- m.Run(ctx) }()
	ch, unsub, _ := m.Subscribe()
	defer unsub()
	m.write(t, hb("2027-01-12T14:30:00.000Z", "ARMED", "", ""))
	select {
	case <-ch:
	case <-time.After(3 * time.Second):
		t.Fatal("Run no detectó el heartbeat")
	}
	cancel()
	if err := <-done; err != nil {
		t.Fatal(err)
	}
}

func TestSync(t *testing.T) {
	st := &fakeStore{}
	m := newMonitor(t, st)
	ctx := context.Background()
	if err := m.Sync(ctx); err != nil {
		t.Fatalf("sin heartbeat: %v", err)
	}
	m.write(t, hb("2027-01-12T15:00:00.000Z", "LOCKED", "DISCONNECTED", ""))
	st.fail = errors.New("base caída")
	if m.Sync(ctx) == nil {
		t.Fatal("un bloqueo sin asentar debe fallar")
	}
	st.fail = nil
	if err := m.Sync(ctx); err != nil || len(st.events) != 1 {
		t.Fatalf("%v %+v", err, st.events)
	}
	m.write(t, "{")
	for i := 0; i < 2; i++ { // también si el archivo inválido no cambió
		if m.Sync(ctx) == nil {
			t.Fatal("heartbeat inválido debe fallar")
		}
	}
}
