# superbot-core. `make build` produce un solo ejecutable (el build del
# dashboard embebido se suma cuando exista core/web/package.json).
GOOS   ?= windows
GOARCH ?= amd64
EXT    := $(if $(filter windows,$(GOOS)),.exe,)
BIN    := bin/superbot-core$(EXT)

.PHONY: build test test-short lint

build:
	CGO_ENABLED=0 GOOS=$(GOOS) GOARCH=$(GOARCH) go build -trimpath -ldflags "-s -w" -o $(BIN) ./cmd/superbot-core

test:
	go test -race ./...

test-short:
	go test -short ./...

lint:
	go vet ./...
	go run honnef.co/go/tools/cmd/staticcheck@latest ./...
