package ingest

import (
	"bytes"
	"encoding/csv"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"testing"
)

// schemaDir apunta al contrato real del repo: los tests no duplican esquemas.
var schemaDir = filepath.Join("..", "..", "..", "bus_schema")

func loadTestRegistry(t *testing.T) *Registry {
	t.Helper()
	r, err := LoadRegistry(schemaDir)
	if err != nil {
		t.Fatalf("LoadRegistry: %v", err)
	}
	return r
}

// examples devuelve los ejemplos oficiales de bus_schema/examples/<kind>.
func examples(t *testing.T, k Kind) map[string]map[string]json.RawMessage {
	t.Helper()
	paths, err := filepath.Glob(filepath.Join(schemaDir, "examples", string(k), "*.json"))
	if err != nil || len(paths) == 0 {
		t.Fatalf("sin ejemplos para %s: %v", k, err)
	}
	out := make(map[string]map[string]json.RawMessage, len(paths))
	for _, p := range paths {
		raw, err := os.ReadFile(p)
		if err != nil {
			t.Fatal(err)
		}
		var m map[string]json.RawMessage
		if err := json.Unmarshal(raw, &m); err != nil {
			t.Fatal(err)
		}
		out[filepath.Base(p)] = m
	}
	return out
}

// toCSV serializa filas JSON tipadas a CSV del contrato: encabezado en el
// orden de required, null = vacío, objetos como JSON, strings sin comillas.
func toCSV(t *testing.T, cols []string, rows []map[string]json.RawMessage) []byte {
	t.Helper()
	var buf bytes.Buffer
	w := csv.NewWriter(&buf)
	_ = w.Write(cols)
	for _, r := range rows {
		rec := make([]string, len(cols))
		for i, c := range cols {
			v := strings.TrimSpace(string(r[c]))
			switch {
			case v == "null" || v == "":
				rec[i] = ""
			case strings.HasPrefix(v, `"`):
				var s string
				if err := json.Unmarshal([]byte(v), &s); err != nil {
					t.Fatal(err)
				}
				rec[i] = s
			default:
				rec[i] = v
			}
		}
		_ = w.Write(rec)
	}
	w.Flush()
	return buf.Bytes()
}

func writeFile(t *testing.T, dir, name string, data []byte) string {
	t.Helper()
	p := filepath.Join(dir, name)
	if err := os.WriteFile(p, data, 0o600); err != nil {
		t.Fatal(err)
	}
	return p
}

func TestLoadRegistryColumns(t *testing.T) {
	r := loadTestRegistry(t)
	want := map[Kind]string{
		KindTrades:  "trade_uuid,signal_id,side,entry_ts,entry_px,exit_ts,exit_px,stop_px,target_px,r_pts,mae,mfe,slippage_ticks,fees,exit_reason,run_mode,strategy_version",
		KindSignals: "signal_id,ts,direction,taken,reject_reason,filters_json,run_mode,strategy_version",
		KindBars1m:  "instrument,ts,o,h,l,c,v",
	}
	for k, cols := range want {
		if got := strings.Join(r.schemas[k].columns, ","); got != cols {
			t.Errorf("%s: columnas %q, docs/03 §3 dice %q", k, got, cols)
		}
	}
	tp := r.schemas[KindTrades].types
	if !tp["target_px"].null || !tp["target_px"].number {
		t.Errorf("target_px debe admitir number|null: %+v", tp["target_px"])
	}
	if !tp["side"].str {
		t.Errorf("side (enum) debe tiparse como string: %+v", tp["side"])
	}
	if !r.schemas[KindSignals].types["filters_json"].object {
		t.Error("filters_json debe ser object")
	}
}

// Los ejemplos oficiales, serializados a CSV, deben volver a validar.
func TestReadCSVExamplesRoundTrip(t *testing.T) {
	r := loadTestRegistry(t)
	dir := t.TempDir()
	for _, k := range []Kind{KindBars1m, KindSignals, KindTrades} {
		ex := examples(t, k)
		names := make([]string, 0, len(ex))
		for n := range ex {
			names = append(names, n)
		}
		sort.Strings(names)
		rows := make([]map[string]json.RawMessage, 0, len(ex))
		for _, n := range names {
			rows = append(rows, ex[n])
		}
		p := writeFile(t, dir, string(k)+".csv", toCSV(t, r.schemas[k].columns, rows))
		b, err := r.ReadFile(k, p)
		if err != nil {
			t.Fatalf("%s: %v", k, err)
		}
		if len(b.Rows) != len(rows) {
			t.Fatalf("%s: %d filas, se esperaban %d", k, len(b.Rows), len(rows))
		}
		if b.Rows[0].Line != 2 {
			t.Errorf("%s: primera fila en línea %d, se esperaba 2", k, b.Rows[0].Line)
		}
	}
}

func TestReadDayConfigExamples(t *testing.T) {
	r := loadTestRegistry(t)
	for name := range examples(t, KindDayConfig) {
		b, err := r.ReadFile(KindDayConfig, filepath.Join(schemaDir, "examples", "day_config", name))
		if err != nil {
			t.Errorf("%s: %v", name, err)
			continue
		}
		if len(b.Rows) != 1 {
			t.Errorf("%s: %d filas", name, len(b.Rows))
		}
	}
}

func TestReadCSVTyping(t *testing.T) {
	r := loadTestRegistry(t)
	ex := examples(t, KindSignals)["tomada.json"]
	p := writeFile(t, t.TempDir(), "signals.csv", toCSV(t, r.schemas[KindSignals].columns, []map[string]json.RawMessage{ex}))
	b, err := r.ReadFile(KindSignals, p)
	if err != nil {
		t.Fatal(err)
	}
	v := b.Rows[0].Values
	if v["taken"] != true {
		t.Errorf("taken = %#v, se esperaba bool true", v["taken"])
	}
	if v["reject_reason"] != nil {
		t.Errorf("reject_reason = %#v, se esperaba nil", v["reject_reason"])
	}
	f, ok := v["filters_json"].(map[string]any)
	if !ok {
		t.Fatalf("filters_json = %T", v["filters_json"])
	}
	if n, ok := f["vwap"].(json.Number); !ok || n.String() != "6015.42" {
		t.Errorf("filters_json.vwap = %#v, se esperaba json.Number 6015.42", f["vwap"])
	}
}

func TestReadCSVRejects(t *testing.T) {
	r := loadTestRegistry(t)
	cols := r.schemas[KindBars1m].columns
	good := examples(t, KindBars1m)["vela_apertura.json"]
	mut := func(field, val string) []byte {
		m := make(map[string]json.RawMessage, len(good))
		for k, v := range good {
			m[k] = v
		}
		m[field] = json.RawMessage(val)
		return toCSV(t, cols, []map[string]json.RawMessage{m})
	}
	cases := map[string][]byte{
		"bom":           append([]byte{0xEF, 0xBB, 0xBF}, toCSV(t, cols, []map[string]json.RawMessage{good})...),
		"header":        []byte("instrument,ts,o,h,l,c\nMES 03-27,2027-01-12T14:30:00Z,1,1,1,1\n"),
		"ts_offset":     mut("ts", `"2027-01-12T14:30:00+00:00"`),
		"ts_micros":     mut("ts", `"2027-01-12T14:30:00.123456Z"`),
		"tick":          mut("o", "6012.3"),
		"instrument":    mut("instrument", `"ES 03-27"`),
		"v_text":        mut("v", `"mucho"`),
		"empty":         []byte(strings.Join(cols, ",") + "\n"),
		"field_count":   []byte(strings.Join(cols, ",") + "\nMES 03-27,2027-01-12T14:30:00Z,1\n"),
		"null_required": mut("c", "null"),
	}
	dir := t.TempDir()
	for name, data := range cases {
		t.Run(name, func(t *testing.T) {
			p := writeFile(t, dir, name+".csv", data)
			_, err := r.ReadFile(KindBars1m, p)
			var inv *ErrInvalid
			if !errors.As(err, &inv) {
				t.Fatalf("se esperaba *ErrInvalid, llegó %v", err)
			}
			if len(inv.Errors) == 0 {
				t.Fatal("ErrInvalid sin errores")
			}
		})
	}
}

func TestReadDayConfigRejectsMajor(t *testing.T) {
	r := loadTestRegistry(t)
	raw, err := os.ReadFile(filepath.Join(schemaDir, "examples", "day_config", "trade_con_noticia.json"))
	if err != nil {
		t.Fatal(err)
	}
	var m map[string]any
	if err := json.Unmarshal(raw, &m); err != nil {
		t.Fatal(err)
	}
	m["version"] = "2.0.0"
	bad, _ := json.Marshal(m)
	p := writeFile(t, t.TempDir(), dayConfig, bad)
	var inv *ErrInvalid
	if _, err := r.ReadFile(KindDayConfig, p); !errors.As(err, &inv) {
		t.Fatalf("major 2 debe rechazarse, llegó %v", err)
	}
}

func TestReadJSONHeartbeatAndAPIEventExamples(t *testing.T) {
	r := loadTestRegistry(t)
	for _, k := range []Kind{KindHeartbeat, KindAPIEvent} {
		dir := filepath.Join("..", "..", "..", "bus_schema", "examples", string(k))
		entries, err := os.ReadDir(dir)
		if err != nil || len(entries) == 0 {
			t.Fatalf("%s: sin ejemplos (%v)", k, err)
		}
		for _, en := range entries {
			raw, err := os.ReadFile(filepath.Join(dir, en.Name()))
			if err != nil {
				t.Fatal(err)
			}
			if _, err := r.ReadJSON(k, en.Name(), raw); err != nil {
				t.Errorf("%s/%s: %v", k, en.Name(), err)
			}
		}
	}
	if _, err := r.ReadJSON(KindAPIEvent, "x", []byte(`{"code":"X"}`)); err == nil {
		t.Fatal("evento incompleto debía fallar")
	}
	var inv *ErrInvalid
	_, err := r.ValidateValue(KindDayConfig, "payload", map[string]any{"mode": "TRADE"})
	if !errors.As(err, &inv) {
		t.Fatalf("ValidateValue: %v", err)
	}
}
