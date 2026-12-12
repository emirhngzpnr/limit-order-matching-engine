import http from 'k6/http';
import { captureTrace } from './orders-common.js';
import { check, sleep } from 'k6';
import { Counter, Trend } from 'k6/metrics';

const baseUrl = (__ENV.BASE_URL || 'http://host.docker.internal:5171')
  .replace(/\/$/, '');
const limit = 10;

const snapshotRequests = new Counter('snapshot_requests');
const snapshotHttpDuration = new Trend('snapshot_http_duration', true);

export const options = {
  scenarios: {
    snapshot_smoke: {
      executor: 'constant-vus',
      vus: 5,
      duration: '30s',
      gracefulStop: '10s',
    },
  },
  thresholds: {
    'http_req_failed{endpoint:snapshot}': ['rate==0'],
    checks: ['rate==1'],
    snapshot_requests: ['count>0'],
  },
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(90)', 'p(95)', 'p(99)'],
  summaryTimeUnit: 'ms',
};

export function setup() {
  const ready = http.get(`${baseUrl}/health/ready`, {
    timeout: '5s',
    redirects: 0,
    tags: { endpoint: 'readiness' },
  });

  if (ready.status !== 200) {
    throw new Error('API is not ready; start the API before running this test.');
  }
}

export default function () {
  const response = http.get(`${baseUrl}/order-book?limit=${limit}`, {
    timeout: '5s',
    redirects: 0,
    tags: { endpoint: 'snapshot', name: 'GET /order-book' },
  });

  captureTrace(response, 'snapshot');
  snapshotRequests.add(1);
  snapshotHttpDuration.add(response.timings.duration);

  let body = null;
  try {
    body = response.json();
  } catch {
    // The checks below report a malformed or non-JSON response as a failure.
  }

  check(response, {
    'snapshot returns 200': (result) => result.status === 200,
    'snapshot contains bounded buy/sell arrays': () =>
      body !== null &&
      Array.isArray(body.buyOrders) &&
      Array.isArray(body.sellOrders) &&
      body.buyOrders.length <= limit &&
      body.sellOrders.length <= limit,
  });

  sleep(0.2);
}

export function handleSummary(data) {
  const report = {
    scenario: 'snapshot-smoke',
    generatedAtUtc: new Date().toISOString(),
    configuration: {
      baseUrl,
      virtualUsers: 5,
      duration: '30s',
      thinkTimeSeconds: 0.2,
      limitPerSide: limit,
      writesOrders: false,
    },
    summary: data,
  };

  const overview = {
    scenario: report.scenario,
    snapshotRequests: data.metrics.snapshot_requests.values.count,
    snapshotRequestsPerSecond: data.metrics.snapshot_requests.values.rate,
    snapshotHttpDurationMilliseconds: data.metrics.snapshot_http_duration.values,
    failedSnapshotRequests:
      data.metrics['http_req_failed{endpoint:snapshot}'].values.passes,
    snapshotFailureRate:
      data.metrics['http_req_failed{endpoint:snapshot}'].values.rate,
    checksPassed: data.metrics.checks.values.passes,
    checksFailed: data.metrics.checks.values.fails,
  };

  return {
    stdout: `${JSON.stringify(overview, null, 2)}\n`,
    '/results/snapshot-summary.json': JSON.stringify(report, null, 2),
  };
}
