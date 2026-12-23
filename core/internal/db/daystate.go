package db

import (
	"context"
	"encoding/json"
	"fmt"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/shopspring/decimal"

	"github.com/Celeritis/ninja-superbot/core/internal/daystate"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

var (
	_ daystate.Store    = (*Store)(nil)
	_ daystate.AckStore = (*Store)(nil)
)

// lastAckSQL: momento del último RISK_ACK, o -infinity si no hubo.
const lastAckSQL = `COALESCE((SELECT max(ts) FROM system_events
	WHERE component = 'core.risk' AND code = 'RISK_ACK'), '-infinity'::timestamptz)`

// Una señal tomada sin trade cerrado cuenta para la semana como −1R:
// stop_pts · tick_value/tick_size (ADR 0010, decisión 3). Una señal con trade
// consume cupo aunque figure taken = false.
const dayRunsSQL = `
SELECT s.run_mode,
       count(*) FILTER (WHERE s.session_date = $2::date AND s.direction = 'LONG'),
       count(*) FILTER (WHERE s.session_date = $2::date AND s.direction = 'SHORT'),
       count(*) FILTER (WHERE s.session_date = $2::date AND t.trade_uuid IS NULL),
       COALESCE(bool_or(t.pnl_net > 0) FILTER (WHERE s.session_date = $2::date), false),
       COALESCE(sum(t.pnl_net) FILTER (WHERE s.session_date = $2::date), 0)::text,
       COALESCE(sum(CASE WHEN t.trade_uuid IS NOT NULL THEN t.pnl_net
                         ELSE -((s.filters->>'stop_pts')::numeric * i.tick_value / i.tick_size) END)
                FILTER (WHERE s.session_date < $2::date), 0)::text
FROM signals s
JOIN instruments i ON i.symbol = s.instrument
LEFT JOIN trades t ON t.signal_id = s.signal_id
WHERE s.session_date BETWEEN $1::date AND $2::date
  AND s.run_mode IN ('sim', 'live')
  AND (s.taken OR t.trade_uuid IS NOT NULL)
GROUP BY s.run_mode`

const dayLocksSQL = `
SELECT DISTINCT code FROM system_events
WHERE component = 'nt8'
  AND (   (code IN ('DAILY_LOSS', 'ORDER_REJECTED', 'DISCONNECTED') AND ts >= $1 AND ts < $2)
       OR (code = 'WEEKLY_LOSS' AND ts >= $3 AND ts < $2)
       OR (code = 'EQUITY_FLOOR' AND ts > ` + lastAckSQL + `))`

// DayState implementa daystate.Store: contadores, PnL y bloqueos en una
// única lectura consistente (docs/04 §2).
func (s *Store) DayState(ctx context.Context, w daystate.Window) (daystate.State, error) {
	var st daystate.State
	opts := pgx.TxOptions{IsoLevel: pgx.RepeatableRead, AccessMode: pgx.ReadOnly}
	err := pgx.BeginTxFunc(ctx, s.pool, opts, func(tx pgx.Tx) error {
		rows, err := tx.Query(ctx, dayRunsSQL, w.WeekStart, w.Date)
		if err != nil {
			return err
		}
		var (
			mode, realized, week string
			r                    daystate.Run
		)
		_, err = pgx.ForEachRow(rows,
			[]any{&mode, &r.LongTaken, &r.ShortTaken, &r.UnresolvedToday, &r.Winner, &realized, &week},
			func() error {
				var err error
				if r.RealizedPnL, err = decimal.NewFromString(realized); err != nil {
					return err
				}
				if r.WeekBeforeToday, err = decimal.NewFromString(week); err != nil {
					return err
				}
				switch mode {
				case "sim":
					st.Sim = r
				case "live":
					st.Live = r
				default:
					return fmt.Errorf("run_mode inesperado %q", mode)
				}
				return nil
			})
		if err != nil {
			return err
		}
		rows, err = tx.Query(ctx, dayLocksSQL, w.DayFrom.UTC(), w.DayTo.UTC(), w.WeekFrom.UTC())
		if err != nil {
			return err
		}
		st.LockCodes, err = pgx.CollectRows(rows, pgx.RowTo[string])
		return err
	})
	if err != nil {
		return daystate.State{}, err
	}
	return st, nil
}

// RecordEquityFloor inserta el evento EQUITY_FLOOR de NT8 solo si no hay
// otro posterior al último RISK_ACK, sin importar el día ni los reinicios
// (docs/04 §2). Un heartbeat anterior al ack se ignora: es el archivo que
// quedó de la estrategia ya detenida. Devuelve si insertó.
func (s *Store) RecordEquityFloor(ctx context.Context, e ingest.SystemEvent) (bool, error) {
	payload, err := json.Marshal(e.Payload)
	if err != nil {
		return false, err
	}
	tag, err := s.pool.Exec(ctx,
		`WITH ack AS (SELECT `+lastAckSQL+` AS ts)
		 INSERT INTO system_events (ts, component, level, code, message, payload)
		 SELECT $1::timestamptz, 'nt8', $2, 'EQUITY_FLOOR', $3, $4::jsonb FROM ack
		 WHERE $1::timestamptz > ack.ts
		   AND NOT EXISTS (SELECT 1 FROM system_events e
		                   WHERE e.component = 'nt8' AND e.code = 'EQUITY_FLOOR' AND e.ts > ack.ts)`,
		e.TS.UTC(), e.Level, e.Message, string(payload))
	if err != nil {
		return false, err
	}
	return tag.RowsAffected() == 1, nil
}

// AckEquityFloor implementa daystate.AckStore. El ts del ack nunca es
// anterior al del bloqueo que levanta, aunque el reloj haya retrocedido.
func (s *Store) AckEquityFloor(ctx context.Context, now time.Time) (bool, error) {
	tag, err := s.pool.Exec(ctx,
		`INSERT INTO system_events (ts, component, level, code, message)
		 SELECT GREATEST($1::timestamptz, max(ts)), 'core.risk', 'WARN', 'RISK_ACK',
		        'EQUITY_FLOOR levantado a mano (superbot-core risk ack)'
		 FROM system_events
		 WHERE component = 'nt8' AND code = 'EQUITY_FLOOR' AND ts > `+lastAckSQL+`
		 HAVING count(*) > 0`, now.UTC())
	if err != nil {
		return false, err
	}
	return tag.RowsAffected() == 1, nil
}
