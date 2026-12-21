package api

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"mime"
	"net/http"
	"strings"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

const (
	codeDayConfig = "DAY_CONFIG"
	eventSource   = "POST /api/events"
)

type eventResponse struct {
	ID        int64 `json:"id"`
	Duplicate bool  `json:"duplicate"`
}

// handleEvents: POST /api/events (docs/04 §4, bus_schema/api_event.schema.json).
// Orden: CSRF y token antes de leer el cuerpo, para no dar información de
// validación a quien no está autenticado.
func (s *Server) handleEvents(w http.ResponseWriter, r *http.Request) {
	if r.Header.Get("Origin") != "" {
		writeError(w, http.StatusForbidden, "origen no permitido", nil)
		return
	}
	if !s.authorized(r) {
		w.Header().Set("WWW-Authenticate", `Bearer realm="superbot-core"`)
		writeError(w, http.StatusUnauthorized, "token inválido o ausente", nil)
		return
	}
	mt, _, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
	if err != nil || mt != "application/json" {
		writeError(w, http.StatusUnsupportedMediaType, "Content-Type debe ser application/json", nil)
		return
	}
	raw, err := io.ReadAll(http.MaxBytesReader(w, r.Body, maxBodyBytes))
	var tooBig *http.MaxBytesError
	switch {
	case errors.As(err, &tooBig):
		writeError(w, http.StatusRequestEntityTooLarge, fmt.Sprintf("cuerpo mayor a %d bytes", maxBodyBytes), nil)
		return
	case err != nil:
		writeError(w, http.StatusBadRequest, "no se pudo leer el cuerpo", nil)
		return
	}
	if !json.Valid(bytes.TrimSpace(raw)) {
		writeError(w, http.StatusBadRequest, "JSON mal formado", nil)
		return
	}

	row, err := s.Registry.ReadJSON(ingest.KindAPIEvent, eventSource, raw)
	if s.writeInvalid(w, err) {
		return
	}
	if err != nil {
		s.Log.Error("POST /api/events", "err", err)
		writeError(w, http.StatusInternalServerError, "error interno", nil)
		return
	}
	v := row.Values
	ts, err := time.Parse(time.RFC3339Nano, fmt.Sprint(v["ts"]))
	if err != nil {
		writeError(w, http.StatusUnprocessableEntity, "ts inválido", nil)
		return
	}
	if ts.After(s.now().Add(maxFutureSkew)) {
		writeError(w, http.StatusUnprocessableEntity, "ts más de 5 min en el futuro (¿reloj del RPA?)", nil)
		return
	}

	eventID, _ := v["event_id"].(string)
	code, _ := v["code"].(string)
	payload, _ := v["payload"].(map[string]any)
	var dayConfig *ingest.Row
	if code == codeDayConfig {
		dc, err := s.Registry.ValidateValue(ingest.KindDayConfig, eventSource+" payload", payload)
		if s.writeInvalid(w, err) {
			return
		}
		if err != nil {
			s.Log.Error("POST /api/events", "err", err)
			writeError(w, http.StatusInternalServerError, "error interno", nil)
			return
		}
		dayConfig = &dc
	}

	ev := ingest.SystemEvent{
		TS:        ts,
		Component: fmt.Sprint(v["component"]),
		Level:     fmt.Sprint(v["level"]),
		Code:      code,
		Message:   fmt.Sprint(v["message"]),
		Payload:   map[string]any{"event_id": eventID, "data": v["payload"]},
	}
	id, inserted, err := s.Store.RecordAPIEvent(r.Context(), ev, eventID, dayConfig)
	switch {
	case errors.Is(err, ingest.ErrEventConflict):
		writeError(w, http.StatusConflict, err.Error(), nil)
		return
	case s.writeInvalid(w, err):
		return
	case err != nil:
		s.Log.Error("POST /api/events", "event_id", eventID, "err", err)
		writeError(w, http.StatusInternalServerError, "error interno", nil)
		return
	}
	status := http.StatusCreated
	if !inserted {
		status = http.StatusOK
	}
	s.Log.Info("evento", "component", ev.Component, "code", ev.Code, "id", id, "duplicate", !inserted)
	writeJSON(w, status, eventResponse{ID: id, Duplicate: !inserted})
}

// writeInvalid responde 422 si err es *ingest.ErrInvalid. Otros errores
// los maneja quien llama; devuelve true si ya respondió.
func (s *Server) writeInvalid(w http.ResponseWriter, err error) bool {
	var inv *ingest.ErrInvalid
	if !errors.As(err, &inv) {
		return false
	}
	writeError(w, http.StatusUnprocessableEntity, "evento inválido", inv.Errors)
	return true
}

// authorized valida "Authorization: Bearer <token>" en tiempo constante. Un
// fallo deja como mucho un AUTH_FAILED por minuto en system_events.
func (s *Server) authorized(r *http.Request) bool {
	const prefix = "Bearer "
	h := r.Header.Get("Authorization")
	if len(h) > len(prefix) && strings.EqualFold(h[:len(prefix)], prefix) && s.Verifier.Check(h[len(prefix):]) {
		return true
	}
	reason := "ausente"
	if h != "" {
		reason = "inválido"
	}
	s.authMu.Lock()
	now := s.now()
	emit := s.authLast.IsZero() || now.Sub(s.authLast) >= authEventEvery
	if emit {
		s.authLast = now
	}
	s.authMu.Unlock()
	// Log y system_events con el mismo límite: un proceso local no puede
	// llenar el log a fuerza de 401.
	if !emit {
		s.Log.Debug("auth fallida en /api/events", "remote", r.RemoteAddr, "token", reason)
		return false
	}
	s.Log.Warn("auth fallida en /api/events (siguientes del minuto en DEBUG)", "remote", r.RemoteAddr, "token", reason)
	{
		if err := s.Store.RecordEvent(r.Context(), ingest.SystemEvent{
			TS: now.UTC(), Component: component, Level: "WARN", Code: "AUTH_FAILED",
			Message: "POST /api/events con token " + reason,
			Payload: map[string]any{"remote_addr": r.RemoteAddr, "token": reason},
		}); err != nil {
			s.Log.Error("registrar AUTH_FAILED", "err", err)
		}
	}
	return false
}
