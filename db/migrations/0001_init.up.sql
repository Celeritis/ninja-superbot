-- 0001_init — esquema inicial de superbot (docs/04 §1, §2, §6).
-- Requiere ejecutarse con un rol con CREATEROLE (superusuario en la primera migración).
-- Todo timestamptz se almacena en UTC. Precios en numeric(10,2); USD en numeric(12,2).
-- Roles sin contraseña: se asignan fuera del repo (Windows Credential Manager).

BEGIN;

-- ---------------------------------------------------------------------------
-- Roles (docs/04 §6)
-- ---------------------------------------------------------------------------
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'admin') THEN
        CREATE ROLE admin LOGIN;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ingest') THEN
        CREATE ROLE ingest LOGIN;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'app_ro') THEN
        CREATE ROLE app_ro LOGIN;
    END IF;
END
$$;

GRANT USAGE, CREATE ON SCHEMA public TO admin;
GRANT USAGE ON SCHEMA public TO ingest, app_ro;

-- Privilegios por defecto sobre los objetos que cree admin.
ALTER DEFAULT PRIVILEGES FOR ROLE admin IN SCHEMA public
    GRANT SELECT, INSERT, UPDATE ON TABLES TO ingest;
ALTER DEFAULT PRIVILEGES FOR ROLE admin IN SCHEMA public
    GRANT SELECT ON TABLES TO app_ro;
ALTER DEFAULT PRIVILEGES FOR ROLE admin IN SCHEMA public
    GRANT USAGE, SELECT ON SEQUENCES TO ingest;
ALTER DEFAULT PRIVILEGES FOR ROLE admin IN SCHEMA public
    REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

-- Todos los objetos siguientes quedan con dueño admin.
SET LOCAL ROLE admin;

-- ---------------------------------------------------------------------------
-- Catálogos
-- ---------------------------------------------------------------------------
CREATE TABLE strategy_versions (
    version     text        PRIMARY KEY
                CHECK (version ~ '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'),
    git_sha     text        CHECK (git_sha ~ '^[0-9a-f]{7,40}$'),
    params      jsonb       CHECK (params IS NULL OR jsonb_typeof(params) = 'object'),
    created_at  timestamptz NOT NULL DEFAULT now()
);
COMMENT ON TABLE strategy_versions IS
    'Versiones de la estrategia (semver). Go da de alta la fila al ver una versión nueva en el bus; params y git_sha pueden completarse después.';

CREATE TABLE instruments (
    symbol      text          PRIMARY KEY CHECK (symbol ~ '^MES (03|06|09|12)-[0-9]{2}$'),
    root        text          NOT NULL,
    expiry      date          NOT NULL,
    tick_size   numeric(10,4) NOT NULL CHECK (tick_size > 0),
    tick_value  numeric(10,4) NOT NULL CHECK (tick_value > 0),
    CHECK (root = split_part(symbol, ' ', 1))
);
COMMENT ON TABLE instruments IS 'Contratos con nombre NT8 (A3: "MES MM-YY").';

CREATE TABLE backtest_runs (
    id               bigint        GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    strategy_version text          NOT NULL REFERENCES strategy_versions (version),
    params           jsonb         NOT NULL CHECK (jsonb_typeof(params) = 'object'),
    data_from        date          NOT NULL,
    data_to          date          NOT NULL,
    n_trades         integer       NOT NULL CHECK (n_trades >= 0),
    expectancy_r     numeric(10,4),
    t_stat           numeric(10,4),
    dsr              numeric(10,4),
    passed           boolean,
    created_at       timestamptz   NOT NULL DEFAULT now(),
    CHECK (data_to >= data_from)
);
COMMENT ON TABLE backtest_runs IS
    'Un intento por fila, incluidos los descartados (docs/05 §5). N = intentos sobre el mismo rango de datos. passed NULL = sin evaluar.';
CREATE INDEX backtest_runs_data_idx ON backtest_runs (data_from, data_to);

-- ---------------------------------------------------------------------------
-- Sesiones, señales y trades
-- ---------------------------------------------------------------------------
CREATE TABLE sessions (
    session_date date          NOT NULL,
    instrument   text          NOT NULL REFERENCES instruments (symbol),
    pdh          numeric(10,2),
    pdl          numeric(10,2),
    pdc          numeric(10,2),
    onh          numeric(10,2),
    onl          numeric(10,2),
    gap          numeric(10,2),
    atr14        numeric(10,2) CHECK (atr14 > 0),
    orh          numeric(10,2),
    orl          numeric(10,2),
    orw          numeric(10,2) CHECK (orw >= 0),
    mode         text          NOT NULL CHECK (mode IN ('TRADE', 'NO_TRADE')),
    skip_reason  text,
    PRIMARY KEY (session_date, instrument),
    CHECK (orl <= orh)
);
COMMENT ON COLUMN sessions.session_date IS 'Fecha de la sesión en ET.';

CREATE TABLE signals (
    signal_id        uuid        PRIMARY KEY,
    ts               timestamptz NOT NULL,
    session_date     date        NOT NULL,
    instrument       text        NOT NULL REFERENCES instruments (symbol),
    direction        text        NOT NULL CHECK (direction IN ('LONG', 'SHORT')),
    taken            boolean     NOT NULL,
    reject_reason    text        CHECK (reject_reason IN (
                         'NEWS_BLOCK', 'VWAP_SIDE', 'VWAP_SLOPE', 'ROOM', 'DIRECTION_DONE',
                         'MAX_TRADES', 'OUTSIDE_WINDOW', 'LOCKED')),
    filters          jsonb       NOT NULL CHECK (jsonb_typeof(filters) = 'object'),
    run_mode         text        NOT NULL CHECK (run_mode IN ('backtest', 'sim', 'live')),
    strategy_version text        NOT NULL REFERENCES strategy_versions (version),
    CHECK (taken = (reject_reason IS NULL)),
    UNIQUE (signal_id, run_mode, strategy_version)
);
COMMENT ON COLUMN signals.ts IS 'Cierre de la vela 5m de la señal (UTC).';
COMMENT ON COLUMN signals.session_date IS 'Fecha ET derivada de ts por Go.';
COMMENT ON COLUMN signals.instrument IS 'No viene en el bus: Go lo toma del day_config del día (D1).';
COMMENT ON COLUMN signals.filters IS 'filters_json del bus (A8).';
CREATE INDEX signals_session_date_idx ON signals (session_date);

CREATE TABLE trades (
    trade_uuid       uuid          PRIMARY KEY,
    signal_id        uuid          NOT NULL UNIQUE,
    instrument       text          NOT NULL REFERENCES instruments (symbol),
    side             text          NOT NULL CHECK (side IN ('LONG', 'SHORT')),
    entry_ts         timestamptz   NOT NULL,
    entry_px         numeric(10,2) NOT NULL CHECK (entry_px > 0),
    exit_ts          timestamptz   NOT NULL,
    exit_px          numeric(10,2) NOT NULL CHECK (exit_px > 0),
    stop_px          numeric(10,2) NOT NULL CHECK (stop_px > 0),
    target_px        numeric(10,2) CHECK (target_px > 0),
    r_pts            numeric(10,2) NOT NULL CHECK (r_pts > 0),
    pnl_gross        numeric(12,2) NOT NULL,
    fees             numeric(12,2) NOT NULL CHECK (fees >= 0),
    pnl_net          numeric(12,2) NOT NULL,
    mae              numeric(10,2) NOT NULL CHECK (mae >= 0),
    mfe              numeric(10,2) NOT NULL CHECK (mfe >= 0),
    slippage_ticks   integer       NOT NULL,
    exit_reason      text          NOT NULL CHECK (exit_reason IN (
                         'STOP', 'TARGET', 'BREAKEVEN', 'TIME_STOP', 'VWAP_TRAIL',
                         'FLAT_EOD', 'RISK_FLATTEN', 'MANUAL')),
    run_mode         text          NOT NULL CHECK (run_mode IN ('backtest', 'sim', 'live')),
    strategy_version text          NOT NULL REFERENCES strategy_versions (version),
    CHECK (exit_ts >= entry_ts),
    CHECK (pnl_net = pnl_gross - fees),
    FOREIGN KEY (signal_id, run_mode, strategy_version)
        REFERENCES signals (signal_id, run_mode, strategy_version)
        DEFERRABLE INITIALLY IMMEDIATE
);
COMMENT ON COLUMN trades.pnl_gross IS 'USD, calculado por Go: (exit-entry)·signo·(tick_value/tick_size)·1 contrato (D2).';
COMMENT ON COLUMN trades.mae IS 'Puntos, >= 0 (A5).';
COMMENT ON COLUMN trades.mfe IS 'Puntos, >= 0 (A5).';
CREATE INDEX trades_entry_ts_idx ON trades (entry_ts);
CREATE INDEX trades_run_mode_version_idx ON trades (run_mode, strategy_version);

CREATE TABLE fills (
    fill_id     text          PRIMARY KEY,
    trade_uuid  uuid          NOT NULL REFERENCES trades (trade_uuid) ON DELETE CASCADE,
    ts          timestamptz   NOT NULL,
    px          numeric(10,2) NOT NULL CHECK (px > 0),
    qty         integer       NOT NULL CHECK (qty > 0),
    order_type  text          NOT NULL
);
COMMENT ON COLUMN fills.fill_id IS 'Id de ejecución del productor (idempotencia).';
CREATE INDEX fills_trade_uuid_idx ON fills (trade_uuid);

-- ---------------------------------------------------------------------------
-- Barras
-- ---------------------------------------------------------------------------
CREATE TABLE bars_1m (
    instrument  text          NOT NULL REFERENCES instruments (symbol),
    ts          timestamptz   NOT NULL,
    o           numeric(10,2) NOT NULL CHECK (o > 0),
    h           numeric(10,2) NOT NULL CHECK (h > 0),
    l           numeric(10,2) NOT NULL CHECK (l > 0),
    c           numeric(10,2) NOT NULL CHECK (c > 0),
    v           bigint        NOT NULL CHECK (v >= 0),
    PRIMARY KEY (instrument, ts),
    CHECK (l <= LEAST(o, c) AND h >= GREATEST(o, c))
);
COMMENT ON COLUMN bars_1m.ts IS 'Inicio de la vela en UTC (A2).';
CREATE INDEX bars_1m_ts_brin ON bars_1m USING brin (ts);

-- ---------------------------------------------------------------------------
-- Noticias
-- ---------------------------------------------------------------------------
CREATE TABLE econ_events (
    id        bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    ts_utc    timestamptz NOT NULL,
    country   text        NOT NULL,
    name      text        NOT NULL,
    impact    text        NOT NULL,
    actual    text,
    forecast  text,
    previous  text,
    source    text        NOT NULL,
    UNIQUE (source, ts_utc, country, name)
);
CREATE INDEX econ_events_ts_idx ON econ_events (ts_utc);

CREATE TABLE news_headlines (
    id      bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    ts_utc  timestamptz NOT NULL,
    source  text        NOT NULL,
    title   text        NOT NULL,
    url     text        NOT NULL UNIQUE,
    tags    text[]      NOT NULL DEFAULT '{}'
);
CREATE INDEX news_headlines_ts_idx ON news_headlines (ts_utc);
CREATE INDEX news_headlines_tags_gin ON news_headlines USING gin (tags);

CREATE TABLE session_events (
    session_date date   NOT NULL,
    event_id     bigint NOT NULL REFERENCES econ_events (id) ON DELETE CASCADE,
    PRIMARY KEY (session_date, event_id)
);
CREATE INDEX session_events_event_idx ON session_events (event_id);

-- ---------------------------------------------------------------------------
-- Eventos del sistema
-- ---------------------------------------------------------------------------
CREATE TABLE system_events (
    id         bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    ts         timestamptz NOT NULL DEFAULT now(),
    component  text        NOT NULL,
    level      text        NOT NULL CHECK (level IN ('DEBUG', 'INFO', 'WARN', 'ERROR', 'CRITICAL')),
    code       text        NOT NULL,
    message    text        NOT NULL,
    payload    jsonb
);
CREATE INDEX system_events_ts_idx ON system_events (ts DESC);
CREATE INDEX system_events_component_ts_idx ON system_events (component, ts DESC);

-- ---------------------------------------------------------------------------
-- Métricas diarias (refresh en EOD)
-- R por trade = pnl_net / (r_pts · tick_value / tick_size), 1 contrato.
-- ---------------------------------------------------------------------------
CREATE MATERIALIZED VIEW mv_daily_metrics AS
WITH sig AS (
    SELECT session_date, run_mode, strategy_version,
           count(*)                     AS n_signals,
           count(*) FILTER (WHERE taken) AS n_taken
    FROM signals
    GROUP BY session_date, run_mode, strategy_version
),
tr AS (
    SELECT s.session_date, t.run_mode, t.strategy_version,
           count(*)                              AS n_trades,
           count(*) FILTER (WHERE t.pnl_net > 0) AS wins,
           count(*) FILTER (WHERE t.pnl_net < 0) AS losses,
           sum(t.pnl_net)                        AS pnl_net,
           sum(t.pnl_net / (t.r_pts * i.tick_value / i.tick_size)) AS sum_r
    FROM trades t
    JOIN signals s     ON s.signal_id = t.signal_id
    JOIN instruments i ON i.symbol = t.instrument
    GROUP BY s.session_date, t.run_mode, t.strategy_version
)
SELECT sig.session_date,
       sig.run_mode,
       sig.strategy_version,
       sig.n_signals,
       sig.n_taken,
       COALESCE(tr.n_trades, 0)                          AS n_trades,
       COALESCE(tr.wins, 0)                              AS wins,
       COALESCE(tr.losses, 0)                            AS losses,
       COALESCE(tr.pnl_net, 0)::numeric(12,2)            AS pnl_net,
       COALESCE(tr.sum_r, 0)::numeric(12,4)              AS sum_r,
       (tr.sum_r / NULLIF(tr.n_trades, 0))::numeric(12,4) AS avg_r
FROM sig
LEFT JOIN tr USING (session_date, run_mode, strategy_version)
WITH DATA;

CREATE UNIQUE INDEX mv_daily_metrics_pk
    ON mv_daily_metrics (session_date, run_mode, strategy_version);

-- La vista solo la puede refrescar su dueño: ingest lo hace a través de esta función.
CREATE FUNCTION refresh_daily_metrics() RETURNS void
    LANGUAGE plpgsql
    SECURITY DEFINER
    SET search_path = pg_catalog, public
AS $$
BEGIN
    REFRESH MATERIALIZED VIEW CONCURRENTLY public.mv_daily_metrics;
END
$$;

REVOKE INSERT, UPDATE ON mv_daily_metrics FROM ingest;
REVOKE EXECUTE ON FUNCTION refresh_daily_metrics() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION refresh_daily_metrics() TO ingest;

RESET ROLE;

COMMIT;
