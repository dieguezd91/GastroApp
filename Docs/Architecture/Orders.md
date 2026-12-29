# Orders

Orders taken on a phone, received by the server exactly once, prepared from the kitchen screen and served by the waiter. Every order of the dining room ends in the account of its table, which the cashier charges. Sales of the point of sale can also be sent to the kitchen.

## Waiter page

`/waiter` (`Pages/Waiter.cshtml`, `wwwroot/js/waiter.js`, `wwwroot/js/order-queue.js`) is a plain Razor page, not a Blazor component, because a Blazor Server circuit stops responding when the connection drops. It is not a PWA: with the page open the waiter can keep taking orders during an outage, but reloading or opening it needs the server.

- It needs PostgreSQL, the `SalonAndProduction` module and `Permission.TakeTableOrders`. Users who can take orders but not sell are sent there from `/`.
- **Cambiar** switches the waiter with a PIN through `/api/auth/pin-switch`; it needs a connection. The draft of each waiter is kept separately.

## Orders that were not sent

Each order gets its `clientOrderId` when it is confirmed and is stored under its own `localStorage` key before the first attempt. It leaves the phone only when the server confirms it or the waiter discards it. The page retries every 10 seconds, and when the connection or the page returns.

- Network errors, timeouts, 5xx and answers that are not JSON keep the order waiting.
- `422` marks it as rejected; the waiter corrects it, which creates a new order, or discards it.
- `401` stops sending until somebody signs in again. An order taken by one waiter and delivered in the session of another keeps its author (`TakenBy`, `SentBy`) and its branch.
- After 2 minutes without being delivered it is not sent until the waiter answers whether the kitchen was already told (`KitchenAlreadyTold`), so that it is not prepared twice.

The browser can delete `localStorage`; the page always shows how many orders are waiting.

## Kitchen screen

`/kitchen` (`Pages/Kitchen.cshtml`, `wwwroot/js/kitchen.js`) needs `Permission.OperateKitchen`; users who only have that are sent there from `/`. It asks the server every 3 seconds instead of keeping a connection open, so a screen that nobody touches recovers by itself after an outage. While it cannot reach the server it says that new orders are not arriving. It shows no prices.

- **Areas.** `BusinessOperationalSettings.PreparationAreas` lists them and `ProductCategory.PreparationArea` picks one; null means the first. `SkipsPreparation` leaves a category out of the kitchen. The area is copied to the order line, so later changes do not move an order. Each screen remembers the area it shows.
- **States.** Each area moves its own lines: `Received`, `InPreparation`, `Ready`. `Order.Status` is calculated from them, `DeliveredAtUtc` and `CancelledAtUtc`; it is never stored. The waiter sees **Listo** when every area finished, and the phone vibrates.
- **Cancelling.** The waiter can cancel until the kitchen starts; after that it needs `Permission.CancelOrRefundSale`. A cancelled order stays on the kitchen screen until somebody presses **Enterado**.
- An order with `KitchenAlreadyTold` is not shown, so that it is not prepared twice.
- **Number.** Starts at 1 every business day and branch. A unique index keeps two simultaneous orders apart; the second one tries the next number.
- Orders leave both screens 12 hours after they were received, even if nobody closed them.

## Printed tickets

**Imprimir comandas** on the kitchen screen prints each new ticket and each cancellation once on the printer of that device (`wwwroot/js/kitchen-print.js`), for the area it shows, with the paper width of the business settings. What was already on the screen when it is turned on is not printed. The browser shows its print dialog for every ticket unless it is started with `--kiosk-printing`, and it cannot tell whether the paper came out, so the screen stays as the reference.

## Tables and accounts

`BusinessOperationalSettings.DiningSectors` lists the tables; they are only names. An account (`TableAccount`) is identified by its name, so a table and a reference written by the waiter work the same way, and two open accounts never share a name (unique index). `AccountService` owns them.

- **Rounds.** An order joins the open account with its name or opens one. The phone also sends the account it saw. If that one was closed in the meantime, the order is stored without account and `/salon` asks the cashier to assign it, because other people may be at the table now.
- **What is owed** is never stored. `Sale.AccountId` and `SaleItem.OrderLineId` link the sales, and the unpaid units are what the sales that were not cancelled do not cover. Cancelling a sale therefore leaves its lines unpaid again, even if the table was already closed.
- **Charging.** `/salon` (`Permission.SellPos`) builds the sale from the stored orders, at the price they were ordered. `SaleService.AddForAccount` checks the unpaid units under the workspace lock, so two registers cannot charge the same line.
- **Closing** is explicit and needs everything paid. The waiter can do it from the phone.
- `DataStorageService.AccountsGate` runs one change at a time over accounts and their orders. Like the rest of the workspace, it assumes a single server instance.

## Stock

The ingredients of an order leave the stock when it is received, not when it is charged; the sale of an account does not touch the stock, and neither does cancelling or refunding it. `SaleService.SettleOrderStock` compares the order with the movements of its lines (`StockMovement.OrderLineId`), so repeating it changes nothing.

- A new order without enough stock is rejected. One the kitchen was already told about is accepted, and the stock may become negative.
- Cancelling returns the ingredients. If the kitchen had started, the same quantity is recorded as waste.
- `Order.StockSettledAtUtc` is null while it is pending. If the server stops between storing the order and moving the stock, the next screen that reads the orders completes it.

## Counter sales

With `BusinessOperationalSettings.SendSalesToKitchen`, `OrderService.SendSaleAsync` creates a `Counter` order for every sale with something to prepare. The number is shown on the receipt and printed on the ticket.

- It runs after the sale is stored, so a failure never affects the charge. The receipt shows it and offers to retry; `ClientOrderId` is the operation id of the sale, so retrying never duplicates. If the server stops between both steps, the order is only sent when the receipt is opened again.
- An order from a sale is cancelled by cancelling the sale. `DropCancelledSalesAsync` checks it every time the orders are read, so no notice can be lost.

## Active orders

`/orders` (`Pages/Orders.razor`) lists what was not served yet from every channel, ready first. It needs `Permission.SellPos`. The cashier hands over counter orders; closing or cancelling the orders of the waiters needs `Permission.CancelOrRefundSale`.

## Server

`Data/OrderEndpoints.cs`: `GET /api/orders/menu`, `GET /api/orders` (latest 30 of the user) and `POST /api/orders`, which requires the `X-GastroApp-Request` header.

`OrderService.SubmitAsync` looks for the order before validating it, so a retry succeeds even if the catalog changed in between. The unique index `IX_Orders_BusinessId_ClientOrderId` settles simultaneous deliveries, and `PayloadHash` rejects a different order with the same id. Prices always come from the server catalog. `TakenAtUtc` is calculated from the age that the phone reports, not from its clock.

An order with a paused product or an option that no longer exists is rejected, unless the kitchen was already told: then it is stored with a `ReviewReason`, because it was probably served and has to reach the bill.

`TableAccounts`, `Orders` and `OrderLines` are not part of the in-memory workspace. Resetting the business data deletes them.
