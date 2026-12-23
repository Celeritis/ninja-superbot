// Package credman lee y escribe credenciales genéricas en Windows Credential
// Manager, con el blob en UTF-16LE como python-keyring. Es por usuario de
// Windows. Los secretos nunca se escriben en logs ni en errores.
package credman

import (
	"errors"
	"unicode/utf16"
)

// ErrNotFound: la credencial no existe.
var ErrNotFound = errors.New("credencial no encontrada en Credential Manager")

// ErrUnsupported: el sistema no tiene Credential Manager.
var ErrUnsupported = errors.New("el Credential Manager solo está disponible en Windows")

// EncodeBlob codifica un secreto como lo guarda python-keyring: UTF-16LE.
func EncodeBlob(secret string) []byte {
	u := utf16.Encode([]rune(secret))
	b := make([]byte, 2*len(u))
	for i, c := range u {
		b[2*i] = byte(c)
		b[2*i+1] = byte(c >> 8)
	}
	return b
}

// DecodeBlob es la inversa de EncodeBlob.
func DecodeBlob(b []byte) (string, error) {
	if len(b)%2 != 0 {
		return "", errors.New("blob de credencial con longitud impar (no es UTF-16LE)")
	}
	u := make([]uint16, len(b)/2)
	for i := range u {
		u[i] = uint16(b[2*i]) | uint16(b[2*i+1])<<8
	}
	return string(utf16.Decode(u)), nil
}
