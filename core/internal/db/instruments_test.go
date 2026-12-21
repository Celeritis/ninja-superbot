package db

import (
	"testing"
	"time"
)

func TestParseInstrument(t *testing.T) {
	cases := map[string]string{ // vencimientos trimestrales: tercer viernes
		"MES 03-27": "2027-03-19",
		"MES 06-27": "2027-06-18",
		"MES 09-26": "2026-09-18",
		"MES 12-26": "2026-12-18",
	}
	for sym, want := range cases {
		s, err := parseInstrument(sym)
		if err != nil {
			t.Fatalf("%s: %v", sym, err)
		}
		if got := s.Expiry.Format(time.DateOnly); got != want {
			t.Errorf("%s: expiry %s, se esperaba %s", sym, got, want)
		}
		if s.Root != "MES" || s.TickSize.String() != "0.25" || s.TickValue.String() != "1.25" {
			t.Errorf("%s: %+v", sym, s)
		}
	}
	for _, bad := range []string{"ES 03-27", "MES 01-27", "MES 3-27", ""} {
		if _, err := parseInstrument(bad); err == nil {
			t.Errorf("%q debe rechazarse", bad)
		}
	}
}

func TestETDate(t *testing.T) {
	cases := map[string]string{
		"2027-01-12T14:50:00Z": "2027-01-12",
		"2027-01-13T04:59:00Z": "2027-01-12", // 23:59 EST
		"2027-01-13T05:00:00Z": "2027-01-13",
		"2027-07-13T03:59:00Z": "2027-07-12", // 23:59 EDT
	}
	for in, want := range cases {
		ts, _ := time.Parse(time.RFC3339, in)
		if got := etDate(ts).Format(time.DateOnly); got != want {
			t.Errorf("%s: %s, se esperaba %s", in, got, want)
		}
	}
}
