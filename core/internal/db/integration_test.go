package db_test

// Tests de integración contra PostgreSQL 17 real (testcontainers) con las
// migraciones del repo (db/migrations, la 0001 mergeada) y conectando con el
// rol de mínimo privilegio `ingest`, igual que en producción.
// Requieren Docker; con -short se omiten. Sin Docker, SUPERBOT_TEST_PG_ADMIN_URL
// apunta a una base vacía y descartable con superusuario (se migra y se trunca).

import (
	"context"
	"fmt"
	"io"
	"log/slog"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/golang-migrate/migrate/v4"
	_ "github.com/golang-migrate/migrate/v4/database/pgx/v5"
	_ "github.com/golang-migrate/migrate/v4/source/file"
	"github.com/jackc/pgx/v5"
	"github.com/testcontainers/testcontainers-go"
	tcpg "github.com/testcontainers/testcontainers-go/modules/postgres"

	"github.com/Celeritis/ninja-superbot/core/internal/db"
	"github.com/Celeritis/ninja-superbot/core/internal/ingest"
)

var (
	repoRoot      = filepath.Join("..", "..", "..")
	migrationsDir = filepath.Join(repoRoot, "db", "migrations")
	schemaDir     = filepath.Join(repoRoot, "bus_schema")
	loteDir       = filepath.Join("testdata", "lote")

	adminURL  string // superusuario del contenedor (solo para preparar/limpiar)
	ingestURL string // rol ingest: el que usa el core
)

const ingestTestPassword = "ingest-test-only" // contenedor efímero de test

func TestMain(m *testing.M) {
	// testing.Short() no está disponible antes de flag.Parse.
	for _, a := range os.Args[1:] {
		if a == "-test.short" || a == "-test.short=true" {
			os.Exit(m.Run())
		}
	}
	os.Exit(runWithPostgres(m))
}

func runWithPostgres(m *testing.M) int {
	ctx := context.Background()
	if u := os.Getenv("SUPERBOT_TEST_PG_ADMIN_URL"); u != "" {
		adminURL = u
		return migrateAndRun(ctx, m)
	}
	ctr, err := tcpg.Run(ctx, "postgres:17",
		tcpg.WithDatabase("superbot"),
		tcpg.WithUsername("postgres"),
		tcpg.WithPassword("postgres"),
		tcpg.BasicWaitStrategies(),
	)
	if err != nil {
		fmt.Fprintf(os.Stderr, "postgres:17 con testcontainers (¿Docker?): %v\n", err)
		return 1
	}
	defer func() { _ = testcontainers.TerminateContainer(ctr) }()

	adminURL, err = ctr.ConnectionString(ctx, "sslmode=disable")
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		return 1
	}
	return migrateAndRun(ctx, m)
}

func migrateAndRun(ctx context.Context, m *testing.M) int {
	if err := migrateUp(adminURL); err != nil {
		fmt.Fprintf(os.Stderr, "migraciones: %v\n", err)
		return 1
	}
	if err := adminExec(ctx, fmt.Sprintf("ALTER ROLE ingest PASSWORD '%s'", ingestTestPassword)); err != nil {
		fmt.Fprintln(os.Stderr, err)
		return 1
	}
	u, err := url.Parse(adminURL)
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		return 1
	}
	u.User = url.UserPassword("ingest", ingestTestPassword)
	ingestURL = u.String()
	return m.Run()
}

func migrateUp(pgURL string) error {
	abs, err := filepath.Abs(migrationsDir)
	if err != nil {
		return err
	}
	dbURL := strings.Replace(pgURL, "postgres://", "pgx5://", 1)
	mg, err := migrate.New("file://"+filepath.ToSlash(abs), dbURL)
	if err != nil {
		return err
	}
	defer mg.Close()
	if err := mg.Up(); err != nil && err != migrate.ErrNoChange {
		return err
	}
	return nil
}

func adminExec(ctx context.Context, sql string) error {
	conn, err := pgx.Connect(ctx, adminURL)
	if err != nil {
		return err
	}
	defer conn.Close(ctx)
	_, err = conn.Exec(ctx, sql)
	return err
}

// --- helpers ---

type env struct {
	t     *testing.T
	ctx   context.Context
	bus   string
	reg   *ingest.Registry
	store *db.Store
}

func newEnv(t *testing.T) *env {
	t.Helper()
	if testing.Short() {
		t.Skip("integración: requiere Docker")
	}
	ctx := context.Background()
	// Base limpia por test (como superusuario: ingest no tiene DELETE/TRUNCATE).
	if err := adminExec(ctx, `TRUNCATE trades, signals, sessions, bars_1m, instruments,
		strategy_versions, system_events RESTART IDENTITY CASCADE`); err != nil {
		t.Fatal(err)
	}
	reg, err := ingest.LoadRegistry(schemaDir)
	if err != nil {
		t.Fatal(err)
	}
	store, err := db.Open(ctx, ingestURL, "")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(store.Close)
	return &env{t: t, ctx: ctx, bus: t.TempDir(), reg: reg, store: store}
}

// ingester crea un Ingester nuevo (sin estado en memoria), como tras un reinicio.
func (e *env) ingester() *ingest.Ingester {
	return &ingest.Ingester{
		BusDir: e.bus, Registry: e.reg, Store: e.store,
		Log:           slog.New(slog.NewTextHandler(io.Discard, nil)),
		SweepInterval: time.Minute,
		Now:           func() time.Time { return time.Date(2027, 1, 12, 21, 0, 0, 0, time.UTC) },
	}
}

func (e *env) copyLote(names ...string) {
	e.t.Helper()
	if len(names) == 0 {
		entries, err := os.ReadDir(loteDir)
		if err != nil {
			e.t.Fatal(err)
		}
		for _, en := range entries {
			names = append(names, en.Name())
		}
	}
	for _, n := range names {
		raw, err := os.ReadFile(filepath.Join(loteDir, n))
		if err != nil {
			e.t.Fatal(err)
		}
		e.write(n, string(raw))
	}
}

// write imita al productor: escribe .tmp y renombra (escritura atómica).
func (e *env) write(name, content string) {
	e.t.Helper()
	tmp := filepath.Join(e.bus, name+".tmp")
	if err := os.WriteFile(tmp, []byte(content), 0o600); err != nil {
		e.t.Fatal(err)
	}
	if err := os.Rename(tmp, filepath.Join(e.bus, name)); err != nil {
		e.t.Fatal(err)
	}
}

func (e *env) sweep(in *ingest.Ingester) ingest.Stats {
	e.t.Helper()
	st, err := in.Sweep(e.ctx)
	if err != nil {
		e.t.Fatalf("Sweep: %v", err)
	}
	return st
}

var countedTables = []string{"instruments", "strategy_versions", "sessions", "bars_1m", "signals", "trades"}

func (e *env) counts() map[string]int {
	e.t.Helper()
	out := make(map[string]int, len(countedTables))
	for _, tbl := range countedTables {
		var n int
		if err := e.store.Pool().QueryRow(e.ctx, "SELECT count(*) FROM "+tbl).Scan(&n); err != nil {
			e.t.Fatal(err)
		}
		out[tbl] = n
	}
	return out
}

func (e *env) events(code string) int {
	e.t.Helper()
	var n int
	if err := e.store.Pool().QueryRow(e.ctx,
		"SELECT count(*) FROM system_events WHERE component = 'core.ingest' AND code = $1", code).Scan(&n); err != nil {
		e.t.Fatal(err)
	}
	return n
}

func (e *env) busFiles(sub string) []string {
	e.t.Helper()
	entries, err := os.ReadDir(filepath.Join(e.bus, sub))
	if err != nil && !os.IsNotExist(err) {
		e.t.Fatal(err)
	}
	var out []string
	for _, en := range entries {
		if en.Type().IsRegular() {
			out = append(out, en.Name())
		}
	}
	return out
}

func assertCounts(t *testing.T, got, want map[string]int) {
	t.Helper()
	for k, w := range want {
		if got[k] != w {
			t.Errorf("%s: %d filas, se esperaban %d", k, got[k], w)
		}
	}
}

// --- tests ---

// Gate F1c (docs/05): reprocesar el mismo lote 2 veces ⇒ 0 duplicados.
func TestGateF1cReprocessSameBatchTwice(t *testing.T) {
	e := newEnv(t)
	want := map[string]int{"instruments": 1, "strategy_versions": 1, "sessions": 1, "bars_1m": 3, "signals": 2, "trades": 1}

	e.copyLote()
	st := e.sweep(e.ingester())
	if st.Archived != 3 || st.Rejected != 0 || st.Pending != 0 {
		t.Fatalf("1.ª pasada: %+v", st)
	}
	first := e.counts()
	assertCounts(t, first, want)
	if got := e.busFiles(""); len(got) != 1 || got[0] != "day_config.json" {
		t.Errorf("en bus/ solo debe quedar day_config.json: %v", got)
	}

	// Mismo lote otra vez, con un Ingester nuevo (como tras un reinicio).
	e.copyLote()
	st = e.sweep(e.ingester())
	if st.Archived != 3 || st.Rejected != 0 || st.Pending != 0 {
		t.Fatalf("2.ª pasada: %+v", st)
	}
	second := e.counts()
	assertCounts(t, second, first)
	if n := e.events("BUS_INVALID") + e.events("BUS_PENDING"); n != 0 {
		t.Errorf("system_events inesperados: %d", n)
	}
	if got := e.busFiles(filepath.Join("archive", "2027-01-12")); len(got) != 6 {
		t.Errorf("archive/2027-01-12 debe tener las 2 copias de los 3 CSV: %v", got)
	}

	// Caída entre commit y rename: aplicar el mismo lote directo no escribe nada.
	for _, n := range []string{"bars_1m_20270112T143200000Z.csv", "signals_20270112T150000000Z.csv", "trades_20270112T151500000Z.csv"} {
		k, _ := ingest.Classify(n)
		b, err := e.reg.ReadFile(k, filepath.Join(loteDir, n))
		if err != nil {
			t.Fatal(err)
		}
		res, err := e.store.Apply(e.ctx, b)
		if err != nil {
			t.Fatal(err)
		}
		if res.Inserted != 0 || res.Updated != 0 || res.Skipped != len(b.Rows) {
			t.Errorf("%s: reproceso debe ser todo Skipped: %+v", n, res)
		}
	}
	assertCounts(t, e.counts(), first)
}

// D1/D2/D3/I2/I3: columnas que completa Go.
func TestDerivedColumns(t *testing.T) {
	e := newEnv(t)
	e.copyLote()
	e.sweep(e.ingester())

	var inst, pnlGross, fees, pnlNet string
	if err := e.store.Pool().QueryRow(e.ctx,
		`SELECT instrument, pnl_gross::text, fees::text, pnl_net::text FROM trades
		  WHERE trade_uuid = 'c2b7f5d4-1e3a-4b9c-8d27-6a0f9e3b5c71'`).Scan(&inst, &pnlGross, &fees, &pnlNet); err != nil {
		t.Fatal(err)
	}
	// LONG 6021.25 → 6030.25 = 9 pts = 36 ticks × 1.25 USD = 45.00; neto 45.00 − 1.24.
	if inst != "MES 03-27" || pnlGross != "45.00" || fees != "1.24" || pnlNet != "43.76" {
		t.Errorf("trade: inst=%s gross=%s fees=%s net=%s", inst, pnlGross, fees, pnlNet)
	}

	var sessionDate time.Time
	var sigInst string
	if err := e.store.Pool().QueryRow(e.ctx,
		`SELECT session_date, instrument FROM signals WHERE signal_id = '3c9e2b71-8a4d-4f06-9b5e-0d7a1c6f2e84'`).Scan(&sessionDate, &sigInst); err != nil {
		t.Fatal(err)
	}
	if sessionDate.Format(time.DateOnly) != "2027-01-12" || sigInst != "MES 03-27" {
		t.Errorf("signal: session_date=%s instrument=%s", sessionDate.Format(time.DateOnly), sigInst)
	}

	var expiry time.Time
	var tickSize, tickValue string
	if err := e.store.Pool().QueryRow(e.ctx,
		`SELECT expiry, tick_size::text, tick_value::text FROM instruments WHERE symbol = 'MES 03-27'`).Scan(&expiry, &tickSize, &tickValue); err != nil {
		t.Fatal(err)
	}
	if expiry.Format(time.DateOnly) != "2027-03-19" || tickSize != "0.2500" || tickValue != "1.2500" {
		t.Errorf("instrument: expiry=%s tick=%s/%s", expiry.Format(time.DateOnly), tickSize, tickValue)
	}

	var params *string
	if err := e.store.Pool().QueryRow(e.ctx,
		`SELECT params::text FROM strategy_versions WHERE version = '0.1.0'`).Scan(&params); err != nil {
		t.Fatal(err)
	}
	if params != nil {
		t.Errorf("strategy_versions.params debe quedar NULL (D3): %s", *params)
	}
}

// Trade antes que su señal ⇒ queda en bus/, un solo WARN, y entra al llegar la señal.
func TestTradeBeforeSignalStaysPending(t *testing.T) {
	e := newEnv(t)
	in := e.ingester()
	e.copyLote("day_config.json", "trades_20270112T151500000Z.csv")

	for i := 0; i < 2; i++ {
		st := e.sweep(in)
		if st.Pending != 1 || st.Archived != 0 || st.Rejected != 0 {
			t.Fatalf("pasada %d: %+v", i, st)
		}
	}
	if n := e.events("BUS_PENDING"); n != 1 {
		t.Errorf("BUS_PENDING = %d, se esperaba 1 (aviso único)", n)
	}
	if c := e.counts(); c["trades"] != 0 {
		t.Errorf("trades = %d", c["trades"])
	}

	e.copyLote("signals_20270112T150000000Z.csv")
	st := e.sweep(in)
	if st.Archived != 2 || st.Pending != 0 {
		t.Fatalf("con la señal: %+v", st)
	}
	assertCounts(t, e.counts(), map[string]int{"signals": 2, "trades": 1})
}

// Señal sin day_config para su fecha ET ⇒ pendiente (I2).
func TestSignalWithoutSessionStaysPending(t *testing.T) {
	e := newEnv(t)
	e.copyLote("signals_20270112T150000000Z.csv")
	st := e.sweep(e.ingester())
	if st.Pending != 1 || st.Archived != 0 {
		t.Fatalf("%+v", st)
	}
	if got := e.busFiles(""); len(got) != 1 {
		t.Errorf("el archivo debe seguir en bus/: %v", got)
	}
}

// Inválidos ⇒ rejected/ + system_events, y el lote es atómico.
func TestInvalidFilesRejectedAtomically(t *testing.T) {
	e := newEnv(t)
	e.copyLote("day_config.json", "signals_20270112T150000000Z.csv")
	e.sweep(e.ingester())

	// 1) Viola el contrato (ts con offset).
	e.write("bars_1m_20270112T150000000Z.csv",
		"instrument,ts,o,h,l,c,v\nMES 03-27,2027-01-12T15:00:00+00:00,6012.25,6015.5,6011,6014.75,10\n")
	// 2) Válido para el esquema, pero la 2.ª fila viola el CHECK de la base
	//    (l > o): no debe entrar ninguna de las dos.
	e.write("bars_1m_20270112T150100000Z.csv",
		"instrument,ts,o,h,l,c,v\n"+
			"MES 03-27,2027-01-12T15:00:00Z,6012.25,6015.5,6011,6014.75,10\n"+
			"MES 03-27,2027-01-12T15:01:00Z,6012.25,6015.5,6013,6014.75,10\n")
	// 3) exit_ts < entry_ts (lo valida el consumidor: CHECK de trades).
	e.write("trades_20270112T151500000Z.csv",
		"trade_uuid,signal_id,side,entry_ts,entry_px,exit_ts,exit_px,stop_px,target_px,r_pts,mae,mfe,slippage_ticks,fees,exit_reason,run_mode,strategy_version\n"+
			"c2b7f5d4-1e3a-4b9c-8d27-6a0f9e3b5c71,7e1a9c3b-5d2f-4a60-b8e4-1c9d0f7a2b35,LONG,2027-01-12T15:14:37.480Z,6021.25,2027-01-12T14:50:00.120Z,6030.25,6016.25,6030.25,5,1.75,9,1,1.24,TARGET,sim,0.1.0\n")

	st := e.sweep(e.ingester())
	if st.Rejected != 3 || st.Archived != 0 {
		t.Fatalf("%+v", st)
	}
	assertCounts(t, e.counts(), map[string]int{"bars_1m": 0, "trades": 0})
	if n := e.events("BUS_INVALID"); n != 3 {
		t.Errorf("BUS_INVALID = %d, se esperaba 3", n)
	}
	if got := e.busFiles("rejected"); len(got) != 3 {
		t.Errorf("rejected/: %v", got)
	}
	if got := e.busFiles(""); len(got) != 1 {
		t.Errorf("en bus/ solo debe quedar day_config.json: %v", got)
	}
}

// Reescritura de un trade ya cargado ⇒ se aplica y queda BUS_OVERWRITE.
func TestOverwriteLeavesAuditEvent(t *testing.T) {
	e := newEnv(t)
	e.copyLote()
	e.sweep(e.ingester())
	raw, err := os.ReadFile(filepath.Join(loteDir, "trades_20270112T151500000Z.csv"))
	if err != nil {
		t.Fatal(err)
	}
	e.write("trades_20270112T160000000Z.csv", strings.Replace(string(raw), ",1.24,", ",1.50,", 1))
	st := e.sweep(e.ingester())
	if st.Archived != 1 {
		t.Fatalf("%+v", st)
	}
	if n := e.events("BUS_OVERWRITE"); n != 1 {
		t.Errorf("BUS_OVERWRITE = %d, se esperaba 1", n)
	}
	var net string
	if err := e.store.Pool().QueryRow(e.ctx, `SELECT pnl_net::text FROM trades`).Scan(&net); err != nil {
		t.Fatal(err)
	}
	if net != "43.50" {
		t.Errorf("pnl_net = %s, se esperaba 43.50", net)
	}
	assertCounts(t, e.counts(), map[string]int{"trades": 1})
}

// Más de 2 decimales en una columna numeric(…,2) ⇒ inválido, sin redondeo.
func TestTradeScaleRejected(t *testing.T) {
	e := newEnv(t)
	e.copyLote("day_config.json", "signals_20270112T150000000Z.csv")
	e.write("trades_20270112T151500000Z.csv",
		"trade_uuid,signal_id,side,entry_ts,entry_px,exit_ts,exit_px,stop_px,target_px,r_pts,mae,mfe,slippage_ticks,fees,exit_reason,run_mode,strategy_version\n"+
			"c2b7f5d4-1e3a-4b9c-8d27-6a0f9e3b5c71,7e1a9c3b-5d2f-4a60-b8e4-1c9d0f7a2b35,LONG,2027-01-12T14:50:00.120Z,6021.25,2027-01-12T15:14:37.480Z,6030.25,6016.25,6030.25,5,1.75,9,1,1.245,TARGET,sim,0.1.0\n")
	st := e.sweep(e.ingester())
	if st.Rejected != 1 || st.Archived != 1 {
		t.Fatalf("%+v", st)
	}
	if c := e.counts(); c["trades"] != 0 {
		t.Errorf("trades = %d", c["trades"])
	}
}

// day_config inválido: se avisa pero no se mueve (lo leen RPA y NT).
func TestInvalidDayConfigNotMoved(t *testing.T) {
	e := newEnv(t)
	e.write("day_config.json", `{"date_et":"2027-01-12","mode":"TRADE","instrument":"MES 03-27","news_block_windows":[],"daily_loss_usd":50,"weekly_loss_usd":100,"equity_floor_usd":350,"version":"2.0.0"}`)
	in := e.ingester()
	for i := 0; i < 2; i++ {
		e.sweep(in)
	}
	if n := e.events("BUS_INVALID"); n != 1 {
		t.Errorf("BUS_INVALID = %d, se esperaba 1", n)
	}
	if got := e.busFiles(""); len(got) != 1 || got[0] != "day_config.json" {
		t.Errorf("day_config.json debe quedar en bus/: %v", got)
	}
	if c := e.counts(); c["sessions"] != 0 {
		t.Errorf("sessions = %d", c["sessions"])
	}
}

// Run: fsnotify dispara la ingesta sin esperar al barrido.
func TestRunPicksUpNewFiles(t *testing.T) {
	e := newEnv(t)
	in := e.ingester()
	in.Debounce = 50 * time.Millisecond
	in.SweepInterval = time.Hour
	ctx, cancel := context.WithCancel(e.ctx)
	done := make(chan error, 1)
	go func() { done <- in.Run(ctx) }()
	defer func() {
		cancel()
		if err := <-done; err != nil {
			t.Error(err)
		}
	}()

	time.Sleep(200 * time.Millisecond) // barrido inicial con bus/ vacío
	e.copyLote("bars_1m_20270112T143200000Z.csv")
	deadline := time.Now().Add(10 * time.Second)
	for time.Now().Before(deadline) {
		if e.counts()["bars_1m"] == 3 && len(e.busFiles("")) == 0 {
			return
		}
		time.Sleep(100 * time.Millisecond)
	}
	t.Fatalf("fsnotify no disparó la ingesta: %v, bus=%v", e.counts(), e.busFiles(""))
}

// Un lote de velas sin archivar se reprocesa: la corrección posterior espera
// y queda como valor final (docs/04 §2).
func TestBarsCorrectionSurvivesArchiveFailure(t *testing.T) {
	e := newEnv(t)
	const head = "instrument,ts,o,h,l,c,v\nMES 03-27,2027-01-12T14:30:00Z,6012.25,6015.5,6011,"
	e.write("bars_1m_20270112T143200000Z.csv", head+"6012,100\n")
	e.write("bars_1m_20270112T144500000Z.csv", head+"6014.75,4821\n")
	blocker := filepath.Join(e.bus, "archive")
	if err := os.WriteFile(blocker, nil, 0o600); err != nil {
		t.Fatal(err)
	}
	conn, err := pgx.Connect(e.ctx, adminURL)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close(e.ctx)
	wantBar := func(wantC string, wantV int) {
		t.Helper()
		var c string
		var v int
		if err := conn.QueryRow(e.ctx, `SELECT c::text, v FROM bars_1m`).Scan(&c, &v); err != nil {
			t.Fatal(err)
		}
		if c != wantC || v != wantV {
			t.Errorf("vela = c %s v %d, esperado c %s v %d", c, v, wantC, wantV)
		}
	}
	in := e.ingester()
	if _, err := in.Sweep(e.ctx); err == nil {
		t.Fatal("se esperaba el error del archivado")
	}
	wantBar("6012.00", 100) // la corrección todavía no se aplicó
	if err := os.Remove(blocker); err != nil {
		t.Fatal(err)
	}
	if st := e.sweep(in); st.Archived != 2 {
		t.Fatalf("Archived = %d, esperado 2", st.Archived)
	}
	wantBar("6014.75", 4821)
}
