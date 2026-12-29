# Waiter orders

Orders taken on a phone and received by the server exactly once. Order states, the kitchen screen and tables are not implemented yet: a received order is only listed back to the waiter, and it does not touch stock, sales or cash.

## Page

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

## Server

`Data/OrderEndpoints.cs`: `GET /api/orders/menu`, `GET /api/orders` (latest 30 of the user) and `POST /api/orders`, which requires the `X-GastroApp-Request` header.

`OrderService.SubmitAsync` looks for the order before validating it, so a retry succeeds even if the catalog changed in between. The unique index `IX_Orders_BusinessId_ClientOrderId` settles simultaneous deliveries, and `PayloadHash` rejects a different order with the same id. Prices always come from the server catalog. `TakenAtUtc` is calculated from the age that the phone reports, not from its clock.

An order with a paused product or an option that no longer exists is rejected, unless the kitchen was already told: then it is stored with a `ReviewReason`, because it was probably served and has to reach the bill.

`Orders` and `OrderLines` are not part of the in-memory workspace. Resetting the business data deletes them.
