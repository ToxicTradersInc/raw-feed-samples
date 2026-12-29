#!/usr/bin/env node
// ToxicTraders Raw Feed end-to-end example (Node.js 18+, no dependencies).
//
// The whole path of a client: read forecasts from the calendar API, receive release values over UDP, pair
// each value with its release, calculate the surprise, write a log, and watch the heartbeat of every
// sending location.
//
//     TOXICTRADERS_EMAIL, TOXICTRADERS_PASSWORD, TOXICTRADERS_API   as in calendar_api.js
//
//     node workflow.js 5000                    listen on UDP port 5000
//     node workflow.js 5000 203.0.113.7 ...    accept datagrams only from these sender addresses
//
// Values are appended to values.csv in the current directory.
'use strict';
const dgram = require('node:dgram');
const fs = require('node:fs');
const { DEFAULT_API, login, fetchCalendar } = require('./calendar_api');

const HEARTBEAT = 2000000001;
const RESERVED_FIRST = 2000000000, RESERVED_LAST = 2000999999;
const DUPLICATE_WINDOW_MS = 60000;       // the same value again is a duplicate
const CALENDAR_REFRESH_MS = 60000;       // forecasts change and releases are rescheduled
const MATCH_WINDOW_MS = 6 * 3600 * 1000; // a value belongs to the release of its indicator scheduled within six hours of arrival
const HEARTBEAT_MISSES = 3;              // warn after this many heartbeat intervals without a heartbeat
const HEARTBEAT_MIN_SILENCE_MS = 3000;   // ... but never sooner than this

const stamp = ms => new Date(ms).toISOString().slice(11, 23);
const number = value => (value === null || value === undefined ? 'none' : String(Math.round(value * 1e6) / 1e6));

const port = Number(process.argv[2]);
const email = process.env.TOXICTRADERS_EMAIL, password = process.env.TOXICTRADERS_PASSWORD;
if (!Number.isInteger(port)) { console.error('usage: workflow.js <port> [allowed sender IPv4 ...]'); process.exit(1); }
if (!email || !password) { console.error('set TOXICTRADERS_EMAIL and TOXICTRADERS_PASSWORD in the environment'); process.exit(1); }
const api = (process.env.TOXICTRADERS_API || DEFAULT_API).replace(/\/+$/, '');
const allowed = new Set(process.argv.slice(3));

// Forecast and previous value per indicator, read again every minute.
let token = '', byIndicator = new Map();
async function refreshCalendar() {
  const now = Date.now();
  try {
    if (!token) token = await login(api, email, password);
    const items = await fetchCalendar(api, token);
    const next = new Map();
    for (const item of items) next.set(item.indicatorId, [...(next.get(item.indicatorId) || []), item]);
    byIndicator = next;
    console.log(`${stamp(now)} calendar: ${items.length} releases`);
  } catch (error) {
    if (error.status === 401) token = '';   // the token expired: sign in again at the next refresh
    console.log(`${stamp(now)} calendar not read: ${error.message}`);
  }
}
// The release of this indicator scheduled closest to now. Match by indicator AND time, not by indicator alone.
function releaseFor(indicatorId, now) {
  let best = null, bestGap = MATCH_WINDOW_MS;
  for (const item of byIndicator.get(indicatorId) || []) {
    const gap = Math.abs(Date.parse(item.scheduledAtUtc) - now);
    if (gap <= bestGap) { best = item; bestGap = gap; }
  }
  return best;
}

// Warns when a sending location that was sending heartbeats goes silent, and says when it is back.
const lastBeat = new Map(), interval = new Map(), silent = new Set();
function beat(sender, now) {
  if (lastBeat.has(sender)) {
    const gap = now - lastBeat.get(sender);
    interval.set(sender, interval.has(sender) ? Math.min(interval.get(sender), gap) : gap);
  }
  if (silent.delete(sender)) console.log(`${stamp(now)} heartbeat from ${sender} is back`);
  lastBeat.set(sender, now);
}
function checkHeartbeats() {
  const now = Date.now();
  for (const [sender, last] of lastBeat) {
    if (silent.has(sender) || !interval.has(sender)) continue;
    const limit = Math.max(HEARTBEAT_MIN_SILENCE_MS, HEARTBEAT_MISSES * interval.get(sender));
    if (now - last > limit) {
      silent.add(sender);
      console.log(`${stamp(now)} WARNING no heartbeat from ${sender} for ${((now - last) / 1000).toFixed(1)} s`);
    }
  }
}

const csvField = text => (/[",\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text);
if (!fs.existsSync('values.csv')) fs.writeFileSync('values.csv', 'arrival_utc,sender,indicator_id,value,forecast,previous,surprise,title\n');
const seen = new Map();   // "indicator ID:raw value bytes" -> time of the first copy
const socket = dgram.createSocket('udp4');

socket.on('message', (msg, from) => {
  const now = Date.now();                 // take the arrival time first, before any other work
  const sender = from.address;
  if (msg.length !== 12 || (allowed.size && !allowed.has(sender))) return;
  const indicatorId = msg.readUInt32LE(0);
  const value = msg.readDoubleLE(4);
  if (indicatorId === HEARTBEAT) return beat(sender, now);
  if (indicatorId >= RESERVED_FIRST && indicatorId <= RESERVED_LAST) return;   // test messages and sample releases are not release values

  const key = `${indicatorId}:${msg.toString('hex', 4, 12)}`;
  if (seen.has(key) && now - seen.get(key) < DUPLICATE_WINDOW_MS) {
    console.log(`${stamp(now)} duplicate id=${indicatorId} value=${number(value)} from ${sender}`);
    return;
  }
  seen.set(key, now);

  const release = releaseFor(indicatorId, now);
  const forecast = release ? release.forecast : null;
  const previous = release ? release.previous : null;
  // No forecast means no surprise. Never replace a missing forecast with zero or with the previous value.
  const surprise = forecast === null || forecast === undefined ? null : value - forecast;
  const title = release ? release.title : '';
  console.log(`${stamp(now)} value id=${indicatorId} value=${number(value)} forecast=${number(forecast)} surprise=${number(surprise)} from ${sender} ${title}`.trimEnd());
  const blank = v => (v === null || v === undefined ? '' : String(v));
  fs.appendFileSync('values.csv', [new Date(now).toISOString(), sender, indicatorId, value, blank(forecast), blank(previous),
    surprise === null ? '' : number(surprise), csvField(title)].join(',') + '\n');
  // Your decision logic goes here: you now have the value, its forecast and the surprise.
});

socket.bind(port, '0.0.0.0', async () => {
  console.log(`listening on UDP port ${port}`);
  await refreshCalendar();
  setInterval(refreshCalendar, CALENDAR_REFRESH_MS);
  setInterval(checkHeartbeats, 1000);
});
