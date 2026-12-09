using Microsoft.VisualStudio.TestPlatform.CrossPlatEngine.Helpers;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text;
using Xunit.Sdk;

namespace MatchEngine.Tests
{
    public class OrderBookTests
    {
        [Fact]
        public void Submit_AddsBuyOrderToEmptyBook()
        {
            var book = new OrderBook();
            var order = new Order(5, 100, OrderSide.Buy);
            book.Submit(order);
            var waitingOrder = Assert.Single(book.GetBuyOrders());
            Assert.Equal(5, waitingOrder.Order.Quantity);
            Assert.Equal(100, waitingOrder.Order.LimitPrice);
        }
        [Fact]
        public void Submit_AddsSellOrderToEmptyBook()
        {
            var book = new OrderBook();
            var order = new Order(3, 105, OrderSide.Sell);
            book.Submit(order);
            var waitingOrder = Assert.Single(book.GetSellOrders());
            Assert.Equal(3, waitingOrder.Order.Quantity);
            Assert.Equal(105, waitingOrder.Order.LimitPrice);
            Assert.Empty(book.GetBuyOrders());

        }

        [Fact]
        public void Submit_MatchesBuyOrderWithWaitingSellOrder()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(5, 100, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(5, trade.Quantity);
            Assert.Equal(100, trade.Price);
        }
        [Fact]
        public void Submit_MatchesSellOrderWithWaitingBuyOrder()
        {
            var book = new OrderBook();
            var buyOrder = new Order(5, 100, OrderSide.Buy);
            var sellOrder = new Order(5, 100, OrderSide.Sell);

            book.Submit(buyOrder);
            var trades = book.Submit(sellOrder);

            var trade = Assert.Single(trades);
            Assert.Equal(5, trade.Quantity);
            Assert.Equal(100, trade.Price);
            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());
        }

        [Fact]
        public void Submit_MatchesBuyOrderAtWaitingSellPrice()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(5, 101, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(5, trade.Quantity);
            Assert.Equal(100, trade.Price);
            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());
        }
        [Fact]
        public void Submit_DoesNotMatchBuyOrderBelowWaitingSellPrice()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(5, 99, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            Assert.Empty(trades);

            var waitingBuy = Assert.Single(book.GetBuyOrders());
            Assert.Equal(99, waitingBuy.Order.LimitPrice);

            var waitingSell = Assert.Single(book.GetSellOrders());
            Assert.Equal(100, waitingSell.Order.LimitPrice);
        }

        [Fact]
        public void Submit_MatchesSellOrderAtWaitingBuyPrice()
        {
            var book = new OrderBook();
            var buyOrder = new Order(5, 101, OrderSide.Buy);
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            book.Submit(buyOrder);
            var trades = book.Submit(sellOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(101, trade.Price);
            Assert.Equal(5, trade.Quantity);
            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());
        }
        [Fact]
        public void Submit_MatchesBuyOrderWithLowestWaitingSellPrice()
        {
            var book = new OrderBook();
            var firstSellOrder = new Order(5, 101, OrderSide.Sell);
            var secondSellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(5, 101, OrderSide.Buy);
            book.Submit(firstSellOrder);
            book.Submit(secondSellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(100, trade.Price);
            Assert.Equal(5, trade.Quantity);
            var waitingSell = Assert.Single(book.GetSellOrders());
            Assert.Equal(101, waitingSell.Order.LimitPrice);
            Assert.Empty(book.GetBuyOrders());

        }
        [Fact]
        public void Submit_MatchesSellOrderWithHighestWaitingBuyPrice()
        {
            var book = new OrderBook();
            var firstBuyOrder = new Order(5, 100, OrderSide.Buy);
            var secondBuyOrder = new Order(5, 101, OrderSide.Buy);
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            book.Submit(firstBuyOrder);
            book.Submit(secondBuyOrder);
            var trades = book.Submit(sellOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(101, trade.Price);
            Assert.Equal(5, trade.Quantity);
            var waitingBuy = Assert.Single(book.GetBuyOrders());
            Assert.Equal(100, waitingBuy.Order.LimitPrice);
            Assert.Empty(book.GetSellOrders());

        }
        [Fact]
        public void Submit_MatchesOldestSellOrderWhenPricesAreEqual()
        {
            var book = new OrderBook();
            var firstSellOrder = new Order(5, 100, OrderSide.Sell);
            var secondSellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(5, 100, OrderSide.Buy);
            book.Submit(firstSellOrder);
            book.Submit(secondSellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(100, trade.Price);
            Assert.Equal(5, trade.Quantity);
            var waitingSell = Assert.Single(book.GetSellOrders());
            Assert.Same(secondSellOrder, waitingSell.Order);
            Assert.Empty(book.GetBuyOrders());

        }
        [Fact]
        public void Submit_MatchesOldestBuyOrderWhenPricesAreEqual()
        {
            var book = new OrderBook();
            var firstBuyOrder = new Order(5, 100, OrderSide.Buy);
            var secondBuyOrder = new Order(5, 100, OrderSide.Buy);
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            book.Submit(firstBuyOrder);
            book.Submit(secondBuyOrder);
            var trades = book.Submit(sellOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(100, trade.Price);
            Assert.Equal(5, trade.Quantity);
            var waitingBuy = Assert.Single(book.GetBuyOrders());
            Assert.Same(secondBuyOrder, waitingBuy.Order);
            Assert.Empty(book.GetSellOrders());

        }

        [Fact]
        public void Submit_PartiallyFillsWaitingSellOrder()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(2, 100, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(100, trade.Price);
            Assert.Equal(2, trade.Quantity);
            var waitingSell = Assert.Single(book.GetSellOrders());
            Assert.Equal(3, waitingSell.RemainingQuantity);
            Assert.Empty(book.GetBuyOrders());
        }

        [Fact]
        public void Submit_AddsRemainingBuyQuantityToBook()
        {
            var book = new OrderBook();
            var sellOrder = new Order(2, 100, OrderSide.Sell);
            var buyOrder = new Order(5, 100, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(100, trade.Price);
            Assert.Equal(2, trade.Quantity);
            var waitingBuy = Assert.Single(book.GetBuyOrders());
            Assert.Equal(3, waitingBuy.RemainingQuantity);
            Assert.Empty(book.GetSellOrders());
        }
        [Fact]
        public void Submit_PartiallyFillsWaitingBuyOrder()
        {
            var book = new OrderBook();
            var buyOrder = new Order(5, 100, OrderSide.Buy);
            var sellOrder = new Order(2, 100, OrderSide.Sell);
            book.Submit(buyOrder);
            var trades = book.Submit(sellOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(100, trade.Price);
            Assert.Equal(2, trade.Quantity);
            var waitingBuy = Assert.Single(book.GetBuyOrders());
            Assert.Equal(3, waitingBuy.RemainingQuantity);
            Assert.Empty(book.GetSellOrders());
        }

        [Fact]
        public void Submit_AddsRemainingSellQuantityToBook()
        {
            var book = new OrderBook();
            var buyOrder = new Order(2, 100, OrderSide.Buy);
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            book.Submit(buyOrder);
            var trades = book.Submit(sellOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(100, trade.Price);
            Assert.Equal(2, trade.Quantity);
            var waitingSell = Assert.Single(book.GetSellOrders());
            Assert.Equal(3, waitingSell.RemainingQuantity);
            Assert.Empty(book.GetBuyOrders());
        }

        [Fact]
        public void Submit_MatchesBuyOrderWithMultipleWaitingSellOrders()
        {
            var book = new OrderBook();
            var firstSellorder = new Order(2, 100, OrderSide.Sell);
            var secondSellorder = new Order(4, 101, OrderSide.Sell);
            var buyOrder = new Order(5, 101, OrderSide.Buy);
            book.Submit(firstSellorder);
            book.Submit(secondSellorder);
            var trades = book.Submit(buyOrder);
            Assert.Collection(trades,
         first =>
       {
           Assert.Equal(100, first.Price);
           Assert.Equal(2, first.Quantity);
       },
         second =>
       {
           Assert.Equal(101, second.Price);
           Assert.Equal(3, second.Quantity);
       });

            var waitingSell = Assert.Single(book.GetSellOrders());
            Assert.Equal(101, waitingSell.Order.LimitPrice);
            Assert.Equal(1, waitingSell.RemainingQuantity);
            Assert.Empty(book.GetBuyOrders());
        }

        [Fact]
        public void Submit_MatchesSellOrderWithMultipleWaitingBuyOrders()
        {
            var book = new OrderBook();
            var firstBuyOrder = new Order(4, 100, OrderSide.Buy);
            var secondBuyOrder = new Order(2, 101, OrderSide.Buy);
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            book.Submit(firstBuyOrder);
            book.Submit(secondBuyOrder);
            var trades = book.Submit(sellOrder);
            Assert.Collection(trades,
                first =>
                {
                    Assert.Equal(101, first.Price);
                    Assert.Equal(2, first.Quantity);
                },
                second =>
                {
                    Assert.Equal(100, second.Price);
                    Assert.Equal(3, second.Quantity);
                }
                );

            var waitingBuy = Assert.Single(book.GetBuyOrders());
            Assert.Equal(1, waitingBuy.RemainingQuantity);
            Assert.Empty(book.GetSellOrders());
        }

        [Fact]
        public void Cancel_RemovesOnlyOrderWithMatchingId()
        {
            var book = new OrderBook();
            var firstSellOrder = new Order(5, 100, OrderSide.Sell);
            var secondSellOrder = new Order(5, 100, OrderSide.Sell);
            book.Submit(firstSellOrder);
            book.Submit(secondSellOrder);
            Assert.True(book.Cancel(firstSellOrder.Id));
            var waitingSellOrder = Assert.Single(book.GetSellOrders());
            Assert.Equal(secondSellOrder.Id, waitingSellOrder.Order.Id);

        }

        [Fact]
        public void Cancel_ReturnsFalseWhenOrderIsNotWaiting()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            book.Submit(sellOrder);
            Assert.False(book.Cancel(Guid.NewGuid()));
            var waitingSellOrder = Assert.Single(book.GetSellOrders());
            Assert.Equal(sellOrder.Id, waitingSellOrder.Order.Id);
        }

        [Fact]
        public void Cancel_RemovesRemainingQuantityOfPartiallyFilledOrder()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(2, 100, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(2, trade.Quantity);
            var waitingSellOrder = Assert.Single(book.GetSellOrders());
            Assert.Equal(3, waitingSellOrder.RemainingQuantity);
            Assert.True(book.Cancel(sellOrder.Id));
            Assert.Empty(book.GetSellOrders());
        }
        [Fact]
        public void Cancel_RemovesWaitingBuyOrder()
        {
            var book = new OrderBook();
            var buyOrder = new Order(5, 100, OrderSide.Buy);
            book.Submit(buyOrder);
            Assert.True(book.Cancel(buyOrder.Id));
            Assert.Empty(book.GetBuyOrders());
        }

        [Fact]
        public void Submit_RecordsBuyAndSellOrderIdsInTrade()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(5, 100, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            var trade = Assert.Single(trades);
            Assert.Equal(buyOrder.Id, trade.BuyOrderId);
            Assert.Equal(sellOrder.Id, trade.SellOrderId);
        }

        [Fact]
        public void Replay_RestoresRemainingQuantityAndOrderId()
        {
            var book = new OrderBook();
            var sellOrder = new Order(5, 100, OrderSide.Sell);
            var buyOrder = new Order(2, 100, OrderSide.Buy);
            book.Submit(sellOrder);
            var trades = book.Submit(buyOrder);
            var waitingSellOrder = Assert.Single(book.GetSellOrders());
            var trade = Assert.Single(trades);
            Assert.Equal(buyOrder.Id, trade.BuyOrderId);
            Assert.Equal(sellOrder.Id, trade.SellOrderId);
            Assert.Equal(3, waitingSellOrder.RemainingQuantity);

            var restoredBook = new OrderBook();
            var restoredSell= new Order(sellOrder.Id,5, 100, OrderSide.Sell);
            var restoredBuy = new Order(buyOrder.Id, 2, 100, OrderSide.Buy);
            restoredBook.Submit(restoredSell);
            restoredBook.Submit(restoredBuy);
            var restoredWaitingSell = Assert.Single(restoredBook.GetSellOrders());
            Assert.Equal(sellOrder.Id, restoredWaitingSell.Order.Id);
            Assert.Equal(3, restoredWaitingSell.RemainingQuantity);
        }

        [Fact]
        public void Replay_AppliesCancellationAfterPartialFill()
        {
            var sellId = Guid.NewGuid();
            var buyId = Guid.NewGuid();

            OrderCommand[] beforeCancel =
            {
                      new SubmitOrderCommand(sellId, 5, 100, OrderSide.Sell),
                      new SubmitOrderCommand(buyId, 2, 100, OrderSide.Buy)
            };

            OrderCommand[] afterCancel =
            {
                  beforeCancel[0],
                  beforeCancel[1],
                  new CancelOrderCommand(sellId)
            };

            var bookBeforeCancel = OrderReplay.Replay(beforeCancel);
            var waitingSell = Assert.Single(bookBeforeCancel.GetSellOrders());
            Assert.Equal(sellId, waitingSell.Order.Id);
            Assert.Equal(3, waitingSell.RemainingQuantity);
            Assert.Empty(bookBeforeCancel.GetBuyOrders());

            var bookAfterCancel = OrderReplay.Replay(afterCancel);
            Assert.Empty(bookAfterCancel.GetSellOrders());
            Assert.Empty(bookAfterCancel.GetBuyOrders());
        }

        [Fact]
        public void GetSnapshot_ReturnsBestOrdersWithinLimit()
        {
            var book = new OrderBook();

            book.Submit(new Order(5, 99, OrderSide.Buy));
            book.Submit(new Order(5, 101, OrderSide.Buy));

            book.Submit(new Order(5, 105, OrderSide.Sell));
            book.Submit(new Order(5, 104, OrderSide.Sell));

            var snapshot = book.GetSnapshot(limit: 1);

            var buy = Assert.Single(snapshot.BuyOrders);
            var sell = Assert.Single(snapshot.SellOrders);

            Assert.Equal(101, buy.Order.LimitPrice);
            Assert.Equal(104, sell.Order.LimitPrice);

            // Görüntüyü sınırlamak gerçek defterden emir silmemeli.
            Assert.Equal(2, book.GetBuyOrders().Length);
            Assert.Equal(2, book.GetSellOrders().Length);
        }

        [Fact]
        public void GetSnapshot_PreservesArrivalOrderWhenPricesAreEqual()
        {
            var book = new OrderBook();

            var first = new Order(5, 100, OrderSide.Buy);
            var second = new Order(3, 100, OrderSide.Buy);

            book.Submit(first);
            book.Submit(second);

            var snapshot = book.GetSnapshot(limit: 2);

            Assert.Equal(2, snapshot.BuyOrders.Count);
            Assert.Same(first, snapshot.BuyOrders[0].Order);
            Assert.Same(second, snapshot.BuyOrders[1].Order);
        }

        [Fact]
        public void GetSnapshot_PreservesEarlierRemainingQuantity()
        {
            var book = new OrderBook();

            var sell = new Order(5, 100, OrderSide.Sell);
            book.Submit(sell);

            var before = book.GetSnapshot(limit: 10);

            book.Submit(new Order(2, 100, OrderSide.Buy));

            var after = book.GetSnapshot(limit: 10);

            var earlierSell = Assert.Single(before.SellOrders);
            var currentSell = Assert.Single(after.SellOrders);

            Assert.Equal(5, earlierSell.RemainingQuantity);
            Assert.Equal(3, currentSell.RemainingQuantity);

            Assert.Equal(sell.Id, earlierSell.Order.Id);
            Assert.Equal(sell.Id, currentSell.Order.Id);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(OrderBook.MaxSnapshotOrdersPerSide + 1)]
        public void GetSnapshot_RejectsInvalidLimit(int limit)
        {
            var book = new OrderBook();

            Assert.Throws<ArgumentOutOfRangeException>(
                () => book.GetSnapshot(limit));
        }

        [Theory]
        [InlineData(OrderSide.Buy)]
        [InlineData(OrderSide.Sell)]
        public void Submit_RejectsDuplicateWaitingIdWithoutChangingBook(
    OrderSide side)
        {
            var book = new OrderBook();

            var original = new Order(5, 100, side);
            book.Submit(original);

            var oppositeSide = side == OrderSide.Buy
                ? OrderSide.Sell
                : OrderSide.Buy;

            var duplicate = new Order(
                original.Id,
                2,
                100,
                oppositeSide);

            Assert.Throws<ArgumentException>(
                () => book.Submit(duplicate));

            var waitingOrders = side == OrderSide.Buy
                ? book.GetBuyOrders()
                : book.GetSellOrders();

            var oppositeOrders = side == OrderSide.Buy
                ? book.GetSellOrders()
                : book.GetBuyOrders();

            var waiting = Assert.Single(waitingOrders);

            Assert.Same(original, waiting.Order);
            Assert.Equal(5, waiting.RemainingQuantity);
            Assert.Empty(oppositeOrders);
        }

        [Theory]
        [InlineData(OrderSide.Buy)]
        [InlineData(OrderSide.Sell)]
        public void Cancel_RemovesIndexEntryAndAllowsOrderToBeAddedAgain(
    OrderSide side)
        {
            var book = new OrderBook();
            var order = new Order(5, 100, side);

            book.Submit(order);

            Assert.True(book.Cancel(order.Id));
            Assert.False(book.Cancel(order.Id));

            // Eski indeks kaydı kalmışsa yeniden ekleme hata verir.
            Assert.Empty(book.Submit(order));

            Assert.True(book.Cancel(order.Id));

            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());
        }

        [Theory]
        [InlineData(OrderSide.Buy)]
        [InlineData(OrderSide.Sell)]
        public void Submit_RemovesFullyFilledOrderFromIndex(
    OrderSide side)
        {
            var book = new OrderBook();

            var resting = new Order(5, 100, side);

            var oppositeSide = side == OrderSide.Buy
                ? OrderSide.Sell
                : OrderSide.Buy;

            var incoming = new Order(5, 100, oppositeSide);

            book.Submit(resting);

            var trade = Assert.Single(book.Submit(incoming));

            Assert.Equal(5, trade.Quantity);

            Assert.False(book.Cancel(resting.Id));
            Assert.False(book.Cancel(incoming.Id));

            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());

            // Tam gerçekleşen emrin eski indeks kaydı bulunmamalı.
            Assert.Empty(book.Submit(resting));

            var waitingOrders = side == OrderSide.Buy
                ? book.GetBuyOrders()
                : book.GetSellOrders();

            var waiting = Assert.Single(waitingOrders);

            Assert.Equal(resting.Id, waiting.Order.Id);
            Assert.Equal(5, waiting.RemainingQuantity);
        }

        [Theory]
        [InlineData(OrderSide.Buy)]
        [InlineData(OrderSide.Sell)]
        public void Cancel_FindsPartiallyFilledOrderThroughIndex(
    OrderSide side)
        {
            var book = new OrderBook();

            var resting = new Order(5, 100, side);

            var oppositeSide = side == OrderSide.Buy
                ? OrderSide.Sell
                : OrderSide.Buy;

            book.Submit(resting);

            var trade = Assert.Single(
                book.Submit(new Order(2, 100, oppositeSide)));

            Assert.Equal(2, trade.Quantity);

            var waitingOrders = side == OrderSide.Buy
                ? book.GetBuyOrders()
                : book.GetSellOrders();

            var waiting = Assert.Single(waitingOrders);

            Assert.Equal(resting.Id, waiting.Order.Id);
            Assert.Equal(3, waiting.RemainingQuantity);

            Assert.True(book.Cancel(resting.Id));
            Assert.False(book.Cancel(resting.Id));

            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());
        }

        [Theory]
        [InlineData(OrderSide.Sell, 100, 101)]
        [InlineData(OrderSide.Buy, 101, 100)]
        public void Cancel_LastOrderAtBestPriceAllowsMatchingNextLevel(
    OrderSide waitingSide,
    int bestPrice,
    int nextPrice)
        {
            var book = new OrderBook();

            var bestOrder = new Order(5, bestPrice, waitingSide);
            var nextOrder = new Order(5, nextPrice, waitingSide);

            book.Submit(bestOrder);
            book.Submit(nextOrder);

            Assert.True(book.Cancel(bestOrder.Id));

            var afterCancel = book.GetSnapshot(limit: 10);

            var waitingOrders = waitingSide == OrderSide.Sell
                ? afterCancel.SellOrders
                : afterCancel.BuyOrders;

            var waitingOrder = Assert.Single(waitingOrders);
            Assert.Equal(nextOrder.Id, waitingOrder.Order.Id);

            var incomingSide = waitingSide == OrderSide.Sell
                ? OrderSide.Buy
                : OrderSide.Sell;

            var incomingOrder = new Order(5, nextPrice, incomingSide);

            var trades = book.Submit(incomingOrder);

            var trade = Assert.Single(trades);

            Assert.Equal(nextPrice, trade.Price);
            Assert.Equal(5, trade.Quantity);

            Assert.Equal(
                waitingSide == OrderSide.Buy ? nextOrder.Id : incomingOrder.Id,
                trade.BuyOrderId);

            Assert.Equal(
                waitingSide == OrderSide.Sell ? nextOrder.Id : incomingOrder.Id,
                trade.SellOrderId);

            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());
        }

        [Theory]
        [InlineData(OrderSide.Sell, 100, 101)]
        [InlineData(OrderSide.Buy, 101, 100)]
        public void Submit_ContinuesToNextPriceLevelWhenBestLevelIsFilled(
    OrderSide waitingSide,
    int bestPrice,
    int nextPrice)
        {
            var book = new OrderBook();

            var bestOrder = new Order(2, bestPrice, waitingSide);
            var nextOrder = new Order(4, nextPrice, waitingSide);

            // Daha kötü fiyatı önce ekleyerek fiyat önceliğini de sınarız.
            book.Submit(nextOrder);
            book.Submit(bestOrder);

            var incomingSide = waitingSide == OrderSide.Sell
                ? OrderSide.Buy
                : OrderSide.Sell;

            var incomingOrder = new Order(5, nextPrice, incomingSide);

            var trades = book.Submit(incomingOrder);

            Assert.Collection(
                trades,
                first =>
                {
                    Assert.Equal(bestPrice, first.Price);
                    Assert.Equal(2, first.Quantity);
                },
                second =>
                {
                    Assert.Equal(nextPrice, second.Price);
                    Assert.Equal(3, second.Quantity);
                });

            var snapshot = book.GetSnapshot(limit: 10);

            var waitingOrders = waitingSide == OrderSide.Sell
                ? snapshot.SellOrders
                : snapshot.BuyOrders;

            var remainingOrder = Assert.Single(waitingOrders);

            Assert.Equal(nextOrder.Id, remainingOrder.Order.Id);
            Assert.Equal(1, remainingOrder.RemainingQuantity);

            var incomingSideOrders = waitingSide == OrderSide.Sell
                ? snapshot.BuyOrders
                : snapshot.SellOrders;

            Assert.Empty(incomingSideOrders);

            // Tamamen gerçekleşmiş emir artık iptal edilemez.
            Assert.False(book.Cancel(bestOrder.Id));
        }

        [Theory]
        [InlineData(OrderSide.Sell)]
        [InlineData(OrderSide.Buy)]
        public void Submit_PreservesFifoWhenPriceLevelIsRecreated(
    OrderSide waitingSide)
        {
            var book = new OrderBook();

            var originalOrder = new Order(2, 100, waitingSide);

            book.Submit(originalOrder);

            Assert.True(book.Cancel(originalOrder.Id));
            Assert.Empty(book.GetBuyOrders());
            Assert.Empty(book.GetSellOrders());

            var firstOrder = new Order(2, 100, waitingSide);
            var secondOrder = new Order(2, 100, waitingSide);

            book.Submit(firstOrder);
            book.Submit(secondOrder);

            var incomingSide = waitingSide == OrderSide.Sell
                ? OrderSide.Buy
                : OrderSide.Sell;

            var incomingOrder = new Order(2, 100, incomingSide);

            var trades = book.Submit(incomingOrder);

            var trade = Assert.Single(trades);

            Assert.Equal(100, trade.Price);
            Assert.Equal(2, trade.Quantity);

            var matchedWaitingOrderId = waitingSide == OrderSide.Sell
                ? trade.SellOrderId
                : trade.BuyOrderId;

            Assert.Equal(firstOrder.Id, matchedWaitingOrderId);

            var snapshot = book.GetSnapshot(limit: 10);

            var waitingOrders = waitingSide == OrderSide.Sell
                ? snapshot.SellOrders
                : snapshot.BuyOrders;

            var remainingOrder = Assert.Single(waitingOrders);

            Assert.Equal(secondOrder.Id, remainingOrder.Order.Id);
            Assert.Equal(2, remainingOrder.RemainingQuantity);

            var incomingSideOrders = waitingSide == OrderSide.Sell
                ? snapshot.BuyOrders
                : snapshot.SellOrders;

            Assert.Empty(incomingSideOrders);
        }
    }
}
