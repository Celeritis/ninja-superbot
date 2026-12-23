//go:build !windows

package credman

// Read no está disponible fuera de Windows.
func Read(target, user string) (string, error) { return "", ErrUnsupported }

// Exists no está disponible fuera de Windows.
func Exists(target string) (bool, error) { return false, ErrUnsupported }

// Write no está disponible fuera de Windows.
func Write(target, user, secret, comment string) error { return ErrUnsupported }

// Delete no está disponible fuera de Windows.
func Delete(target string) error { return ErrUnsupported }
