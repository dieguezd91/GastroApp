# Public menu

`/carta/{code}` is the menu that the customers open with a QR code. It has no login and no Blazor circuit, and it can only be read.

- `Branch.PublicMenuCode` is its address: random, unique, and null while the menu is not published. `/settings/menu` (`ManageFiscalSettings`) publishes it, shows the QR and stops publishing it. Publishing again gives another address, so printed codes stop working for good; the page warns before.
- `PublicMenuService.FindAsync` answers nothing for an unknown address, an inactive branch or a business without an active plan. The page then returns 404, or 503 when the database fails.
- It shows the active products that are not `HiddenFromMenu`, by category, with their current price, `Description` and active options. A product that the point of sale would reject for lack of stock (one unit) says «No disponible por ahora». `PublicMenu` carries no costs, stock figures or identifiers.
- Browsers may keep the page for 30 seconds, so a change of price or stock can take that long to show.

Ordering, paying or asking for the bill from the menu are out of scope.
