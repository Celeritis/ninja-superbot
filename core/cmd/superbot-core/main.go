// Command superbot-core: ingesta del bus a PostgreSQL y API local (F1c).
// Noticias, métricas y dashboard se suman en PRs posteriores.
//
// Uso:
//
//	superbot-core [flags]                 servicio: ingesta + /api/events + /api/live
//	superbot-core token init|rotate       crea o rota el token de /api/events
//	superbot-core db rotate [flags]       cambia y guarda la contraseña de PostgreSQL
//	superbot-core risk ack [flags]        levanta EQUITY_FLOOR tras la revisión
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
	"time"

	"github.com/Celeritis/ninja-superbot/core/internal/api"
	"github.com/Celeritis/ninja-superbot/core/internal/config"
	"github.com/Celeritis/ninja-superbot/core/internal/daystate"
	"github.com/Celeritis/ninja-superbot/core/internal/db"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
	"github.com/Celeritis/ninja-superbot/core/internal/live"
	"github.com/Celeritis/ninja-superbot/core/internal/pgcred"
	"github.com/Celeritis/ninja-superbot/core/internal/token"
)

func main() {
	log := slog.New(slog.NewJSONHandler(os.Stderr, nil))
	var err error
	switch {
	case len(os.Args) > 1 && os.Args[1] == "token":
		err = tokenCmd(os.Args[2:], token.CredMan{})
	case len(os.Args) > 1 && os.Args[1] == "db":
		err = dbCmd(os.Args[2:], pgcred.CredMan{})
	case len(os.Args) > 1 && os.Args[1] == "risk":
		err = riskCmd(os.Args[2:])
	default:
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

// dbCmd: "db rotate" cambia la contraseña del rol de pg-url y la guarda en
// Credential Manager. La primera vez entra con PGPASSWORD o pgpass.
func dbCmd(args []string, store pgcred.Store) error {
	if len(args) == 0 || args[0] != "rotate" {
		return errors.New("uso: superbot-core db rotate [flags]")
	}
	cfg, err := config.Load(args[1:], os.Getenv)
	if err != nil {
		return fmt.Errorf("config: %w", err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	role, err := pgcred.Rotate(ctx, store, cfg.PGURL)
	if err != nil {
		return err
	}
	fmt.Printf("contraseña de %s cambiada y guardada en Credential Manager (%s): reiniciar superbot-core\n", role, pgcred.Target)
	return nil
}

// openStore abre la base con la contraseña de Credential Manager.
func openStore(ctx context.Context, dsn string) (*db.Store, error) {
	pw, err := pgcred.Resolve(pgcred.CredMan{}, dsn)
	if err != nil {
		return nil, fmt.Errorf("postgres: %w", err)
	}
	store, err := db.Open(ctx, dsn, pw)
	if err != nil {
		return nil, fmt.Errorf("postgres: %w", err)
	}
	return store, nil
}

// riskCmd: "risk ack" levanta EQUITY_FLOOR (docs/04 §2). Usa la misma
// configuración que el servicio.
func riskCmd(args []string) error {
	if len(args) == 0 || args[0] != "ack" {
		return errors.New("uso: superbot-core risk ack [flags]")
	}
	cfg, err := config.Load(args[1:], os.Getenv)
	if err != nil {
		return fmt.Errorf("config: %w", err)
	}
	reg, err := ingest.LoadRegistry(cfg.SchemaDir)
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	store, err := openStore(ctx, cfg.PGURL)
	if err != nil {
		return err
	}
	defer store.Close()
	acked, err := daystate.Ack(ctx, cfg.BusDir, reg, store, time.Now())
	if err != nil {
		return err
	}
	if acked {
		fmt.Println("EQUITY_FLOOR levantado (RISK_ACK registrado): ya podés habilitar la estrategia en NT8")
	} else {
		fmt.Println("no hay un EQUITY_FLOOR vigente en la base: no se registró nada. Si NT8 lo informó con el core apagado, arrancá el core y repetí el comando")
	}
	return nil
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

	store, err := openStore(ctx, cfg.PGURL)
	if err != nil {
		return err
	}
	defer store.Close()

	log.Info("superbot-core iniciado", "bus", cfg.BusDir, "schemas", cfg.SchemaDir,
		"contrato", reg.Version(ingest.KindAPIEvent), "sweep", cfg.SweepInterval.String(), "listen", cfg.Listen)
	day := daystate.New(cfg.BusDir, reg, store, log.With("component", "core.daystate"))
	in := &ingest.Ingester{
		BusDir:        cfg.BusDir,
		Registry:      reg,
		Store:         store,
		Log:           log.With("component", "core.ingest"),
		SweepInterval: cfg.SweepInterval,
		Debounce:      cfg.Debounce,
		OnBatch:       day.Notify,
	}
	mon := &live.Monitor{
		Path:     filepath.Join(cfg.BusDir, "heartbeat.json"),
		Registry: reg,
		Store:    store,
		Log:      log.With("component", "core.live"),
		OnReason: day.Notify,
	}
	day.Sync = mon.Sync
	srv := &api.Server{
		Addr:     cfg.Listen,
		Verifier: verifier,
		Registry: reg,
		Store:    store,
		Live:     mon,
		Log:      log.With("component", "core.api"),
	}
	return runAll(ctx, in.Run, mon.Run, day.Run, srv.Run)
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
