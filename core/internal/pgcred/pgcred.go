// Package pgcred gestiona la contraseña con la que el core entra a PostgreSQL.
// Vive en Windows Credential Manager (Target, usuario = rol de la base) y
// nunca se acepta por flag, se muestra ni se escribe en logs (docs/04 §6).
package pgcred

import (
	"context"
	"crypto/hmac"
	"crypto/pbkdf2"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"errors"
	"fmt"

	"github.com/jackc/pgx/v5"

	"github.com/Celeritis/ninja-superbot/core/internal/credman"
)

// Target es el TargetName de la credencial genérica.
const Target = "superbot/postgres"

// ErrNotFound: falta la credencial (ejecutar `superbot-core db rotate`).
var ErrNotFound = errors.New("contraseña de PostgreSQL no encontrada en Credential Manager (ejecutar: superbot-core db rotate)")

// Store lee y escribe la contraseña de un rol. Los tests usan un doble.
type Store interface {
	Load(role string) (string, error)
	Save(role, password string) error
}

// CredMan es el Store sobre Windows Credential Manager.
type CredMan struct{}

// Load implementa Store.
func (CredMan) Load(role string) (string, error) {
	pw, err := credman.Read(Target, role)
	if errors.Is(err, credman.ErrNotFound) {
		return "", ErrNotFound
	}
	if err == nil && pw == "" {
		return "", fmt.Errorf("la credencial %q está vacía", Target)
	}
	return pw, err
}

// Save implementa Store.
func (CredMan) Save(role, password string) error {
	return credman.Write(Target, role, password, "superbot-core: contraseña de PostgreSQL")
}

// Resolve devuelve la contraseña para la DSN. Fuera de Windows devuelve ""
// y pgx usa PGPASSWORD o pgpass (desarrollo y CI).
func Resolve(s Store, dsn string) (string, error) {
	cfg, err := pgx.ParseConfig(dsn)
	if err != nil {
		return "", errors.New("pg-url mal formada")
	}
	pw, err := s.Load(cfg.User)
	if errors.Is(err, credman.ErrUnsupported) {
		return "", nil
	}
	return pw, err
}

// Rotate cambia la contraseña del rol de la DSN por una al azar y la guarda.
// Entra con la guardada o, la primera vez, con PGPASSWORD o pgpass. El cambio
// en la base se confirma solo si la credencial quedó escrita.
func Rotate(ctx context.Context, s Store, dsn string) (role string, err error) {
	cfg, err := pgx.ParseConfig(dsn)
	if err != nil {
		return "", errors.New("pg-url mal formada")
	}
	old, err := s.Load(cfg.User)
	switch {
	case err == nil:
		cfg.Password = old
	case !errors.Is(err, ErrNotFound):
		return "", err
	}
	conn, err := pgx.ConnectConfig(ctx, cfg)
	if err != nil {
		return "", fmt.Errorf("postgres: %w", err)
	}
	defer conn.Close(context.WithoutCancel(ctx))

	raw := make([]byte, 32)
	if _, err := rand.Read(raw); err != nil {
		return "", err
	}
	pw := base64.RawURLEncoding.EncodeToString(raw)
	verifier, err := scramVerifier(pw)
	if err != nil {
		return "", err
	}
	tx, err := conn.Begin(ctx)
	if err != nil {
		return "", err
	}
	defer func() { _ = tx.Rollback(context.WithoutCancel(ctx)) }()
	// El servidor recibe solo el verificador SCRAM: la contraseña no puede
	// quedar en sus logs. No lleva comillas, así que no hace falta escaparlo.
	sql := "ALTER ROLE " + pgx.Identifier{cfg.User}.Sanitize() + " PASSWORD '" + verifier + "'"
	if _, err := tx.Exec(ctx, sql); err != nil {
		return "", fmt.Errorf("cambiar la contraseña de %s: %w", cfg.User, err)
	}
	if err := s.Save(cfg.User, pw); err != nil {
		return "", err
	}
	if err := tx.Commit(ctx); err != nil {
		err = fmt.Errorf("confirmar la contraseña nueva: %w", err)
		if cfg.Password != "" { // la que sigue vigente en la base
			if e := s.Save(cfg.User, cfg.Password); e != nil {
				err = errors.Join(err, fmt.Errorf("restaurar la credencial anterior: %w", e))
			}
		}
		return "", err
	}
	return cfg.User, nil
}

// scramVerifier arma el valor de pg_authid.rolpassword (RFC 5803). La
// contraseña es ASCII, así que SASLprep no la cambia.
func scramVerifier(password string) (string, error) {
	const iterations = 4096
	salt := make([]byte, 16)
	if _, err := rand.Read(salt); err != nil {
		return "", err
	}
	salted, err := pbkdf2.Key(sha256.New, password, salt, iterations, sha256.Size)
	if err != nil {
		return "", err
	}
	stored := sha256.Sum256(mac(salted, "Client Key"))
	b64 := base64.StdEncoding.EncodeToString
	return fmt.Sprintf("SCRAM-SHA-256$%d:%s$%s:%s", iterations, b64(salt), b64(stored[:]), b64(mac(salted, "Server Key"))), nil
}

func mac(key []byte, msg string) []byte {
	h := hmac.New(sha256.New, key)
	h.Write([]byte(msg))
	return h.Sum(nil)
}
