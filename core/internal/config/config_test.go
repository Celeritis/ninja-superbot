package config

import (
	"io"
	"os"
	"strings"
	"testing"
	"time"
)

func envMap(m map[string]string) func(string) string {
	return func(k string) string { return m[k] }
}

func TestLoadEnvAndFlags(t *testing.T) {
	bus, schema := t.TempDir(), t.TempDir()
	c, err := Load([]string{"-sweep-interval", "10s"}, envMap(map[string]string{
		"SUPERBOT_BUS_DIR":    bus,
		"SUPERBOT_SCHEMA_DIR": schema,
		"SUPERBOT_PG_URL":     "postgres://ingest@127.0.0.1:5432/superbot",
		"SUPERBOT_DEBOUNCE":   "250ms",
	}))
	if err != nil {
		t.Fatal(err)
	}
	if c.BusDir != bus || c.SchemaDir != schema {
		t.Errorf("dirs = %q %q", c.BusDir, c.SchemaDir)
	}
	if c.SweepInterval != 10*time.Second {
		t.Errorf("la flag debe ganar al default: %v", c.SweepInterval)
	}
	if c.Debounce != 250*time.Millisecond {
		t.Errorf("debounce = %v", c.Debounce)
	}
}

func TestLoadRejectsPasswordInDSN(t *testing.T) {
	for _, dsn := range []string{
		"postgres://ingest:secreto@127.0.0.1/superbot",
		"postgres://ingest@127.0.0.1/superbot?sslmode=disable&password=secreto",
		"postgresql://ingest@127.0.0.1/superbot?PASSWORD=secreto",
		"host=127.0.0.1 user=ingest password=secreto dbname=superbot",
		"host=127.0.0.1 user=ingest dbname=superbot PassWord = secreto",
	} {
		_, err := Load(nil, envMap(map[string]string{
			"SUPERBOT_BUS_DIR":    t.TempDir(),
			"SUPERBOT_SCHEMA_DIR": t.TempDir(),
			"SUPERBOT_PG_URL":     dsn,
		}))
		if err == nil || !strings.Contains(err.Error(), "contraseña") {
			t.Errorf("%q: se esperaba error por contraseña, llegó %v", dsn, err)
		}
	}
}

func TestLoadRejectsMalformedURL(t *testing.T) {
	_, err := Load(nil, envMap(map[string]string{
		"SUPERBOT_BUS_DIR":    t.TempDir(),
		"SUPERBOT_SCHEMA_DIR": t.TempDir(),
		"SUPERBOT_PG_URL":     "postgres://ingest@127.0.0.1:puerto/superbot",
	}))
	if err == nil || !strings.Contains(err.Error(), "mal formada") {
		t.Fatalf("se esperaba error por URL mal formada, llegó %v", err)
	}
}

func TestLoadAcceptsKeywordDSNWithoutPassword(t *testing.T) {
	if _, err := Load(nil, envMap(map[string]string{
		"SUPERBOT_BUS_DIR":    t.TempDir(),
		"SUPERBOT_SCHEMA_DIR": t.TempDir(),
		"SUPERBOT_PG_URL":     "host=127.0.0.1 user=ingest dbname=superbot sslmode=disable",
	})); err != nil {
		t.Fatal(err)
	}
}

func TestLoadMissing(t *testing.T) {
	_, err := Load(nil, envMap(nil))
	if err == nil {
		t.Fatal("se esperaba error")
	}
	for _, s := range []string{"bus-dir", "schema-dir", "pg-url"} {
		if !strings.Contains(err.Error(), s) {
			t.Errorf("falta mencionar %s en %v", s, err)
		}
	}
}

func TestListenDefaultAndLoopbackOnly(t *testing.T) {
	base := map[string]string{
		"SUPERBOT_BUS_DIR":    t.TempDir(),
		"SUPERBOT_SCHEMA_DIR": t.TempDir(),
		"SUPERBOT_PG_URL":     "postgres://ingest@127.0.0.1:5432/superbot",
	}
	c, err := Load(nil, envMap(base))
	if err != nil {
		t.Fatal(err)
	}
	if c.Listen != "127.0.0.1:8080" {
		t.Errorf("listen por defecto = %q", c.Listen)
	}
	for _, ok := range []string{"127.0.0.1:9000", "127.0.0.2:8080", "[::1]:8080"} {
		if _, err := Load([]string{"-listen", ok}, envMap(base)); err != nil {
			t.Errorf("%q: %v", ok, err)
		}
	}
	for _, bad := range []string{"0.0.0.0:8080", ":8080", "localhost:8080", "192.168.1.10:8080",
		"[::]:8080", "127.0.0.1", "127.0.0.1:0", "127.0.0.1:99999"} {
		if _, err := Load([]string{"-listen", bad}, envMap(base)); err == nil || !strings.Contains(err.Error(), "listen") {
			t.Errorf("%q: se esperaba rechazo, llegó %v", bad, err)
		}
	}
}

// La ayuda de las flags no puede mostrar la DSN del entorno.
func TestHelpDoesNotPrintDSN(t *testing.T) {
	r, w, err := os.Pipe()
	if err != nil {
		t.Fatal(err)
	}
	stderr := os.Stderr
	os.Stderr = w
	_, loadErr := Load([]string{"-no-existe"}, envMap(map[string]string{"SUPERBOT_PG_URL": "postgres://ingest:secreto@127.0.0.1/superbot"}))
	os.Stderr = stderr
	w.Close()
	out, err := io.ReadAll(r)
	if err != nil {
		t.Fatal(err)
	}
	if loadErr == nil || len(out) == 0 || strings.Contains(string(out), "secreto") {
		t.Fatalf("err = %v, ayuda = %q", loadErr, out)
	}
}
