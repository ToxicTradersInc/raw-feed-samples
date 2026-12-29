#!/usr/bin/env node
// LUT: the look-up table that turns the figures of one economic release into a trading signal
// (Node.js 16+, no dependencies). The rules are described in ../README.md.
//
//     node lut.js --test ../tables/test-vectors.json            reproduce the shared scenarios
//     node lut.js --listen 5000 ../tables/example-release.json  decide on live UDP values
'use strict';
const fs = require('node:fs');

const GRADES = { '': 0, notrade: 0, none: 0, c: 1, t: 2, a: 3, n: 4 };   // C conflict, T test, A aggressive, N normal
const LETTERS = { 2: 'T', 3: 'A', 4: 'N' };
const isMain = item => String(item.role || 'main').toLowerCase() !== 'secondary';

class Lut {
  constructor(model) {
    const meta = model.meta || {}, confirmation = meta.confirmation || {};
    this.eventId = meta.event_id || 0;
    this.stopOnNoTrade = !!meta.stop_on_no_trade;
    this.disabled = !!meta.disabled;                              // a muted file decides nothing
    this.fudgeEps = meta.fudge_eps === undefined ? 1e-5 : meta.fudge_eps;
    this.confirmMainFrom = GRADES[String(confirmation.main_from === undefined ? 'C' : confirmation.main_from).toLowerCase()];
    this.confirmSecondaryFrom = GRADES[String(confirmation.secondary_from === undefined ? 'NoTrade' : confirmation.secondary_from).toLowerCase()];
    this.coefficients = new Map(Object.entries(model.coefficients || {}).map(([key, value]) => [String(key), Number(value)]));
    let groups = model.groups || [];
    // Old files list items at the top level: one group that waits for all of them.
    if (!groups.length && model.items) groups = [{ name: 'Items', timeout_ms: meta.collect_window_ms || 0, items: model.items }];
    this.groups = groups.map(group => {
      const items = new Map();
      for (const item of group.items || []) {
        const ids = String(item.ids || item.id || '').split(',').map(part => part.trim()).filter(Boolean);
        if (ids.length) items.set(ids[0], { ...item, ids });      // the first ID is the canonical one
      }
      return { name: group.name || '', eventId: group.event_id || this.eventId, timeoutMs: group.timeout_ms || 0,
        waitMode: String(group.wait_mode || 'all').toLowerCase(), items,
        started: null, outcome: null, code: null, detail: '', seen: new Map(), mainBuy: false, mainSell: false };
    });
  }

  // One figure against its forecast: grade, direction and trade code.
  grade(item, rawId, value) {
    const coefficient = this.coefficients.has(rawId) ? this.coefficients.get(rawId) : 1;
    const actual = value * (item.scale === undefined ? 1 : item.scale) * coefficient;   // scale and coefficient apply to the figure only
    const delta = actual - item.forecast;
    const lower = item.thresholds.lower, upper = item.thresholds.upper;
    // A figure exactly on a threshold must count: 4.2 - 4.3 is -0.0999999999999996 in binary floating
    // point. The deviation is pushed away from the middle of the C corridor by a small epsilon.
    const middle = (lower.C + upper.C) * 0.5;
    const d = delta + (delta < middle ? -this.fudgeEps : this.fudgeEps);
    const up = d >= upper.N ? 4 : d >= upper.A ? 3 : d >= upper.T ? 2 : d >= upper.C ? 1 : 0;
    const down = d <= lower.N ? 4 : d <= lower.A ? 3 : d <= lower.T ? 2 : d <= lower.C ? 1 : 0;
    const buyUpper = String(item.buy_side || 'upper').toLowerCase() !== 'lower';
    let grade = 0, isBuy = true;
    if (buyUpper) { if (up) grade = up; else if (down) { grade = down; isBuy = false; } }
    else if (down) grade = down; else if (up) { grade = up; isBuy = false; }
    return { id: item.ids[0], name: item.name || '', isMain: isMain(item), forecast: item.forecast, actual, delta, grade, isBuy,
      code: grade >= 2 ? (isBuy ? 'Buy' : 'Sell') + LETTERS[grade] : null };   // C never gives a trade code
  }

  // Feed one figure. Returns the groups this figure closed.
  submit(atMs, indicatorId, value) {
    const closed = [], rawId = String(indicatorId);
    for (const group of this.groups) {
      if (this.disabled) break;
      let canonical = null;
      for (const [key, item] of group.items) if (item.ids.includes(rawId)) { canonical = key; break; }
      if (group.outcome || canonical === null) continue;
      if (group.started !== null && group.timeoutMs > 0 && atMs > group.started + group.timeoutMs) {
        closed.push(this.finish(group, 'Timeout'));               // the timer fired before this figure arrived
        continue;
      }
      if (group.started === null && group.timeoutMs > 0) group.started = atMs;   // the timer starts with the first figure of the group
      const leg = this.grade(group.items.get(canonical), rawId, value);
      group.seen.set(canonical, leg);                             // a repeated figure replaces the earlier one
      if (leg.isMain && leg.grade >= 1) {                         // ... but a direction once shown is remembered
        if (leg.isBuy) group.mainBuy = true; else group.mainSell = true;
      }
      if (this.stopOnNoTrade && leg.grade < (leg.isMain ? this.confirmMainFrom : this.confirmSecondaryFrom)) {
        closed.push(this.finish(group, 'NoTrade', null, 'below the confirmation grade'));
        continue;
      }
      const result = this.decide(group);
      if (result) closed.push(result);
    }
    return closed;
  }

  // Call regularly. Closes every group whose timer has run out.
  tick(atMs) {
    const closed = [];
    for (const group of this.groups) {
      if (this.disabled) break;
      if (!group.outcome && group.started !== null && atMs > group.started + group.timeoutMs) closed.push(this.finish(group, 'Timeout'));
    }
    return closed;
  }

  finish(group, outcome, code = null, detail = '') {
    group.outcome = outcome; group.code = code; group.detail = detail;
    return { group: group.name, eventId: group.eventId, outcome, code, detail };
  }

  decide(group) {
    const seen = [...group.seen.values()];
    const mains = seen.filter(leg => leg.isMain);
    const needMain = [...group.items.values()].filter(isMain).length;
    let best = null;
    for (const leg of mains) if (leg.code && (best === null || leg.grade > best.grade)) best = leg;
    if (group.mainBuy && group.mainSell) return this.finish(group, 'Conflict', null, 'main items disagree');   // a C direction counts
    if (best) {
      for (const leg of seen) {                                   // a secondary item with a trade code against the main one
        if (!leg.isMain && leg.code && leg.isBuy !== best.isBuy) {
          return this.finish(group, 'Conflict', null, `${leg.id}:${leg.code} against main ${best.id}:${best.code}`);
        }
      }
      if (group.waitMode === 'prn' && best.grade === 4) return this.finish(group, 'Trade', best.code);   // PRN: N does not wait for the rest
      if (group.waitMode === 'pra' && best.grade >= 3) return this.finish(group, 'Trade', best.code);    // PRA: A or N does not wait
    }
    if (seen.length === group.items.size) return best ? this.finish(group, 'Trade', best.code) : this.finish(group, 'NoTrade');
    if (this.stopOnNoTrade && mains.length === needMain && !best) return this.finish(group, 'NoTrade', null, 'no main item is tradable');
    return null;
  }

  // One label for the whole file: the strongest trade, else Conflict, else Timeout, else NoTrade.
  summary() {
    const trades = this.groups.filter(group => group.outcome === 'Trade').map(group => group.code);
    if (trades.length) return trades.reduce((best, code) => ('TAN'.indexOf(code.slice(-1)) > 'TAN'.indexOf(best.slice(-1)) ? code : best));
    for (const outcome of ['Conflict', 'Timeout', 'NoTrade']) if (this.groups.some(group => group.outcome === outcome)) return outcome;
    return null;
  }
}

function runTests(path) {
  const data = JSON.parse(fs.readFileSync(path, 'utf8'));
  let failed = 0;
  for (const test of data.cases) {
    const lut = new Lut(data.tables[test.table]);
    for (const step of test.steps) {
      if (step.tick) lut.tick(step.at_ms); else lut.submit(step.at_ms, step.id, step.value);
    }
    const got = lut.groups.map(group => ({ group: group.name, outcome: group.outcome, code: group.code }));
    const same = JSON.stringify(got) === JSON.stringify(test.expect) && lut.summary() === test.summary;
    if (!same) failed++;
    console.log(`${same ? 'PASS' : 'FAIL'} ${test.name}: ${got.map(g => `${g.group}=${g.code || g.outcome}`).join('; ')} -> ${lut.summary()}`);
  }
  console.log(`${data.cases.length - failed} of ${data.cases.length} scenarios passed`);
  return failed ? 1 : 0;
}

function listen(port, path) {
  const model = JSON.parse(fs.readFileSync(path, 'utf8'));
  let lut = new Lut(model), decidedAt = null;
  const nowMs = () => Number(process.hrtime.bigint() / 1000000n);
  const report = closed => {
    for (const result of closed) {
      const group = lut.groups.find(g => g.name === result.group);
      for (const leg of group.seen.values()) {
        console.log(`  ${leg.name}: actual ${leg.actual} forecast ${leg.forecast} grade ${'-CTAN'[leg.grade]} ${leg.isBuy ? 'buy' : 'sell'}`);
      }
      console.log(`GROUP ${result.group} event ${result.eventId}: ${result.code || result.outcome}${result.detail ? ` (${result.detail})` : ''}`);
      decidedAt = nowMs();
    }
  };
  const socket = require('node:dgram').createSocket('udp4');
  socket.on('message', msg => { if (msg.length === 12) report(lut.submit(nowMs(), msg.readUInt32LE(0), msg.readDoubleLE(4))); });
  setInterval(() => {                         // wake up often enough to close a group on time
    report(lut.tick(nowMs()));
    if (decidedAt !== null && nowMs() - decidedAt > 5000) { lut = new Lut(model); decidedAt = null; }   // ready for the next release
  }, 20);
  socket.bind(port, '0.0.0.0', () => console.log(`listening on UDP port ${port}`));
}

module.exports = { Lut };
if (require.main === module) {
  const args = process.argv.slice(2);
  if (args.length === 2 && args[0] === '--test') process.exit(runTests(args[1]));
  else if (args.length === 3 && args[0] === '--listen') listen(Number(args[1]), args[2]);
  else { console.error('usage: lut.js --test <test-vectors.json> | --listen <port> <lut.json>'); process.exit(1); }
}
