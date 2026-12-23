package db_test

import (
	"encoding/json"
	"fmt"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"reflect"
	"slices"
	"testing"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/daystate"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
	"github.com/Celeritis/ninja-superbot/core/internal/live"
)

// addSignal inserta una señal tomada con stop de 5 pts y, si pnl != "", su
// trade cerrado con ese PnL neto.
func (e *env) addSignal(n int, day, dir, mode, pnl string) {
	e.t.Helper()
	exec := func(sql string, args ...any) {
		e.t.Helper()
		if _, err := e.store.Pool().Exec(e.ctx, sql, args...); err != nil {
			e.t.Fatal(err)
		}
	}
	exec(`INSERT INTO instruments VALUES ('MES 03-27','MES','2027-03-19',0.25,1.25) ON CONFLICT DO NOTHING`)
	exec(`INSERT INTO strategy_versions (version) VALUES ('0.1.0') ON CONFLICT DO NOTHING`)
	id := fmt.Sprintf("00000000-0000-4000-8000-%012d", n)
	exec(`INSERT INTO signals VALUES ($1, $2::date + time '15:00', $2::date, 'MES 03-27', $3, true, NULL,
		'{"stop_pts": 5}', $4, '0.1.0')`, id, day, dir, mode)
	if pnl != "" {
		exec(`INSERT INTO trades VALUES ($1, $1, 'MES 03-27', $3, $2::date + time '15:00', 6000, $2::date + time '15:30',
			6000, 5995, 6009, 5, $5::numeric, 0, $5::numeric, 0, 0, 0, 'STOP', $4, '0.1.0')`, id, day, dir, mode, pnl)
	}
}

func (e *env) addEvent(ts, comp, code string) {
	e.t.Helper()
	at, err := time.Parse(time.RFC3339, ts)
	if err != nil {
		e.t.Fatal(err)
	}
	if err := e.store.RecordEvent(e.ctx, ingest.SystemEvent{TS: at, Component: comp, Level: "WARN", Code: code, Message: code}); err != nil {
		e.t.Fatal(err)
	}
}

// Miércoles 13/01/2027 10:00 ET; la semana empieza el lunes 11.
var wed = time.Date(2027, 1, 13, 15, 0, 0, 0, time.UTC)

func (e *env) state(at time.Time) daystate.State {
	e.t.Helper()
	st, err := e.store.DayState(e.ctx, daystate.WindowAt(at))
	if err != nil {
		e.t.Fatal(err)
	}
	return st
}

func TestDayStateRuns(t *testing.T) {
	e := newEnv(t)
	if st := e.state(wed); !reflect.DeepEqual(st.Sim, daystate.Run{RealizedPnL: st.Sim.RealizedPnL, WeekBeforeToday: st.Sim.WeekBeforeToday}) {
		t.Fatalf("base vacía: %+v", st)
	}
	e.addSignal(1, "2027-01-08", "LONG", "sim", "-90")    // semana anterior
	e.addSignal(2, "2027-01-11", "LONG", "sim", "-20.50") // lunes
	e.addSignal(3, "2027-01-12", "SHORT", "sim", "")      // ayer sin cierre ⇒ −1R = −25
	e.addSignal(4, "2027-01-13", "LONG", "sim", "-10.24")
	e.addSignal(5, "2027-01-13", "SHORT", "sim", "")
	e.addSignal(6, "2027-01-13", "LONG", "live", "12.5")
	e.addSignal(7, "2027-01-13", "LONG", "backtest", "500")
	e.addSignal(8, "2027-01-14", "LONG", "sim", "-1") // posterior: no cuenta

	st := e.state(wed)
	s := st.Sim
	if s.LongTaken != 1 || s.ShortTaken != 1 || s.UnresolvedToday != 1 || s.Winner ||
		s.RealizedPnL.StringFixed(2) != "-10.24" || s.WeekBeforeToday.StringFixed(2) != "-45.50" {
		t.Errorf("sim: %+v", s)
	}
	l := st.Live
	if l.LongTaken != 1 || l.ShortTaken != 0 || l.UnresolvedToday != 0 || !l.Winner ||
		l.RealizedPnL.StringFixed(2) != "12.50" || !l.WeekBeforeToday.IsZero() {
		t.Errorf("live: %+v", l)
	}
}

func TestDayStateLocks(t *testing.T) {
	for _, c := range []struct {
		name   string
		events [][3]string
		want   []string
	}{
		{"del día", [][3]string{{"2027-01-13T05:00:00Z", "nt8", "DISCONNECTED"}}, []string{"DISCONNECTED"}},
		{"diarios de ayer", [][3]string{{"2027-01-13T04:59:59Z", "nt8", "DISCONNECTED"}, {"2027-01-12T15:00:00Z", "nt8", "DAILY_LOSS"}}, nil},
		{"semanal del lunes", [][3]string{{"2027-01-11T15:00:00Z", "nt8", "WEEKLY_LOSS"}}, []string{"WEEKLY_LOSS"}},
		{"semanal anterior", [][3]string{{"2027-01-08T15:00:00Z", "nt8", "WEEKLY_LOSS"}}, nil},
		{"piso viejo sin ack", [][3]string{{"2026-12-01T15:00:00Z", "nt8", "EQUITY_FLOOR"}}, []string{"EQUITY_FLOOR"}},
		{"piso con ack", [][3]string{{"2026-12-01T15:00:00Z", "nt8", "EQUITY_FLOOR"}, {"2026-12-02T15:00:00Z", "core.risk", "RISK_ACK"}}, nil},
		{"ack de otro componente", [][3]string{{"2026-12-01T15:00:00Z", "nt8", "EQUITY_FLOOR"}, {"2026-12-02T15:00:00Z", "rpa", "RISK_ACK"}}, []string{"EQUITY_FLOOR"}},
		{"no son bloqueos de riesgo", [][3]string{{"2027-01-13T14:00:00Z", "nt8", "MANUAL_LOCK"}, {"2027-01-13T14:00:00Z", "nt8", "WINNER"}, {"2027-01-13T14:00:00Z", "rpa", "DAILY_LOSS"}}, nil},
	} {
		t.Run(c.name, func(t *testing.T) {
			e := newEnv(t)
			for _, ev := range c.events {
				e.addEvent(ev[0], ev[1], ev[2])
			}
			if got := e.state(wed).LockCodes; !slices.Equal(got, c.want) {
				t.Fatalf("%v, se esperaba %v", got, c.want)
			}
		})
	}
}

func TestEquityFloorAckCycle(t *testing.T) {
	e := newEnv(t)
	mon := func() *live.Monitor {
		return &live.Monitor{Path: filepath.Join(e.bus, "heartbeat.json"), Registry: e.reg, Store: e.store,
			Log: slog.New(slog.NewTextHandler(io.Discard, nil))}
	}
	step := func(m *live.Monitor, ts time.Time) {
		t.Helper()
		e.write("heartbeat.json", `{"ts":"`+ts.Format("2006-01-02T15:04:05.000Z")+`","state":"LOCKED","position":0,"avg_px":null,`+
			`"daily_pnl":0,"connected":true,"strategy_version":"0.1.0","state_reason":"EQUITY_FLOOR","state_detail":null}`)
		if err := m.Check(e.ctx); err != nil {
			t.Fatal(err)
		}
	}
	floors := func(want int, locked bool) {
		t.Helper()
		if n := e.eventsAny("EQUITY_FLOOR"); n != want {
			t.Fatalf("EQUITY_FLOOR: %d filas, se esperaban %d", n, want)
		}
		if got := len(e.state(wed).LockCodes) == 1; got != locked {
			t.Fatalf("bloqueado = %v", got)
		}
	}
	m := mon()
	step(m, wed)
	step(m, wed.Add(24*time.Hour))     // día nuevo
	step(mon(), wed.Add(48*time.Hour)) // core reiniciado
	floors(1, true)

	// Heartbeat reciente: la estrategia sigue bloqueada en memoria.
	at := wed.Add(48 * time.Hour)
	if _, err := daystate.Ack(e.ctx, e.bus, e.reg, e.store, at.Add(5*time.Second)); err == nil {
		t.Fatal("el ack debía fallar con la estrategia activa")
	}
	ack := at.Add(2 * time.Minute)
	for i, want := range []bool{true, false} { // el segundo no tiene nada que levantar
		if got, err := daystate.Ack(e.ctx, e.bus, e.reg, e.store, ack); err != nil || got != want {
			t.Fatalf("ack %d: %v %v", i, got, err)
		}
	}
	floors(1, false)

	step(mon(), at) // core reiniciado relee el heartbeat viejo: no revive el bloqueo
	floors(1, false)
	step(m, ack.Add(time.Minute)) // bloqueo nuevo, aun con el motivo en memoria
	floors(2, true)
}

// Del lote en el bus al archivo que lee NT8, con el rol ingest.
func TestDayStateEndToEnd(t *testing.T) {
	e := newEnv(t)
	pub := daystate.New(e.bus, e.reg, e.store, slog.New(slog.NewTextHandler(io.Discard, nil)))
	pub.Now = func() time.Time { return time.Date(2027, 1, 12, 21, 0, 0, 0, time.UTC) }
	read := func() (m struct {
		Complete bool `json:"complete"`
		Sim      struct {
			Long       int     `json:"long_taken"`
			Unresolved int     `json:"unresolved_today"`
			Winner     bool    `json:"winner"`
			PnL        float64 `json:"realized_pnl_usd"`
		} `json:"sim"`
	}) {
		t.Helper()
		if err := pub.Publish(e.ctx); err != nil {
			t.Fatal(err)
		}
		raw, err := os.ReadFile(filepath.Join(e.bus, daystate.FileName))
		if err != nil {
			t.Fatal(err)
		}
		if err := json.Unmarshal(raw, &m); err != nil {
			t.Fatal(err)
		}
		return m
	}
	e.copyLote()
	if read().Complete {
		t.Fatal("con lotes pendientes debe ser incompleto")
	}
	in, notified := e.ingester(), 0
	in.OnBatch = func() { notified++ }
	e.sweep(in)
	if m := read(); !m.Complete || m.Sim.Long != 1 || m.Sim.Unresolved != 0 || !m.Sim.Winner || m.Sim.PnL != 43.76 {
		t.Fatalf("%+v", m)
	}
	if notified != 2 { // signals y trades; bars_1m y day_config no
		t.Fatalf("avisos %d", notified)
	}
}
