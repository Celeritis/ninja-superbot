// Package token gestiona el token local de POST /api/events. Vive en Windows
// Credential Manager como credencial genérica (Target, User) con el blob en
// UTF-16LE, que es como lo escribe y lo lee python-keyring:
//
//	keyring.get_password("superbot/core-api", "rpa")
//
// El core y el RPA deben correr con la misma cuenta de Windows, porque
// Credential Manager es por usuario. El token nunca se acepta por flag ni
// por variable de entorno, ni se escribe en logs.
package token

import (
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"errors"
	"fmt"

	"github.com/Celeritis/ninja-superbot/core/internal/credman"
)

const (
	// Target es el TargetName de la credencial genérica (servicio en keyring).
	Target = "superbot/core-api"
	// User es el UserName de la credencial (usuario en keyring).
	User = "rpa"
	// randomBytes: 256 bits de entropía.
	randomBytes = 32
	// encodedLen = base64url sin relleno de randomBytes.
	encodedLen = 43
)

// ErrNotFound: no hay credencial guardada (ejecutar `superbot-core token init`).
var ErrNotFound = errors.New("token no encontrado en Credential Manager (ejecutar: superbot-core token init)")

// CredMan es el Store sobre Windows Credential Manager del usuario actual.
// Fuera de Windows no hay almacén: el core no arranca la API sin token
// (fail-closed) y los tests usan un doble.
type CredMan struct{}

// Load lee el token y valida que la credencial sea la esperada.
func (CredMan) Load() (string, error) {
	tok, err := credman.Read(Target, User)
	if errors.Is(err, credman.ErrNotFound) {
		return "", ErrNotFound
	}
	if err != nil {
		return "", err
	}
	return tok, Validate(tok)
}

// Exists informa si la credencial ya existe, aunque sea inválida.
func (CredMan) Exists() (bool, error) { return credman.Exists(Target) }

// Save crea o reemplaza la credencial.
func (CredMan) Save(tok string) error {
	if err := Validate(tok); err != nil {
		return err
	}
	return credman.Write(Target, User, tok, "superbot-core: token de POST /api/events")
}

// Store lee y escribe el token. La implementación real es Credential
// Manager (Windows); los tests usan un doble.
type Store interface {
	Load() (string, error)
	Save(token string) error
	Exists() (bool, error)
}

// Generate devuelve un token nuevo: 32 bytes de crypto/rand en base64url
// sin relleno (43 caracteres ASCII).
func Generate() (string, error) {
	b := make([]byte, randomBytes)
	if _, err := rand.Read(b); err != nil {
		return "", err
	}
	return base64.RawURLEncoding.EncodeToString(b), nil
}

// Validate comprueba el formato de un token leído del almacén, para no
// arrancar con un valor truncado o editado a mano.
func Validate(tok string) error {
	if len(tok) != encodedLen {
		return fmt.Errorf("token con longitud %d, se esperaba %d (regenerar con: superbot-core token rotate)", len(tok), encodedLen)
	}
	raw, err := base64.RawURLEncoding.DecodeString(tok)
	if err != nil || len(raw) != randomBytes {
		return errors.New("token mal formado (regenerar con: superbot-core token rotate)")
	}
	return nil
}

// Verifier compara tokens en tiempo constante. Guarda solo el hash SHA-256
// para que la comparación no dependa de la longitud de lo recibido.
type Verifier struct {
	sum [sha256.Size]byte
}

// NewVerifier valida el formato y crea el verificador.
func NewVerifier(tok string) (*Verifier, error) {
	if err := Validate(tok); err != nil {
		return nil, err
	}
	return &Verifier{sum: sha256.Sum256([]byte(tok))}, nil
}

// Check informa si got es el token.
func (v *Verifier) Check(got string) bool {
	s := sha256.Sum256([]byte(got))
	return subtle.ConstantTimeCompare(s[:], v.sum[:]) == 1
}

// Init crea el token si no existe. Devuelve false si ya existía (no lo toca).
func Init(s Store) (bool, error) {
	ok, err := s.Exists()
	if err != nil {
		return false, err
	}
	if ok {
		return false, nil
	}
	return true, Rotate(s)
}

// Rotate genera un token nuevo y reemplaza el existente. El core y el RPA
// deben reiniciarse para tomarlo.
func Rotate(s Store) error {
	tok, err := Generate()
	if err != nil {
		return err
	}
	return s.Save(tok)
}
