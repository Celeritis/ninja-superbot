//go:build windows

package token

import (
	"errors"
	"fmt"

	"github.com/danieljoos/wincred"
)

// CredMan es el Store sobre Windows Credential Manager del usuario actual.
type CredMan struct{}

// Load lee el token y valida que la credencial sea la esperada.
func (CredMan) Load() (string, error) {
	c, err := wincred.GetGenericCredential(Target)
	if err != nil {
		if errors.Is(err, wincred.ErrElementNotFound) {
			return "", ErrNotFound
		}
		return "", fmt.Errorf("credencial %s: %w", Target, err)
	}
	if c.UserName != User {
		return "", fmt.Errorf("la credencial %q tiene usuario %q, se esperaba %q", Target, c.UserName, User)
	}
	tok, err := DecodeBlob(c.CredentialBlob)
	if err != nil {
		return "", err
	}
	return tok, Validate(tok)
}

// Exists informa si la credencial ya existe.
func (CredMan) Exists() (bool, error) {
	_, err := wincred.GetGenericCredential(Target)
	switch {
	case err == nil:
		return true, nil
	case errors.Is(err, wincred.ErrElementNotFound):
		return false, nil
	default:
		return false, fmt.Errorf("credencial %s: %w", Target, err)
	}
}

// Save crea o reemplaza la credencial. Persistencia local a la máquina:
// no viaja con un perfil itinerante.
func (CredMan) Save(tok string) error {
	if err := Validate(tok); err != nil {
		return err
	}
	c := wincred.NewGenericCredential(Target)
	c.UserName = User
	c.CredentialBlob = EncodeBlob(tok)
	c.Persist = wincred.PersistLocalMachine
	c.Comment = "superbot-core: token de POST /api/events"
	if err := c.Write(); err != nil {
		return fmt.Errorf("credencial %s: %w", Target, err)
	}
	return nil
}
