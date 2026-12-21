package token

import (
	"bytes"
	"errors"
	"strings"
	"testing"
)

type memStore struct {
	tok   string
	saves int
}

func (m *memStore) Load() (string, error) {
	if m.tok == "" {
		return "", ErrNotFound
	}
	return m.tok, nil
}
func (m *memStore) Save(t string) error   { m.tok = t; m.saves++; return nil }
func (m *memStore) Exists() (bool, error) { return m.tok != "", nil }

func TestGenerateFormat(t *testing.T) {
	a, err := Generate()
	if err != nil {
		t.Fatal(err)
	}
	b, _ := Generate()
	if a == b {
		t.Fatal("dos tokens iguales")
	}
	if err := Validate(a); err != nil {
		t.Fatalf("Validate(%q): %v", a, err)
	}
	for _, bad := range []string{"", "corto", a[:42], a + "x", strings.Repeat("!", 43)} {
		if Validate(bad) == nil {
			t.Errorf("Validate(%q) debía fallar", bad)
		}
	}
}

// Mismo blob que escribe python-keyring (pywin32 guarda el str como UTF-16LE).
func TestBlobUTF16LE(t *testing.T) {
	got := EncodeBlob("Ab-_")
	want := []byte{'A', 0, 'b', 0, '-', 0, '_', 0}
	if !bytes.Equal(got, want) {
		t.Fatalf("EncodeBlob = %v, want %v", got, want)
	}
	tok, _ := Generate()
	back, err := DecodeBlob(EncodeBlob(tok))
	if err != nil || back != tok {
		t.Fatalf("ida y vuelta: %q, %v", back, err)
	}
	if _, err := DecodeBlob([]byte{1, 2, 3}); err == nil {
		t.Fatal("blob impar debía fallar")
	}
}

func TestVerifier(t *testing.T) {
	tok, _ := Generate()
	v, err := NewVerifier(tok)
	if err != nil {
		t.Fatal(err)
	}
	if !v.Check(tok) {
		t.Fatal("el token correcto no verifica")
	}
	for _, bad := range []string{"", tok[:42], tok + " ", strings.ToUpper(tok)} {
		if bad != tok && v.Check(bad) {
			t.Errorf("Check(%q) debía fallar", bad)
		}
	}
	if _, err := NewVerifier("x"); err == nil {
		t.Fatal("NewVerifier con token inválido debía fallar")
	}
}

func TestInitAndRotate(t *testing.T) {
	m := &memStore{}
	created, err := Init(m)
	if err != nil || !created {
		t.Fatalf("Init: %v %v", created, err)
	}
	first := m.tok
	created, err = Init(m)
	if err != nil || created || m.tok != first {
		t.Fatalf("Init no debe pisar un token existente: %v %v", created, err)
	}
	if err := Rotate(m); err != nil || m.tok == first || m.saves != 2 {
		t.Fatalf("Rotate: %v", err)
	}
}

func TestCredManUnsupportedOffWindows(t *testing.T) {
	if _, err := (CredMan{}).Load(); err != nil && !errors.Is(err, ErrUnsupported) && !errors.Is(err, ErrNotFound) {
		t.Fatalf("Load: %v", err)
	}
}
