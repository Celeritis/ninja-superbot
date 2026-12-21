package db

import (
	"fmt"
	"regexp"
	"strconv"
	"time"

	"github.com/shopspring/decimal"
)

// Especificación CME de Micro E-mini S&P 500 (decisión I3): solo raíz MES.
var (
	mesTickSize  = decimal.RequireFromString("0.25")
	mesTickValue = decimal.RequireFromString("1.25")
	symbolRe     = regexp.MustCompile(`^MES (03|06|09|12)-([0-9]{2})$`)
)

// instrumentSpec es la fila de instruments que el core da de alta al ver un
// símbolo por primera vez.
type instrumentSpec struct {
	Symbol    string
	Root      string
	Expiry    time.Time
	TickSize  decimal.Decimal
	TickValue decimal.Decimal
}

// parseInstrument deriva la fila de instruments de un nombre NT8 (A3).
// El vencimiento de los índices de CME es el tercer viernes del mes.
func parseInstrument(symbol string) (instrumentSpec, error) {
	m := symbolRe.FindStringSubmatch(symbol)
	if m == nil {
		return instrumentSpec{}, fmt.Errorf("instrumento %q no soportado (solo MES trimestral)", symbol)
	}
	month, _ := strconv.Atoi(m[1])
	yy, _ := strconv.Atoi(m[2])
	return instrumentSpec{
		Symbol:    symbol,
		Root:      "MES",
		Expiry:    thirdFriday(2000+yy, time.Month(month)),
		TickSize:  mesTickSize,
		TickValue: mesTickValue,
	}, nil
}

func thirdFriday(year int, month time.Month) time.Time {
	d := time.Date(year, month, 1, 0, 0, 0, 0, time.UTC)
	offset := (int(time.Friday) - int(d.Weekday()) + 7) % 7
	return d.AddDate(0, 0, offset+14)
}
