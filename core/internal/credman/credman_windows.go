//go:build windows

package credman

import (
	"errors"
	"fmt"

	"github.com/danieljoos/wincred"
)

// Read devuelve el secreto y exige que la credencial sea del usuario esperado.
func Read(target, user string) (string, error) {
	c, err := wincred.GetGenericCredential(target)
	if err != nil {
		if errors.Is(err, wincred.ErrElementNotFound) {
			return "", ErrNotFound
		}
		return "", fmt.Errorf("credencial %s: %w", target, err)
	}
	if c.UserName != user {
		return "", fmt.Errorf("la credencial %q tiene usuario %q, se esperaba %q", target, c.UserName, user)
	}
	return DecodeBlob(c.CredentialBlob)
}

// Exists informa si la credencial ya existe.
func Exists(target string) (bool, error) {
	_, err := wincred.GetGenericCredential(target)
	switch {
	case err == nil:
		return true, nil
	case errors.Is(err, wincred.ErrElementNotFound):
		return false, nil
	default:
		return false, fmt.Errorf("credencial %s: %w", target, err)
	}
}

// Write crea o reemplaza la credencial. Persistencia local a la máquina: no
// viaja con un perfil itinerante.
func Write(target, user, secret, comment string) error {
	c := wincred.NewGenericCredential(target)
	c.UserName = user
	c.CredentialBlob = EncodeBlob(secret)
	c.Persist = wincred.PersistLocalMachine
	c.Comment = comment
	if err := c.Write(); err != nil {
		return fmt.Errorf("credencial %s: %w", target, err)
	}
	return nil
}

// Delete borra la credencial; no es un error que no exista.
func Delete(target string) error {
	c, err := wincred.GetGenericCredential(target)
	if err == nil {
		err = c.Delete()
	}
	if err != nil && !errors.Is(err, wincred.ErrElementNotFound) {
		return fmt.Errorf("credencial %s: %w", target, err)
	}
	return nil
}
