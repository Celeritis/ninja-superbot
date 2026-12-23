package db_test

import (
	"context"
	"errors"
	"net/url"
	"testing"

	"github.com/jackc/pgx/v5"

	"github.com/Celeritis/ninja-superbot/core/internal/pgcred"
)

type memCred struct {
	pw   map[string]string
	fail error
}

func (m *memCred) Load(role string) (string, error) {
	if pw, ok := m.pw[role]; ok {
		return pw, nil
	}
	return "", pgcred.ErrNotFound
}

func (m *memCred) Save(role, pw string) error {
	if m.fail != nil {
		return m.fail
	}
	m.pw[role] = pw
	return nil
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

func TestRotatePassword(t *testing.T) {
	if testing.Short() {
		t.Skip("requiere PostgreSQL")
	}
	ctx := context.Background()
	const role = "rotate_test"
	if err := adminExec(ctx, "CREATE ROLE "+role+" LOGIN PASSWORD 'inicial'"); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = adminExec(context.Background(), "DROP ROLE "+role) })
	u, err := url.Parse(adminURL)
	if err != nil {
		t.Fatal(err)
	}
	u.User = url.User(role)
	dsn := u.String()
	t.Setenv("PGPASSWORD", "inicial") // primera vez: entra con el entorno

	m := &memCred{pw: map[string]string{}, fail: errors.New("sin permiso")}
	before := rolPassword(t, role)
	if _, err := pgcred.Rotate(ctx, m, dsn); err == nil {
		t.Fatal("sin guardar la credencial debía fallar")
	}
	if rolPassword(t, role) != before {
		t.Fatal("la base cambió aunque la credencial no se guardó")
	}

	m.fail = nil
	for i := 0; i < 2; i++ { // la segunda entra con la guardada
		if got, err := pgcred.Rotate(ctx, m, dsn); err != nil || got != role {
			t.Fatalf("Rotate #%d = %q, %v", i, got, err)
		}
	}
	// El servidor valida la contraseña guardada con un verificador armado por él mismo.
	cfg, err := pgx.ParseConfig(dsn)
	if err != nil {
		t.Fatal(err)
	}
	cfg.Password = m.pw[role]
	conn, err := pgx.ConnectConfig(ctx, cfg)
	if err != nil {
		t.Fatalf("la contraseña guardada no entra: %v", err)
	}
	conn.Close(ctx)
}
