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
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"

	"github.com/Celeritis/ninja-superbot/core/internal/credman"
)

// Nombres de las credenciales genéricas. TargetNext guarda la contraseña nueva
// hasta comprobar que entra: un corte a mitad de camino no pierde ninguna.
const (
	Target     = "superbot/postgres"
	TargetNext = "superbot/postgres.next"
)

// ErrNotFound: falta la credencial (ejecutar `superbot-core db rotate`).
var ErrNotFound = errors.New("contraseña de PostgreSQL no encontrada en Credential Manager (ejecutar: superbot-core db rotate)")

// checkTimeout acota la comprobación de la contraseña nueva, que no hereda el
// plazo del comando: tiene que correr aunque ese plazo haya vencido.
const checkTimeout = 10 * time.Second

// Store lee y escribe contraseñas. Load devuelve ErrNotFound si no existe.
// Los tests usan un doble.
type Store interface {
	Load(target, role string) (string, error)
	Save(target, role, password string) error
	Delete(target string) error
}

// CredMan es el Store sobre Windows Credential Manager.
type CredMan struct{}

// Load implementa Store.
func (CredMan) Load(target, role string) (string, error) {
	pw, err := credman.Read(target, role)
	if errors.Is(err, credman.ErrNotFound) {
		return "", ErrNotFound
	}
	if err == nil && pw == "" {
		return "", fmt.Errorf("la credencial %q está vacía", target)
	}
	return pw, err
}

// Save implementa Store.
func (CredMan) Save(target, role, password string) error {
	return credman.Write(target, role, password, "superbot-core: contraseña de PostgreSQL")
}

// Delete implementa Store.
func (CredMan) Delete(target string) error { return credman.Delete(target) }

// Resolve devuelve la contraseña para la DSN. Fuera de Windows devuelve ""
// y pgx usa PGPASSWORD o pgpass (desarrollo y CI).
func Resolve(s Store, dsn string) (string, error) {
	cfg, err := pgx.ParseConfig(dsn)
	if err != nil {
		return "", errors.New("pg-url mal formada")
	}
	pw, err := s.Load(Target, cfg.User)
	if errors.Is(err, credman.ErrUnsupported) {
		return "", nil
	}
	return pw, err
}

// Rotate cambia la contraseña del rol de la DSN por una al azar y la guarda.
// Entra con la guardada o, la primera vez, con PGPASSWORD o pgpass. La nueva
// se guarda aparte antes de tocar la base y reemplaza a la vigente recién
// cuando se comprobó que entra. Si se interrumpe, repetirla lo resuelve.
func Rotate(ctx context.Context, s Store, dsn string) (role string, err error) {
	cfg, err := pgx.ParseConfig(dsn)
	if err != nil {
		return "", errors.New("pg-url mal formada")
	}
	role = cfg.User
	if err := resolvePending(ctx, s, cfg); err != nil {
		return "", err
	}
	current, err := s.Load(Target, role)
	saved := err == nil
	if err != nil && !errors.Is(err, ErrNotFound) {
		return "", err
	}
	if saved {
		cfg.Password = current
	}
	conn, err := pgx.ConnectConfig(ctx, cfg)
	if err != nil {
		if saved && rejected(err) {
			return "", fmt.Errorf("PostgreSQL rechazó la contraseña guardada en %q (recuperación en docs/04 §6): %w", Target, err)
		}
		return "", fmt.Errorf("postgres: %w", err)
	}
	defer conn.Close(context.WithoutCancel(ctx))

	raw := make([]byte, 32)
	if _, err := rand.Read(raw); err != nil {
		return "", err
	}
	next := base64.RawURLEncoding.EncodeToString(raw)
	verifier, err := scramVerifier(next)
	if err != nil {
		return "", err
	}
	if err := s.Save(TargetNext, role, next); err != nil {
		return "", err
	}
	// El servidor recibe solo el verificador SCRAM: la contraseña no puede
	// quedar en sus logs. No lleva comillas, así que no hace falta escaparlo.
	sql := "ALTER ROLE " + pgx.Identifier{role}.Sanitize() + " PASSWORD '" + verifier + "'"
	if _, err := conn.Exec(ctx, sql); err != nil {
		err = fmt.Errorf("cambiar la contraseña de %s: %w", role, err)
		var pgErr *pgconn.PgError
		if errors.As(err, &pgErr) { // el servidor la rechazó: no cambió nada
			return "", errors.Join(err, s.Delete(TargetNext))
		}
		// Sin respuesta no se sabe si se aplicó. Si la nueva entra, se aplicó;
		// si no, queda guardada y la próxima ejecución lo resuelve.
		if check(ctx, cfg, next) != nil {
			return "", fmt.Errorf("resultado sin confirmar, volver a ejecutar db rotate: %w", err)
		}
	} else if err := check(ctx, cfg, next); err != nil {
		return "", fmt.Errorf("comprobar la contraseña nueva, volver a ejecutar db rotate: %w", err)
	}
	return role, promote(s, role, next)
}

// resolvePending termina una rotación interrumpida: si la contraseña pendiente
// entra, es la vigente; si PostgreSQL la rechaza, el cambio no se aplicó.
func resolvePending(ctx context.Context, s Store, cfg *pgx.ConnConfig) error {
	next, err := s.Load(TargetNext, cfg.User)
	if errors.Is(err, ErrNotFound) {
		return nil
	}
	if err != nil {
		return err
	}
	switch err := check(ctx, cfg, next); {
	case err == nil:
		return promote(s, cfg.User, next)
	case rejected(err):
		return s.Delete(TargetNext)
	default:
		return fmt.Errorf("comprobar la contraseña pendiente: %w", err)
	}
}

func promote(s Store, role, password string) error {
	if err := s.Save(Target, role, password); err != nil {
		return fmt.Errorf("la contraseña nueva quedó en %q, volver a ejecutar db rotate: %w", TargetNext, err)
	}
	return s.Delete(TargetNext)
}

// check comprueba que la contraseña entra, con una conexión nueva.
func check(ctx context.Context, cfg *pgx.ConnConfig, password string) error {
	ctx, cancel := context.WithTimeout(context.WithoutCancel(ctx), checkTimeout)
	defer cancel()
	c := cfg.Copy()
	c.Password = password
	conn, err := pgx.ConnectConfig(ctx, c)
	if err != nil {
		return err
	}
	return conn.Close(ctx)
}

// rejected informa si PostgreSQL rechazó la contraseña (28P01).
func rejected(err error) bool {
	var pgErr *pgconn.PgError
	return errors.As(err, &pgErr) && pgErr.Code == "28P01"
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
