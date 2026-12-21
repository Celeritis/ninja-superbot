package db

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"time"

	"github.com/jackc/pgx/v5"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

// RecordAPIEvent guarda un evento de POST /api/events en system_events de
// forma idempotente, sin columna nueva: el event_id va en payload.event_id y
// el reintento se detecta por (component, ts, payload->>'event_id'), que usa
// el índice system_events_component_ts_idx. Un advisory lock por event_id
// serializa reintentos concurrentes.
//
// Si dayConfig no es nil (code DAY_CONFIG), en la misma transacción hace el
// upsert de sessions/instruments con el mismo código que la ingesta del bus
// (docs/04 §2). Un error de contenido de la base devuelve *ingest.ErrInvalid.
//
// Un reintento debe ser idéntico (code, level, message y payload); si no,
// devuelve ingest.ErrEventConflict. Devuelve el id de la fila y false si ya
// existía (reintento).
func (s *Store) RecordAPIEvent(ctx context.Context, e ingest.SystemEvent, eventID string, dayConfig *ingest.Row) (int64, bool, error) {
	payload, err := json.Marshal(e.Payload)
	if err != nil {
		return 0, false, err
	}
	ts := e.TS.UTC()
	var (
		id       int64
		inserted bool
	)
	err = pgx.BeginFunc(ctx, s.pool, func(tx pgx.Tx) error {
		if _, err := tx.Exec(ctx, `SELECT pg_advisory_xact_lock(hashtextextended($1, 0))`, eventID); err != nil {
			return err
		}
		var (
			code, level, msg string
			samePayload      bool
		)
		err := tx.QueryRow(ctx,
			`SELECT id, code, level, message, payload IS NOT DISTINCT FROM $4::jsonb FROM system_events
			 WHERE component = $1 AND ts = $2 AND payload->>'event_id' = $3
			 ORDER BY id LIMIT 1`,
			e.Component, ts, eventID, string(payload)).Scan(&id, &code, &level, &msg, &samePayload)
		switch {
		case err == nil:
			if code != e.Code || level != e.Level || msg != e.Message || !samePayload {
				return ingest.ErrEventConflict
			}
			return nil
		case !errors.Is(err, pgx.ErrNoRows):
			return err
		}
		if dayConfig != nil {
			var res ingest.Result
			b := &ingest.Batch{Kind: ingest.KindDayConfig, Path: "POST /api/events", Rows: []ingest.Row{*dayConfig}}
			a := applier{tx: tx, batch: b, res: &res, instruments: map[string]bool{}, versions: map[string]bool{}}
			if err := a.dayConfig(ctx, &b.Rows[0]); err != nil {
				return classify(b.Path, 1, err)
			}
		}
		inserted = true
		return tx.QueryRow(ctx,
			`INSERT INTO system_events (ts, component, level, code, message, payload)
			 VALUES ($1, $2, $3, $4, $5, $6::jsonb) RETURNING id`,
			ts, e.Component, e.Level, e.Code, e.Message, string(payload)).Scan(&id)
	})
	if err != nil {
		return 0, false, err
	}
	return id, inserted, nil
}

// LastEventCode devuelve el code del último system_events de component con
// ts en [from, to). ok = false si no hay ninguno.
func (s *Store) LastEventCode(ctx context.Context, component string, from, to time.Time) (string, bool, error) {
	var code string
	err := s.pool.QueryRow(ctx,
		`SELECT code FROM system_events
		 WHERE component = $1 AND ts >= $2 AND ts < $3
		 ORDER BY ts DESC, id DESC LIMIT 1`,
		component, from.UTC(), to.UTC()).Scan(&code)
	if errors.Is(err, pgx.ErrNoRows) {
		return "", false, nil
	}
	if err != nil {
		return "", false, fmt.Errorf("último evento %s: %w", component, err)
	}
	return code, true, nil
}
