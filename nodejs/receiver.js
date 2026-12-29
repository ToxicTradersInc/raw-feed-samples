#!/usr/bin/env node
// ToxicTraders Raw Feed receiver example (Node.js 16+, no dependencies).
//
//     node receiver.js 5000                    listen on UDP port 5000
//     node receiver.js 5000 203.0.113.7 ...    accept datagrams only from these sender addresses
'use strict';
const dgram = require('node:dgram');

const HEARTBEAT = 2000000001;                               // value: Unix time of sending, in seconds
const TEST_MESSAGE = 2000000002;                            // value: the test number shown in your account
const SAMPLE_FIRST = 2000000101, SAMPLE_LAST = 2000000104;  // sample release of the integration test
const RESERVED_FIRST = 2000000000, RESERVED_LAST = 2000999999;
const DUPLICATE_WINDOW_MS = 60000;                          // the same value again is a duplicate

// Your logic goes here. Called once per release value; duplicates never reach it.
function onValue(indicatorId, value) {}

const port = Number(process.argv[2]);
if (!Number.isInteger(port)) {
  console.error('usage: receiver.js <port> [allowed sender IPv4 ...]');
  process.exit(1);
}
const allowed = new Set(process.argv.slice(3));
const seen = new Map();   // "indicator ID:raw value bytes" -> time of the first copy
const socket = dgram.createSocket('udp4');

socket.on('message', (msg, sender) => {
  const now = Date.now();
  if (msg.length !== 12 || (allowed.size && !allowed.has(sender.address))) return;   // not a feed message, or not from an agreed sender
  const indicatorId = msg.readUInt32LE(0);
  const value = msg.readDoubleLE(4);

  let kind;
  if (indicatorId === HEARTBEAT) kind = `heartbeat delay_ms=${(now - value * 1000).toFixed(1)}`;
  else if (indicatorId === TEST_MESSAGE) kind = 'test';
  else if (indicatorId >= SAMPLE_FIRST && indicatorId <= SAMPLE_LAST) kind = 'sample';
  else if (indicatorId >= RESERVED_FIRST && indicatorId <= RESERVED_LAST) kind = 'reserved';
  else {
    const key = `${indicatorId}:${msg.toString('hex', 4, 12)}`;
    const first = seen.get(key);
    if (first !== undefined && now - first < DUPLICATE_WINDOW_MS) kind = 'duplicate';
    else {
      seen.set(key, now);
      kind = 'value';
      onValue(indicatorId, value);
    }
  }
  const stamp = new Date(now).toISOString().slice(11, 23);
  console.log(`${stamp} ${sender.address} ${kind} id=${indicatorId} value=${value}`);
});

socket.bind(port, '0.0.0.0', () => console.log(`listening on UDP port ${port}`));
