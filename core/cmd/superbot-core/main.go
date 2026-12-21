// Command superbot-core: ingesta del bus a PostgreSQL (F1c). API, noticias,
// métricas y dashboard se suman en PRs posteriores.
package main

import (
	"context"
	"fmt"
	"log/slog"
	"os"
	"os/signal"
	"syscall"

	"github.com/Celeritis/ninja-superbot/core/internal/config"
	"github.com/Celeritis/ninja-superbot/core/internal/db"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

func main() {
	log := slog.New(slog.NewJSONHandler(os.Stderr, nil))
	if err := run(log); err != nil {
		log.Error("superbot-core", "err", err)
		os.Exit(1)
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

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	store, err := db.Open(ctx, cfg.PGURL)
	if err != nil {
		return fmt.Errorf("postgres: %w", err)
	}
	defer store.Close()

	log.Info("ingesta iniciada", "bus", cfg.BusDir, "schemas", cfg.SchemaDir,
		"contrato_trades", reg.Version(ingest.KindTrades), "sweep", cfg.SweepInterval.String())
	in := &ingest.Ingester{
		BusDir:        cfg.BusDir,
		Registry:      reg,
		Store:         store,
		Log:           log,
		SweepInterval: cfg.SweepInterval,
		Debounce:      cfg.Debounce,
	}
	return in.Run(ctx)
}
