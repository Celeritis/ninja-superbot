package pgcred

import (
	"errors"
	"testing"

	"github.com/Celeritis/ninja-superbot/core/internal/credman"
)

type fakeStore struct {
	pw  string
	err error
}

func (f fakeStore) Load(target, role string) (string, error) {
	if target != Target || role != "ingest" {
		return "", errors.New("credencial inesperada: " + target + " " + role)
	}
	return f.pw, f.err
}
func (f fakeStore) Save(string, string, string) error { return nil }
func (f fakeStore) Delete(string) error               { return nil }

func TestResolve(t *testing.T) {
	const dsn = "postgres://ingest@127.0.0.1:5432/superbot"
	if pw, err := Resolve(fakeStore{pw: "x"}, dsn); err != nil || pw != "x" {
		t.Fatalf("Resolve = %q, %v", pw, err)
	}
	// Sin credencial en Windows no arranca: no cae a pgpass en silencio.
	if _, err := Resolve(fakeStore{err: ErrNotFound}, dsn); !errors.Is(err, ErrNotFound) {
		t.Fatalf("se esperaba ErrNotFound: %v", err)
	}
	if pw, err := Resolve(fakeStore{err: credman.ErrUnsupported}, dsn); err != nil || pw != "" {
		t.Fatalf("fuera de Windows: %q, %v", pw, err)
	}
}
