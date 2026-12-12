import http from 'k6/http';
import { sleep } from 'k6';
import { Counter } from 'k6/metrics';
import { baseUrl, runId, captureTrace, assertThat, setupIsolated, requireEmptyBook } from './orders-common.js';

// 503 is expected overload, but still counted and its response contract checked below.
http.setResponseCallback(http.expectedStatuses(200, 204, 503));
const submitted = new Counter('overload_submitted');
const submitRejected = new Counter('overload_submit_rejected');
const cancelled = new Counter('overload_cancelled');
const cancelRejected = new Counter('overload_cancel_rejected');
const completed = new Counter('overload_completed');
const attempts = new Counter('overload_attempts');
const unexpected = new Counter('overload_unexpected');

export const options = {
  scenarios: {
    overload: { executor: 'constant-vus', vus: 32, duration: '15s', gracefulStop: '30s' },
  },
  thresholds: {
    checks: ['rate==1'], http_req_failed: ['rate==0'],
    overload_completed: ['count>0'], overload_submit_rejected: ['count>0'],
    overload_unexpected: ['count==0'],
  },
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(95)', 'p(99)'],
  summaryTimeUnit: 'ms',
};

export function setup() {
  if ((__ENV.OVERLOAD_TEST || '').toLowerCase() !== 'true') throw new Error('Use the isolated Overload profile.');
  setupIsolated();
  unexpected.add(0);
}
export const teardown = requireEmptyBook;

function ensure(condition, label) {
  if (!condition) unexpected.add(1);
  assertThat(condition, label);
}

function rejected(response) {
  ensure(response.headers['Retry-After'] === '1', '503 has Retry-After one second');
  let body;
  try { body = response.json(); } catch (_) { ensure(false, '503 has JSON body'); }
  ensure(body.status === 503 && typeof body.traceId === 'string', '503 is traced ProblemDetails');
}

function backoff() { sleep(1 + Math.random() * 0.1); }

export default function () {
  const response = http.post(`${baseUrl}/orders`, JSON.stringify({
    quantity: 1, limitPrice: 100, side: 'Buy',
  }), {
    headers: { 'Content-Type': 'application/json', 'Idempotency-Key': crypto.randomUUID() },
    timeout: '10s', redirects: 0, tags: { name: 'POST /orders' },
  });
  captureTrace(response, 'submit');
  attempts.add(1);
  if (response.status === 503) {
    submitRejected.add(1);
    rejected(response);
    backoff();
    return;
  }
  ensure(response.status === 200, 'accepted submit returns 200');
  submitted.add(1);
  let order;
  try { order = response.json(); } catch (_) { ensure(false, 'accepted submit has JSON body'); }
  ensure(/^[a-f0-9-]{36}$/i.test(order.orderId) && Array.isArray(order.trades) &&
    order.trades.length === 0, 'buy has an ID and no trades');

  // Retry only admission-rejected cancellations; transport/unknown outcomes fail the run.
  const deadline = Date.now() + 20000;
  while (Date.now() < deadline) {
    const cancellation = http.del(`${baseUrl}/orders/${order.orderId}`, null, {
      timeout: '10s', redirects: 0, tags: { name: 'DELETE /orders/:orderId' },
    });
    captureTrace(cancellation, 'cancel');
    attempts.add(1);
    if (cancellation.status === 503) {
      cancelRejected.add(1);
      rejected(cancellation);
      backoff();
      continue;
    }
    ensure(cancellation.status === 204, 'owned order cancellation returns 204');
    cancelled.add(1);
    completed.add(1);
    return;
  }
  ensure(false, 'accepted order cancelled within cleanup budget');
}

export function handleSummary(data) {
  const count = name => data.metrics[name]?.values.count || 0;
  const result = {
    completedCycles: count('overload_completed'), commandRequests: count('overload_attempts'),
    acceptedSubmissions: count('overload_submitted'), rejectedSubmissions: count('overload_submit_rejected'),
    acceptedCancellations: count('overload_cancelled'), rejectedCancellations: count('overload_cancel_rejected'),
    unexpected: count('overload_unexpected'), httpFailureRate: data.metrics.http_req_failed?.values.rate,
    checksPassed: data.metrics.checks?.values.passes, checksFailed: data.metrics.checks?.values.fails,
  };
  const report = {
    scenario: 'orders-overload', runId, generatedAtUtc: new Date().toISOString(),
    configuration: { virtualUsers: 32, duration: '15s', gracefulStop: '30s',
      workflow: 'new buys, cancel accepted buys; back off on 503 for one second plus jitter' },
    result, summary: data,
  };
  return {
    stdout: `${JSON.stringify(result, null, 2)}\n`,
    '/results/orders-overload-summary.json': JSON.stringify(report, null, 2),
  };
}
