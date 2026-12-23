package db_test

import (
	"bytes"
	"context"
	"errors"
	"net"
	"net/url"
	"sync/atomic"
	"testing"

	"github.com/jackc/pgx/v5"

	"github.com/Celeritis/ninja-superbot/core/internal/pgcred"
)

// memCred: credenciales en memoria; fail simula que una no se puede escribir.
type memCred struct {
	pw   map[string]string
	fail string
}

func (m *memCred) Load(target, _ string) (string, error) {
	if pw, ok := m.pw[target]; ok {
		return pw, nil
	}
	return "", pgcred.ErrNotFound
}

func (m *memCred) Save(target, _, pw string) error {
	if target == m.fail {
		return errors.New("sin permiso")
	}
	m.pw[target] = pw
	return nil
}

func (m *memCred) Delete(target string) error {
	delete(m.pw, target)
	return nil
}

// loseReply reenvía el tráfico a PostgreSQL y, si drop está activo, corta la
// conexión del cliente al ver el ALTER ROLE: antes de que llegue al servidor
// (lose="request") o después de que lo aplicó (lose="reply").
func loseReply(t *testing.T, backend, lose string) (addr string, drop *atomic.Bool) {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	drop = new(atomic.Bool)
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func() {
				defer c.Close()
				b, err := net.Dial("tcp", backend)
				if err != nil {
					return
				}
				defer b.Close()
				var mute atomic.Bool
				done := make(chan struct{})
				go func() { // servidor → cliente
					defer close(done)
					defer c.Close()
					buf := make([]byte, 32<<10)
					for {
						n, err := b.Read(buf)
						if err != nil || mute.Load() {
							return
						}
						if _, err := c.Write(buf[:n]); err != nil {
							return
						}
					}
				}()
				buf := make([]byte, 32<<10)
				for {
					n, err := c.Read(buf)
					if err != nil {
						return
					}
					if drop.Load() && bytes.Contains(buf[:n], []byte("ALTER ROLE")) {
						if lose == "request" {
							return
						}
						mute.Store(true)
						_, _ = b.Write(buf[:n])
						<-done // el servidor ya respondió
						return
					}
					if _, err := b.Write(buf[:n]); err != nil {
						return
					}
				}
			}()
		}
	}()
	return ln.Addr().String(), drop
}

func rolPassword(t *testing.T, role string) string {
	t.Helper()
	conn, err := pgx.Connect(context.Background(), adminURL)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close(context.Background())
	var h string
	if err := conn.QueryRow(context.Background(), "SELECT rolpassword FROM pg_authid WHERE rolname = $1", role).Scan(&h); err != nil {
		t.Fatal(err)
	}
	return h
}

// rotateRole crea un rol con contraseña y devuelve su DSN.
func rotateRole(t *testing.T, role string) *url.URL {
	t.Helper()
	if testing.Short() {
		t.Skip("requiere PostgreSQL")
	}
	if err := adminExec(context.Background(), "CREATE ROLE "+role+" LOGIN PASSWORD 'inicial'"); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = adminExec(context.Background(), "DROP ROLE "+role) })
	u, err := url.Parse(adminURL)
	if err != nil {
		t.Fatal(err)
	}
	u.User = url.User(role)
	t.Setenv("PGPASSWORD", "inicial") // la primera vez entra con el entorno
	return u
}

// assertSaved exige que la credencial guardada entre y que no quede pendiente.
func assertSaved(t *testing.T, m *memCred, u *url.URL) {
	t.Helper()
	cfg, err := pgx.ParseConfig(u.String())
	if err != nil {
		t.Fatal(err)
	}
	cfg.Password = m.pw[pgcred.Target]
	conn, err := pgx.ConnectConfig(context.Background(), cfg)
	if err != nil {
		t.Fatalf("la contraseña guardada no entra: %v", err)
	}
	conn.Close(context.Background())
	if _, ok := m.pw[pgcred.TargetNext]; ok {
		t.Error("quedó una contraseña pendiente")
	}
}

func TestRotatePassword(t *testing.T) {
	const role = "rotate_test"
	u := rotateRole(t, role)
	ctx := context.Background()

	m := &memCred{pw: map[string]string{}, fail: pgcred.TargetNext}
	before := rolPassword(t, role)
	if _, err := pgcred.Rotate(ctx, m, u.String()); err == nil {
		t.Fatal("sin guardar la credencial debía fallar")
	}
	if rolPassword(t, role) != before {
		t.Fatal("la base cambió aunque la credencial no se guardó")
	}

	// La base cambió y no se pudo reemplazar la vigente: la nueva no se pierde.
	m.fail = pgcred.Target
	if _, err := pgcred.Rotate(ctx, m, u.String()); err == nil || m.pw[pgcred.TargetNext] == "" {
		t.Fatalf("la contraseña nueva debía quedar pendiente: %v", err)
	}

	m.fail = ""
	for i := range 2 { // la segunda entra con la guardada
		if got, err := pgcred.Rotate(ctx, m, u.String()); err != nil || got != role {
			t.Fatalf("Rotate #%d = %q, %v", i, got, err)
		}
		assertSaved(t, m, u)
	}

	// Pendiente que nunca llegó a la base (proceso muerto antes del cambio).
	m.pw[pgcred.TargetNext] = "no aplicada"
	if _, err := pgcred.Rotate(ctx, m, u.String()); err != nil {
		t.Fatal(err)
	}
	assertSaved(t, m, u)
}

func TestRotatePasswordConnectionLost(t *testing.T) {
	for _, lose := range []string{"reply", "request"} {
		t.Run(lose, func(t *testing.T) {
			role := "rotate_lost_" + lose
			u := rotateRole(t, role)
			ctx := context.Background()
			m := &memCred{pw: map[string]string{}}
			if _, err := pgcred.Rotate(ctx, m, u.String()); err != nil {
				t.Fatal(err)
			}
			addr, drop := loseReply(t, u.Host, lose)
			proxied := *u
			proxied.Host = addr
			old := m.pw[pgcred.Target]
			before := rolPassword(t, role)

			drop.Store(true)
			_, err := pgcred.Rotate(ctx, m, proxied.String())
			drop.Store(false)
			if applied := rolPassword(t, role) != before; applied != (lose == "reply") {
				t.Fatalf("la prueba no reprodujo el corte: aplicado = %v", applied)
			}
			if lose == "reply" { // se aplicó: vale la nueva
				if err != nil || m.pw[pgcred.Target] == old {
					t.Fatalf("debía quedar la contraseña nueva: %v", err)
				}
			} else { // no se aplicó: la vigente sigue guardada
				if err == nil || m.pw[pgcred.Target] != old {
					t.Fatalf("debía fallar y conservar la vigente: %v", err)
				}
				if _, err := pgcred.Rotate(ctx, m, u.String()); err != nil {
					t.Fatalf("repetirla debía resolverlo: %v", err)
				}
			}
			assertSaved(t, m, u)
		})
	}
}
