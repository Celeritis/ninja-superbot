// Package daystate publica bus/day_state.json (core → NT, docs/04 §2, ADR
// 0010): el estado del día y de la semana ET reconstruido desde PostgreSQL,
// que NT8 aplica antes de permitir entradas para que un reinicio no devuelva
// el cupo ni borre bloqueos.
//
// Si algo falla (base caída, disco), el archivo no se reescribe y su ts
// envejece: NT8 lo rechaza y no opera (fail-closed).
package daystate

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io/fs"
	"log/slog"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"time"
	_ "time/tzdata" // America/New_York también en Windows sin zoneinfo

	"github.com/shopspring/decimal"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

const (
	// FileName es el archivo del bus.
	FileName = "day_state.json"
	// DefaultInterval: reescritura periódica (docs/04 §2).
	DefaultInterval = 5 * time.Second
	// publishTimeout acota cada publicación si la base no responde.
	publishTimeout = 4 * time.Second

	tsLayout = "2006-01-02T15:04:05.000Z07:00"
)

var marketTZ = mustLoadLocation("America/New_York")

func mustLoadLocation(name string) *time.Location {
	loc, err := time.LoadLocation(name)
	if err != nil {
		panic(err)
	}
	return loc
}

// Window es el día ET a publicar y su semana, que empieza el lunes ET.
type Window struct {
	Date      string    // día ET, YYYY-MM-DD
	WeekStart string    // lunes ET, YYYY-MM-DD
	DayFrom   time.Time // 00:00 ET del día
	DayTo     time.Time // 00:00 ET del día siguiente
	WeekFrom  time.Time // 00:00 ET del lunes
}

// WindowAt devuelve la ventana del día ET que contiene t.
func WindowAt(t time.Time) Window {
	et := t.In(marketTZ)
	day := func(offset int) time.Time {
		return time.Date(et.Year(), et.Month(), et.Day()+offset, 0, 0, 0, 0, marketTZ)
	}
	monday := day(-((int(et.Weekday()) + 6) % 7))
	return Window{
		Date: day(0).Format(time.DateOnly), WeekStart: monday.Format(time.DateOnly),
		DayFrom: day(0), DayTo: day(1), WeekFrom: monday,
	}
}

// Run es el estado de un run_mode.
type Run struct {
	LongTaken       int
	ShortTaken      int
	UnresolvedToday int
	Winner          bool
	RealizedPnL     decimal.Decimal
	WeekBeforeToday decimal.Decimal
}

// State es lo que la base sabe del día. LockCodes son los motivos vigentes,
// sin orden ni duplicados garantizados.
type State struct {
	Sim, Live Run
	LockCodes []string
}

// Store lee el estado en una única lectura consistente (internal/db).
type Store interface {
	DayState(ctx context.Context, w Window) (State, error)
}

// Publisher reescribe day_state.json al arrancar, cada Interval y tras
// cada Notify.
type Publisher struct {
	BusDir   string
	Registry *ingest.Registry
	Store    Store
	Log      *slog.Logger
	Interval time.Duration // 0 ⇒ DefaultInterval
	Now      func() time.Time
	// Sync asienta en la base el heartbeat.json actual antes de leerla, para
	// no publicar sin un bloqueo que NT8 ya informó (live.Monitor.Sync). Un
	// error impide publicar. nil solo en tests.
	Sync func(ctx context.Context) error

	wake chan struct{}
}

// New crea un Publisher listo para recibir Notify antes de Run.
func New(busDir string, reg *ingest.Registry, store Store, log *slog.Logger) *Publisher {
	return &Publisher{BusDir: busDir, Registry: reg, Store: store, Log: log, Now: time.Now, wake: make(chan struct{}, 1)}
}

// Notify pide publicar cuanto antes. No bloquea; varios avisos se agrupan.
func (p *Publisher) Notify() {
	select {
	case p.wake <- struct{}{}:
	default:
	}
}

// Run publica hasta que ctx termine. Un fallo no detiene el proceso: se
// registra una vez por racha y se reintenta.
func (p *Publisher) Run(ctx context.Context) error {
	every := p.Interval
	if every <= 0 {
		every = DefaultInterval
	}
	t := time.NewTicker(every)
	defer t.Stop()
	failing := false
	for {
		err := p.Publish(ctx)
		switch {
		case ctx.Err() != nil:
			return nil
		case err != nil && !failing:
			p.Log.Error("day_state.json sin publicar (NT8 no operará si persiste)", "err", err)
		case err == nil && failing:
			p.Log.Info("day_state.json publicado de nuevo")
		}
		failing = err != nil
		select {
		case <-ctx.Done():
			return nil
		case <-p.wake:
		case <-t.C:
		}
	}
}

// Publish calcula y escribe el estado una vez. El orden es parte del
// contrato: ts, heartbeat, bus/, bus/rejected/, bus/ otra vez y por último la
// base. Así un lote archivado antes de ts siempre está incluido, y uno que se
// mueve en el medio, en cualquier sentido, se ve pendiente o rechazado.
func (p *Publisher) Publish(ctx context.Context) error {
	ctx, cancel := context.WithTimeout(ctx, publishTimeout)
	defer cancel()

	ts := p.Now().UTC().Truncate(time.Millisecond)
	w := WindowAt(ts)
	if p.Sync != nil {
		if err := p.Sync(ctx); err != nil {
			return fmt.Errorf("heartbeat.json sin asentar: %w", err)
		}
	}
	pending, err := countPending(p.BusDir)
	if err != nil {
		return err
	}
	rejected, err := countRejected(p.BusDir, w.WeekFrom)
	if err != nil {
		return err
	}
	again, err := countPending(p.BusDir)
	if err != nil {
		return err
	}
	st, err := p.Store.DayState(ctx, w)
	if err != nil {
		return err
	}
	raw, err := encode(ts, w, st, incompleteReason(max(pending, again), rejected), p.Registry.Version(ingest.KindDayState))
	if err != nil {
		return err
	}
	if _, err := p.Registry.ReadJSON(ingest.KindDayState, FileName, raw); err != nil {
		return err
	}
	return writeAtomic(filepath.Join(p.BusDir, FileName), raw)
}

type runJSON struct {
	LongTaken       int         `json:"long_taken"`
	ShortTaken      int         `json:"short_taken"`
	UnresolvedToday int         `json:"unresolved_today"`
	Winner          bool        `json:"winner"`
	RealizedPnL     json.Number `json:"realized_pnl_usd"`
	WeekBeforeToday json.Number `json:"week_pnl_before_today_usd"`
}

type stateJSON struct {
	TS               string  `json:"ts"`
	DateET           string  `json:"date_et"`
	Complete         bool    `json:"complete"`
	IncompleteReason *string `json:"incomplete_reason"`
	LockReason       *string `json:"lock_reason"`
	Sim              runJSON `json:"sim"`
	Live             runJSON `json:"live"`
	Version          string  `json:"version"`
}

func encode(ts time.Time, w Window, st State, incomplete, version string) ([]byte, error) {
	run := func(r Run) runJSON {
		return runJSON{
			LongTaken: r.LongTaken, ShortTaken: r.ShortTaken, UnresolvedToday: r.UnresolvedToday, Winner: r.Winner,
			RealizedPnL:     json.Number(r.RealizedPnL.StringFixed(2)),
			WeekBeforeToday: json.Number(r.WeekBeforeToday.StringFixed(2)),
		}
	}
	lock, err := worstLock(st.LockCodes)
	if err != nil {
		return nil, err
	}
	out := stateJSON{
		TS: ts.Format(tsLayout), DateET: w.Date, Complete: incomplete == "", LockReason: lock,
		Sim: run(st.Sim), Live: run(st.Live), Version: version,
	}
	if incomplete != "" {
		out.IncompleteReason = &incomplete
	}
	return json.Marshal(out)
}

// lockSeverity: mismo orden que RiskGuard en NT8 (docs/02 §7). El empate
// entre ORDER_REJECTED y DISCONNECTED se resuelve siempre igual.
var lockSeverity = map[string]int{
	"EQUITY_FLOOR": 5, "WEEKLY_LOSS": 4, "DAILY_LOSS": 3, "ORDER_REJECTED": 2, "DISCONNECTED": 1,
}

func worstLock(codes []string) (*string, error) {
	var worst *string
	for _, c := range codes {
		sev, ok := lockSeverity[c]
		if !ok {
			return nil, fmt.Errorf("motivo de bloqueo desconocido %q", c)
		}
		if worst == nil || sev > lockSeverity[*worst] {
			worst = &c
		}
	}
	return worst, nil
}

func incompleteReason(pending, rejected int) string {
	var parts []string
	if pending > 0 {
		parts = append(parts, fmt.Sprintf("%d lote(s) de signals/trades pendientes en bus/", pending))
	}
	if rejected > 0 {
		parts = append(parts, fmt.Sprintf("%d lote(s) de signals/trades de la semana en bus/rejected/", rejected))
	}
	return strings.Join(parts, "; ")
}

// countPending cuenta los lotes de signals y trades sin ingerir.
func countPending(busDir string) (int, error) {
	entries, err := os.ReadDir(busDir)
	if err != nil {
		return 0, err
	}
	n := 0
	for _, e := range entries {
		if k, ok := ingest.Classify(e.Name()); ok && (k == ingest.KindSignals || k == ingest.KindTrades) {
			n++
		}
	}
	return n, nil
}

// rejectedName: lote rechazado, con el .N que agrega el core si el nombre
// ya estaba tomado.
var rejectedName = regexp.MustCompile(`^(?:signals|trades)(?:_([0-9TZ]+))?(?:\.[0-9]+)?\.csv$`)

// countRejected cuenta los lotes de signals y trades rechazados con sello
// desde weekFrom. Sin un sello legible no se puede descartar: cuenta siempre.
func countRejected(busDir string, weekFrom time.Time) (int, error) {
	entries, err := os.ReadDir(filepath.Join(busDir, ingest.RejectedDir))
	if errors.Is(err, fs.ErrNotExist) {
		return 0, nil
	}
	if err != nil {
		return 0, err
	}
	n := 0
	for _, e := range entries {
		m := rejectedName.FindStringSubmatch(e.Name())
		if m == nil {
			continue
		}
		if stamp, ok := parseStamp(m[1]); ok && stamp.Before(weekFrom) {
			continue
		}
		n++
	}
	return n, nil
}

// parseStamp lee el sello YYYYMMDDTHHMMSSfffZ del nombre de un lote.
func parseStamp(s string) (time.Time, bool) {
	if len(s) != len("20060102T150405000Z") {
		return time.Time{}, false
	}
	// time.Parse exige un separador antes de los milisegundos.
	t, err := time.Parse("20060102T150405.000Z", s[:15]+"."+s[15:])
	return t, err == nil
}

// writeAtomic escribe .tmp y renombra (docs/03 §3).
func writeAtomic(path string, raw []byte) error {
	tmp := path + ".tmp"
	f, err := os.OpenFile(tmp, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o640)
	if err != nil {
		return err
	}
	_, err = f.Write(raw)
	if err == nil {
		err = f.Sync()
	}
	if cerr := f.Close(); err == nil {
		err = cerr
	}
	if err == nil {
		err = os.Rename(tmp, path)
	}
	if err != nil {
		_ = os.Remove(tmp)
	}
	return err
}
