// LUT: the look-up table that turns the figures of one economic release into a trading signal
// (Go 1.21+, standard library only). The rules are described in ../README.md.
//
//	go run lut.go --test ../tables/test-vectors.json
package main

import (
	"encoding/json"
	"fmt"
	"os"
	"strconv"
	"strings"
)

// Grades: 0 none, 1 C conflict, 2 T test, 3 A aggressive, 4 N normal.
var grades = map[string]int{"": 0, "notrade": 0, "none": 0, "c": 1, "t": 2, "a": 3, "n": 4}
var letters = []string{"", "", "T", "A", "N"}

type item struct {
	ids                                                            []string
	name                                                           string
	isMain, buyUpper                                               bool
	forecast, scale                                                float64
	lowerN, lowerA, lowerT, lowerC, upperC, upperT, upperA, upperN float64
}

// Leg is one figure after grading.
type Leg struct {
	ID, Name                string
	IsMain, IsBuy           bool
	Forecast, Actual, Delta float64
	Grade                   int
	Code                    string // BuyT .. SellN; empty for C and for no grade
}

// Group is one group of the file with its state.
type Group struct {
	Name, WaitMode, Outcome, Code, Detail string
	EventID, TimeoutMs                    int
	mainBuy, mainSell                     bool
	started                               *float64
	items                                 []item
	seen                                  map[string]Leg
	seenOrder                             []string
}

// Result describes a group that has just closed.
type Result struct {
	Group, Outcome, Code, Detail string
	EventID                      int
}

// Lut is one loaded file.
type Lut struct {
	Groups                                []*Group
	coefficients                          map[string]float64
	stopOnNoTrade, disabled               bool
	fudgeEps                              float64
	confirmMainFrom, confirmSecondaryFrom int
}

func num(v any, fallback float64) float64 {
	if f, ok := v.(float64); ok {
		return f
	}
	return fallback
}
func flag(v any) bool { b, _ := v.(bool); return b }
func text(v any, fallback string) string {
	switch t := v.(type) {
	case string:
		return t
	case float64:
		return strconv.FormatFloat(t, 'f', -1, 64)
	}
	return fallback
}
func object(v any) map[string]any { m, _ := v.(map[string]any); return m }

// NewLut builds the engine from a parsed LUT file.
func NewLut(model map[string]any) *Lut {
	meta := object(model["meta"])
	confirmation := object(meta["confirmation"])
	l := &Lut{coefficients: map[string]float64{}, stopOnNoTrade: flag(meta["stop_on_no_trade"]),
		disabled: flag(meta["disabled"]), fudgeEps: num(meta["fudge_eps"], 1e-5), // a muted file decides nothing
		confirmMainFrom:      grades[strings.ToLower(text(confirmation["main_from"], "C"))],
		confirmSecondaryFrom: grades[strings.ToLower(text(confirmation["secondary_from"], "NoTrade"))]}
	for key, value := range object(model["coefficients"]) {
		l.coefficients[key] = num(value, 1)
	}
	groups, _ := model["groups"].([]any)
	if top, ok := model["items"].([]any); ok && len(groups) == 0 {
		// Old files list items at the top level: one group that waits for all of them.
		groups = []any{map[string]any{"name": "Items", "timeout_ms": num(meta["collect_window_ms"], 0), "items": top}}
	}
	for _, raw := range groups {
		node := object(raw)
		eventID := int(num(node["event_id"], 0))
		if eventID == 0 {
			eventID = int(num(meta["event_id"], 0))
		}
		g := &Group{Name: text(node["name"], ""), EventID: eventID, TimeoutMs: int(num(node["timeout_ms"], 0)),
			WaitMode: strings.ToLower(text(node["wait_mode"], "all")), seen: map[string]Leg{}}
		list, _ := node["items"].([]any)
		for _, rawItem := range list {
			it := object(rawItem)
			idText := text(it["ids"], "")
			if idText == "" {
				idText = text(it["id"], "")
			}
			var ids []string
			for _, part := range strings.Split(idText, ",") {
				if part = strings.TrimSpace(part); part != "" {
					ids = append(ids, part)
				}
			}
			if len(ids) == 0 {
				continue
			}
			thresholds := object(it["thresholds"])
			lower, upper := object(thresholds["lower"]), object(thresholds["upper"])
			g.items = append(g.items, item{ids: ids, name: text(it["name"], ""), forecast: num(it["forecast"], 0), scale: num(it["scale"], 1),
				isMain:   strings.ToLower(text(it["role"], "main")) != "secondary",
				buyUpper: strings.ToLower(text(it["buy_side"], "upper")) != "lower",
				lowerN:   num(lower["N"], 0), lowerA: num(lower["A"], 0), lowerT: num(lower["T"], 0), lowerC: num(lower["C"], 0),
				upperC: num(upper["C"], 0), upperT: num(upper["T"], 0), upperA: num(upper["A"], 0), upperN: num(upper["N"], 0)})
		}
		l.Groups = append(l.Groups, g)
	}
	return l
}

// grade judges one figure against its forecast: grade, direction and trade code.
func (l *Lut) grade(it item, rawID string, value float64) Leg {
	factor, ok := l.coefficients[rawID]
	if !ok {
		factor = 1
	}
	actual := value * it.scale * factor // scale and coefficient apply to the figure only
	delta := actual - it.forecast
	// A figure exactly on a threshold must count: 4.2 - 4.3 is -0.0999999999999996 in binary floating
	// point. The deviation is pushed away from the middle of the C corridor by a small epsilon.
	d := delta + l.fudgeEps
	if delta < (it.lowerC+it.upperC)*0.5 {
		d = delta - l.fudgeEps
	}
	up, down := 0, 0
	switch {
	case d >= it.upperN:
		up = 4
	case d >= it.upperA:
		up = 3
	case d >= it.upperT:
		up = 2
	case d >= it.upperC:
		up = 1
	}
	switch {
	case d <= it.lowerN:
		down = 4
	case d <= it.lowerA:
		down = 3
	case d <= it.lowerT:
		down = 2
	case d <= it.lowerC:
		down = 1
	}
	grade, isBuy := 0, true
	if it.buyUpper {
		if up > 0 {
			grade = up
		} else if down > 0 {
			grade, isBuy = down, false
		}
	} else if down > 0 {
		grade = down
	} else if up > 0 {
		grade, isBuy = up, false
	}
	code := "" // C never gives a trade code
	if grade >= 2 {
		code = map[bool]string{true: "Buy", false: "Sell"}[isBuy] + letters[grade]
	}
	return Leg{ID: it.ids[0], Name: it.name, IsMain: it.isMain, IsBuy: isBuy, Forecast: it.forecast, Actual: actual, Delta: delta, Grade: grade, Code: code}
}

// Submit feeds one figure and returns the groups this figure closed.
func (l *Lut) Submit(atMs float64, rawID string, value float64) []Result {
	var closed []Result
	for _, g := range l.Groups {
		if l.disabled {
			break
		}
		var found *item
		for i := range g.items {
			for _, id := range g.items[i].ids {
				if id == rawID {
					found = &g.items[i]
				}
			}
		}
		if g.Outcome != "" || found == nil {
			continue
		}
		if g.started != nil && g.TimeoutMs > 0 && atMs > *g.started+float64(g.TimeoutMs) {
			closed = append(closed, l.finish(g, "Timeout", "", "")) // the timer fired before this figure arrived
			continue
		}
		if g.started == nil && g.TimeoutMs > 0 {
			start := atMs // the timer starts with the first figure of the group
			g.started = &start
		}
		leg := l.grade(*found, rawID, value)
		if _, ok := g.seen[leg.ID]; !ok {
			g.seenOrder = append(g.seenOrder, leg.ID)
		}
		g.seen[leg.ID] = leg              // a repeated figure replaces the earlier one
		if leg.IsMain && leg.Grade >= 1 { // ... but a direction once shown is remembered
			if leg.IsBuy {
				g.mainBuy = true
			} else {
				g.mainSell = true
			}
		}
		below := l.confirmSecondaryFrom
		if leg.IsMain {
			below = l.confirmMainFrom
		}
		if l.stopOnNoTrade && leg.Grade < below {
			closed = append(closed, l.finish(g, "NoTrade", "", "below the confirmation grade"))
			continue
		}
		if result, ok := l.decide(g); ok {
			closed = append(closed, result)
		}
	}
	return closed
}

// Tick closes every group whose timer has run out. Call it regularly.
func (l *Lut) Tick(atMs float64) []Result {
	var closed []Result
	for _, g := range l.Groups {
		if l.disabled {
			break
		}
		if g.Outcome == "" && g.started != nil && atMs > *g.started+float64(g.TimeoutMs) {
			closed = append(closed, l.finish(g, "Timeout", "", ""))
		}
	}
	return closed
}

func (l *Lut) finish(g *Group, outcome, code, detail string) Result {
	g.Outcome, g.Code, g.Detail = outcome, code, detail
	return Result{Group: g.Name, EventID: g.EventID, Outcome: outcome, Code: code, Detail: detail}
}

func (l *Lut) decide(g *Group) (Result, bool) {
	var best *Leg
	mainSeen, needMain := 0, 0
	for _, it := range g.items {
		if it.isMain {
			needMain++
		}
	}
	for _, id := range g.seenOrder {
		leg := g.seen[id]
		if !leg.IsMain {
			continue
		}
		mainSeen++
		if leg.Code != "" && (best == nil || leg.Grade > best.Grade) {
			copyOfLeg := leg
			best = &copyOfLeg
		}
	}
	if g.mainBuy && g.mainSell { // main items disagree; a C direction counts
		return l.finish(g, "Conflict", "", "main items disagree"), true
	}
	if best != nil {
		for _, id := range g.seenOrder { // a secondary item with a trade code against the main one
			leg := g.seen[id]
			if !leg.IsMain && leg.Code != "" && leg.IsBuy != best.IsBuy {
				return l.finish(g, "Conflict", "", leg.ID+":"+leg.Code+" against main "+best.ID+":"+best.Code), true
			}
		}
		if g.WaitMode == "prn" && best.Grade == 4 { // PRN: a main item at N does not wait for the rest
			return l.finish(g, "Trade", best.Code, ""), true
		}
		if g.WaitMode == "pra" && best.Grade >= 3 { // PRA: a main item at A or N does not wait
			return l.finish(g, "Trade", best.Code, ""), true
		}
	}
	if len(g.seen) == len(g.items) { // every item of the group has arrived
		if best != nil {
			return l.finish(g, "Trade", best.Code, ""), true
		}
		return l.finish(g, "NoTrade", "", ""), true
	}
	if l.stopOnNoTrade && mainSeen == needMain && best == nil {
		return l.finish(g, "NoTrade", "", "no main item is tradable"), true
	}
	return Result{}, false
}

// Summary is one label for the whole file: the strongest trade, else Conflict, else Timeout, else NoTrade.
func (l *Lut) Summary() string {
	best := ""
	for _, g := range l.Groups {
		if g.Outcome == "Trade" && (best == "" || strings.Index("TAN", g.Code[len(g.Code)-1:]) > strings.Index("TAN", best[len(best)-1:])) {
			best = g.Code
		}
	}
	if best != "" {
		return best
	}
	for _, outcome := range []string{"Conflict", "Timeout", "NoTrade"} {
		for _, g := range l.Groups {
			if g.Outcome == outcome {
				return outcome
			}
		}
	}
	return ""
}

func main() {
	if len(os.Args) != 3 || os.Args[1] != "--test" {
		fmt.Fprintln(os.Stderr, "usage: lut --test <test-vectors.json>")
		os.Exit(1)
	}
	raw, err := os.ReadFile(os.Args[2])
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	var data map[string]any
	if err = json.Unmarshal(raw, &data); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	cases, _ := data["cases"].([]any)
	failed := 0
	for _, rawCase := range cases {
		test := object(rawCase)
		lut := NewLut(object(object(data["tables"])[text(test["table"], "")]))
		steps, _ := test["steps"].([]any)
		for _, rawStep := range steps {
			step := object(rawStep)
			if flag(step["tick"]) {
				lut.Tick(num(step["at_ms"], 0))
			} else {
				lut.Submit(num(step["at_ms"], 0), text(step["id"], ""), num(step["value"], 0))
			}
		}
		expect, _ := test["expect"].([]any)
		same := len(expect) == len(lut.Groups) && text(test["summary"], "") == lut.Summary()
		var shown []string
		for i, g := range lut.Groups {
			if same {
				want := object(expect[i])
				same = text(want["group"], "") == g.Name && text(want["outcome"], "") == g.Outcome && text(want["code"], "") == g.Code
			}
			label := g.Code
			if label == "" {
				label = g.Outcome
			}
			if label == "" {
				label = "open"
			}
			shown = append(shown, g.Name+"="+label)
		}
		verdict := "PASS"
		if !same {
			verdict = "FAIL"
			failed++
		}
		fmt.Printf("%s %s: %s -> %s\n", verdict, text(test["name"], ""), strings.Join(shown, "; "), lut.Summary())
	}
	fmt.Printf("%d of %d scenarios passed\n", len(cases)-failed, len(cases))
	if failed > 0 {
		os.Exit(1)
	}
}
