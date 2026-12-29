# Reports and expenses

`/reports` answers what was sold, what it cost and what was left, over any period of up to a year. `ManagementReportService` derives everything from the workspace on each request; nothing is stored. It needs `ViewReports`.

## What each figure means

- **Net** is what was collected after discounts, minus the refunds *made in the period*, whatever the day of the sale. Cancelled sales are told apart. The discount of a sale is spread over its lines.
- **Days** are business days (`BusinessDayStartHour`), like the daily summary.
- **IVA** is subtracted only for a Responsable Inscripto, whose costs are stored without it.
- **Cost** is `SaleItem.UnitCost`, captured at checkout from the recipe (or the cost written by hand), so a later invoice does not change an old margin. Lines older than that field use today's cost, and the page says so. A line whose cost is unknown counts as zero and its amount is shown apart, because the margin is overstated.
- A refunded product that returned to the stock stops costing; one that went to the bin does not.
- **Commissions** use today's rules of the business settings, percentage plus a fixed amount, over the payment with its tip and over the sale of the channel. They are not assumed to come back with a refund.
- **Waste** values the waste movements at the last known cost, plus what was lost in production.
- **Result** is the margin minus the waste and the expenses.

`Sale.Channel` is the channel of the account it charges, or the counter. A sale paid in two ways gives each method its part of the cost, and the commissions of a sale are spread over its products by what each brought, so every grouping adds up to the total.

The menu section compares each product with the period: popular from 70% of the average units, and profitable when a unit leaves at least what the average unit leaves.

The spreadsheet has one line per product sold or refunded, with a semicolon and a decimal comma. Texts that a spreadsheet would run as a formula are escaped.

## Expenses

`/expenses` records what is not a purchase of ingredients, with a day, a category and an amount. It lives only in PostgreSQL (`Expense`), and a repeated save with the same operation stores it once. Removing one keeps the record. An expense does not move the cash register: the page reminds to register the withdrawal.

## Notices and the daily close

`ManagementNoticeService` derives what the owner should look at. The home page of who has `ViewReports` lists it before the stock and cost alerts, and refreshes every minute:

- **Late orders:** past their promised time, or without one and older than `LateOrderMinutes` (30 by default, in the business settings).
- **Cash:** registers closed in the day with a difference, and registers still open from an earlier day.
- **Cancellations:** at least 3 made in the day and more than twice the daily average of the previous 28 days, counting only days with sales. It tells who made them.
- **Discounts:** at least 5% of the gross and more than twice the percentage of those 28 days.

`/summary` writes the close of any day as a text to send by WhatsApp or copy. Nothing is sent automatically: the application has no email or messaging provider.
