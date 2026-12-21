package db_test

// Integración de POST /api/events y del monitor de heartbeat contra la base
// real con el rol ingest: idempotencia sin columna nueva, DAY_CONFIG ⇒
// sessions en la misma transacción y state_reason ⇒ system_events sin
// duplicar tras un reinicio.

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/api"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
	"github.com/Celeritis/ninja-superbot/core/internal/live"
	"github.com/Celeritis/ninja-superbot/core/internal/token"
)

func (e *env) apiHandler() (http.Handler, string) {
	e.t.Helper()
	tok, _ := token.Generate()
	v, err := token.NewVerifier(tok)
	if err != nil {
		e.t.Fatal(err)
	}
	s := &api.Server{
		Addr: "127.0.0.1:8080", Verifier: v, Registry: e.reg, Store: e.store, Live: &live.Monitor{},
		Log: slog.New(slog.NewTextHandler(io.Discard, nil)),
		Now: func() time.Time { return time.Date(2027, 1, 15, 0, 0, 0, 0, time.UTC) },
	}
	return s.Handler(), tok
}

func postEvent(t *testing.T, h http.Handler, tok, body string) (int, string) {
	t.Helper()
	req := httptest.NewRequest(http.MethodPost, "http://127.0.0.1:8080/api/events", strings.NewReader(body))
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Authorization", "Bearer "+tok)
	rec := httptest.NewRecorder()
	h.ServeHTTP(rec, req)
	return rec.Code, rec.Body.String()
}

func readExample(t *testing.T, name string) string {
	t.Helper()
	raw, err := os.ReadFile(filepath.Join(schemaDir, "examples", "api_event", name))
	if err != nil {
		t.Fatal(err)
	}
	return string(raw)
}

func TestAPIEventIdempotent(t *testing.T) {
	e := newEnv(t)
	h, tok := e.apiHandler()
	body := readExample(t, "resume.json")

	code, resp := postEvent(t, h, tok, body)
	if code != http.StatusCreated {
		t.Fatalf("alta: %d %s", code, resp)
	}
	code, resp2 := postEvent(t, h, tok, body)
	if code != http.StatusOK || !strings.Contains(resp2, `"duplicate":true`) {
		t.Fatalf("reintento: %d %s", code, resp2)
	}
	if e.eventsAny("RESUME") != 1 {
		t.Fatalf("RESUME guardado %d veces", e.eventsAny("RESUME"))
	}
	var comp, lvl, msg, evID, nonce string
	var ts time.Time
	if err := e.store.Pool().QueryRow(e.ctx,
		`SELECT component, level, message, ts, payload->>'event_id', payload->'data'->>'nonce'
		 FROM system_events WHERE code = 'RESUME'`).Scan(&comp, &lvl, &msg, &ts, &evID, &nonce); err != nil {
		t.Fatal(err)
	}
	if comp != "rpa.telegram" || lvl != "INFO" || evID != "3f1c2b7a-9d4e-4c1a-8b2f-6e5d4c3b2a19" ||
		nonce == "" || !ts.Equal(time.Date(2027, 1, 14, 15, 40, 5, 120e6, time.UTC)) {
		t.Fatalf("fila: %s %s %s %v %s %s", comp, lvl, msg, ts, evID, nonce)
	}

	// Mismo event_id/component/ts con otro mensaje: conflicto, no se guarda.
	code, _ = postEvent(t, h, tok, strings.Replace(body, "RESUME enviado", "OTRO texto", 1))
	if code != http.StatusConflict || e.eventsAny("RESUME") != 1 {
		t.Fatalf("conflicto: %d, filas %d", code, e.eventsAny("RESUME"))
	}
}

func TestAPIEventConcurrentRetries(t *testing.T) {
	e := newEnv(t)
	h, tok := e.apiHandler()
	body := readExample(t, "resume.json")
	var wg sync.WaitGroup
	codes := make(chan int, 8)
	for range 8 {
		wg.Add(1)
		go func() {
			defer wg.Done()
			c, _ := postEvent(t, h, tok, body)
			codes <- c
		}()
	}
	wg.Wait()
	close(codes)
	created := 0
	for c := range codes {
		switch c {
		case http.StatusCreated:
			created++
		case http.StatusOK:
		default:
			t.Errorf("status %d", c)
		}
	}
	if created != 1 || e.eventsAny("RESUME") != 1 {
		t.Fatalf("8 reintentos concurrentes: %d altas, %d filas", created, e.eventsAny("RESUME"))
	}
}

func TestAPIDayConfigUpsertsSessions(t *testing.T) {
	e := newEnv(t)
	h, tok := e.apiHandler()
	body := readExample(t, "day_config.json")
	if code, resp := postEvent(t, h, tok, body); code != http.StatusCreated {
		t.Fatalf("alta: %d %s", code, resp)
	}
	var mode string
	if err := e.store.Pool().QueryRow(e.ctx,
		`SELECT mode FROM sessions WHERE session_date = '2027-01-12' AND instrument = 'MES 03-27'`).Scan(&mode); err != nil {
		t.Fatal(err)
	}
	if mode != "TRADE" {
		t.Fatalf("mode = %s", mode)
	}
	assertCounts(t, e.counts(), map[string]int{"instruments": 1, "sessions": 1})

	// El mismo day_config por el bus (ingesta) no duplica: mismo upsert.
	var dc map[string]json.RawMessage
	_ = json.Unmarshal([]byte(body), &dc)
	e.write("day_config.json", string(dc["payload"]))
	st := e.sweep(e.ingester())
	if st.Rejected != 0 {
		t.Fatalf("ingesta: %+v", st)
	}
	assertCounts(t, e.counts(), map[string]int{"instruments": 1, "sessions": 1})

	// Historial: otro día, enviado después (sin chequeo de "hoy").
	old := strings.NewReplacer(`"2027-01-12"`, `"2026-12-15"`, `8a7b6c5d-4e3f`, `8a7b6c5d-4e40`,
		`"TRADE"`, `"NO_TRADE"`).Replace(body)
	if code, resp := postEvent(t, h, tok, old); code != http.StatusCreated {
		t.Fatalf("historial: %d %s", code, resp)
	}
	assertCounts(t, e.counts(), map[string]int{"instruments": 1, "sessions": 2})
	if e.eventsAny("DAY_CONFIG") != 2 {
		t.Fatalf("DAY_CONFIG en system_events: %d", e.eventsAny("DAY_CONFIG"))
	}
}

func TestAPIDayConfigInvalidWritesNothing(t *testing.T) {
	e := newEnv(t)
	h, tok := e.apiHandler()
	// Payload fuera de day_config.schema.json: nada en sessions ni system_events.
	bad := strings.Replace(readExample(t, "day_config.json"), `"daily_loss_usd": 50`, `"daily_loss_usd": 0`, 1)
	code, resp := postEvent(t, h, tok, bad)
	if code != http.StatusUnprocessableEntity || !strings.Contains(resp, "daily_loss_usd") {
		t.Fatalf("inválido: %d %s", code, resp)
	}
	assertCounts(t, e.counts(), map[string]int{})
	if e.eventsAny("DAY_CONFIG") != 0 {
		t.Fatal("un DAY_CONFIG inválido no debe quedar en system_events")
	}
}

func TestAPIEventTxRollsBackOnDBError(t *testing.T) {
	e := newEnv(t)
	// Llamada directa al Store con un Row que saltea el esquema: el upsert
	// de sessions falla (raíz distinta de MES) y el evento no debe quedar.
	row := ingest.Row{Line: 1, Values: map[string]any{"instrument": "ES 03-27", "date_et": "2027-01-12", "mode": "TRADE"}}
	_, _, err := e.store.RecordAPIEvent(e.ctx, ingest.SystemEvent{
		TS: time.Date(2027, 1, 12, 14, 0, 0, 0, time.UTC), Component: "rpa.premarket", Level: "INFO",
		Code: "DAY_CONFIG", Message: "x", Payload: map[string]any{"event_id": "x"},
	}, "6f1c2b7a-9d4e-4c1a-8b2f-6e5d4c3b2a19", &row)
	var inv *ingest.ErrInvalid
	if !errors.As(err, &inv) {
		t.Fatalf("se esperaba *ErrInvalid, llegó %v", err)
	}
	if e.eventsAny("DAY_CONFIG") != 0 {
		t.Fatal("el evento no debe quedar si falla el upsert de sessions")
	}
}

func TestHeartbeatReasonToSystemEvents(t *testing.T) {
	e := newEnv(t)
	path := filepath.Join(e.bus, "heartbeat.json")
	newMon := func() *live.Monitor {
		return &live.Monitor{Path: path, Registry: e.reg, Store: e.store,
			Log: slog.New(slog.NewTextHandler(io.Discard, nil))}
	}
	hb := func(ts, state, reason string) string {
		r := "null"
		if reason != "" {
			r = `"` + reason + `"`
		}
		return `{"ts":"` + ts + `","state":"` + state + `","position":0,"avg_px":null,"daily_pnl":-51.24,` +
			`"connected":true,"strategy_version":"0.1.0","state_reason":` + r + `,"state_detail":null}`
	}
	step := func(m *live.Monitor, content string) {
		t.Helper()
		e.write("heartbeat.json", content)
		if err := m.Check(context.Background()); err != nil {
			t.Fatal(err)
		}
	}
	m := newMon()
	step(m, hb("2027-01-14T15:30:00.000Z", "ARMED", ""))
	step(m, hb("2027-01-14T15:32:40.000Z", "LOCKED", "DAILY_LOSS"))
	step(m, hb("2027-01-14T15:32:50.000Z", "LOCKED", "DAILY_LOSS"))

	// Reinicio del core con el mismo heartbeat: no duplica.
	step(newMon(), hb("2027-01-14T15:33:00.000Z", "LOCKED", "DAILY_LOSS"))
	if n := e.eventsAny("DAILY_LOSS"); n != 1 {
		t.Fatalf("DAILY_LOSS %d veces", n)
	}
	var lvl, comp, state string
	var ts time.Time
	if err := e.store.Pool().QueryRow(e.ctx,
		`SELECT level, component, ts, payload->>'state' FROM system_events WHERE code = 'DAILY_LOSS'`).
		Scan(&lvl, &comp, &ts, &state); err != nil {
		t.Fatal(err)
	}
	if lvl != "WARN" || comp != "nt8" || state != "LOCKED" || !ts.Equal(time.Date(2027, 1, 14, 15, 32, 40, 0, time.UTC)) {
		t.Fatalf("fila: %s %s %v %s", lvl, comp, ts, state)
	}
	// Heartbeat inválido ⇒ un HEARTBEAT_INVALID.
	step(m, `{"ts":"mal"}`)
	if n := e.eventsAny("HEARTBEAT_INVALID"); n != 1 {
		t.Fatalf("HEARTBEAT_INVALID %d", n)
	}
}

// eventsAny cuenta filas de system_events con code, de cualquier component.
func (e *env) eventsAny(code string) int {
	e.t.Helper()
	var n int
	if err := e.store.Pool().QueryRow(e.ctx,
		"SELECT count(*) FROM system_events WHERE code = $1", code).Scan(&n); err != nil {
		e.t.Fatal(err)
	}
	return n
}

func TestAPIDayConfigRetryWithOtherPayloadConflicts(t *testing.T) {
	e := newEnv(t)
	h, tok := e.apiHandler()
	body := readExample(t, "day_config.json")
	if code, resp := postEvent(t, h, tok, body); code != http.StatusCreated {
		t.Fatalf("alta: %d %s", code, resp)
	}
	other := strings.Replace(body, `"mode": "TRADE"`, `"mode": "NO_TRADE"`, 1)
	if code, resp := postEvent(t, h, tok, other); code != http.StatusConflict {
		t.Fatalf("mismo event_id con otro payload: %d %s", code, resp)
	}
	var mode string
	if err := e.store.Pool().QueryRow(e.ctx, `SELECT mode FROM sessions`).Scan(&mode); err != nil || mode != "TRADE" {
		t.Fatalf("sessions no debe cambiar: %s %v", mode, err)
	}
}
