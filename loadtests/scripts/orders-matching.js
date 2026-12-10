import { sleep } from 'k6';
import {
  assertThat, submit, cancel, snapshot, completedCycles, setupIsolated,
  requireEmptyBook, writeSummary,
} from './orders-common.js';

export const options = {
  scenarios: {
    partial_match: {
      executor: 'per-vu-iterations', vus: 1, iterations: 10,
      maxDuration: '30s', gracefulStop: '10s',
    },
  },
  thresholds: {
    checks: ['rate==1'], http_req_failed: ['rate==0'], completed_cycles: ['count==10'],
  },
  summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(95)', 'p(99)'],
  summaryTimeUnit: 'ms',
};

export const setup = setupIsolated;
export const teardown = requireEmptyBook;

export default function () {
  const sell = submit(5, 100, 'Sell');
  assertThat(sell.trades.length === 0, 'sell waits without trades');
  const buy = submit(2, 100, 'Buy');
  assertThat(buy.trades.length === 1, 'buy produces one trade');
  const trade = buy.trades[0];
  assertThat(trade.sellOrderId === sell.orderId && trade.buyOrderId === buy.orderId &&
    trade.price === 100 && trade.quantity === 2, 'trade records expected IDs and fill');

  const book = snapshot();
  assertThat(book.buyOrders.length === 0 && book.sellOrders.length === 1 &&
    book.sellOrders[0].orderId === sell.orderId &&
    book.sellOrders[0].remainingQuantity === 3, 'sell retains three units');

  cancel(sell.orderId);
  completedCycles.add(1);
  sleep(0.2);
}

export function handleSummary(data) {
  return writeSummary(data, 'orders-matching', {
    virtualUsers: 1, iterations: 10, thinkTimeSeconds: 0.2,
    workflow: 'sell five, buy two, inspect remaining three, cancel remainder',
  });
}
