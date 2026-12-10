import { sleep } from 'k6';
import {
  assertThat, submit, cancel, completedCycles, setupIsolated,
  requireEmptyBook, writeSummary,
} from './orders-common.js';

const virtualUsers = Number(__ENV.CONCURRENT_VUS || 5);
if (![5, 10, 20].includes(virtualUsers)) {
  throw new Error('CONCURRENT_VUS must be 5, 10 or 20 for this bounded experiment.');
}

export const options = {
  scenarios: {
    submit_cancel: {
      executor: 'constant-vus', vus: virtualUsers, duration: '30s', gracefulStop: '10s',
    },
  },
  thresholds: {
    checks: ['rate==1'], http_req_failed: ['rate==0'], completed_cycles: ['count>0'],
  },
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(95)', 'p(99)'],
  summaryTimeUnit: 'ms',
};

export const setup = setupIsolated;
export const teardown = requireEmptyBook;

export default function () {
  // All orders are buys, so users cannot match each other's orders.
  const order = submit(5, 100, 'Buy');
  assertThat(order.trades.length === 0, 'buy waits without trades');
  cancel(order.orderId);
  completedCycles.add(1);
  sleep(0.2);
}

export function handleSummary(data) {
  return writeSummary(data, 'orders-concurrent', {
    virtualUsers, duration: '30s', thinkTimeSeconds: 0.2,
    workflow: 'submit buy, cancel own buy',
  });
}
