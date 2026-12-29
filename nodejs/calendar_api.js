#!/usr/bin/env node
// ToxicTraders Raw Feed calendar API example (Node.js 18+, no dependencies).
//
// Signs in, reads the releases of the coming days with their forecast and previous values, and prints them.
// The account e-mail and password come from the environment, never from the command line:
//
//     TOXICTRADERS_EMAIL      your account e-mail
//     TOXICTRADERS_PASSWORD   your account password
//     TOXICTRADERS_API        optional base URL; default https://toxictraders.com
//                             (http://127.0.0.1:8080 for the simulator's mock API)
//
//     node calendar_api.js              all countries, today and the next six days
//     node calendar_api.js US           one country
'use strict';

const DEFAULT_API = 'https://toxictraders.com';

// The API answered with an error status. `status` is the HTTP code, `retryAfter` the wait in seconds for 429.
class ApiError extends Error {
  constructor(status, message, retryAfter = '') {
    super(`HTTP ${status}: ${message}`);
    this.status = status;
    this.retryAfter = retryAfter;
  }
}

async function request(url, { body, token } = {}) {
  const headers = { Accept: 'application/json' };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  if (token) headers.Authorization = `Bearer ${token}`;
  const response = await fetch(url, {
    method: body === undefined ? 'GET' : 'POST', headers,
    body: body === undefined ? undefined : JSON.stringify(body), signal: AbortSignal.timeout(15000),
  });
  if (!response.ok) {
    let message = response.statusText;
    try { message = (await response.json()).error || message; } catch { /* the error body is not JSON */ }
    throw new ApiError(response.status, message, response.headers.get('retry-after') || '');
  }
  return response.json();
}

// Returns the access token. Send it as `Authorization: Bearer <token>`; never put it into a URL.
async function login(api, email, password) {
  return (await request(`${api}/api/Auth/login`, { body: { email, password, rememberMe: false } })).token;
}

// Scheduled releases with forecast and previous values. Dates are UTC, YYYY-MM-DD; all filters are optional.
async function fetchCalendar(api, token, { from, to, country, indicatorId } = {}) {
  const query = new URLSearchParams();
  for (const [key, value] of Object.entries({ from, to, country, indicatorId })) if (value) query.set(key, String(value));
  const text = query.toString();
  return (await request(`${api}/api/RawFeed/Calendar${text ? `?${text}` : ''}`, { token })).items;
}

// A missing forecast is `null`, never zero: show it as "none" and do not calculate with it.
const textOrNone = value => (value === null || value === undefined ? 'none' : String(value));

async function main() {
  const api = (process.env.TOXICTRADERS_API || DEFAULT_API).replace(/\/+$/, '');
  const email = process.env.TOXICTRADERS_EMAIL, password = process.env.TOXICTRADERS_PASSWORD;
  if (!email || !password) {
    console.error('set TOXICTRADERS_EMAIL and TOXICTRADERS_PASSWORD in the environment');
    process.exit(1);
  }
  let items;
  try {
    const token = await login(api, email, password);
    items = await fetchCalendar(api, token, { country: process.argv[2] });
  } catch (error) {
    const hint = { 401: 'sign in again', 403: 'this account has no active Raw Feed term',
      429: `rate limit, retry after ${error.retryAfter || '?'} s`, 503: 'not available now, retry later' }[error.status];
    console.error(error.message + (hint ? ` (${hint})` : ''));
    process.exit(1);
  }
  items.sort((a, b) => a.scheduledAtUtc.localeCompare(b.scheduledAtUtc) || a.indicatorId - b.indicatorId);
  for (const item of items) {
    console.log(`${item.scheduledAtUtc} ${item.country} id=${item.indicatorId} forecast=${textOrNone(item.forecast)} previous=${textOrNone(item.previous)} ${item.title}`);
  }
  console.log(`${items.length} releases`);
}

module.exports = { DEFAULT_API, ApiError, login, fetchCalendar };
if (require.main === module) main();
