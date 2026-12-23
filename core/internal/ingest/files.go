package ingest

import (
	"errors"
	"fmt"
	"io/fs"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strings"
	"time"
)

const (
	archiveDir = "archive"
	dayConfig  = "day_config.json"
	// RejectedDir: subdirectorio del bus con los archivos inválidos.
	RejectedDir = "rejected"
)

// batchName: lotes CSV que escribe el productor con tmp → rename
// (decisión I1: trades_<YYYYMMDDTHHMMSSfffZ>.csv; el nombre sin sufijo
// también se acepta).
var batchName = regexp.MustCompile(`^(trades|signals|bars_1m)(_[0-9TZ]+)?\.csv$`)

// Classify devuelve el Kind de un nombre de archivo del bus, o false si el
// core no lo consume (heartbeat.json, control.json, *.tmp, etc.).
func Classify(name string) (Kind, bool) {
	if name == dayConfig {
		return KindDayConfig, true
	}
	m := batchName.FindStringSubmatch(name)
	if m == nil {
		return "", false
	}
	return Kind(m[1]), true
}

type pendingFile struct {
	kind Kind
	path string
	name string
}

// scan lista los archivos consumibles de busDir en orden de proceso:
// por Kind (processOrder) y, dentro de cada Kind, por nombre (el sufijo
// de timestamp ordena cronológicamente).
func scan(busDir string) ([]pendingFile, error) {
	entries, err := os.ReadDir(busDir)
	if err != nil {
		return nil, err
	}
	rank := make(map[Kind]int, len(processOrder))
	for i, k := range processOrder {
		rank[k] = i
	}
	var out []pendingFile
	for _, e := range entries {
		if !e.Type().IsRegular() {
			continue
		}
		k, ok := Classify(e.Name())
		if !ok {
			continue
		}
		out = append(out, pendingFile{kind: k, path: filepath.Join(busDir, e.Name()), name: e.Name()})
	}
	sort.SliceStable(out, func(i, j int) bool {
		if rank[out[i].kind] != rank[out[j].kind] {
			return rank[out[i].kind] < rank[out[j].kind]
		}
		return out[i].name < out[j].name
	})
	return out, nil
}

// archive mueve un archivo ya commiteado a bus/archive/AAAA-MM-DD/ (fecha
// UTC de proceso). Devuelve la ruta final.
func archive(busDir, path string, now time.Time) (string, error) {
	return moveUnique(path, filepath.Join(busDir, archiveDir, now.UTC().Format("2006-01-02")))
}

// reject mueve un archivo inválido a bus/rejected/.
func reject(busDir, path string) (string, error) {
	return moveUnique(path, filepath.Join(busDir, RejectedDir))
}

// moveUnique renombra path dentro de dir sin pisar archivos existentes:
// si el nombre está tomado agrega .1, .2, … antes de la extensión.
func moveUnique(path, dir string) (string, error) {
	if err := os.MkdirAll(dir, 0o750); err != nil {
		return "", err
	}
	base := filepath.Base(path)
	ext := filepath.Ext(base)
	stem := strings.TrimSuffix(base, ext)
	for i := 0; i < 10000; i++ {
		name := base
		if i > 0 {
			name = fmt.Sprintf("%s.%d%s", stem, i, ext)
		}
		dst := filepath.Join(dir, name)
		if _, err := os.Lstat(dst); err == nil {
			continue
		} else if !errors.Is(err, fs.ErrNotExist) {
			return "", err
		}
		if err := os.Rename(path, dst); err != nil {
			return "", err
		}
		return dst, nil
	}
	return "", fmt.Errorf("sin nombre libre para %s en %s", base, dir)
}
