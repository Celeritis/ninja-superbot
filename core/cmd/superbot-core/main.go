// Command superbot-core: ingesta del bus a PostgreSQL y API local (F1c).
// Noticias, métricas y dashboard se suman en PRs posteriores.
//
// Uso:
//
//	superbot-core [flags]                 servicio: ingesta + /api/events + /api/live
//	superbot-core token init|rotate       crea o rota el token de /api/events
package main

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"os"
	"os/signal"
	"path/filepath"
	"sync"
	"syscall"

	"github.com/Celeritis/ninja-superbot/core/internal/api"
	"github.com/Celeritis/ninja-superbot/core/internal/config"
	"github.com/Celeritis/ninja-superbot/core/internal/db"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
	"github.com/Celeritis/ninja-superbot/core/internal/live"
	"github.com/Celeritis/ninja-superbot/core/internal/token"
)

func main() {
	log := slog.New(slog.NewJSONHandler(os.Stderr, nil))
	var err error
	if len(os.Args) > 1 && os.Args[1] == "token" {
		err = tokenCmd(os.Args[2:], token.CredMan{})
	} else {
		err = run(log)
	}
	if err != nil {
		log.Error("superbot-core", "err", err)
		os.Exit(1)
	}
}

// tokenCmd gestiona el token en Credential Manager. Nunca lo imprime: el
// RPA lo lee con keyring desde la misma cuenta de Windows.
func tokenCmd(args []string, store token.Store) error {
	if len(args) != 1 {
		return errors.New("uso: superbot-core token init|rotate")
	}
	switch args[0] {
	case "init":
		created, err := token.Init(store)
		if err != nil {
			return err
		}
		if created {
			fmt.Printf("token creado en Credential Manager (%s, usuario %s)\n", token.Target, token.User)
		} else {
			fmt.Printf("ya existe un token en %s; para reemplazarlo: superbot-core token rotate\n", token.Target)
		}
		return nil
	case "rotate":
		if err := token.Rotate(store); err != nil {
			return err
		}
		fmt.Printf("token rotado en %s: reiniciar superbot-core y el RPA\n", token.Target)
		return nil
	default:
		return fmt.Errorf("subcomando de token desconocido %q (init|rotate)", args[0])
	}
}

func run(log *slog.Logger) error {
	cfg, err := config.Load(os.Args[1:], os.Getenv)
	if err != nil {
		return fmt.Errorf("config: %w", err)
	}
	reg, err := ingest.LoadRegistry(cfg.SchemaDir)
	if err != nil {
		return err
	}
	// Fail-closed: sin token válido el core no arranca.
	tok, err := token.CredMan{}.Load()
	if err != nil {
		return fmt.Errorf("token de /api/events: %w", err)
	}
	verifier, err := token.NewVerifier(tok)
	if err != nil {
		return fmt.Errorf("token de /api/events: %w", err)
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	store, err := db.Open(ctx, cfg.PGURL)
	if err != nil {
		return fmt.Errorf("postgres: %w", err)
	}
	defer store.Close()

	log.Info("superbot-core iniciado", "bus", cfg.BusDir, "schemas", cfg.SchemaDir,
		"contrato", reg.Version(ingest.KindAPIEvent), "sweep", cfg.SweepInterval.String(), "listen", cfg.Listen)
	in := &ingest.Ingester{
		BusDir:        cfg.BusDir,
		Registry:      reg,
		Store:         store,
		Log:           log.With("component", "core.ingest"),
		SweepInterval: cfg.SweepInterval,
		Debounce:      cfg.Debounce,
	}
	mon := &live.Monitor{
		Path:     filepath.Join(cfg.BusDir, "heartbeat.json"),
		Registry: reg,
		Store:    store,
		Log:      log.With("component", "core.live"),
	}
	srv := &api.Server{
		Addr:     cfg.Listen,
		Verifier: verifier,
		Registry: reg,
		Store:    store,
		Live:     mon,
		Log:      log.With("component", "core.api"),
	}
	return runAll(ctx, in.Run, mon.Run, srv.Run)
}

// runAll corre las tareas hasta que ctx termine o una falle; en ese caso
// cancela las demás y devuelve el primer error.
func runAll(ctx context.Context, tasks ...func(context.Context) error) error {
	ctx, cancel := context.WithCancel(ctx)
	defer cancel()
	var (
		wg    sync.WaitGroup
		once  sync.Once
		first error
	)
	for _, t := range tasks {
		wg.Add(1)
		go func() {
			defer wg.Done()
			err := t(ctx)
			if err == nil && ctx.Err() == nil {
				err = errors.New("una tarea terminó sin error antes de tiempo")
			}
			if err != nil {
				once.Do(func() { first = err; cancel() })
			}
		}()
	}
	wg.Wait()
	return first
}
