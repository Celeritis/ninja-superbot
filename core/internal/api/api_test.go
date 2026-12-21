package api

import (
	"bufio"
	"context"
	"encoding/json"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
	"github.com/Celeritis/ninja-superbot/core/internal/live"
	"github.com/Celeritis/ninja-superbot/core/internal/token"
)

var schemaDir = filepath.Join("..", "..", "..", "bus_schema")

var fixedNow = time.Date(2027, 1, 12, 14, 10, 0, 0, time.UTC)

type recorded struct {
	ev        ingest.SystemEvent
	eventID   string
	dayConfig *ingest.Row
}

type fakeStore struct {
	mu     sync.Mutex
	api    []recorded
	events []ingest.SystemEvent
	result func(recorded) (int64, bool, error)
}

func (f *fakeStore) RecordAPIEvent(_ context.Context, e ingest.SystemEvent, id string, dc *ingest.Row) (int64, bool, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	r := recorded{e, id, dc}
	f.api = append(f.api, r)
	if f.result != nil {
		return f.result(r)
	}
	return int64(len(f.api)), true, nil
}

func (f *fakeStore) RecordEvent(_ context.Context, e ingest.SystemEvent) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.events = append(f.events, e)
	return nil
}

type fakeLive struct {
	snap  live.Snapshot
	ok    bool
	ch    chan live.Snapshot
	full  bool
	unsub int
}

func (l *fakeLive) Latest() (live.Snapshot, bool) { return l.snap, l.ok }
func (l *fakeLive) Subscribe() (<-chan live.Snapshot, func(), error) {
	if l.full {
		return nil, nil, live.ErrTooManySubscribers
	}
	return l.ch, func() { l.unsub++ }, nil
}

type fixture struct {
	srv   *Server
	store *fakeStore
	live  *fakeLive
	tok   string
	h     http.Handler
}

func newFixture(t *testing.T) *fixture {
	t.Helper()
	reg, err := ingest.LoadRegistry(schemaDir)
	if err != nil {
		t.Fatal(err)
	}
	tok, _ := token.Generate()
	v, err := token.NewVerifier(tok)
	if err != nil {
		t.Fatal(err)
	}
	f := &fixture{store: &fakeStore{}, live: &fakeLive{ch: make(chan live.Snapshot, 1)}, tok: tok}
	f.srv = &Server{
		Addr: "127.0.0.1:8080", Verifier: v, Registry: reg, Store: f.store, Live: f.live,
		Log: slog.New(slog.NewTextHandler(io.Discard, nil)), Now: func() time.Time { return fixedNow },
		Keepalive: 20 * time.Millisecond,
	}
	f.h = f.srv.Handler()
	return f
}

const resumeBody = `{"event_id":"3f1c2b7a-9d4e-4c1a-8b2f-6e5d4c3b2a19","ts":"2027-01-12T14:05:00.120Z",
 "component":"rpa.telegram","level":"INFO","code":"RESUME","message":"RESUME por Telegram","payload":{"nonce":"x"}}`

const dayConfigBody = `{"event_id":"8a7b6c5d-4e3f-4a2b-9c1d-0e9f8a7b6c5d","ts":"2027-01-12T14:05:00.000Z",
 "component":"rpa.premarket","level":"INFO","code":"DAY_CONFIG","message":"day_config 2027-01-12",
 "payload":{"date_et":"2027-01-12","mode":"TRADE","instrument":"MES 03-27","news_block_windows":["09:58-10:05"],
 "daily_loss_usd":50,"weekly_loss_usd":100,"equity_floor_usd":350,"version":"1.2.0"}}`

func (f *fixture) post(body string, mod func(*http.Request)) *httptest.ResponseRecorder {
	req := httptest.NewRequest(http.MethodPost, "http://127.0.0.1:8080/api/events", strings.NewReader(body))
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("Authorization", "Bearer "+f.tok)
	if mod != nil {
		mod(req)
	}
	rec := httptest.NewRecorder()
	f.h.ServeHTTP(rec, req)
	return rec
}

func TestPostEventCreated(t *testing.T) {
	f := newFixture(t)
	rec := f.post(resumeBody, nil)
	if rec.Code != http.StatusCreated {
		t.Fatalf("status %d: %s", rec.Code, rec.Body)
	}
	var resp eventResponse
	if err := json.Unmarshal(rec.Body.Bytes(), &resp); err != nil || resp.ID != 1 || resp.Duplicate {
		t.Fatalf("respuesta %s (%v)", rec.Body, err)
	}
	got := f.store.api[0]
	if got.eventID != "3f1c2b7a-9d4e-4c1a-8b2f-6e5d4c3b2a19" || got.dayConfig != nil {
		t.Fatalf("store recibió %+v", got)
	}
	e := got.ev
	if e.Component != "rpa.telegram" || e.Level != "INFO" || e.Code != "RESUME" || e.Message != "RESUME por Telegram" ||
		!e.TS.Equal(time.Date(2027, 1, 12, 14, 5, 0, 120e6, time.UTC)) {
		t.Fatalf("evento %+v", e)
	}
	if e.Payload["event_id"] != got.eventID || e.Payload["data"].(map[string]any)["nonce"] != "x" {
		t.Fatalf("payload %+v", e.Payload)
	}
	if rec.Header().Get("X-Content-Type-Options") != "nosniff" || rec.Header().Get("Cache-Control") != "no-store" {
		t.Fatalf("cabeceras %v", rec.Header())
	}
}

func TestPostEventDuplicateAndConflict(t *testing.T) {
	f := newFixture(t)
	f.store.result = func(recorded) (int64, bool, error) { return 7, false, nil }
	rec := f.post(resumeBody, nil)
	if rec.Code != http.StatusOK || !strings.Contains(rec.Body.String(), `"duplicate":true`) {
		t.Fatalf("reintento: %d %s", rec.Code, rec.Body)
	}
	f.store.result = func(recorded) (int64, bool, error) { return 0, false, ingest.ErrEventConflict }
	if rec := f.post(resumeBody, nil); rec.Code != http.StatusConflict {
		t.Fatalf("conflicto: %d %s", rec.Code, rec.Body)
	}
	f.store.result = func(recorded) (int64, bool, error) {
		return 0, false, &ingest.ErrInvalid{Path: "x", Errors: []ingest.ValidationError{{Line: 1, Msg: "CHECK"}}}
	}
	if rec := f.post(resumeBody, nil); rec.Code != http.StatusUnprocessableEntity {
		t.Fatalf("inválido en la base: %d %s", rec.Code, rec.Body)
	}
	f.store.result = func(recorded) (int64, bool, error) { return 0, false, context.DeadlineExceeded }
	if rec := f.post(resumeBody, nil); rec.Code != http.StatusInternalServerError || strings.Contains(rec.Body.String(), "deadline") {
		t.Fatalf("error interno no debe filtrar detalles: %d %s", rec.Code, rec.Body)
	}
}

func TestPostDayConfig(t *testing.T) {
	f := newFixture(t)
	rec := f.post(dayConfigBody, nil)
	if rec.Code != http.StatusCreated {
		t.Fatalf("status %d: %s", rec.Code, rec.Body)
	}
	dc := f.store.api[0].dayConfig
	if dc == nil || dc.Values["instrument"] != "MES 03-27" || dc.Values["date_et"] != "2027-01-12" {
		t.Fatalf("dayConfig %+v", dc)
	}
	// Payload que no cumple day_config.schema.json ⇒ 422 y nada en la base.
	bad := strings.Replace(dayConfigBody, `"MES 03-27"`, `"ES 03-27"`, 1)
	rec = f.post(bad, nil)
	if rec.Code != http.StatusUnprocessableEntity || !strings.Contains(rec.Body.String(), "instrument") {
		t.Fatalf("day_config inválido: %d %s", rec.Code, rec.Body)
	}
	major := strings.Replace(dayConfigBody, `"version":"1.2.0"`, `"version":"2.0.0"`, 1)
	if rec := f.post(major, nil); rec.Code != http.StatusUnprocessableEntity {
		t.Fatalf("major distinto: %d %s", rec.Code, rec.Body)
	}
	null := strings.Replace(dayConfigBody, dayConfigBody[strings.Index(dayConfigBody, `"payload":`):], `"payload":null}`, 1)
	if rec := f.post(null, nil); rec.Code != http.StatusUnprocessableEntity {
		t.Fatalf("DAY_CONFIG sin payload: %d %s", rec.Code, rec.Body)
	}
	if len(f.store.api) != 1 {
		t.Fatalf("eventos inválidos llegaron a la base: %d", len(f.store.api))
	}
}

func TestPostEventValidation(t *testing.T) {
	f := newFixture(t)
	cases := map[string]struct {
		body   string
		status int
	}{
		"json roto":         {`{"event_id":`, http.StatusBadRequest},
		"component nt8":     {strings.Replace(resumeBody, `"rpa.telegram"`, `"nt8"`, 1), http.StatusUnprocessableEntity},
		"component core":    {strings.Replace(resumeBody, `"rpa.telegram"`, `"core.ingest"`, 1), http.StatusUnprocessableEntity},
		"campo extra":       {strings.Replace(resumeBody, `"level"`, `"x":1,"level"`, 1), http.StatusUnprocessableEntity},
		"ts sin Z":          {strings.Replace(resumeBody, `14:05:00.120Z`, `14:05:00.120+00:00`, 1), http.StatusUnprocessableEntity},
		"ts futuro":         {strings.Replace(resumeBody, `2027-01-12T14:05`, `2027-01-12T14:16`, 1), http.StatusUnprocessableEntity},
		"uuid v1":           {strings.Replace(resumeBody, `-4c1a-`, `-1c1a-`, 1), http.StatusUnprocessableEntity},
		"level inválido":    {strings.Replace(resumeBody, `"INFO"`, `"NOTICE"`, 1), http.StatusUnprocessableEntity},
		"code minúsculas":   {strings.Replace(resumeBody, `"RESUME"`, `"resume"`, 1), http.StatusUnprocessableEntity},
		"message vacío":     {strings.Replace(resumeBody, `"RESUME por Telegram"`, `""`, 1), http.StatusUnprocessableEntity},
		"payload no objeto": {strings.Replace(resumeBody, `{"nonce":"x"}`, `[1]`, 1), http.StatusUnprocessableEntity},
		"dos objetos":       {resumeBody + resumeBody, http.StatusBadRequest},
	}
	for name, c := range cases {
		if rec := f.post(c.body, nil); rec.Code != c.status {
			t.Errorf("%s: status %d, want %d: %s", name, rec.Code, c.status, rec.Body)
		}
	}
	if len(f.store.api) != 0 {
		t.Fatalf("%d eventos inválidos llegaron a la base", len(f.store.api))
	}
	if rec := f.post(`{"ts":"2027-01-12T14:15:00Z"}`, nil); !strings.Contains(rec.Body.String(), "errors") {
		t.Fatalf("422 debe listar errores: %s", rec.Body)
	}
}

func TestPostEventTransportChecks(t *testing.T) {
	f := newFixture(t)
	cases := map[string]struct {
		mod    func(*http.Request)
		body   string
		status int
	}{
		"sin token":        {func(r *http.Request) { r.Header.Del("Authorization") }, resumeBody, http.StatusUnauthorized},
		"token erróneo":    {func(r *http.Request) { r.Header.Set("Authorization", "Bearer "+strings.Repeat("A", 43)) }, resumeBody, http.StatusUnauthorized},
		"esquema Basic":    {func(r *http.Request) { r.Header.Set("Authorization", "Basic "+f.tok) }, resumeBody, http.StatusUnauthorized},
		"token en query":   {func(r *http.Request) { r.Header.Del("Authorization"); r.URL.RawQuery = "token=" + f.tok }, resumeBody, http.StatusUnauthorized},
		"origin":           {func(r *http.Request) { r.Header.Set("Origin", "https://evil.example") }, resumeBody, http.StatusForbidden},
		"host rebinding":   {func(r *http.Request) { r.Host = "evil.example:8080" }, resumeBody, http.StatusForbidden},
		"content-type":     {func(r *http.Request) { r.Header.Set("Content-Type", "text/plain") }, resumeBody, http.StatusUnsupportedMediaType},
		"cuerpo enorme":    {nil, `{"a":"` + strings.Repeat("x", maxBodyBytes) + `"}`, http.StatusRequestEntityTooLarge},
		"localhost ok":     {func(r *http.Request) { r.Host = "localhost:8080" }, resumeBody, http.StatusCreated},
		"charset ok":       {func(r *http.Request) { r.Header.Set("Content-Type", "application/json; charset=utf-8") }, resumeBody, http.StatusCreated},
		"bearer minúscula": {func(r *http.Request) { r.Header.Set("Authorization", "bearer "+f.tok) }, resumeBody, http.StatusCreated},
	}
	for name, c := range cases {
		rec := f.post(c.body, c.mod)
		if rec.Code != c.status {
			t.Errorf("%s: status %d, want %d: %s", name, rec.Code, c.status, rec.Body)
		}
		if c.status == http.StatusUnauthorized && rec.Header().Get("WWW-Authenticate") == "" {
			t.Errorf("%s: falta WWW-Authenticate", name)
		}
	}
	// 4 fallos de auth en el mismo minuto ⇒ un solo AUTH_FAILED, sin el token.
	if len(f.store.events) != 1 || f.store.events[0].Code != "AUTH_FAILED" {
		t.Fatalf("AUTH_FAILED: %+v", f.store.events)
	}
	if raw, _ := json.Marshal(f.store.events[0]); strings.Contains(string(raw), f.tok) {
		t.Fatal("AUTH_FAILED no debe incluir el token")
	}
	if rec := httptest.NewRecorder(); true {
		f.h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "http://127.0.0.1:8080/api/events", nil))
		if rec.Code != http.StatusMethodNotAllowed {
			t.Errorf("GET /api/events: %d", rec.Code)
		}
	}
}

func readEvent(t *testing.T, r *bufio.Reader) liveEvent {
	t.Helper()
	for {
		line, err := r.ReadString('\n')
		if err != nil {
			t.Fatalf("SSE: %v", err)
		}
		if data, ok := strings.CutPrefix(line, "data: "); ok {
			var ev liveEvent
			if err := json.Unmarshal([]byte(data), &ev); err != nil {
				t.Fatalf("data %q: %v", data, err)
			}
			return ev
		}
	}
}

func TestLiveSSE(t *testing.T) {
	f := newFixture(t)
	hb := `{"ts":"2027-01-12T14:09:50.000Z","state":"ARMED","position":0,"avg_px":null,"daily_pnl":0,
	  "connected":true,"strategy_version":"0.1.0","state_reason":null,"state_detail":null}`
	f.live.snap = live.Snapshot{Heartbeat: json.RawMessage(hb), TS: time.Date(2027, 1, 12, 14, 9, 50, 0, time.UTC), ReceivedAt: fixedNow}
	f.live.ok = true

	ts := httptest.NewServer(f.h)
	defer ts.Close()
	f.srv.Addr = strings.TrimPrefix(ts.URL, "http://")
	f.h = f.srv.Handler()
	ts.Config.Handler = f.h

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	req, _ := http.NewRequestWithContext(ctx, http.MethodGet, ts.URL+"/api/live", nil)
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK || !strings.HasPrefix(resp.Header.Get("Content-Type"), "text/event-stream") {
		t.Fatalf("status %d %s", resp.StatusCode, resp.Header.Get("Content-Type"))
	}
	br := bufio.NewReader(resp.Body)
	ev := readEvent(t, br)
	if ev.Stale || ev.AgeS == nil || *ev.AgeS != 10 || !strings.Contains(string(ev.Heartbeat), `"ARMED"`) {
		t.Fatalf("primer evento %+v", ev)
	}

	// Heartbeat nuevo con más de 60 s de antigüedad ⇒ stale.
	old := live.Snapshot{Heartbeat: json.RawMessage(strings.Replace(hb, "ARMED", "IN_POSITION", 1)),
		TS: fixedNow.Add(-61 * time.Second), ReceivedAt: fixedNow}
	f.live.ch <- old
	// Puede colarse un keepalive (ARMED) antes del heartbeat nuevo.
	for i := 0; ; i++ {
		ev = readEvent(t, br)
		if strings.Contains(string(ev.Heartbeat), "IN_POSITION") {
			break
		}
		if i == 10 {
			t.Fatal("no llegó el heartbeat nuevo")
		}
	}
	if !ev.Stale {
		t.Fatalf("evento stale %+v", ev)
	}
	// Keepalive: reenvía el último estado.
	ev = readEvent(t, br)
	if !strings.Contains(string(ev.Heartbeat), `"ARMED"`) {
		t.Fatalf("keepalive %+v", ev)
	}
}

func TestLiveWithoutHeartbeatAndLimit(t *testing.T) {
	f := newFixture(t)
	ev := f.srv.liveEvent(live.Snapshot{}, false)
	if !ev.Stale || string(ev.Heartbeat) != "null" || ev.AgeS != nil {
		t.Fatalf("sin heartbeat: %+v", ev)
	}
	f.live.full = true
	rec := httptest.NewRecorder()
	f.h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "http://127.0.0.1:8080/api/live", nil))
	if rec.Code != http.StatusServiceUnavailable {
		t.Fatalf("límite de clientes: %d", rec.Code)
	}
	req := httptest.NewRequest(http.MethodGet, "http://127.0.0.1:8080/api/live", nil)
	req.Header.Set("Origin", "https://evil.example")
	rec = httptest.NewRecorder()
	f.h.ServeHTTP(rec, req)
	if rec.Code != http.StatusForbidden {
		t.Fatalf("origin ajeno en /api/live: %d", rec.Code)
	}
	rec = httptest.NewRecorder()
	f.h.ServeHTTP(rec, httptest.NewRequest(http.MethodGet, "http://evil.example/api/live", nil))
	if rec.Code != http.StatusForbidden {
		t.Fatalf("host en /api/live: %d", rec.Code)
	}
}
