package ingest

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"slices"
	"testing"
	"time"
)

// fakeStore anota los lotes aplicados y falla los que se le indiquen.
type fakeStore struct {
	applied []string
	fail    map[string]error
	events  []SystemEvent
	evErr   error // falla de RecordEvent
}

func (s *fakeStore) Apply(_ context.Context, b *Batch) (Result, error) {
	name := filepath.Base(b.Path)
	if err := s.fail[name]; err != nil {
		return Result{}, err
	}
	s.applied = append(s.applied, name)
	return Result{Inserted: 1}, nil
}

func (s *fakeStore) RecordEvent(_ context.Context, e SystemEvent) error {
	if s.evErr != nil {
		return s.evErr
	}
	s.events = append(s.events, e)
	return nil
}

const (
	barsOld   = "bars_1m_20270112T143000000Z.csv"
	barsFix   = "bars_1m_20270112T144500000Z.csv"
	barsNewer = "bars_1m_20270112T150000000Z.csv"
	signalsA  = "signals_20270112T150000000Z.csv"
)

func newTestIngester(t *testing.T) (*Ingester, *fakeStore) {
	t.Helper()
	store := &fakeStore{fail: map[string]error{}}
	in := &Ingester{
		BusDir: t.TempDir(), Registry: loadTestRegistry(t), Store: store,
		Log: slog.New(slog.NewTextHandler(io.Discard, nil)),
		Now: func() time.Time { return time.Date(2027, 1, 12, 21, 0, 0, 0, time.UTC) },
	}
	return in, store
}

// put deja en bus/ un ejemplo válido del contrato con cada nombre.
func put(t *testing.T, in *Ingester, k Kind, names ...string) {
	t.Helper()
	for _, row := range examples(t, k) {
		data := toCSV(t, in.Registry.schemas[k].columns, []map[string]json.RawMessage{row})
		for _, n := range names {
			writeFile(t, in.BusDir, n, data)
		}
		return
	}
}

func wantApplied(t *testing.T, s *fakeStore, want ...string) {
	t.Helper()
	if !slices.Equal(s.applied, want) {
		t.Fatalf("aplicados = %v, esperado %v", s.applied, want)
	}
}

func TestSweepBarsFailureHoldsLaterBars(t *testing.T) {
	for name, cause := range map[string]error{"base caída": errors.New("conn refused"), "pendiente": ErrPending} {
		t.Run(name, func(t *testing.T) {
			in, s := newTestIngester(t)
			put(t, in, KindBars1m, barsOld, barsFix, barsNewer)
			put(t, in, KindSignals, signalsA)
			s.fail[barsFix] = cause

			st, _ := in.Sweep(context.Background())
			// El anterior al fallo y los demás tipos no se frenan.
			wantApplied(t, s, barsOld, signalsA)
			if st.Archived != 2 {
				t.Errorf("Archived = %d, esperado 2", st.Archived)
			}

			s.applied, s.fail = nil, nil
			if _, err := in.Sweep(context.Background()); err != nil {
				t.Fatal(err)
			}
			wantApplied(t, s, barsFix, barsNewer) // en orden de sello
		})
	}
}

// Commit hecho pero sin archivar (rename bloqueado en Windows): el lote viejo
// se reprocesa, así que la corrección debe quedar para después.
func TestSweepBarsArchiveFailureHoldsCorrection(t *testing.T) {
	in, s := newTestIngester(t)
	put(t, in, KindBars1m, barsOld, barsFix)
	blocker := writeFile(t, in.BusDir, archiveDir, nil) // impide crear archive/

	st, err := in.Sweep(context.Background())
	if err == nil {
		t.Fatal("se esperaba el error del archivado")
	}
	if st.Pending != 1 {
		t.Errorf("Pending = %d, esperado 1", st.Pending)
	}
	wantApplied(t, s, barsOld)

	if err := os.Remove(blocker); err != nil {
		t.Fatal(err)
	}
	s.applied = nil
	if _, err := in.Sweep(context.Background()); err != nil {
		t.Fatal(err)
	}
	wantApplied(t, s, barsOld, barsFix)
}

// Un lote inválido sale a rejected/ y no se reintenta: no puede pisar nada.
func TestSweepRejectedBarsDoNotHold(t *testing.T) {
	in, s := newTestIngester(t)
	writeFile(t, in.BusDir, barsOld, []byte("no,es,el,contrato\n"))
	put(t, in, KindBars1m, barsFix)

	st, err := in.Sweep(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if st.Rejected != 1 || st.Archived != 1 {
		t.Errorf("stats = %+v, esperado 1 rechazado y 1 archivado", st)
	}
	wantApplied(t, s, barsFix)
}

// Un freno que dura avisa una sola vez; uno breve, no (docs/04 §2).
func TestSweepBarsStallEvent(t *testing.T) {
	in, s := newTestIngester(t)
	now := in.Now()
	in.Now = func() time.Time { return now }
	put(t, in, KindBars1m, barsOld, barsFix, barsNewer)
	s.fail[barsOld] = errors.New("acceso denegado")
	sweepAt := func(d time.Duration, wantEvents int) {
		t.Helper()
		now = now.Add(d)
		_, _ = in.Sweep(context.Background())
		if len(s.events) != wantEvents {
			t.Fatalf("eventos = %d, esperado %d: %+v", len(s.events), wantEvents, s.events)
		}
	}

	sweepAt(0, 0)
	sweepAt(barsStallAfter-time.Second, 0)
	s.evErr = errors.New("base caída")
	sweepAt(time.Second, 0)
	s.evErr = nil
	sweepAt(time.Second, 1) // el aviso perdido se reintenta
	sweepAt(time.Hour, 1)
	e := s.events[0]
	if e.Code != "BUS_STALLED" || e.Level != "ERROR" || e.Payload["file"] != barsOld || e.Payload["waiting"] != 2 {
		t.Errorf("evento = %+v", e)
	}

	// Se destraba el primero y falla otro: cuenta desde cero y avisa aparte.
	s.fail = map[string]error{barsFix: errors.New("acceso denegado")}
	sweepAt(0, 1)
	sweepAt(barsStallAfter, 2)

	// Destrabado todo, un freno breve posterior no hereda el tiempo anterior.
	s.fail = map[string]error{}
	sweepAt(0, 2)
	put(t, in, KindBars1m, barsFix)
	s.fail[barsFix] = errors.New("acceso denegado")
	sweepAt(time.Hour, 2)
}
