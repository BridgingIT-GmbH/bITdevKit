---
created: 2026-12-08
status: planned
---

# OrderFiesta Purchasing Backoffice

## Problem statement

Purchasing staff need to see which orders are awaiting approval, which deliveries are still outstanding, and how each order reached its current state. OrderFiesta gives developers a runnable DevKit example that follows those decisions from terminal input through domain rules to persistence.

## Solution

Create OrderFiesta in `examples/OrderFiesta` as a .NET 10 backoffice with a 5250-inspired Terminal.Gui workspace. **Ordering** is the first operational module. It provides the order register, approval queue, receiving queue, and order history. **Inventory** appears in the module menu as a placeholder for stock and replenishment. Automated workflow tests verify the complete order lifecycle in both storage modes.

The default workspace uses the DevKit in-memory repository. `--sqlite` uses a local database so orders can be reopened in a later session. Both modes use the same domain model, application workflow, and repository contract.

## Prerequisite

Implement OrderFiesta after the [Domain Modeling Hardening specification](spec-domain-modeling-hardening.md) is complete. Use its qualified smart-enumeration and value-object APIs and the purchase-order model described in the Domain Model guide. The app supplies the interactive workspace and persistence composition for that model.

## User stories

1. As a developer learning DevKit, I want to launch the workspace without configuring any services, so that I can explore a purchase order immediately.
2. As an operator, I want an order list with a reference, supplier, status, line count, and quoted total, so that I can identify the order I need.
3. As an operator, I want to search by supplier or order reference and filter by status, so that I can find orders at the right stage.
4. As an operator, I want to create a draft for a supplier, so that I can assemble the order in stages.
5. As an operator, I want to open an order and inspect its items, quantities, unit prices, and total, so that I can check the order before submitting it.
6. As an operator, I want to add, edit, or remove multiple draft lines before saving, so that I can review the replacement as a whole.
7. As an operator, I want to cancel staged edits or correct a rejected replacement, so that the saved lines stay intact until I save valid edits.
8. As an operator, I want to preview a EUR quote and confirm submission, so that I understand the amount and resulting status before committing.
9. As an operator, I want a useful explanation when an empty order, an ineligible supplier, or a missing price blocks submission, so that I know what needs attention.
10. As a purchasing reviewer, I want a queue of submitted orders and a way to approve or reject each one, so that purchasing decisions are recorded.
11. As a buyer, I want to revise a rejected order or cancel an unreceived one with a reason, so that I can resolve exceptions and keep their history.
12. As a receiving clerk, I want to see ordered, received, and outstanding quantities per line, so that I can post partial deliveries accurately.
13. As a receiving clerk, I want repeat delivery references and receipts above the outstanding quantity rejected, so that posted quantities reflect the deliveries received.
14. As an operator, I want a timeline of submission, approval, rejection, revision, receipt, and cancellation activity, so that I can explain a status after reopening SQLite.
15. As a developer learning DevKit, I want to reload an order through a fresh EF Core context, so that I can see typed IDs, quantities, receipts, and smart status round-trip.
16. As a developer or test runner, I want automated checks for the same application workflow, so that I can reproduce its results and verify invalid input from a build.
17. As an operator, I want a module menu and a consistent set of screen keys, so that I can move between modules without losing my place.
18. As a developer, I want Ordering and Inventory to register their own features, so that stock and replenishment can evolve independently of ordering.

## Implementation decisions

### Modules and host

Use a single executable project at `examples/OrderFiesta/OrderFiesta.csproj`. Group each module's
code by layer under `Modules` and use matching namespaces.

```text
examples/OrderFiesta/
├── OrderFiesta.csproj
├── Program.cs
└── Modules/
    ├── Ordering/
    │   ├── Application/
    │   ├── Domain/
    │   ├── Presentation/
    │   └── Infrastructure/
    └── Inventory/
        ├── Application/
        ├── Domain/
        ├── Presentation/
        └── Infrastructure/
```

- The host owns launch options, dependency injection, the Terminal.Gui event loop, and the module menu. It composes both modules explicitly and opens Ordering by default.
- Ordering puts purchase-order rules in `Domain`, workflows in `Application`, repository registration and the SQLite context in `Infrastructure`, and terminal screens in `Presentation`. Inventory contributes its module entry and landing screen. Its other layers are reserved for stock and replenishment.
- Keep dependencies pointing inward within each module. Module folders and namespaces define the boundaries inside the shared assembly. [Modular monolith architecture](../adr/0003-modular-monolith-architecture.md)
- The DevKit `IModule` lifecycle includes ASP.NET Core pipeline hooks. The terminal host composes its modules through their service registrations. [DevKit module contract](../../src/Common.Modules/IModule.cs)

### Terminal experience

- Use Terminal.Gui 2.6.0 for the full-screen workspace. Center an 80×24 working canvas in larger terminals. In smaller terminals show a resize message, keep the exit key available, and preserve the current screen state for restoration. Use a black canvas, green data, light headings, muted blue help text, and a visible focus marker. Keep data legible in monochrome. [Terminal.Gui keyboard handling](https://tui-cs.github.io/Terminal.Gui/docs/keyboard.html) · [Terminal.Gui StatusBar](https://tui-cs.github.io/Terminal.Gui/api/Terminal.Gui.Views.StatusBar.html)
- Ordering opens on **Orders**, with shortcuts to **Approvals** and **Receiving**. Show storage mode, active search, status filter, and a table with reference, supplier, status, and quote. **Approvals** lists Submitted orders. **Receiving** lists Approved and Partially received orders with outstanding quantities. An empty order register offers **New purchase order** as its first action.
- The order register has a visible focused row. With the table focused, Enter opens that order. The `5=View` row option also opens a single order when submitted. In a search or edit field, Enter applies the active form. Tab and Shift+Tab move between fields. The footer shows available actions, including `F3=Back/Exit`, `F4=Modules`, `F5=Refresh`, `F6=New`, and `F12=Cancel`, where applicable. Keep focus and selection tied to typed IDs. Returning from Inventory restores Ordering's current view and filter.
- The detail screen keeps reference, supplier, status, and quote in a persistent header. Show one work area at a time for **Lines**, **Receipts**, and **Activity**, exposed as `F7`, `F8`, and `F9` respectively. Default to Lines and show ordered, received, and outstanding quantities per line. Present actions that apply to the current state.
- A draft editor stages edits until **Save lines**. Saving passes the complete set through `ReplaceLines` once. A failed save keeps the staged input and shows the correction. Back or module navigation with unsaved edits offers **Save**, **Discard**, and **Stay**. `F12=Cancel` asks for confirmation before discarding edits. Require a separate confirmation to submit the order.
- Reviewers confirm approval or enter a reason to reject. Buyers can reopen a rejection for revision or enter a reason to cancel an eligible order. The receipt form stages per-line quantities under a supplier delivery reference and shows the remaining quantities before posting. Successful actions return to the refreshed detail view. Failed actions show a correction message and keep the entered values available.
- The fictional supplier catalog includes an eligible supplier and a pending supplier. Choose a supplier at creation. Each line has a product code, positive quantity, and optional EUR unit price. Show an unpriced state for an incomplete quote and render user-entered data as plain text. Approval and receiving act as work queues for the same local operator.

### Order lifecycle

Keep the original `Draft` and `Submitted` IDs. Assign stable IDs to the remaining statuses.

| Action | From | To | Rule |
|---|---|---|---|
| Create | New | Draft `1` | Assign an order ID and select a supplier. |
| Edit lines | Draft `1` | Draft `1` | Validate the entire replacement before saving. |
| Submit | Draft `1` | Submitted `2` | Require at least one line, a complete quote, and an eligible supplier. |
| Approve | Submitted `2` | Approved `3` | Confirm the internal purchasing decision. |
| Reject | Submitted `2` | Rejected `4` | Capture the rejection reason. |
| Revise | Rejected `4` | Draft `1` | Reopen for editing and retain the prior decision in history. |
| Post receipt | Approved `3` or Partially received `5` | Partially received `5` or Received `6` | Require a unique delivery reference and one or more distinct order lines with positive quantities within each line's outstanding balance. Move to Received when all balances reach zero. |
| Cancel | Draft `1`, Submitted `2`, Approved `3`, or Rejected `4` | Cancelled `7` | Require a reason and zero posted receipts. |

### Domain and persistence

- `PurchaseOrder.Create` constructs a Draft aggregate from a nonempty `PurchaseOrderId`. `PurchaseOrderLine` has its own typed ID and belongs to the order. The line references a catalog item by its stable `CatalogItemId`. `CatalogItem.Sku` is a separate validated and normalized stock-keeping code; changing it preserves order and inventory references. The root validates the complete replacement before changing the lines and raises `PurchaseOrderLinesReplaced` after a successful change. `OrderedQuantity.Create` accepts positive integers and uses `ComparableSingleValueObject<int>` for ordering.
- Use `PurchaseOrderStatus` for lifecycle state, `TryFromValue` for status input, and specifications for the order register and queues.
- `PurchaseOrderPricing.Quote` computes `Money` from line quantities and the supplied prices. The application workflow loads the order, applies the supplier approval policy, handles quote failures, invokes `Submit`, and saves through `IGenericRepository<PurchaseOrder>`. The aggregate rejects empty or non-draft submissions and raises `PurchaseOrderSubmitted` once on success.
- The aggregate owns posted receipts and validates every entry in a `NonEmptyList<ReceiptLine>` before applying the receipt. Treat delivery references as case-insensitive after trimming and require uniqueness within the order. Derive received and outstanding quantities from posted receipts and ordered lines. A rejected or repeated delivery leaves receipts, quantities, status, activity, and pending events intact. Record a meaningful domain event for each successful lifecycle action.
- Store activity entries with the order, including action, time, and the reason or delivery reference where applicable. Save each successful action and its activity in one repository write. The SQLite provider stores typed IDs, quantities, decimal prices, status IDs, lines, receipts, and activity. Reload through a fresh EF Core context. Pending domain events belong to the live aggregate, with event publication covered separately in the Domain Model guide.

### Run modes

- Bind process arguments with DevKit's `ConsoleCommandBinder.TryBind` and a launch command that declares its properties with `ConsoleCommandOption`. Keep quoted status values and database paths as single tokens. Normalize bare `--sqlite` to an empty option value for the default file. Reject unknown options and extra positional arguments at the launch boundary because the binder permits them. Finish validation before opening a database or initializing Terminal.Gui. The binder comes from DevKit Presentation and brings Spectre.Console transitively. Terminal.Gui owns interactive rendering and the host writes plain-text help and errors. [DevKit console command binder](../../src/Presentation/ConsoleCommands/ConsoleCommandBinder.cs)
- With no flags, open an empty in-memory workspace. Make its session-only lifetime visible in the header.
- `--sqlite` opens the local persistent workspace. Use the user's local application data directory for the default database. Accept `--sqlite <database-file>` for an explicit workspace database so the example can be tested with isolated data. Show which database the workspace opened.
- `--status <value>` sets the initial order filter. An unknown value prints `Unknown order status '<value>'.` and exits with code `2` before querying. `--help` describes the options. Print help and errors as plain text. If input is redirected for an interactive launch, explain that the workspace requires a terminal and point to `--help`.

## Testing decisions

- Include the app and its test project in the solution. Document `dotnet run --project examples/OrderFiesta` and the `-- --sqlite` variant in the example README.
- Verify public application workflows through order commands and queries in automated tests. Use in-memory storage and a disposable SQLite database. Check the `25.00 EUR` quote, approval queue, two one-unit receipts, and reload in Received status. Assert persisted state, domain events, and failed operations.
- Use a pseudo-terminal at 80×24 to create, edit, quote, and submit a draft. Open it in **Approvals**, then post partial and final deliveries from **Receiving**. Verify single-row `5=View`, Tab traversal, function keys, focus, detail work areas, and monochrome rendering. Check Save, Discard, and Stay on navigation with staged edits, including a failed Save. Resize down and back up with a staged draft and verify recovery to its original screen and input. Confirm that quitting restores the terminal session.
- Open Inventory from the module menu and return to Ordering. Verify both modules appear once, Inventory presents a placeholder, and the original Ordering view and filter are retained.
- Verify atomic replacement and the submission rejection cases. Check rejection with a reason, revision, and cancellation allowed only before receipt. Confirm that approval removes the order from the approval queue and final receipt removes it from receiving.
- Post one unit against an approved two-unit order and verify one unit remains. Reject a duplicate delivery reference and an unknown line ID. Post the final unit and verify `Received`. On a separate approved order with two lines, reject a receipt whose first quantity fits but whose second exceeds the balance. Verify every rejection preserves existing receipts, status, activity, and events.
- Verify the launch command binds standalone `--sqlite`, `--sqlite <database-file>` with spaces, and a quoted `--status` such as `Partially received`. Check help, unknown options, missing values, and unknown status with redirected input. Check errors and help before terminal initialization. Reopen a named SQLite workspace in a second process and verify the order, lines, receipts, and activity in a fresh context.

## Out of scope

Sales orders, payments, Inventory stock and replenishment workflows, returns or receipt reversals, supplier integrations, role-based access, multi-step approval routing, and a web or desktop GUI.

## Further notes

Add a model reference to the app README with source links for the aggregate, child entities, typed IDs, quantities, statuses, pricing, events, and persistence mapping. Keep it aligned with the [Domain Model guide](../features-domain.md) and its self-contained examples.
