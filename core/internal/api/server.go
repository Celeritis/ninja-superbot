// Package api es la API local de superbot-core (docs/04 §4): solo escucha en
// loopback, POST /api/events exige el token local (internal/token) y
// GET /api/live difunde el heartbeat por SSE.
package api

import (
	"context"
	"encoding/json"
	"errors"
	"log/slog"
	"net"
	"net/http"
	"strings"
	"sync"
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/config"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
	"github.com/Celeritis/ninja-superbot/core/internal/live"
	"github.com/Celeritis/ninja-superbot/core/internal/token"
)

const (
	component = "core.api"
	// maxBodyBytes: cuerpo máximo de POST /api/events.
	maxBodyBytes = 64 << 10
	// maxFutureSkew: un evento con ts más adelantado se rechaza.
	maxFutureSkew = 5 * time.Minute
	// authEventEvery: como mucho un AUTH_FAILED en system_events por período.
	authEventEvery = time.Minute
	// DefaultKeepalive: reenvío del estado por SSE (recalcula age_s/stale).
	DefaultKeepalive = 15 * time.Second
	// StaleAfter: heartbeat más viejo ⇒ stale (mismo umbral que el watchdog, docs/03 §4).
	StaleAfter = 60 * time.Second
)

// EventStore es lo que la API necesita de la base (internal/db).
type EventStore interface {
	RecordAPIEvent(ctx context.Context, e ingest.SystemEvent, eventID string, dayConfig *ingest.Row) (int64, bool, error)
	RecordEvent(ctx context.Context, e ingest.SystemEvent) error
}

// Live es la fuente del heartbeat (internal/live.Monitor).
type Live interface {
	Latest() (live.Snapshot, bool)
	Subscribe() (<-chan live.Snapshot, func(), error)
}

// Server agrupa dependencias y configuración de la API.
type Server struct {
	Addr      string // host:port loopback ya validado (config)
	Verifier  *token.Verifier
	Registry  *ingest.Registry
	Store     EventStore
	Live      Live
	Log       *slog.Logger
	Now       func() time.Time
	Keepalive time.Duration // 0 ⇒ DefaultKeepalive

	authMu   sync.Mutex
	authLast time.Time
}

func (s *Server) now() time.Time {
	if s.Now != nil {
		return s.Now()
	}
	return time.Now()
}

// Handler arma las rutas con los controles comunes.
func (s *Server) Handler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("POST /api/events", s.handleEvents)
	mux.HandleFunc("GET /api/live", s.handleLive)
	return s.guard(mux)
}

// Run escucha en Addr hasta que ctx termine.
func (s *Server) Run(ctx context.Context) error {
	if err := config.CheckLoopback(s.Addr); err != nil {
		return err
	}
	ln, err := net.Listen("tcp", s.Addr)
	if err != nil {
		return err
	}
	srv := &http.Server{
		Handler:           s.Handler(),
		ReadHeaderTimeout: 5 * time.Second,
		ReadTimeout:       10 * time.Second,
		WriteTimeout:      15 * time.Second, // SSE la extiende por escritura
		IdleTimeout:       60 * time.Second,
		MaxHeaderBytes:    16 << 10,
		BaseContext:       func(net.Listener) context.Context { return ctx },
		ErrorLog:          slog.NewLogLogger(s.Log.Handler(), slog.LevelWarn),
	}
	errc := make(chan error, 1)
	go func() { errc <- srv.Serve(ln) }()
	s.Log.Info("api escuchando", "addr", ln.Addr().String())
	select {
	case err := <-errc:
		return err
	case <-ctx.Done():
	}
	shCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	if err := srv.Shutdown(shCtx); err != nil {
		return err
	}
	if err := <-errc; !errors.Is(err, http.ErrServerClosed) {
		return err
	}
	return nil
}

// allowedHosts: valores aceptados del header Host (anti DNS rebinding).
func allowedHosts(addr string) map[string]bool {
	host, port, _ := net.SplitHostPort(addr)
	ok := map[string]bool{strings.ToLower(net.JoinHostPort(host, port)): true}
	if ip := net.ParseIP(host); ip != nil && ip.IsLoopback() {
		ok["localhost:"+port] = true
	}
	return ok
}

// allowedOrigins: Origin aceptado en GET (el propio dashboard).
func allowedOrigins(hosts map[string]bool) map[string]bool {
	ok := make(map[string]bool, len(hosts))
	for h := range hosts {
		ok["http://"+h] = true
	}
	return ok
}

// guard aplica a todas las rutas: Host permitido, Origin ausente o propio
// (POST /api/events exige ausente, ver handleEvents) y cabeceras defensivas.
func (s *Server) guard(next http.Handler) http.Handler {
	hosts := allowedHosts(s.Addr)
	origins := allowedOrigins(hosts)
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		h := w.Header()
		h.Set("X-Content-Type-Options", "nosniff")
		h.Set("Cache-Control", "no-store")
		h.Set("Referrer-Policy", "no-referrer")
		if !hosts[strings.ToLower(r.Host)] {
			writeError(w, http.StatusForbidden, "host no permitido", nil)
			return
		}
		if o := r.Header.Get("Origin"); o != "" && !origins[strings.ToLower(o)] {
			writeError(w, http.StatusForbidden, "origen no permitido", nil)
			return
		}
		next.ServeHTTP(w, r)
	})
}

type errorBody struct {
	Error  string                   `json:"error"`
	Errors []ingest.ValidationError `json:"errors,omitempty"`
}

func writeError(w http.ResponseWriter, status int, msg string, verrs []ingest.ValidationError) {
	writeJSON(w, status, errorBody{Error: msg, Errors: verrs})
}

func writeJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}
