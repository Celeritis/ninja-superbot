package ingest

import (
	"bytes"
	"encoding/csv"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
	"unicode/utf8"
)

// Row es una fila del bus ya tipada y validada contra su esquema.
// Los números se conservan como json.Number para no perder precisión
// (dinero y precios se convierten a decimal, nunca a float64).
type Row struct {
	Line   int
	Values map[string]any
}

// Batch es el contenido validado de un archivo del bus.
type Batch struct {
	Kind Kind
	Path string
	Rows []Row
}

// ErrInvalid envuelve todos los errores de contrato de un archivo; el
// archivo completo va a bus/rejected/.
type ErrInvalid struct {
	Path   string
	Errors []ValidationError
}

func (e *ErrInvalid) Error() string {
	var b strings.Builder
	fmt.Fprintf(&b, "%s inválido", e.Path)
	for i, ve := range e.Errors {
		if i == 5 {
			fmt.Fprintf(&b, "; … %d más", len(e.Errors)-5)
			break
		}
		b.WriteString("; ")
		b.WriteString(ve.Error())
	}
	return b.String()
}

// maxErrors acota los errores reportados por archivo.
const maxErrors = 50

// MaxFileBytes es el tamaño máximo de un archivo del bus (un día de
// bars_1m ronda 100 KB).
const MaxFileBytes = 64 << 20

// ReadFile lee y valida un archivo del bus. Devuelve *ErrInvalid si viola
// el contrato; cualquier otro error es de E/S y el archivo se reintenta.
func (r *Registry) ReadFile(k Kind, path string) (*Batch, error) {
	s, ok := r.schemas[k]
	if !ok {
		return nil, fmt.Errorf("kind desconocido %q", k)
	}
	fi, err := os.Stat(path)
	if err != nil {
		return nil, err
	}
	if fi.Size() > MaxFileBytes {
		return nil, &ErrInvalid{Path: path, Errors: []ValidationError{{Line: 1,
			Msg: fmt.Sprintf("archivo de %d bytes supera el máximo de %d", fi.Size(), MaxFileBytes)}}}
	}
	raw, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	var rows []Row
	var verrs []ValidationError
	if k == KindDayConfig {
		rows, verrs = s.readJSON(raw)
	} else {
		rows, verrs = s.readCSV(raw)
	}
	if len(verrs) > 0 {
		return nil, &ErrInvalid{Path: path, Errors: verrs}
	}
	return &Batch{Kind: k, Path: path, Rows: rows}, nil
}

// ReadJSON valida un objeto JSON (UTF-8 sin BOM, un solo objeto) contra el
// esquema de k. Lo usan los consumidores que no leen archivos del bus por
// barrido (heartbeat.json, cuerpo de POST /api/events). source identifica el
// origen en el error (*ErrInvalid).
func (r *Registry) ReadJSON(k Kind, source string, raw []byte) (Row, error) {
	s, ok := r.schemas[k]
	if !ok {
		return Row{}, fmt.Errorf("kind desconocido %q", k)
	}
	rows, verrs := s.readJSON(raw)
	if len(verrs) > 0 {
		return Row{}, &ErrInvalid{Path: source, Errors: verrs}
	}
	return rows[0], nil
}

// ValidateValue valida un objeto ya decodificado (con json.Number) contra el
// esquema de k, p. ej. el payload de un evento DAY_CONFIG.
func (r *Registry) ValidateValue(k Kind, source string, v map[string]any) (Row, error) {
	s, ok := r.schemas[k]
	if !ok {
		return Row{}, fmt.Errorf("kind desconocido %q", k)
	}
	if err := s.validate(1, v); err != nil {
		return Row{}, &ErrInvalid{Path: source, Errors: []ValidationError{err.(ValidationError)}}
	}
	return Row{Line: 1, Values: v}, nil
}

func checkEncoding(raw []byte) *ValidationError {
	if bytes.HasPrefix(raw, []byte{0xEF, 0xBB, 0xBF}) {
		return &ValidationError{Line: 1, Msg: "UTF-8 con BOM (el contrato exige sin BOM)"}
	}
	if !utf8.Valid(raw) {
		return &ValidationError{Line: 1, Msg: "no es UTF-8 válido"}
	}
	return nil
}

func (s *rowSchema) readJSON(raw []byte) ([]Row, []ValidationError) {
	if e := checkEncoding(raw); e != nil {
		return nil, []ValidationError{*e}
	}
	dec := json.NewDecoder(bytes.NewReader(raw))
	dec.UseNumber()
	var v map[string]any
	if err := dec.Decode(&v); err != nil {
		return nil, []ValidationError{{Line: 1, Msg: truncate("JSON inválido: " + err.Error())}}
	}
	if _, err := dec.Token(); !errors.Is(err, io.EOF) {
		return nil, []ValidationError{{Line: 1, Msg: "contenido extra después del objeto JSON"}}
	}
	if err := s.validate(1, v); err != nil {
		return nil, []ValidationError{err.(ValidationError)}
	}
	return []Row{{Line: 1, Values: v}}, nil
}

func (s *rowSchema) readCSV(raw []byte) ([]Row, []ValidationError) {
	if e := checkEncoding(raw); e != nil {
		return nil, []ValidationError{*e}
	}
	cr := csv.NewReader(bytes.NewReader(raw))
	cr.FieldsPerRecord = len(s.columns)
	cr.ReuseRecord = false

	header, err := cr.Read()
	if err != nil {
		return nil, []ValidationError{{Line: 1, Msg: "encabezado ilegible: " + err.Error()}}
	}
	if strings.Join(header, ",") != strings.Join(s.columns, ",") {
		return nil, []ValidationError{{Line: 1, Msg: truncate(fmt.Sprintf("encabezado %q; se espera %q", strings.Join(header, ","), strings.Join(s.columns, ",")))}}
	}

	var rows []Row
	var verrs []ValidationError
	for {
		rec, err := cr.Read()
		if errors.Is(err, io.EOF) {
			break
		}
		line, _ := cr.FieldPos(0)
		if err != nil {
			verrs = append(verrs, ValidationError{Line: line, Msg: truncate(err.Error())})
			var pe *csv.ParseError
			if errors.As(err, &pe) && errors.Is(pe.Err, csv.ErrFieldCount) {
				if len(verrs) >= maxErrors {
					break
				}
				continue
			}
			break // error de comillas: el resto del archivo no es confiable
		}
		v := make(map[string]any, len(s.columns))
		ok := true
		for i, col := range s.columns {
			val, cerr := s.types[col].parse(rec[i])
			if cerr != nil {
				verrs = append(verrs, ValidationError{Line: line, Column: col, Msg: truncate(cerr.Error())})
				ok = false
				continue
			}
			v[col] = val
		}
		if ok {
			if err := s.validate(line, v); err != nil {
				verrs = append(verrs, err.(ValidationError))
			} else {
				rows = append(rows, Row{Line: line, Values: v})
			}
		}
		if len(verrs) >= maxErrors {
			break
		}
	}
	if len(verrs) == 0 && len(rows) == 0 {
		verrs = append(verrs, ValidationError{Line: 1, Msg: "archivo sin filas"})
	}
	return rows, verrs
}

// parse convierte una celda CSV al valor JSON que el esquema espera.
// Vacío = null. Lo que no encaja se deja como string para que el esquema
// reporte el error de tipo con su mensaje estándar.
func (t colType) parse(cell string) (any, error) {
	if cell == "" {
		return nil, nil
	}
	switch {
	case t.boolean && (cell == "true" || cell == "false"):
		return cell == "true", nil
	case (t.number || t.integer) && isJSONNumber(cell):
		return json.Number(cell), nil
	case (t.object || t.array) && (cell[0] == '{' || cell[0] == '['):
		dec := json.NewDecoder(strings.NewReader(cell))
		dec.UseNumber()
		var v any
		if err := dec.Decode(&v); err != nil {
			return nil, fmt.Errorf("JSON inválido: %w", err)
		}
		if dec.More() {
			return nil, errors.New("JSON con contenido extra")
		}
		return v, nil
	default:
		return cell, nil
	}
}

func isJSONNumber(s string) bool {
	if s == "" || !(s[0] == '-' || (s[0] >= '0' && s[0] <= '9')) {
		return false
	}
	var n json.Number
	return json.Unmarshal([]byte(s), &n) == nil
}
