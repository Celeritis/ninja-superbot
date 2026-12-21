package api

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/live"
)

// liveEvent es el data de cada "event: heartbeat" de /api/live.
type liveEvent struct {
	Heartbeat  json.RawMessage `json:"heartbeat"`   // null si nunca hubo uno válido
	ReceivedAt *string         `json:"received_at"` // cuándo lo leyó el core (UTC)
	AgeS       *float64        `json:"age_s"`       // now − heartbeat.ts
	Stale      bool            `json:"stale"`       // sin heartbeat o age_s > 60
	ServerTS   string          `json:"server_ts"`   // reloj del core (UTC)
}

const tsLayout = "2006-01-02T15:04:05.000Z07:00"

func (s *Server) liveEvent(snap live.Snapshot, ok bool) liveEvent {
	now := s.now().UTC()
	ev := liveEvent{Heartbeat: json.RawMessage("null"), Stale: true, ServerTS: now.Format(tsLayout)}
	if !ok {
		return ev
	}
	age := now.Sub(snap.TS).Seconds()
	recv := snap.ReceivedAt.UTC().Format(tsLayout)
	ev.Heartbeat = compact(snap.Heartbeat)
	ev.ReceivedAt = &recv
	ev.AgeS = &age
	ev.Stale = now.Sub(snap.TS) > StaleAfter
	return ev
}

func compact(raw json.RawMessage) json.RawMessage {
	var buf bytes.Buffer
	if err := json.Compact(&buf, raw); err != nil {
		return json.RawMessage("null")
	}
	return json.RawMessage(buf.Bytes())
}

// handleLive: GET /api/live por SSE. Sin token (decisión 2, ADR 0007): solo
// loopback con Host verificado; el EventSource del navegador no manda
// cabeceras. Envía el último estado al conectar, cada heartbeat nuevo y un
// reenvío cada Keepalive con age_s/stale recalculados.
func (s *Server) handleLive(w http.ResponseWriter, r *http.Request) {
	ch, cancel, err := s.Live.Subscribe()
	if errors.Is(err, live.ErrTooManySubscribers) {
		writeError(w, http.StatusServiceUnavailable, err.Error(), nil)
		return
	}
	if err != nil {
		writeError(w, http.StatusInternalServerError, "error interno", nil)
		return
	}
	defer cancel()

	h := w.Header()
	h.Set("Content-Type", "text/event-stream; charset=utf-8")
	h.Set("Connection", "keep-alive")
	h.Set("X-Accel-Buffering", "no")
	w.WriteHeader(http.StatusOK)
	rc := http.NewResponseController(w)

	send := func(snap live.Snapshot, ok bool) error {
		data, err := json.Marshal(s.liveEvent(snap, ok))
		if err != nil {
			return err
		}
		if err := rc.SetWriteDeadline(time.Now().Add(10 * time.Second)); err != nil {
			return err
		}
		if _, err := fmt.Fprintf(w, "event: heartbeat\ndata: %s\n\n", data); err != nil {
			return err
		}
		return rc.Flush()
	}
	if err := rc.SetWriteDeadline(time.Now().Add(10 * time.Second)); err != nil {
		return
	}
	if _, err := fmt.Fprint(w, "retry: 5000\n\n"); err != nil {
		return
	}
	if err := send(s.Live.Latest()); err != nil {
		return
	}
	every := s.Keepalive
	if every <= 0 {
		every = DefaultKeepalive
	}
	t := time.NewTicker(every)
	defer t.Stop()
	for {
		select {
		case <-r.Context().Done():
			return
		case snap := <-ch:
			if err := send(snap, true); err != nil {
				return
			}
		case <-t.C:
			if err := send(s.Live.Latest()); err != nil {
				return
			}
		}
	}
}
