import http from 'k6/http';
import { check, fail } from 'k6';
import { Counter, Trend } from 'k6/metrics';

export const baseUrl = (__ENV.BASE_URL || '').replace(/\/$/, '');
export const runId = __ENV.WRITE_TEST_RUN_ID || '';
export const completedCycles = new Counter('completed_cycles');
const commandRequests = new Counter('command_requests');
const submitDuration = new Trend('order_submit_http_duration', true);
const cancelDuration = new Trend('order_cancel_http_duration', true);

export function assertThat(condition, name) {
  if (!check(null, { [name]: () => condition })) {
    fail(name);
  }
}

export function snapshot() {
  const response = http.get(`${baseUrl}/order-book?limit=10`, {
    timeout: '10s', redirects: 0, tags: { name: 'GET /order-book' },
  });
  assertThat(response.status === 200, 'snapshot returns 200');
  const body = response.json();
  assertThat(Array.isArray(body.buyOrders) && Array.isArray(body.sellOrders),
    'snapshot has buy/sell arrays');
  return body;
}

export function requireEmptyBook() {
  const book = snapshot();
  assertThat(book.buyOrders.length === 0 && book.sellOrders.length === 0,
    'isolated book is empty');
}

export function setupIsolated() {
  if (baseUrl !== 'http://host.docker.internal:5181' ||
      !/^[a-f0-9]{32}$/.test(runId)) {
    throw new Error('Use Run-IsolatedWriteTest.ps1 with the dedicated port and run ID.');
  }
  const response = http.get(`${baseUrl}/health/ready`, {
    timeout: '10s', redirects: 0, tags: { name: 'GET /health/ready' },
  });
  assertThat(response.status === 200, 'isolated API is ready');
  requireEmptyBook();
}

export function submit(quantity, price, side) {
  const response = http.post(`${baseUrl}/orders`, JSON.stringify({
    quantity, limitPrice: price, side,
  }), {
    timeout: '10s', redirects: 0,
    headers: { 'Content-Type': 'application/json', 'Idempotency-Key': crypto.randomUUID() },
    tags: { name: 'POST /orders' },
  });
  captureTrace(response, 'submit');
  commandRequests.add(1);
  submitDuration.add(response.timings.duration);
  assertThat(response.status === 200, 'submit returns 200');
  const body = response.json();
  assertThat(typeof body.orderId === 'string' &&
    /^[a-f0-9-]{36}$/i.test(body.orderId) && Array.isArray(body.trades),
    'submit has an order ID and trades');
  return body;
}

export function cancel(orderId) {
  const response = http.del(`${baseUrl}/orders/${orderId}`, null, {
    timeout: '10s', redirects: 0, tags: { name: 'DELETE /orders/:orderId' },
  });
  captureTrace(response, 'cancel');
  commandRequests.add(1);
  cancelDuration.add(response.timings.duration);
  assertThat(response.status === 204, 'cancel returns 204');
}

export function writeSummary(data, scenario, configuration) {
  const result = {
    completedCycles: data.metrics.completed_cycles?.values.count || 0,
    commandRequests: data.metrics.command_requests?.values.count || 0,
    httpFailureRate: data.metrics.http_req_failed?.values.rate,
    checksPassed: data.metrics.checks?.values.passes,
    checksFailed: data.metrics.checks?.values.fails,
    submitHttpMilliseconds: data.metrics.order_submit_http_duration?.values,
    cancelHttpMilliseconds: data.metrics.order_cancel_http_duration?.values,
  };
  const report = {
    scenario, runId, generatedAtUtc: new Date().toISOString(), configuration,
    result, summary: data,
  };
  return {
    stdout: `${JSON.stringify({ scenario, virtualUsers: configuration.virtualUsers, ...result }, null, 2)}\n`,
    [`/results/${scenario}-summary.json`]: JSON.stringify(report, null, 2),
  };
}

// Opt-in trace correlation; never log payloads or business identifiers.
export function captureTrace(response, operation) {
  if ((__ENV.CAPTURE_TELEMETRY || '').toLowerCase() !== 'true' || response.timings.duration < 100) return;
  const traceId = response.headers['X-Trace-Id'];
  if (/^[a-f0-9]{32}$/.test(traceId || '')) console.log(JSON.stringify({
    telemetryTrace: { traceId, operation, durationMs: response.timings.duration, status: response.status,
      atUtc: new Date().toISOString() }
  }));
}
