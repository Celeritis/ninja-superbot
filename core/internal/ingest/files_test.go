package ingest

import (
	"os"
	"path/filepath"
	"testing"
	"time"
)

func TestClassify(t *testing.T) {
	cases := map[string]Kind{
		"day_config.json":                 KindDayConfig,
		"trades.csv":                      KindTrades,
		"trades_20270112T143000123Z.csv":  KindTrades,
		"signals_20270112T145000000Z.csv": KindSignals,
		"bars_1m.csv":                     KindBars1m,
		"bars_1m_20270112T150000000Z.csv": KindBars1m,
	}
	for name, want := range cases {
		if got, ok := Classify(name); !ok || got != want {
			t.Errorf("Classify(%q) = %q,%v; se esperaba %q", name, got, ok, want)
		}
	}
	for _, name := range []string{
		"heartbeat.json", "control.json", "trades.csv.tmp", "trades_x.csv",
		"bars_5m.csv", "TRADES.csv", "day_config.json.tmp", "signals_.csv",
	} {
		if k, ok := Classify(name); ok {
			t.Errorf("Classify(%q) = %q; no debe consumirse", name, k)
		}
	}
}

func TestScanOrder(t *testing.T) {
	dir := t.TempDir()
	for _, n := range []string{
		"trades_20270112T160000000Z.csv", "trades_20270112T150000000Z.csv",
		"signals.csv", "bars_1m.csv", "day_config.json", "heartbeat.json", "trades.csv.tmp",
	} {
		writeFile(t, dir, n, []byte("x"))
	}
	if err := os.Mkdir(filepath.Join(dir, archiveDir), 0o750); err != nil {
		t.Fatal(err)
	}
	files, err := scan(dir)
	if err != nil {
		t.Fatal(err)
	}
	want := []string{
		"day_config.json", "bars_1m.csv", "signals.csv",
		"trades_20270112T150000000Z.csv", "trades_20270112T160000000Z.csv",
	}
	if len(files) != len(want) {
		t.Fatalf("scan = %d archivos, se esperaban %d", len(files), len(want))
	}
	for i, f := range files {
		if f.name != want[i] {
			t.Errorf("posición %d: %s, se esperaba %s", i, f.name, want[i])
		}
	}
}

func TestArchiveUnique(t *testing.T) {
	dir := t.TempDir()
	now := time.Date(2027, 1, 12, 23, 59, 0, 0, time.FixedZone("ET", -5*3600)) // 04:59Z del 13
	var dsts []string
	for i := 0; i < 3; i++ {
		p := writeFile(t, dir, "trades.csv", []byte{byte('a' + i)})
		dst, err := archive(dir, p, now)
		if err != nil {
			t.Fatal(err)
		}
		dsts = append(dsts, dst)
	}
	day := filepath.Join(dir, archiveDir, "2027-01-13")
	want := []string{"trades.csv", "trades.1.csv", "trades.2.csv"}
	for i, w := range want {
		if dsts[i] != filepath.Join(day, w) {
			t.Errorf("destino %d = %s, se esperaba %s", i, dsts[i], filepath.Join(day, w))
		}
	}
	if _, err := os.Stat(filepath.Join(dir, "trades.csv")); !os.IsNotExist(err) {
		t.Error("el original debe desaparecer de bus/")
	}
}
