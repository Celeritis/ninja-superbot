package daystate

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/shopspring/decimal"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

type fakeStore struct {
	st     State
	err    error
	window Window
	onRead func()
	acks   int
}

func (f *fakeStore) DayState(_ context.Context, w Window) (State, error) {
	f.window = w
	if f.onRead != nil {
		f.onRead()
	}
	return f.st, f.err
}

func (f *fakeStore) AckEquityFloor(context.Context, time.Time) (bool, error) {
	f.acks++
	return true, nil
}

func registry(t *testing.T) *ingest.Registry {
	t.Helper()
	reg, err := ingest.LoadRegistry(filepath.Join("..", "..", "..", "bus_schema"))
	if err != nil {
		t.Fatal(err)
	}
	return reg
}

// now: martes 12/01/2027 10:20 ET.
var now = time.Date(2027, 1, 12, 15, 20, 4, 120_900_000, time.UTC)

func newPublisher(t *testing.T, st *fakeStore) *Publisher {
	t.Helper()
	p := New(t.TempDir(), registry(t), st, slog.New(slog.NewTextHandler(io.Discard, nil)))
	p.Now = func() time.Time { return now }
	return p
}

func touch(t *testing.T, elem ...string) {
	t.Helper()
	path := filepath.Join(elem...)
	if err := os.MkdirAll(filepath.Dir(path), 0o750); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, nil, 0o600); err != nil {
		t.Fatal(err)
	}
}

func publish(t *testing.T, p *Publisher) map[string]any {
	t.Helper()
	if err := p.Publish(context.Background()); err != nil {
		t.Fatal(err)
	}
	raw, err := os.ReadFile(filepath.Join(p.BusDir, FileName))
	if err != nil {
		t.Fatal(err)
	}
	var m map[string]any
	if err := json.Unmarshal(raw, &m); err != nil {
		t.Fatal(err)
	}
	return m
}

func TestWindowAt(t *testing.T) {
	for _, c := range []struct{ at, date, week, from, to string }{
		{"2027-01-12T15:20:00Z", "2027-01-12", "2027-01-11", "2027-01-12T05:00:00Z", "2027-01-13T05:00:00Z"},
		{"2027-01-12T04:59:59Z", "2027-01-11", "2027-01-11", "2027-01-11T05:00:00Z", "2027-01-12T05:00:00Z"}, // lunes 23:59 ET
		{"2027-01-11T04:59:59Z", "2027-01-10", "2027-01-04", "2027-01-10T05:00:00Z", "2027-01-11T05:00:00Z"}, // domingo: semana anterior
		{"2027-03-14T16:00:00Z", "2027-03-14", "2027-03-08", "2027-03-14T05:00:00Z", "2027-03-15T04:00:00Z"}, // inicio de horario de verano: 23 h
	} {
		at, _ := time.Parse(time.RFC3339, c.at)
		w := WindowAt(at)
		if w.Date != c.date || w.WeekStart != c.week ||
			w.DayFrom.UTC().Format(time.RFC3339) != c.from || w.DayTo.UTC().Format(time.RFC3339) != c.to ||
			w.WeekFrom.In(marketTZ).Format("2006-01-02 15:04") != c.week+" 00:00" {
			t.Errorf("%s: %+v", c.at, w)
		}
	}
}

func TestPublishState(t *testing.T) {
	st := &fakeStore{st: State{
		Sim: Run{LongTaken: 1, RealizedPnL: decimal.RequireFromString("-27.48"),
			WeekBeforeToday: decimal.RequireFromString("-31.9600")},
		Live:      Run{Winner: true},
		LockCodes: []string{"DISCONNECTED", "WEEKLY_LOSS", "DAILY_LOSS"},
	}}
	p := newPublisher(t, st)
	touch(t, p.BusDir, "bars_1m_20270112T151900000Z.csv") // las velas no afectan
	touch(t, p.BusDir, "trades_20270112T151900000Z.csv.tmp")
	m := publish(t, p)
	sim := m["sim"].(map[string]any)
	if m["ts"] != "2027-01-12T15:20:04.120Z" || m["date_et"] != "2027-01-12" || m["complete"] != true ||
		m["incomplete_reason"] != nil || m["lock_reason"] != "WEEKLY_LOSS" ||
		sim["long_taken"] != 1.0 || sim["realized_pnl_usd"] != -27.48 || sim["week_pnl_before_today_usd"] != -31.96 ||
		m["live"].(map[string]any)["winner"] != true {
		t.Fatalf("%v", m)
	}
	if st.window != WindowAt(now) {
		t.Fatalf("ventana %+v", st.window)
	}
	if _, err := os.Stat(filepath.Join(p.BusDir, FileName+".tmp")); !os.IsNotExist(err) {
		t.Fatal("quedó el .tmp")
	}
}

func TestIncomplete(t *testing.T) {
	for _, c := range []struct {
		file     string
		complete bool
	}{
		{"signals_20270112T150000000Z.csv", false},
		{"trades.csv", false},
		{"rejected/trades_20270112T150000000Z.csv", false},
		{"rejected/trades_20270112T150000000Z.1.csv", false},
		{"rejected/signals_20270111T050000000Z.csv", false}, // lunes 00:00 ET
		{"rejected/signals_20270111T045959999Z.csv", true},  // domingo 23:59 ET
		{"rejected/trades.csv", false},                      // sin sello: cuenta siempre
		{"rejected/trades_20279999T150000000Z.csv", false},  // sello ilegible
		{"rejected/bars_1m_20270112T150000000Z.csv", true},  // no afecta
		{"archive/2027-01-12/trades_20270112T150000000Z.csv", true},
	} {
		p := newPublisher(t, &fakeStore{})
		touch(t, p.BusDir, c.file)
		m := publish(t, p)
		if m["complete"] != c.complete || (m["incomplete_reason"] == nil) != c.complete {
			t.Errorf("%s: complete=%v reason=%v", c.file, m["complete"], m["incomplete_reason"])
		}
	}
}

// Un lote que se archiva mientras se lee la base se informa pendiente: el
// listado va antes que la lectura.
func TestListsBusBeforeReadingDB(t *testing.T) {
	st := &fakeStore{}
	p := newPublisher(t, st)
	lote := filepath.Join(p.BusDir, "trades_20270112T152000000Z.csv")
	touch(t, lote)
	st.onRead = func() { _ = os.Remove(lote) }
	if m := publish(t, p); m["complete"] != false {
		t.Fatalf("%v", m)
	}
	if m := publish(t, p); m["complete"] != true {
		t.Fatalf("%v", m)
	}
}

func TestFailureKeepsPreviousFile(t *testing.T) {
	st := &fakeStore{}
	p := newPublisher(t, st)
	publish(t, p)
	path := filepath.Join(p.BusDir, FileName)
	before, _ := os.ReadFile(path)
	p.Now = func() time.Time { return now.Add(time.Minute) }

	st.err = errors.New("base caída")
	if p.Publish(context.Background()) == nil {
		t.Fatal("se esperaba error")
	}
	st.err, st.st.LockCodes = nil, []string{"OTRO"}
	if p.Publish(context.Background()) == nil {
		t.Fatal("un bloqueo desconocido no debe publicarse como null")
	}
	if after, _ := os.ReadFile(path); string(after) != string(before) {
		t.Fatal("el archivo cambió pese al error")
	}
}

func TestRunNotify(t *testing.T) {
	reads := make(chan struct{}, 10)
	st := &fakeStore{onRead: func() { reads <- struct{}{} }}
	p := newPublisher(t, st)
	p.Interval = time.Hour
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan error, 1)
	go func() { done <- p.Run(ctx) }()
	for i := 0; i < 2; i++ { // arranque y Notify
		select {
		case <-reads:
		case <-time.After(5 * time.Second):
			t.Fatal("sin publicar")
		}
		p.Notify()
	}
	cancel()
	if err := <-done; err != nil {
		t.Fatal(err)
	}
}

func TestAck(t *testing.T) {
	hb := func(age time.Duration, state, reason string) string {
		return `{"ts":"` + now.Add(-age).Format(tsLayout) + `","state":"` + state + `","position":0,"avg_px":null,` +
			`"daily_pnl":0,"connected":true,"strategy_version":"0.1.0","state_reason":` + reason + `,"state_detail":null}`
	}
	for _, c := range []struct {
		name, content string
		ok            bool
	}{
		{"sin heartbeat", "", true},
		{"estrategia activa y bloqueada", hb(10*time.Second, "LOCKED", `"EQUITY_FLOOR"`), false},
		{"estrategia detenida", hb(61*time.Second, "LOCKED", `"EQUITY_FLOOR"`), true},
		{"activa sin el bloqueo", hb(10*time.Second, "ARMED", "null"), true},
		{"ilegible", "{", false},
	} {
		dir, st := t.TempDir(), &fakeStore{}
		if c.content != "" {
			if err := os.WriteFile(filepath.Join(dir, "heartbeat.json"), []byte(c.content), 0o600); err != nil {
				t.Fatal(err)
			}
		}
		acked, err := Ack(context.Background(), dir, registry(t), st, now)
		if acked != c.ok || (err == nil) != c.ok || (st.acks == 1) != c.ok {
			t.Errorf("%s: acked=%v err=%v", c.name, acked, err)
		}
		if strings.Contains(c.name, "bloqueada") && !errors.Is(err, ErrStrategyRunning) {
			t.Errorf("%s: %v", c.name, err)
		}
	}
}

func TestSyncErrorBlocksPublish(t *testing.T) {
	p := newPublisher(t, &fakeStore{})
	p.Sync = func(context.Context) error { return errors.New("pendiente") }
	if p.Publish(context.Background()) == nil {
		t.Fatal("se esperaba error")
	}
	if _, err := os.Stat(filepath.Join(p.BusDir, FileName)); !os.IsNotExist(err) {
		t.Fatal("no debía publicar")
	}
}
