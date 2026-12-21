-- 0001_init (down) — revierte exactamente 0001_init.up.sql.
-- Atención: los roles son globales del clúster; si existían antes del up, también se eliminan.

BEGIN;

DROP FUNCTION IF EXISTS refresh_daily_metrics();
DROP MATERIALIZED VIEW IF EXISTS mv_daily_metrics;

DROP TABLE IF EXISTS system_events;
DROP TABLE IF EXISTS session_events;
DROP TABLE IF EXISTS news_headlines;
DROP TABLE IF EXISTS econ_events;
DROP TABLE IF EXISTS bars_1m;
DROP TABLE IF EXISTS fills;
DROP TABLE IF EXISTS trades;
DROP TABLE IF EXISTS signals;
DROP TABLE IF EXISTS sessions;
DROP TABLE IF EXISTS backtest_runs;
DROP TABLE IF EXISTS instruments;
DROP TABLE IF EXISTS strategy_versions;

-- Quita privilegios por defecto, permisos sobre el schema y cualquier objeto remanente de los roles.
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'admin') THEN
        DROP OWNED BY admin;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ingest') THEN
        DROP OWNED BY ingest;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'app_ro') THEN
        DROP OWNED BY app_ro;
    END IF;
END
$$;

DROP ROLE IF EXISTS app_ro;
DROP ROLE IF EXISTS ingest;
DROP ROLE IF EXISTS admin;

COMMIT;
