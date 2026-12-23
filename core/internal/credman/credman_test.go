package credman

import (
	"bytes"
	"testing"
)

// Mismo blob que escribe python-keyring (pywin32 guarda el str como UTF-16LE).
func TestBlobUTF16LE(t *testing.T) {
	got := EncodeBlob("Ab-_")
	want := []byte{'A', 0, 'b', 0, '-', 0, '_', 0}
	if !bytes.Equal(got, want) {
		t.Fatalf("EncodeBlob = %v, want %v", got, want)
	}
	tok := "abc-_ñ€"
	back, err := DecodeBlob(EncodeBlob(tok))
	if err != nil || back != tok {
		t.Fatalf("ida y vuelta: %q, %v", back, err)
	}
	if _, err := DecodeBlob([]byte{1, 2, 3}); err == nil {
		t.Fatal("blob impar debía fallar")
	}
}
