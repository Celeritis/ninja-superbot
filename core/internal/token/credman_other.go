//go:build !windows

package token

// CredMan fuera de Windows no tiene almacén: el core no arranca la API sin
// token (fail-closed). Los tests usan un doble de Store.
type CredMan struct{}

// Load implementa Store.
func (CredMan) Load() (string, error) { return "", ErrUnsupported }

// Exists implementa Store.
func (CredMan) Exists() (bool, error) { return false, ErrUnsupported }

// Save implementa Store.
func (CredMan) Save(string) error { return ErrUnsupported }
