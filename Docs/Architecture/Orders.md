# Orders

Orders taken on a phone, received by the server exactly once, prepared from the kitchen screen and served by the waiter. Every order of the dining room ends in the account of its table, which the cashier charges. Sales of the point of sale can also be sent to the kitchen.

## Waiter page

`/waiter` (`Pages/Waiter.cshtml`, `wwwroot/js/waiter.js`, `wwwroot/js/order-queue.js`) is a plain Razor page, not a Blazor component, because a Blazor Server circuit stops responding when the connection drops. It is not a PWA: with the page open the waiter can keep taking orders during an outage, but reloading or opening it needs the server.

- It needs PostgreSQL, the `SalonAndProduction` module and `Permission.TakeTableOrders`. Users who can take orders but not sell are sent there from `/`.
- Once a table is chosen the tables fold, to leave room for the products. After sending, the page stays ready for the next order and says whether the last one was sent or is waiting for the connection.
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
- **Removing products.** `OrderService.RemoveUnitsAsync` takes units out of a sent order with a reason, under the same rule: the waiter who took it until the kitchen starts, and afterwards somebody with `Permission.CancelOrRefundSale` or their PIN. `OrderLine.Quantity` keeps what was sent and `RemovedQuantity` what was taken out. The ticket shows **QUITAR** until somebody presses **Enterado**; if more is removed meanwhile, that confirmation is refused. Adding products is always a new round.
- An order with `KitchenAlreadyTold` is not shown, so that it is not prepared twice.
- **Number.** Starts at 1 every business day and branch. A unique index keeps two simultaneous orders apart; the second one tries the next number.
- Orders leave both screens 12 hours after they were received, even if nobody closed them.

## Printed tickets

**Imprimir comandas** on the kitchen screen prints each new ticket, each removal and each cancellation once on the printer of that device (`wwwroot/js/kitchen-print.js`), for the area it shows, with the paper width of the business settings. A ticket another screen already started is printed too. What was already on the screen when it is turned on is not printed. The browser shows its print dialog for every ticket unless it is started with `--kiosk-printing`, and it cannot tell whether the paper came out, so the screen stays as the reference.

## Tables and accounts

`BusinessOperationalSettings.DiningSectors` lists the tables; they are only names. An account (`TableAccount`) is identified by its name, so a table and a reference written by the waiter work the same way, and two open accounts never share a name (unique index). `AccountService` owns them.

- **Rounds.** An order joins the open account with its name or opens one. The phone also sends the account it saw. If that one was closed in the meantime, the order is stored without account and `/salon` asks the cashier to assign it, because other people may be at the table now.
- **What is owed** is never stored. `Sale.AccountId` and `SaleItem.OrderLineId` link the sales, and the unpaid units are what the sales that were not cancelled do not cover. Cancelling a sale therefore leaves its lines unpaid again, even if the table was already closed.
- **Charging.** `/salon` (`Permission.SellPos`) builds the sale from the stored orders, at the price they were ordered. `SaleService.AddForAccount` checks the unpaid units under the workspace lock, so two registers cannot charge the same line.
- **Splitting by product.** `AccountService.PrepareCharge` takes the units one person pays, and each person gets their own sale.
- **Equal parts and partial payments.** `AccountPayment` is money received before charging the account. Cash enters the register at once (`CashMovementType.AccountPayment`); the sale that charges the rest takes every pending payment as its own. Meanwhile the account cannot be split by product. Each payment counts in the register that received it, even if another one charges the rest. Voiding one needs `Permission.CancelOrRefundSale` or a PIN.
- **Discounts** are stored with the account (`AccountService.SetDiscountAsync`) and apply to everything it still owes, including later rounds, until somebody changes them. `AccountView.Due` already includes them. Splitting by product, a percentage is the same for everybody and a fixed amount is shared in proportion. `TableAccount.DiscountValue` of a fixed amount includes what the sales that were not cancelled already took, so cancelling one gives its part back. A discount over the limit of the cashier asks for the PIN when it is entered, and `DiscountAuthorizedByUserId` avoids asking again in each payment. A charge prepared with another discount is refused.
- **Tips** are recorded on card and transfer payments (`SalePayment.TipAmount`), apart from the total of the sale and its invoice. `/salon` adds up what the business owes each waiter today. A cash tip does not go through the register and is not recorded.
- **Moving.** `AccountService.MoveAsync` renames the account and its orders. The new table must be free; joining two accounts is not supported.
- **Closing** is explicit and needs everything paid. The receipt of the sale that finishes paying offers **Cerrar mesa** or **Dejarla abierta**, and the waiter can do it from the phone.
- **Names.** Tables are usually stored as a number; `TableAccount.DisplayName` (`tableName` in `order-ui.js`) shows them as "Mesa 3".
- **Loading from the dining room.** Users with `Permission.TakeTableOrders` can touch a free table, or **Agregar productos** in an account, to open `/waiter?mesa=` with it chosen. An unsent draft of another table is never changed.
- `DataStorageService.AccountsGate` runs one change at a time over accounts and their orders. Like the rest of the workspace, it assumes a single server instance.

## Pickup and delivery

`/takeaway` (`Pages/Takeaway.razor`, `Permission.SellPos`) loads orders by phone or to take away. Each one is a `TableAccount` with `Channel` `Pickup` or `Delivery`, so charging, partial payments, tips, discounts, removing products and cancelling work as in the dining room. The dining room never shows them.

- **Loading.** `TakeawayService.SubmitAsync` stores the order and its account in one transaction. Confirming again with the same `ClientOrderId` stores it once, and a different content is refused. `NameKey` is that identifier, because two customers can have the same name.
- **Customers.** `Customer` belongs to the whole business and is identified by the last 10 digits of the phone. Loading an order updates it; a pickup keeps the address it had. The account copies the address, so later changes do not alter an order.
- **Fee.** `BusinessOperationalSettings.DeliveryZones` sets it. It is an order line without product (`TakeawayService.FeeName`), so it reaches the sale, the receipt and the invoice without being prepared or using stock.
- **Couriers** are only names (`BusinessOperationalSettings.Couriers`). While an order is out, the kitchen does not show it and the page adds up what each courier has to bring back. Card tips go to the courier.
- **Handing over** needs it paid; it delivers the orders and closes the account. An account whose orders were all cancelled closes itself the next time the list is read, unless it has partial payments to give back.
- **Orders for another day.** `Order.PromisedAtUtc` is when the customer wants it and `Order.ReleaseAtUtc` when the kitchen gets it: at the start of that business day, of the day before, or at once (`KitchenNotice`). Until then the kitchen and `/orders` do not show it, its stock does not leave, and it cannot be sent or handed over. Its number belongs to the day of the release. A deposit is a partial payment. Nothing runs at the release time: the queries compare it with the clock, and the first read after it applies the stock.
- **Correcting.** The phone, the address and the time of a sent order can be corrected (`TakeawayService.CorrectAsync`). Bringing an order forward sends it to the kitchen with a new number. One the kitchen already has cannot go to another day.
- **Adding products.** `TakeawayService.AddProductsAsync` stores what was added as another order of the same account, so the kitchen gets a ticket with only that. The ticket, its print and `/orders` show the number of the first order (`Order.AddedToNumber`, calculated when they are read). It does not pay the delivery again, and it goes with the time of the first order: if the kitchen does not have that one yet, it receives both together. What was already paid stays paid and only the addition is owed. It is refused once the courier left. Correcting the time or cancelling from `/takeaway` applies to all the orders of the account; `/orders` can cancel an addition, but not the first order while it has additions.
- **Customers page.** `/customers` (`CustomerService`) searches by name, phone or address and shows the last 50 orders of a customer in any branch.

## Stock

The ingredients of an order leave the stock when it is received, not when it is charged; the sale of an account does not touch the stock, and neither does cancelling or refunding it. `SaleService.SettleOrderStock` compares the order with the movements of its lines (`StockMovement.OrderLineId`), so repeating it changes nothing.

- A new order without enough stock is rejected. One the kitchen was already told about is accepted, and the stock may become negative. The same happens if a counter sale takes the last units in the instant between accepting the order and moving its stock: no sale waits for the database write of an order.
- Cancelling, or removing products, returns their ingredients. If the kitchen had started, or the order was already served, the same quantity is recorded as waste.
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

`TableAccounts`, `Orders`, `OrderLines` and `Customers` are not part of the in-memory workspace. Resetting the business data deletes them.
