// Package db implementa ingest.Store sobre PostgreSQL con pgx. Es el único
// escritor de la base (rol ingest) y cada lote del bus se aplica en una
// única transacción con upsert idempotente (docs/04 §2).
package db

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"time"
	_ "time/tzdata" // America/New_York también en Windows sin zoneinfo

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/shopspring/decimal"

	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

// marketTZ: la lógica de mercado (session_date) va en ET; se almacena UTC.
var marketTZ = mustLoadLocation("America/New_York")

func mustLoadLocation(name string) *time.Location {
	loc, err := time.LoadLocation(name)
	if err != nil {
		panic(err)
	}
	return loc
}

// Store es la implementación PostgreSQL de ingest.Store.
type Store struct {
	pool *pgxpool.Pool
}

var _ ingest.Store = (*Store)(nil)

// Open crea el pool y verifica la conexión. Con password vacía, pgx la busca
// en PGPASSWORD o pgpass.
func Open(ctx context.Context, url, password string) (*Store, error) {
	cfg, err := pgxpool.ParseConfig(url)
	if err != nil {
		return nil, err
	}
	if password != "" {
		cfg.ConnConfig.Password = password
	}
	cfg.ConnConfig.RuntimeParams["application_name"] = "superbot-core"
	cfg.ConnConfig.RuntimeParams["timezone"] = "UTC"
	pool, err := pgxpool.NewWithConfig(ctx, cfg)
	if err != nil {
		return nil, err
	}
	if err := pool.Ping(ctx); err != nil {
		pool.Close()
		return nil, err
	}
	return &Store{pool: pool}, nil
}

// Close libera el pool.
func (s *Store) Close() { s.pool.Close() }

// Pool expone el pool (tests y futuros paquetes de solo lectura).
func (s *Store) Pool() *pgxpool.Pool { return s.pool }

// Apply implementa ingest.Store.
func (s *Store) Apply(ctx context.Context, b *ingest.Batch) (ingest.Result, error) {
	var res ingest.Result
	err := pgx.BeginFunc(ctx, s.pool, func(tx pgx.Tx) error {
		a := applier{tx: tx, batch: b, res: &res,
			instruments: map[string]bool{}, versions: map[string]bool{}}
		for i := range b.Rows {
			row := &b.Rows[i]
			var err error
			switch b.Kind {
			case ingest.KindDayConfig:
				err = a.dayConfig(ctx, row)
			case ingest.KindBars1m:
				err = a.bar(ctx, row)
			case ingest.KindSignals:
				err = a.signal(ctx, row)
			case ingest.KindTrades:
				err = a.trade(ctx, row)
			default:
				return fmt.Errorf("kind no soportado: %s", b.Kind)
			}
			if err != nil {
				return classify(b.Path, row.Line, err)
			}
		}
		return nil
	})
	if err != nil {
		return ingest.Result{}, err
	}
	return res, nil
}

// RecordEvent implementa ingest.Store.
func (s *Store) RecordEvent(ctx context.Context, e ingest.SystemEvent) error {
	var payload any
	if e.Payload != nil {
		raw, err := json.Marshal(e.Payload)
		if err != nil {
			return err
		}
		payload = string(raw)
	}
	_, err := s.pool.Exec(ctx,
		`INSERT INTO system_events (ts, component, level, code, message, payload)
		 VALUES ($1, $2, $3, $4, $5, $6::jsonb)`,
		e.TS.UTC(), e.Component, e.Level, e.Code, e.Message, payload)
	return err
}

// errContent marca un error de contenido detectado en Go (no de la base).
type errContent struct{ msg string }

func (e errContent) Error() string { return e.msg }

// classify convierte errores de una fila en las categorías de ingest:
// violaciones de datos (clase 22) o de integridad (clase 23) y errores de
// contenido detectados en Go ⇒ *ingest.ErrInvalid (archivo a rejected/).
// ErrPending pasa tal cual. El resto es infraestructura y se reintenta.
func classify(path string, line int, err error) error {
	if errors.Is(err, ingest.ErrPending) {
		return fmt.Errorf("línea %d: %w", line, err)
	}
	var ce errContent
	if errors.As(err, &ce) {
		return &ingest.ErrInvalid{Path: path, Errors: []ingest.ValidationError{{Line: line, Msg: ce.msg}}}
	}
	var pe *pgconn.PgError
	if errors.As(err, &pe) && (strings.HasPrefix(pe.Code, "22") || strings.HasPrefix(pe.Code, "23")) {
		msg := fmt.Sprintf("%s (SQLSTATE %s", pe.Message, pe.Code)
		if pe.ConstraintName != "" {
			msg += ", " + pe.ConstraintName
		}
		return &ingest.ErrInvalid{Path: path, Errors: []ingest.ValidationError{{Line: line, Msg: msg + ")"}}}
	}
	return err
}

type applier struct {
	tx          pgx.Tx
	batch       *ingest.Batch
	res         *ingest.Result
	instruments map[string]bool // ya asegurados en esta transacción
	versions    map[string]bool
}

// count registra el resultado de un upsert con RETURNING (xmax = 0):
// sin fila devuelta = idéntica a la existente (el WHERE IS DISTINCT FROM
// evitó el UPDATE).
func (a *applier) count(ctx context.Context, sql string, args ...any) error {
	var inserted bool
	err := a.tx.QueryRow(ctx, sql, args...).Scan(&inserted)
	switch {
	case errors.Is(err, pgx.ErrNoRows):
		a.res.Skipped++
	case err != nil:
		return err
	case inserted:
		a.res.Inserted++
	default:
		a.res.Updated++
	}
	return nil
}

func (a *applier) ensureInstrument(ctx context.Context, symbol string) error {
	if a.instruments[symbol] {
		return nil
	}
	spec, err := parseInstrument(symbol)
	if err != nil {
		return errContent{err.Error()}
	}
	if _, err := a.tx.Exec(ctx,
		`INSERT INTO instruments (symbol, root, expiry, tick_size, tick_value)
		 VALUES ($1, $2, $3, $4, $5) ON CONFLICT (symbol) DO NOTHING`,
		spec.Symbol, spec.Root, spec.Expiry, spec.TickSize.String(), spec.TickValue.String()); err != nil {
		return err
	}
	a.instruments[symbol] = true
	return nil
}

// ensureVersion: alta automática de strategy_versions (D3).
func (a *applier) ensureVersion(ctx context.Context, version string) error {
	if a.versions[version] {
		return nil
	}
	if _, err := a.tx.Exec(ctx,
		`INSERT INTO strategy_versions (version) VALUES ($1) ON CONFLICT (version) DO NOTHING`,
		version); err != nil {
		return err
	}
	a.versions[version] = true
	return nil
}

// dayConfig: upsert de sessions(session_date, instrument, mode) (I2). El
// resto de las columnas de sessions las completa otro productor.
func (a *applier) dayConfig(ctx context.Context, r *ingest.Row) error {
	v := r.Values
	inst := str(v["instrument"])
	if err := a.ensureInstrument(ctx, inst); err != nil {
		return err
	}
	date, err := time.Parse(time.DateOnly, str(v["date_et"]))
	if err != nil {
		return errContent{"date_et: " + err.Error()}
	}
	return a.count(ctx,
		`INSERT INTO sessions (session_date, instrument, mode) VALUES ($1, $2, $3)
		 ON CONFLICT (session_date, instrument) DO UPDATE SET mode = EXCLUDED.mode
		 WHERE sessions.mode IS DISTINCT FROM EXCLUDED.mode
		 RETURNING (xmax = 0)`,
		date, inst, str(v["mode"]))
}

func (a *applier) bar(ctx context.Context, r *ingest.Row) error {
	v := r.Values
	inst := str(v["instrument"])
	if err := a.ensureInstrument(ctx, inst); err != nil {
		return err
	}
	ts, err := parseTS(v["ts"])
	if err != nil {
		return err
	}
	o, h, l, c := num(v["o"]), num(v["h"]), num(v["l"]), num(v["c"])
	return a.count(ctx,
		`INSERT INTO bars_1m (instrument, ts, o, h, l, c, v) VALUES ($1, $2, $3, $4, $5, $6, $7)
		 ON CONFLICT (instrument, ts) DO UPDATE SET
		   o = EXCLUDED.o, h = EXCLUDED.h, l = EXCLUDED.l, c = EXCLUDED.c, v = EXCLUDED.v
		 WHERE (bars_1m.o, bars_1m.h, bars_1m.l, bars_1m.c, bars_1m.v)
		   IS DISTINCT FROM (EXCLUDED.o, EXCLUDED.h, EXCLUDED.l, EXCLUDED.c, EXCLUDED.v)
		 RETURNING (xmax = 0)`,
		inst, ts, o, h, l, c, num(v["v"]))
}

// sessionInstrument resuelve el instrumento del día ET desde sessions
// (D1/I2). Sin fila ⇒ pendiente; más de una ⇒ ambiguo, inválido.
func (a *applier) sessionInstrument(ctx context.Context, date time.Time) (string, error) {
	rows, err := a.tx.Query(ctx,
		`SELECT instrument FROM sessions WHERE session_date = $1 ORDER BY instrument`, date)
	if err != nil {
		return "", err
	}
	insts, err := pgx.CollectRows(rows, pgx.RowTo[string])
	if err != nil {
		return "", err
	}
	switch len(insts) {
	case 0:
		return "", fmt.Errorf("%w: sin day_config/sessions para %s", ingest.ErrPending, date.Format(time.DateOnly))
	case 1:
		return insts[0], nil
	default:
		return "", errContent{fmt.Sprintf("sessions ambiguo para %s: %v", date.Format(time.DateOnly), insts)}
	}
}

func (a *applier) signal(ctx context.Context, r *ingest.Row) error {
	v := r.Values
	ts, err := parseTS(v["ts"])
	if err != nil {
		return err
	}
	sessionDate := etDate(ts)
	inst, err := a.sessionInstrument(ctx, sessionDate)
	if err != nil {
		return err
	}
	version := str(v["strategy_version"])
	if err := a.ensureVersion(ctx, version); err != nil {
		return err
	}
	filters, err := json.Marshal(v["filters_json"])
	if err != nil {
		return errContent{"filters_json: " + err.Error()}
	}
	return a.count(ctx,
		`INSERT INTO signals (signal_id, ts, session_date, instrument, direction, taken,
		                      reject_reason, filters, run_mode, strategy_version)
		 VALUES ($1, $2, $3, $4, $5, $6, $7, $8::jsonb, $9, $10)
		 ON CONFLICT (signal_id) DO UPDATE SET
		   ts = EXCLUDED.ts, session_date = EXCLUDED.session_date, instrument = EXCLUDED.instrument,
		   direction = EXCLUDED.direction, taken = EXCLUDED.taken, reject_reason = EXCLUDED.reject_reason,
		   filters = EXCLUDED.filters, run_mode = EXCLUDED.run_mode, strategy_version = EXCLUDED.strategy_version
		 WHERE (signals.ts, signals.session_date, signals.instrument, signals.direction, signals.taken,
		        signals.reject_reason, signals.filters, signals.run_mode, signals.strategy_version)
		   IS DISTINCT FROM
		       (EXCLUDED.ts, EXCLUDED.session_date, EXCLUDED.instrument, EXCLUDED.direction, EXCLUDED.taken,
		        EXCLUDED.reject_reason, EXCLUDED.filters, EXCLUDED.run_mode, EXCLUDED.strategy_version)
		 RETURNING (xmax = 0)`,
		str(v["signal_id"]), ts, sessionDate, inst, str(v["direction"]), v["taken"],
		nullStr(v["reject_reason"]), string(filters), str(v["run_mode"]), version)
}

func (a *applier) trade(ctx context.Context, r *ingest.Row) error {
	v := r.Values
	signalID, runMode, version := str(v["signal_id"]), str(v["run_mode"]), str(v["strategy_version"])

	// El trade hereda el instrumento de su señal (que lo tomó de sessions).
	var inst string
	var tickSize, tickValue decimal.Decimal
	err := a.tx.QueryRow(ctx,
		`SELECT s.instrument, i.tick_size::text, i.tick_value::text
		   FROM signals s JOIN instruments i ON i.symbol = s.instrument
		  WHERE s.signal_id = $1 AND s.run_mode = $2 AND s.strategy_version = $3`,
		signalID, runMode, version).Scan(&inst, (*decText)(&tickSize), (*decText)(&tickValue))
	if errors.Is(err, pgx.ErrNoRows) {
		return fmt.Errorf("%w: falta la señal %s (%s, %s)", ingest.ErrPending, signalID, runMode, version)
	}
	if err != nil {
		return err
	}

	entryTS, err := parseTS(v["entry_ts"])
	if err != nil {
		return err
	}
	exitTS, err := parseTS(v["exit_ts"])
	if err != nil {
		return err
	}
	// Columnas numeric(…,2) sin multipleOf en el esquema: más de 2 decimales
	// se rechaza en vez de dejar que la base redondee en silencio.
	for _, col := range []string{"fees", "r_pts", "mae", "mfe"} {
		if d := dec(v[col]); !d.Equal(d.Round(2)) {
			return errContent{fmt.Sprintf("%s=%s tiene más de 2 decimales (numeric(…,2))", col, v[col])}
		}
	}
	entry, exit := dec(v["entry_px"]), dec(v["exit_px"])
	fees := dec(v["fees"])
	sign := decimal.NewFromInt(1)
	if str(v["side"]) == "SHORT" {
		sign = sign.Neg()
	}
	// D2: 1 contrato; pnl en USD.
	gross := exit.Sub(entry).Mul(sign).Mul(tickValue).Div(tickSize).Round(2)
	net := gross.Sub(fees)

	return a.count(ctx,
		`INSERT INTO trades (trade_uuid, signal_id, instrument, side, entry_ts, entry_px, exit_ts, exit_px,
		                     stop_px, target_px, r_pts, pnl_gross, fees, pnl_net, mae, mfe,
		                     slippage_ticks, exit_reason, run_mode, strategy_version)
		 VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20)
		 ON CONFLICT (trade_uuid) DO UPDATE SET
		   signal_id = EXCLUDED.signal_id, instrument = EXCLUDED.instrument, side = EXCLUDED.side,
		   entry_ts = EXCLUDED.entry_ts, entry_px = EXCLUDED.entry_px, exit_ts = EXCLUDED.exit_ts,
		   exit_px = EXCLUDED.exit_px, stop_px = EXCLUDED.stop_px, target_px = EXCLUDED.target_px,
		   r_pts = EXCLUDED.r_pts, pnl_gross = EXCLUDED.pnl_gross, fees = EXCLUDED.fees,
		   pnl_net = EXCLUDED.pnl_net, mae = EXCLUDED.mae, mfe = EXCLUDED.mfe,
		   slippage_ticks = EXCLUDED.slippage_ticks, exit_reason = EXCLUDED.exit_reason,
		   run_mode = EXCLUDED.run_mode, strategy_version = EXCLUDED.strategy_version
		 WHERE (trades.signal_id, trades.instrument, trades.side, trades.entry_ts, trades.entry_px,
		        trades.exit_ts, trades.exit_px, trades.stop_px, trades.target_px, trades.r_pts,
		        trades.pnl_gross, trades.fees, trades.pnl_net, trades.mae, trades.mfe,
		        trades.slippage_ticks, trades.exit_reason, trades.run_mode, trades.strategy_version)
		   IS DISTINCT FROM
		       (EXCLUDED.signal_id, EXCLUDED.instrument, EXCLUDED.side, EXCLUDED.entry_ts, EXCLUDED.entry_px,
		        EXCLUDED.exit_ts, EXCLUDED.exit_px, EXCLUDED.stop_px, EXCLUDED.target_px, EXCLUDED.r_pts,
		        EXCLUDED.pnl_gross, EXCLUDED.fees, EXCLUDED.pnl_net, EXCLUDED.mae, EXCLUDED.mfe,
		        EXCLUDED.slippage_ticks, EXCLUDED.exit_reason, EXCLUDED.run_mode, EXCLUDED.strategy_version)
		 RETURNING (xmax = 0)`,
		str(v["trade_uuid"]), signalID, inst, str(v["side"]), entryTS, entry.String(), exitTS, exit.String(),
		num(v["stop_px"]), num(v["target_px"]), num(v["r_pts"]), gross.String(), fees.String(), net.String(),
		num(v["mae"]), num(v["mfe"]), num(v["slippage_ticks"]), str(v["exit_reason"]), runMode, version)
}

// --- conversión de valores ya validados por el esquema ---

func str(v any) string {
	s, _ := v.(string)
	return s
}

func nullStr(v any) any {
	if s, ok := v.(string); ok {
		return s
	}
	return nil
}

// num pasa un json.Number como texto a un parámetro numeric/integer
// (sin pasar por float64); null ⇒ NULL.
func num(v any) any {
	if n, ok := v.(json.Number); ok {
		return n.String()
	}
	return nil
}

// dec convierte un json.Number validado a decimal.
func dec(v any) decimal.Decimal {
	n, _ := v.(json.Number)
	return decimal.RequireFromString(n.String())
}

func parseTS(v any) (time.Time, error) {
	t, err := time.Parse(time.RFC3339Nano, str(v))
	if err != nil {
		return time.Time{}, errContent{"timestamp: " + err.Error()}
	}
	return t.UTC(), nil
}

// etDate es la fecha de sesión en ET de un instante UTC, como DATE.
func etDate(ts time.Time) time.Time {
	y, m, d := ts.In(marketTZ).Date()
	return time.Date(y, m, d, 0, 0, 0, 0, time.UTC)
}

// decText escanea un numeric::text a decimal.Decimal.
type decText decimal.Decimal

func (d *decText) Scan(src any) error {
	s, ok := src.(string)
	if !ok {
		return fmt.Errorf("decText: tipo %T", src)
	}
	v, err := decimal.NewFromString(s)
	if err != nil {
		return err
	}
	*d = decText(v)
	return nil
}
