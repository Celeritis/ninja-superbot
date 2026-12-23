// Package config carga la configuración de superbot-core desde flags y
// variables de entorno (las flags ganan). No maneja secretos: la contraseña
// de PostgreSQL sale de Windows Credential Manager (internal/pgcred).
package config

import (
	"errors"
	"flag"
	"fmt"
	"net"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"time"
)

// Config es la configuración efectiva del proceso.
type Config struct {
	BusDir        string        // directorio del bus (C:\SuperBot\bus)
	SchemaDir     string        // directorio de bus_schema/*.schema.json
	PGURL         string        // DSN de PostgreSQL, sin contraseña
	SweepInterval time.Duration // barrido de respaldo de bus/
	Debounce      time.Duration // espera tras un evento fsnotify
	Listen        string        // API local: IP de loopback:puerto
}

// DefaultListen: la API solo escucha en loopback (docs/04 §4).
const DefaultListen = "127.0.0.1:8080"

const envPrefix = "SUPERBOT_"

// Load parsea args (sin el nombre del programa) con fallback a getenv.
func Load(args []string, getenv func(string) string) (Config, error) {
	fs := flag.NewFlagSet("superbot-core", flag.ContinueOnError)
	env := func(k, def string) string {
		if v := strings.TrimSpace(getenv(envPrefix + k)); v != "" {
			return v
		}
		return def
	}
	sweepDef, err := time.ParseDuration(env("SWEEP_INTERVAL", "30s"))
	if err != nil {
		return Config{}, fmt.Errorf("%sSWEEP_INTERVAL: %w", envPrefix, err)
	}
	debDef, err := time.ParseDuration(env("DEBOUNCE", "500ms"))
	if err != nil {
		return Config{}, fmt.Errorf("%sDEBOUNCE: %w", envPrefix, err)
	}

	var c Config
	fs.StringVar(&c.BusDir, "bus-dir", env("BUS_DIR", ""), "directorio del bus ("+envPrefix+"BUS_DIR)")
	fs.StringVar(&c.SchemaDir, "schema-dir", env("SCHEMA_DIR", ""), "directorio de bus_schema ("+envPrefix+"SCHEMA_DIR)")
	fs.StringVar(&c.PGURL, "pg-url", "", "DSN de PostgreSQL sin contraseña ("+envPrefix+"PG_URL)")
	fs.DurationVar(&c.SweepInterval, "sweep-interval", sweepDef, "barrido de respaldo ("+envPrefix+"SWEEP_INTERVAL)")
	fs.StringVar(&c.Listen, "listen", env("LISTEN", DefaultListen), "API local, solo IP de loopback ("+envPrefix+"LISTEN)")
	fs.DurationVar(&c.Debounce, "debounce", debDef, "espera tras un evento del watcher ("+envPrefix+"DEBOUNCE)")
	if err := fs.Parse(args); err != nil {
		return Config{}, err
	}
	// No va como default de la flag: la ayuda imprime los defaults y mostraría
	// una contraseña puesta por error en la DSN.
	if c.PGURL == "" {
		c.PGURL = env("PG_URL", "")
	}
	return c, c.validate()
}

func (c *Config) validate() error {
	var errs []error
	if c.BusDir == "" {
		errs = append(errs, errors.New("falta bus-dir"))
	}
	if c.SchemaDir == "" {
		errs = append(errs, errors.New("falta schema-dir"))
	}
	if c.PGURL == "" {
		errs = append(errs, errors.New("falta pg-url"))
	} else if err := checkNoPassword(c.PGURL); err != nil {
		errs = append(errs, err)
	}
	if c.SweepInterval < time.Second {
		errs = append(errs, errors.New("sweep-interval debe ser >= 1s"))
	}
	if c.Debounce < 0 {
		errs = append(errs, errors.New("debounce no puede ser negativo"))
	}
	if err := CheckLoopback(c.Listen); err != nil {
		errs = append(errs, err)
	}
	if len(errs) > 0 {
		return errors.Join(errs...)
	}
	for _, d := range []*string{&c.BusDir, &c.SchemaDir} {
		abs, err := filepath.Abs(*d)
		if err != nil {
			return err
		}
		st, err := os.Stat(abs)
		if err != nil {
			return err
		}
		if !st.IsDir() {
			return fmt.Errorf("%s no es un directorio", abs)
		}
		*d = abs
	}
	return nil
}

// CheckLoopback exige host:port con una IP literal de loopback (127.0.0.0/8
// o ::1) y puerto explícito. Un nombre de host se rechaza: podría resolver
// fuera de loopback.
func CheckLoopback(addr string) error {
	host, port, err := net.SplitHostPort(addr)
	if err != nil {
		return fmt.Errorf("listen %q: %w", addr, err)
	}
	if p, err := strconv.Atoi(port); err != nil || p < 1 || p > 65535 {
		return fmt.Errorf("listen %q: puerto inválido", addr)
	}
	ip := net.ParseIP(host)
	if ip == nil || !ip.IsLoopback() {
		return fmt.Errorf("listen %q: solo se admite una IP de loopback (127.0.0.1 o ::1)", addr)
	}
	return nil
}

var kvPassword = regexp.MustCompile(`(?i)(^|\s)password\s*=`)

// checkNoPassword rechaza una DSN con contraseña en cualquiera de sus
// formas: URL (user:pass@ o ?password=) o clave=valor (password=...).
func checkNoPassword(dsn string) error {
	errPw := errors.New("pg-url no debe incluir contraseña (va en Credential Manager: superbot-core db rotate)")
	if strings.HasPrefix(dsn, "postgres://") || strings.HasPrefix(dsn, "postgresql://") {
		u, err := url.Parse(dsn)
		if err != nil {
			return errors.New("pg-url mal formada")
		}
		if u.User != nil {
			if _, has := u.User.Password(); has {
				return errPw
			}
		}
		for k := range u.Query() {
			if strings.EqualFold(k, "password") {
				return errPw
			}
		}
		return nil
	}
	if kvPassword.MatchString(dsn) {
		return errPw
	}
	return nil
}
