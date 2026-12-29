// ToxicTraders Raw Feed receiver example (Go 1.21+, standard library only).
//
//	go run receiver.go 5000                    listen on UDP port 5000
//	go run receiver.go 5000 203.0.113.7 ...    accept datagrams only from these sender addresses
package main

import (
	"encoding/binary"
	"fmt"
	"math"
	"net"
	"os"
	"strconv"
	"time"
)

const (
	heartbeat     = 2000000001 // value: Unix time of sending, in seconds
	testMessage   = 2000000002 // value: the test number shown in your account
	sampleFirst   = 2000000101 // sample release of the integration test
	sampleLast    = 2000000104
	reservedFirst = 2000000000
	reservedLast  = 2000999999
)

// duplicateWindow: the same value again within this time is a duplicate.
const duplicateWindow = 60 * time.Second

// onValue is where your logic goes. Called once per release value; duplicates never reach it.
func onValue(indicatorID uint32, value float64) {}

type key struct {
	id   uint32
	bits uint64
}

func main() {
	if len(os.Args) < 2 {
		fmt.Fprintln(os.Stderr, "usage: receiver <port> [allowed sender IPv4 ...]")
		os.Exit(1)
	}
	port, err := strconv.Atoi(os.Args[1])
	if err != nil {
		fmt.Fprintln(os.Stderr, "port must be a number")
		os.Exit(1)
	}
	allowed := map[string]bool{}
	for _, address := range os.Args[2:] {
		allowed[address] = true
	}
	conn, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4zero, Port: port})
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	defer conn.Close()
	fmt.Printf("listening on UDP port %d\n", port)
	seen := map[key]time.Time{} // first copy of each value

	buffer := make([]byte, 64)
	for {
		n, from, err := conn.ReadFromUDP(buffer)
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		now := time.Now()
		sender := from.IP.String()
		if n != 12 || (len(allowed) > 0 && !allowed[sender]) {
			continue // not a feed message, or not from an agreed sender
		}
		indicatorID := binary.LittleEndian.Uint32(buffer[:4])
		bits := binary.LittleEndian.Uint64(buffer[4:12])
		value := math.Float64frombits(bits)

		var kind string
		switch {
		case indicatorID == heartbeat:
			kind = fmt.Sprintf("heartbeat delay_ms=%.1f", (float64(now.UnixNano())/1e9-value)*1000)
		case indicatorID == testMessage:
			kind = "test"
		case indicatorID >= sampleFirst && indicatorID <= sampleLast:
			kind = "sample"
		case indicatorID >= reservedFirst && indicatorID <= reservedLast:
			kind = "reserved"
		default:
			k := key{indicatorID, bits}
			if first, ok := seen[k]; ok && now.Sub(first) < duplicateWindow {
				kind = "duplicate"
			} else {
				seen[k] = now
				kind = "value"
				onValue(indicatorID, value)
			}
		}
		fmt.Printf("%s %s %s id=%d value=%s\n", now.UTC().Format("15:04:05.000"), sender, kind, indicatorID,
			strconv.FormatFloat(value, 'g', -1, 64))
	}
}
