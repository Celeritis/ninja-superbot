package ingest

import (
	"bytes"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"

	"github.com/santhosh-tekuri/jsonschema/v6"
	"golang.org/x/text/language"
	"golang.org/x/text/message"
)

// Kind identifica un mensaje del bus que consume el core.
type Kind string

const (
	KindDayConfig Kind = "day_config"
	KindBars1m    Kind = "bars_1m"
	KindSignals   Kind = "signals"
	KindTrades    Kind = "trades"
	// KindHeartbeat y KindAPIEvent no son lotes de ingesta: los consumen
	// internal/live (heartbeat.json) e internal/api (POST /api/events).
	KindHeartbeat Kind = "heartbeat"
	KindAPIEvent  Kind = "api_event"
	// KindDayState lo escribe el core (internal/daystate) y lo lee NT.
	KindDayState Kind = "day_state"
)

// processOrder es el orden de proceso dentro de un barrido: los padres de
// los FK (sessions, instruments, signals) antes que los hijos.
var processOrder = []Kind{KindDayConfig, KindBars1m, KindSignals, KindTrades}

// registryKinds son todos los esquemas que el core carga al arrancar.
var registryKinds = append(append([]Kind{}, processOrder...), KindHeartbeat, KindAPIEvent, KindDayState)

// colType son los tipos JSON admitidos por una columna según el esquema.
type colType struct {
	null, boolean, number, integer, str, object, array bool
}

// rowSchema es el esquema compilado de un mensaje más los metadatos que el
// lector de CSV necesita para tipar las celdas.
type rowSchema struct {
	kind     Kind
	version  string
	columns  []string // orden de "required" = orden del encabezado CSV
	types    map[string]colType
	compiled *jsonschema.Schema
}

// Registry contiene los esquemas del bus cargados desde disco. Es la única
// fuente de verdad de columnas y tipos: el core no los duplica en Go.
type Registry struct {
	schemas map[Kind]*rowSchema
}

// LoadRegistry carga y compila <dir>/<kind>.schema.json para cada Kind.
// Falla si falta alguno: el core no arranca sin contrato.
func LoadRegistry(dir string) (*Registry, error) {
	r := &Registry{schemas: make(map[Kind]*rowSchema, len(registryKinds))}
	for _, k := range registryKinds {
		s, err := loadRowSchema(dir, k)
		if err != nil {
			return nil, fmt.Errorf("esquema %s: %w", k, err)
		}
		r.schemas[k] = s
	}
	return r, nil
}

// Version devuelve el campo "version" del esquema de k.
func (r *Registry) Version(k Kind) string { return r.schemas[k].version }

func loadRowSchema(dir string, k Kind) (*rowSchema, error) {
	path := filepath.Join(dir, string(k)+".schema.json")
	raw, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	doc, err := jsonschema.UnmarshalJSON(bytes.NewReader(raw))
	if err != nil {
		return nil, err
	}
	var meta struct {
		ID         string                     `json:"$id"`
		Version    string                     `json:"version"`
		Required   []string                   `json:"required"`
		Properties map[string]json.RawMessage `json:"properties"`
		Defs       map[string]json.RawMessage `json:"$defs"`
	}
	if err := json.Unmarshal(raw, &meta); err != nil {
		return nil, err
	}
	if meta.ID == "" || meta.Version == "" || len(meta.Required) == 0 {
		return nil, fmt.Errorf("%s: faltan $id, version o required", path)
	}

	c := jsonschema.NewCompiler()
	c.AssertFormat()
	c.DefaultDraft(jsonschema.Draft2020)
	if err := c.AddResource(meta.ID, doc); err != nil {
		return nil, err
	}
	compiled, err := c.Compile(meta.ID)
	if err != nil {
		return nil, err
	}

	s := &rowSchema{
		kind:     k,
		version:  meta.Version,
		columns:  meta.Required,
		types:    make(map[string]colType, len(meta.Required)),
		compiled: compiled,
	}
	for _, col := range meta.Required {
		p, ok := meta.Properties[col]
		if !ok {
			return nil, fmt.Errorf("%s: required %q sin properties", path, col)
		}
		var t colType
		if err := collectTypes(p, meta.Defs, &t, 0); err != nil {
			return nil, fmt.Errorf("%s.%s: %w", k, col, err)
		}
		if t == (colType{}) {
			return nil, fmt.Errorf("%s.%s: no se pudo inferir el tipo", k, col)
		}
		s.types[col] = t
	}
	return s, nil
}

// collectTypes infiere los tipos JSON posibles de un subesquema siguiendo
// type, enum, const, $ref internos (#/$defs/...), anyOf y oneOf.
func collectTypes(raw json.RawMessage, defs map[string]json.RawMessage, t *colType, depth int) error {
	if depth > 8 {
		return fmt.Errorf("anidamiento excesivo")
	}
	var n struct {
		Type  json.RawMessage   `json:"type"`
		Enum  []json.RawMessage `json:"enum"`
		Const json.RawMessage   `json:"const"`
		Ref   string            `json:"$ref"`
		AnyOf []json.RawMessage `json:"anyOf"`
		OneOf []json.RawMessage `json:"oneOf"`
	}
	if err := json.Unmarshal(raw, &n); err != nil {
		return err
	}
	if len(n.Type) > 0 {
		var names []string
		if n.Type[0] == '[' {
			if err := json.Unmarshal(n.Type, &names); err != nil {
				return err
			}
		} else {
			var one string
			if err := json.Unmarshal(n.Type, &one); err != nil {
				return err
			}
			names = []string{one}
		}
		for _, name := range names {
			switch name {
			case "null":
				t.null = true
			case "boolean":
				t.boolean = true
			case "number":
				t.number = true
			case "integer":
				t.integer = true
			case "string":
				t.str = true
			case "object":
				t.object = true
			case "array":
				t.array = true
			default:
				return fmt.Errorf("tipo desconocido %q", name)
			}
		}
	}
	vals := n.Enum
	if len(n.Const) > 0 {
		vals = append(vals, n.Const)
	}
	for _, v := range vals {
		markLiteral(v, t)
	}
	if n.Ref != "" {
		name, ok := strings.CutPrefix(n.Ref, "#/$defs/")
		if !ok {
			return fmt.Errorf("$ref no interno: %s", n.Ref)
		}
		d, ok := defs[name]
		if !ok {
			return fmt.Errorf("$ref inexistente: %s", n.Ref)
		}
		if err := collectTypes(d, defs, t, depth+1); err != nil {
			return err
		}
	}
	for _, sub := range append(n.AnyOf, n.OneOf...) {
		if err := collectTypes(sub, defs, t, depth+1); err != nil {
			return err
		}
	}
	return nil
}

func markLiteral(v json.RawMessage, t *colType) {
	s := strings.TrimSpace(string(v))
	switch {
	case s == "null":
		t.null = true
	case s == "true" || s == "false":
		t.boolean = true
	case strings.HasPrefix(s, `"`):
		t.str = true
	case strings.HasPrefix(s, "{"):
		t.object = true
	case strings.HasPrefix(s, "["):
		t.array = true
	default:
		t.number = true
	}
}

// ValidationError describe una fila que no cumple el contrato.
type ValidationError struct {
	Line   int    `json:"line"` // línea del archivo (1 = encabezado)
	Column string `json:"column,omitempty"`
	Msg    string `json:"msg"`
}

// maxMsg acota el texto derivado del archivo (contenido no confiable) que
// llega a system_events.
const maxMsg = 256

func truncate(s string) string {
	r := []rune(s)
	if len(r) <= maxMsg {
		return s
	}
	return string(r[:maxMsg]) + "…"
}

func (e ValidationError) Error() string {
	if e.Column != "" {
		return fmt.Sprintf("línea %d, %s: %s", e.Line, e.Column, e.Msg)
	}
	return fmt.Sprintf("línea %d: %s", e.Line, e.Msg)
}

// validate valida un valor ya tipado (map[string]any con json.Number) contra
// el esquema compilado.
func (s *rowSchema) validate(line int, v map[string]any) error {
	if err := s.compiled.Validate(v); err != nil {
		return ValidationError{Line: line, Msg: truncate(flattenValidation(err))}
	}
	return nil
}

func flattenValidation(err error) string {
	ve, ok := err.(*jsonschema.ValidationError)
	if !ok {
		return err.Error()
	}
	printer := message.NewPrinter(language.Spanish)
	var leaves []string
	var walk func(e *jsonschema.ValidationError)
	walk = func(e *jsonschema.ValidationError) {
		if len(e.Causes) == 0 {
			loc := "/" + strings.Join(e.InstanceLocation, "/")
			leaves = append(leaves, fmt.Sprintf("%s: %s", loc, e.ErrorKind.LocalizedString(printer)))
			return
		}
		for _, c := range e.Causes {
			walk(c)
		}
	}
	walk(ve)
	return strings.Join(leaves, "; ")
}
