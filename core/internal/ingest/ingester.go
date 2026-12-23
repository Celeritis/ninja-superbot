package ingest

import (
	"context"
	"crypto/sha256"
	"errors"
	"fmt"
	"io/fs"
	"log/slog"
	"os"
	"path/filepath"
	"time"

	"github.com/fsnotify/fsnotify"
)

// Store persiste lotes validados. La implementación (internal/db) aplica
// cada lote en una única transacción con upsert idempotente.
type Store interface {
	// Apply escribe el lote completo o nada. Devuelve un error que envuelve
	// ErrPending si faltan filas padre (FK) que pueden llegar después, o
	// *ErrInvalid si el contenido viola una regla de la base (CHECK).
	Apply(ctx context.Context, b *Batch) (Result, error)
	// RecordEvent inserta en system_events, fuera de la transacción del lote.
	RecordEvent(ctx context.Context, e SystemEvent) error
}

// Result resume lo que hizo Apply.
type Result struct {
	Inserted int // filas nuevas
	Updated  int // filas existentes que cambiaron
	Skipped  int // filas idénticas (reproceso)
}

// ErrPending: el lote es válido pero depende de filas que todavía no
// existen (p. ej. trade sin su signal, fecha sin sessions). El archivo se
// queda en bus/ y se reintenta en el próximo barrido.
var ErrPending = errors.New("pendiente de dependencias")

// ErrEventConflict: POST /api/events con un event_id ya guardado (mismo
// component y ts) y otro contenido. No es un reintento: se rechaza.
var ErrEventConflict = errors.New("event_id ya registrado con otro contenido")

// SystemEvent es una fila de system_events.
type SystemEvent struct {
	TS        time.Time
	Component string
	Level     string // DEBUG, INFO, WARN, ERROR, CRITICAL
	Code      string
	Message   string
	Payload   map[string]any
}

const component = "core.ingest"

// Ingester procesa bus/ con un único worker: fsnotify lo despierta y un
// barrido periódico cubre los eventos perdidos.
type Ingester struct {
	BusDir        string
	Registry      *Registry
	Store         Store
	Log           *slog.Logger
	SweepInterval time.Duration
	Debounce      time.Duration
	Now           func() time.Time
	// OnBatch se llama tras archivar o rechazar un lote de signals o trades
	// (day_state.json, docs/04 §2). No debe bloquear. Puede ser nil.
	OnBatch func()

	warned  map[string]time.Time // archivos pendientes ya avisados (por modtime)
	dcHash  [32]byte             // último day_config.json aplicado
	dcValid bool

	stall barsStall // lote de bars_1m que frena a los posteriores
}

// barsStallAfter: tiempo frenado antes de avisar. Un rename bloqueado un
// instante en Windows se resuelve solo en el barrido siguiente.
const barsStallAfter = 2 * time.Minute

// barsStall sigue al lote de bars_1m que no sale de bus/.
type barsStall struct {
	name     string
	since    time.Time
	reported bool
}

// Stats resume un barrido.
type Stats struct {
	Archived, Rejected, Pending int
}

func (in *Ingester) init() {
	if in.Now == nil {
		in.Now = time.Now
	}
	if in.Log == nil {
		in.Log = slog.Default()
	}
	if in.warned == nil {
		in.warned = make(map[string]time.Time)
	}
}

// Run bloquea hasta que ctx se cancela.
func (in *Ingester) Run(ctx context.Context) error {
	in.init()
	w, err := fsnotify.NewWatcher()
	if err != nil {
		return err
	}
	defer w.Close()
	if err := w.Add(in.BusDir); err != nil {
		return fmt.Errorf("watch %s: %w", in.BusDir, err)
	}

	sweep := time.NewTicker(in.SweepInterval)
	defer sweep.Stop()
	debounce := time.NewTimer(0) // barrido inicial inmediato
	for {
		select {
		case <-ctx.Done():
			return nil
		case ev, ok := <-w.Events:
			if !ok {
				return errors.New("watcher cerrado")
			}
			if ev.Has(fsnotify.Create) || ev.Has(fsnotify.Write) || ev.Has(fsnotify.Rename) {
				if _, ok := Classify(filepath.Base(ev.Name)); ok {
					debounce.Reset(in.Debounce)
				}
			}
		case err, ok := <-w.Errors:
			if !ok {
				return errors.New("watcher cerrado")
			}
			// p. ej. desborde del buffer: el barrido periódico lo cubre.
			in.Log.Warn("fsnotify", "err", err)
			debounce.Reset(0)
		case <-debounce.C:
			in.sweepLogged(ctx)
		case <-sweep.C:
			in.sweepLogged(ctx)
		}
	}
}

func (in *Ingester) sweepLogged(ctx context.Context) {
	st, err := in.Sweep(ctx)
	if err != nil {
		in.Log.Error("barrido", "err", err)
		return
	}
	if st != (Stats{}) {
		in.Log.Info("barrido", "archived", st.Archived, "rejected", st.Rejected, "pending", st.Pending)
	}
}

// Sweep procesa una vez todos los archivos consumibles de bus/. Un error
// devuelto es de infraestructura (E/S, base caída); los errores de
// contenido se resuelven moviendo el archivo o dejándolo pendiente.
func (in *Ingester) Sweep(ctx context.Context) (Stats, error) {
	in.init()
	files, err := scan(in.BusDir)
	if err != nil {
		return Stats{}, err
	}
	var st Stats
	var errs []error
	barsHeld, barsWaiting := "", 0
	var barsCause error
	for _, f := range files {
		if err := ctx.Err(); err != nil {
			return st, err
		}
		if f.kind == KindBars1m && barsHeld != "" {
			st.Pending++
			barsWaiting++
			continue
		}
		// Un error de infraestructura en un archivo (p. ej. rename bloqueado
		// en Windows) no frena a los siguientes; se reintenta en el próximo
		// barrido.
		err := in.processFile(ctx, f, &st)
		if err != nil {
			errs = append(errs, fmt.Errorf("%s: %w", f.name, err))
		}
		// Un lote de velas que sigue en bus/ se va a reprocesar: si los más
		// nuevos se aplicaran antes, después pisaría sus correcciones
		// (docs/04 §2). Uno rechazado ya salió de bus/ y no frena.
		if f.kind == KindBars1m && stillInBus(f.path) {
			barsHeld, barsCause = f.name, err
		}
	}
	if err := in.trackBarsStall(ctx, barsHeld, barsCause, barsWaiting); err != nil {
		errs = append(errs, err)
	}
	return st, errors.Join(errs...)
}

// trackBarsStall avisa una vez por lote (y por proceso) en system_events si
// las velas llevan barsStallAfter frenadas. name vacío = sin freno. Si el
// aviso no se puede guardar, se reintenta en el próximo barrido.
func (in *Ingester) trackBarsStall(ctx context.Context, name string, cause error, waiting int) error {
	if name == "" {
		in.stall = barsStall{}
		return nil
	}
	now := in.Now().UTC()
	if in.stall.name != name {
		in.stall = barsStall{name: name, since: now}
	}
	if in.stall.reported || now.Sub(in.stall.since) < barsStallAfter {
		return nil
	}
	msg := name + ": lote de velas sin procesar; los posteriores esperan"
	if cause != nil {
		msg += ": " + cause.Error()
	}
	if err := in.Store.RecordEvent(ctx, SystemEvent{
		TS: now, Component: component, Level: "ERROR", Code: "BUS_STALLED", Message: msg,
		Payload: map[string]any{
			"file": name, "kind": string(KindBars1m), "waiting": waiting,
			"held_since": in.stall.since.Format(time.RFC3339),
		},
	}); err != nil {
		return fmt.Errorf("aviso BUS_STALLED: %w", err)
	}
	in.stall.reported = true
	return nil
}

// stillInBus: ante la duda (error distinto de "no existe") responde que sí.
func stillInBus(path string) bool {
	_, err := os.Lstat(path)
	return !errors.Is(err, fs.ErrNotExist)
}

func (in *Ingester) processFile(ctx context.Context, f pendingFile, st *Stats) error {
	// day_config.json es del RPA y lo lee NT: se aplica pero nunca se mueve.
	var hash [32]byte
	if f.kind == KindDayConfig {
		raw, err := os.ReadFile(f.path)
		if err != nil {
			return err
		}
		hash = sha256.Sum256(raw)
		if in.dcValid && hash == in.dcHash {
			return nil
		}
	}

	b, err := in.Registry.ReadFile(f.kind, f.path)
	if err == nil {
		var res Result
		res, err = in.Store.Apply(ctx, b)
		if err == nil {
			delete(in.warned, f.path)
			if f.kind == KindDayConfig {
				in.dcHash, in.dcValid = hash, true
				return nil
			}
			dst, mvErr := archive(in.BusDir, f.path, in.Now())
			if mvErr != nil {
				// Commit hecho: si el rename falla, el próximo barrido lo
				// reprocesa y el upsert no genera duplicados.
				return mvErr
			}
			st.Archived++
			in.notifyBatch(f.kind)
			if res.Updated > 0 && (f.kind == KindTrades || f.kind == KindSignals) {
				// Reescritura de histórico: queda traza de auditoría.
				if err := in.Store.RecordEvent(ctx, SystemEvent{
					TS: in.Now().UTC(), Component: component, Level: "WARN", Code: "BUS_OVERWRITE",
					Message: fmt.Sprintf("%s: %d filas existentes modificadas", f.name, res.Updated),
					Payload: map[string]any{"file": f.name, "kind": string(f.kind), "updated": res.Updated, "archived_to": dst},
				}); err != nil {
					return err
				}
			}
			in.Log.Info("archivado", "file", f.name, "to", dst, "inserted", res.Inserted, "updated", res.Updated, "skipped", res.Skipped)
			return nil
		}
	}

	var inv *ErrInvalid
	switch {
	case errors.As(err, &inv):
		return in.rejectFile(ctx, f, inv, hash, st)
	case errors.Is(err, ErrPending):
		st.Pending++
		return in.warnPending(ctx, f, err)
	default:
		return err
	}
}

func (in *Ingester) notifyBatch(k Kind) {
	if in.OnBatch != nil && (k == KindSignals || k == KindTrades) {
		in.OnBatch()
	}
}

func (in *Ingester) rejectFile(ctx context.Context, f pendingFile, inv *ErrInvalid, hash [32]byte, st *Stats) error {
	payload := map[string]any{"file": f.name, "kind": string(f.kind), "errors": inv.Errors}
	if f.kind == KindDayConfig {
		// No se mueve (lo necesitan RPA y NT); se avisa una vez por contenido.
		in.dcHash, in.dcValid = hash, true
	} else {
		dst, err := reject(in.BusDir, f.path)
		if err != nil {
			return err
		}
		payload["moved_to"] = dst
		in.notifyBatch(f.kind)
	}
	st.Rejected++
	in.Log.Warn("rechazado", "file", f.name, "err", inv)
	return in.Store.RecordEvent(ctx, SystemEvent{
		TS: in.Now().UTC(), Component: component, Level: "ERROR", Code: "BUS_INVALID",
		Message: inv.Error(), Payload: payload,
	})
}

func (in *Ingester) warnPending(ctx context.Context, f pendingFile, cause error) error {
	fi, err := os.Stat(f.path)
	if err != nil {
		return err
	}
	if last, ok := in.warned[f.path]; ok && last.Equal(fi.ModTime()) {
		return nil
	}
	in.warned[f.path] = fi.ModTime()
	in.Log.Warn("pendiente", "file", f.name, "err", cause)
	return in.Store.RecordEvent(ctx, SystemEvent{
		TS: in.Now().UTC(), Component: component, Level: "WARN", Code: "BUS_PENDING",
		Message: cause.Error(), Payload: map[string]any{"file": f.name, "kind": string(f.kind)},
	})
}
