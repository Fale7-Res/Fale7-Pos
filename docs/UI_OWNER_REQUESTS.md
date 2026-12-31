# Owner UI and feature requests

## Cashier shift handover clarification — 2026-11-09

Owner request: Ahmed finishes his own shift, enters the physically counted cash blind, then sees the server's expected amount and difference, completes the normal close/handover, and the next cashier signs in with their own PIN and opens their own shift with the cash actually received. Normal shift opening needs no manager approval. Only one shift may be open at a time. Never force-close another cashier's shift, invent a count/handover or expose expected cash before counting. Existing discrepancy approvals are unchanged.

The reported obstruction is the separate business-day prerequisite: the cashier currently has to switch to a manager account to open the accounting day, then switch back. The requested startup experience must avoid this account roundtrip while retaining valid accounting-day association. Changing cashiers must not close or recreate the business day. Cashier permissions must not be broadened to management close/reopen operations.

### Current source findings and verification

- OpenShiftHandler already accepts shifts_open_own or shifts_manage, has no manager-approval parameter, and rejects an existing open shift; the database's filtered unique index is the concurrency backstop.
- CashierViewModel.ShiftClose already separates blind count, PrepareShiftClose preview and confirmed close, then displays the statement. Close approval for a discrepancy remains a separate policy.
- OpenShiftHandler currently calls BusinessDayGate.RequireOpenAsync; OpenBusinessDayHandler separately requires business_day_open. The default cashier lacks that permission. This is the source-supported reason for the manager login roundtrip, not a missing permission to open their own shift.
- Fresh capability probe on 2026-11-09: one existing SQL test failed in FalahApiFactory.CreateDatabase at connection.Open, BEFORE database creation or any business assertion. Message: The instance of SQL Server you attempted to connect to requires encryption but this machine does not support it. This execution identity is desktop-lokrnd1\codexsandboxoffline. It is an environment blocker, not a demonstrated product test failure.
- The existing compiled Domain ShiftTests and AuthorizationTests passed 29/29. These establish only the covered pure rules, not this complete SQL/native handover flow. No new financial implementation or production access was performed.
- Evidence: artifacts/codex-shift-workflow-20261109/sql-preflight.log and sql-preflight.trx; existing-shift-rules.log and existing-shift-rules.trx.

### Concrete implementation target for a SQL-capable continuation

Review a narrowly scoped create-or-reuse accounting-day path inside authorized shift opening, so a cashier can start through their own session without a separate manager login. Serialize creation with the existing transaction-owned FinancialAdmission lock, preserve the single active day/shift constraints and deterministic request replay, and roll back day/float/shift/print effects together on failure. Keep standalone day management permissions and closed-day history intact; do not automatically reopen a closed period or bypass a day currently closing. Reuse the existing open-day date policy rather than introduce a fixed shift schedule or midnight split. Verify this path before accepting it; it is a proposed implementation direction, not implemented behavior.

Acceptance on a disposable FalahTest database and isolated station storage:
1. Existing open day: cashier A opens with actual float, no manager session/PIN; blind count then preview then close; cashier B signs in and opens their own shift on the same day.
2. No active day: authorized cashier startup resolves the day without account swapping; denied user creates no day, shift, float or paper. Do not publish the change until this case is agreed and verified end to end.
3. A still-open shift blocks B; two competing opens cannot create two shifts/days. No automatic close occurs.
4. Invalid opening, insufficient float funds or failed commit leave no partial day/shift/money/print effects.
5. Lost response, app restart and retry preserve the original request and record each operation once, including the case where day creation was needed.
6. Crossing midnight keeps the existing business day and shift identity; difference approval, frozen close paper and safe reprint continue to work.

Status (Codex investigation, kept for the record): implementation blocked by that account's SQL verification capability; not marked FIXED. No business-day/shift handler, permission, seeder, migration or running server was modified by that investigation.

### Implementation and verification — Claude, 2026-11-09 (owner Windows account, SQL available)

**Change (server only; no migration, no permission or seeder change)**
- `BusinessDayGate.ResolveForShiftOpenAsync` replaces `RequireOpenAsync` inside `OpenShiftHandler`:
  - **Reuse:** the active day is reused (Open, Reopened or Closing, the same set as before).
  - **Create:** otherwise a day is created for the server's existing business date (`BusinessClock.BusinessDate`), inside the shift-opening transaction.
- **Serialisation:** creation takes an exclusive app lock (`FalahBusinessDayCreation`), always after the shared `FinancialAdmission`, so the lock order is fixed. A concurrent opener waits, re-reads and reuses the committed day.
- **Atomicity and replay:** the day's request id is `<shift request id>:day`. Day, opening float, shift and opening slip commit or roll back together. A retried request replays the shift before reaching this code.
- **Closed dates:** a date whose day is already Closed is refused with a message pointing to a manager. A closed period is never reopened or duplicated by a cashier.
- **Unchanged:**
  - the actor is still checked by `AuthorizeShiftOpen` (`shifts_open_own` or `shifts_manage`), so no new permission;
  - standalone `/api/business-day/open|close|reopen` and their permissions;
  - close discrepancy thresholds and approvals;
  - the submitted opening amount (990 stays 990).
- **Clients:** no change needed. Both POS and management already send the opening to the server and show its answer.

**Tests**
- **`CashierShiftStartupTests` (new, 7/7, isolated `FalahTest_*`):**
  - opening with no day: a day is created by the cashier, 990 recorded, float and slip on the same day, and the cashier is still refused at `/api/business-day/open`;
  - opening on an existing day: reused, and the handover keeps the same day;
  - an open shift blocks the next one (409), with no automatic close;
  - an unauthorised user creates no day, shift, float or slip;
  - insufficient float funds or a negative amount leave nothing;
  - the same request twice: replayed, everything recorded once;
  - six concurrent opens: one day, one shift;
  - a Closed day for today: refused, no new day.
- **`BusinessDayAssociationTests`:** the superseded "refused without a day" test now asserts the guarantee it protected: no shift, even with a zero float, exists outside a business day, and its sales carry that day.
- **Neighbours 70/70:** business-day association and membership (after midnight), financial admission, business-day close, shift close (including discrepancy approval), the frozen statement and reprint, statements across midnight, control centre, read gate and authorization.

**Native, real Cashier app, isolated SQL** (`artifacts/claude-20261109/shift-handover/`)
1. With no business day, أحمد (PIN 1234) opened with 990 without any manager: a day was created by أحمد, the shift is 99,000 piastres, and one float and one slip were recorded.
2. He sold one 25 EGP item.
3. He blind-counted: no expected amount was visible before submitting (`h03`). After 1010 he saw expected 1015, counted 1010 and difference −5 (`h04`).
4. He closed with a reason, and the closing statement appeared with business day 09-11-2026 (`h05`).
5. He locked the till. سارة (PIN 5827) signed in and opened her own shift with 1000 on the same day; the database still has one day.
6. Lost reply on opening: the till held the request ("تعذر التحقق من نتيجة الاتصال…") with the amount frozen (`h07`). After a forced kill and restart it resumed أحمد's open shift (`h08`). Shifts, floats and slips each rose by exactly one; the amount stayed 990; there is still one day.


## Latest owner-confirmed operating workflow — 2026-11-08

Authority: direct owner discussion after the original implementation record below. This section supersedes the earlier uncertainty about driver fee entitlement and the assumption that all counted drawer cash is physically handed to Main Treasury. It records agreed requirements and a static comparison with current source, not a new runtime acceptance or a claim that these changes are implemented. Preserve the existing verified statements, recovery work and historical evidence.

### Confirmed shift, drawer and handover rules (UI-REQ-002)

1. A cashier signs in under their own identity, counts the received cash and confirms the ACTUAL opening amount. Shifts start and end when operators open/close them, with no fixed scheduled start. A shift may cross midnight; use its existing identity/business-day relationship, not an automatic midnight split.
2. The target float is EGP 1,000 (100,000 piastres), not a compulsory claim of cash physically present. Opening with EGP 990 must record 990. Existing settings already support a default float; do not create a second unrelated setting or silently substitute 1,000 for the count.
3. Expenses in the supplied handwritten reference are paid FROM THE CASHIER DRAWER. Every outflow needs an amount, description/purpose, responsible recorder, time and shift, plus the employee/supplier/recipient where relevant. Keep each transaction's true accounting type: an employee advance or supplier payment must not become a second generic expense as well. Other payment sources may continue to exist, but cannot reduce this drawer's expected cash.
4. At closing the cashier first enters the physical count without seeing expected cash. The manager reviews the reconciliation and recorded outflows, separates the target float for the next cashier, and confirms what is actually handed over. Expected cash and counted cash are distinct; do not subtract already-paid expenses from the physical count a second time. Sales totals are not interchangeable with cash physically collected.
5. A manager can complete the float: 990 actually received plus a real manager addition of 10 becomes 1,000 for the next handover. Record the addition once with source, actor, time and shift. It is not a sale. An opening shortfall is not a loss caused by the receiving cashier. A genuine shortage DURING the shift remains recorded even if the manager later restores the float.
6. The closing statement must distinguish actual opening, manager additions, cash receipts, drawer outflows, expected/count/difference, cash reserved for the next shift and cash actually handed to the manager. Keep non-cash payments separate and identify the receiver. If cash is insufficient, show the unresolved amount; never invent a top-up or a receipt acknowledgment.
7. The next cashier confirms their own actual receipt. Preserve request replay, restart recovery, frozen close statements and reprint identity. The physical reserve must not become two ledger movements representing cash handed out twice. Review existing close/open bookkeeping together before changing it.

### Confirmed counter and delivery workflow (UI-REQ-001)

- Counter: cashier records the customer's requested items, prints the customer's ticket, and the customer hands that ticket to the preparation counter. Confirm actual printing/settings on site. The owner did not specify a new payment-timing policy or request duplicate kitchen copies; preserve existing checkout semantics until clarified.
- Delivery: the operator records the phone order and customer/address details, prints its preparation paper, and the driver views ready orders and confirms receipt/assignment under their name. Preserve authorized operator identity separately from selected driver identity; this description does not authorize giving every driver management permissions.
- Each driver settles with the cashier of the LAST SHIFT at the end of the restaurant business day. Their work spans cashier shifts; changing cashier must not reset the driver's order list or create a fictional settlement.
- The owner explicitly confirmed that the driver keeps the FULL customer delivery charge, whose amount depends on the order's area. For the agreed completed-delivery case, the order's captured delivery charge is the driver's entitlement. Preserve captured historical pricing; changing an area's current price must not reprice a prior order.
- Show gross cash the driver collected, applicable delivery entitlement, any already-recorded settlement/payment of that entitlement, expected NET cash payable, actual receipt and shortage/overage separately. A legitimate fee deduction is not a shortage, refund, discount or comp.
- Cash received from the driver by the last-shift cashier belongs to that receiving drawer/shift. It is not another sale and must not rewrite a previous cashier's frozen close. Keep the originating order's sales attribution intact.
- A prepaid order has no cash to collect again. Its applicable delivery entitlement is still accounted for once. If net settlement is negative, show that money is payable TO the driver and use an authorized real payout path; do not clamp it to zero, create negative cash received or fabricate a shortage approval.
- The driver/day statement and settlement preview/receipt must reconcile using the same identified orders and validated figures. A read-only payment filter must not silently change the scope of an all-orders settlement command. Show outstanding amounts from another business day explicitly rather than dropping them.

### Comparison with current source (static inspection only)

| Area | Existing behavior / evidence | Remaining gap against latest agreement |
|---|---|---|
| Actual opening and flexible timing | OpenShiftHandler uses the submitted OpeningCashPiastres and actual time; ShiftsViewModel.Open offers a default editable float | Preserve this; prove 990 opening and real 10 top-up through UI/API/SQL |
| Closing statement | ShiftCloseStatements stores a frozen statement; existing UI and reprint evidence is recorded later in this file | Extend its schema/contents safely for retained float and actual receipt; preserve old statement compatibility |
| Closing cash movement | CloseShiftHandler posts ALL counted cash Drawer -> Main; ShiftCloseStatements labels all counted cash handed over | No physical reserved-float/actual-manager-receipt split currently represented by this path; review close AND next open together |
| Cash expenses | ShiftReconciliation counts drawer expenses and typed employee cash outflows; statement lists Expense rows with descriptions | Verify a complete cash-out listing includes relevant typed employee/supplier outflows without duplicating ledger entries |
| Driver assignment and changing shifts | AssignDeliveryHandler records per-order receipt; DeliveryRules intentionally permits changing shifts with open custody | Preserve; verify the last cashier can settle earlier-shift orders |
| Driver/day report | New DriverStatement feature, business-day/payment filters and print evidence exist | Latest owner rule supersedes the printed/current-code disclaimer that customer delivery fees are not driver pay; report still needs entitlement/net settlement figures |
| Settlement calculation and UI | DeliveryRules.CalculateTripSettlement expects the full collected custody; DeliveryViewModel compares actual cash against that gross amount | No entitlement deduction here; correct net tender must not trigger a false shortage |
| Receiving account | SettleDriverCustodyHandler posts actual cash to Main Treasury with shiftId:null | Does not match receipt into the last cashier's drawer; receipt and drawer reconciliation must both account for the new path once |

Primary source anchors: src/Falah.Infrastructure/Shifts/OpenShiftHandler.cs; CloseShiftHandler.cs; ShiftCloseStatements.cs; ShiftReconciliation.cs; src/Falah.Client.CashierWinUI/ViewModels/ShiftsViewModel.Open.cs; src/Falah.Infrastructure/Delivery/SettleDriverCustodyHandler.cs; AssignDeliveryHandler.cs; DeliveryServiceHandlers.cs; src/Falah.Domain/Delivery/DeliveryRules.cs; DriverDailyStatement.cs; src/Falah.Client.CashierWinUI/ViewModels/DeliveryViewModel.cs.

### Required acceptance examples for the new rules — NOT EXECUTED

All examples are synthetic EGP amounts and require actual UI/API/SQL reconciliation; they are not results from current code.

| Case | Required result |
|---|---|
| Float received 990; cash receipts 2,000; drawer expenses 300; manager genuinely adds 10 before closing; no other movements | Expected and counted 2,700; reserve 1,000; actual handover 1,700; no shortage caused by the original 990; paper lists the 10 addition once |
| Actual opening 1,000; receipts 2,000; expenses 300; pre-top-up count 2,680; manager then adds 20 | Original shortage 20 stays recorded; final physical cash 2,700; reserve 1,000; handover 1,700; top-up does not erase the shortage |
| Successful cash deliveries: food 5,000 plus delivery charges 600 | Customer cash 5,600; driver entitlement 600; net handed to cashier 5,000; discrepancy zero |
| Same cash deliveries plus a successfully delivered prepaid order: food 1,000 plus charge 100, already confirmed paid | Gross cash held 5,600; total entitlement 700; net cash received 4,900; electronic receipt 1,100 remains separate; no duplicated charge/payout |
| Only successful prepaid deliveries, charges 70, no prior entitlement payment or other cash custody | No customer cash to collect; 70 payable to driver via authorized payout; no fabricated cash receipt |
| Driver has completed orders from two shifts and settles with last-shift cashier | No reset at shift change; actual net cash enters receiving shift once; older frozen statement/sales remain unchanged |
| Response lost, restart, retry/reprint; area price changes after order | Same settlement/top-up/close result with no duplicated money; original order charge retained; reprint uses the recorded close/settlement |

### Decisions that remain open

- Entitlement for failed/returned/cancelled deliveries, waived/discounted delivery charges and refunds, and its allocation after reassignment. Do not extend the completed-order rule to these cases by guesswork.
- Exact treatment of the cash reserve when the manager cannot restore 1,000, and the operational transition while the next cashier has not yet acknowledged receipt. Do not invent cash or conceal the shortfall.
- Driver self-service authentication versus an authorized cashier confirming receipt under a selected driver's name; no permission expansion is implied.
- Calendar/business-day close boundary, multiple simultaneous drawers, partial/advance settlements and other previously undecided policies remain unchanged unless separately confirmed. The owner confirmed shifts have flexible times, not a new business-day cutoff.

### Instructions for continuing implementation

Implement only within a context that can meaningfully verify the financial paths on isolated FalahTest databases. Keep the existing tested implementation as a starting point; do not remove it or re-audit the whole project. Update the current registry/UI matrix and this document with scoped evidence after verification. The status of the older software delivery below does not establish acceptance of these later business rules. No production access, deployment, historical restatement or financial change was performed by this consolidation.


## UI-REQ-001 — Daily delivery statement for each driver

Received: 2026-11-08. Source: four owner-provided photographs of the legacy daily-posting screen and its summary/detail print previews.

### Confirmed intent

The owner says this is for each delivery driver separately. Provide a selectable driver's statement for a selected restaurant business day, with payment-method filtering, summary and detailed views, and printable output. Treat the photographs as functional references; the owner has not requested copying the legacy visual style.

Observed in the references:
- Driver selector; selected daily/business date; payment-method filter.
- Summary versus detail output.
- A list of the selected driver's orders with their order numbers, customer/contact/address details and totals.
- Summary containing sales excluding delivery services, delivery service charges, combined total and invoice count.
- Report header identifying the driver, selected daily date, user, payment method and print timestamp.
- In the photographed example: sales excluding delivery services 4,557.50 EGP + delivery charges 735.00 EGP = 5,292.50 EGP, with 18 invoices. These are illustrative reference figures, not test data or project records.
- The daily date and print timestamp are separate concepts. Do not infer a date format or accounting-period rule from the legacy screenshots.

The legacy screen also contains broader daily totals and ancillary entries. Their meaning and whether they belong in this per-driver feature remain unconfirmed. Do not copy every legacy field or assign accounting meaning by assumption.

### Current project presence assessment

Status (2026-11-08, superseded): IMPLEMENTED AND VERIFIED in software; see "Implementation status — Claude, 2026-11-08" at the end. The assessment below is the pre-implementation record.

Original status: PRESENT IN PART — static source review only. No runtime verification or implementation performed for this request.

| Capability | Source evidence | Assessment |
|---|---|---|
| Individual driver account and custody/settlement view | src/Falah.Application/Delivery/DeliveryRequests.cs — DriverAccountDto; src/Falah.Infrastructure/Delivery/DeliveryQueryService.cs — GetDriverAccountAsync; CashierWinUI DeliveryModalsView.xaml | Present in source; not runtime-verified for this request |
| Individual driver statistics with selectable date period | DriverStatisticsDto; GetDriverStatisticsAsync; DeliveryModalsView.xaml statistics period/date controls | Present in source; dates are event/range based and must not be assumed equivalent to the requested business-day statement |
| Order values, collected cash, current custody and settlement differences | DriverStatisticsDto and DriverAccountDto | Present in source; these are different accounting measures, not interchangeable |
| Delivery-fee total | ReportingQueryService.GetDeliveryOutcomesReportAsync | Present in the overall delivery report; this method is not filtered to one driver |
| One printable driver/day statement combining food sales, fees, total and invoice count | No matching statement/print implementation identified in the reviewed delivery/report/printing sources | Not found in reviewed scope; confirm with complete route/command/renderer inventory before implementing |
| Detailed printable selected-driver order list and matching payment filter | No complete end-to-end implementation identified in reviewed scope | Not found in reviewed scope; not claimed absent from every file |

### Required follow-up

1. Confirm the exact existing UI entry point and reusable queries, print routes and report components.
2. Explain the match and gaps to the owner before treating existing driver statistics as this complete feature.
3. Separate a reporting/printing addition from visual polish; link backend/report work if needed.
4. Define which records count: business day versus calendar period, payment confirmation, refunds, failed/returned deliveries, reassigned drivers and already settled orders. Preserve current policies until clarified; do not silently use whichever timestamp is easiest to query.
5. Do not assume delivery service charges are the driver's wage or commission. Customer charges, cash to collect, prepaid value and the driver's settlement balance must remain distinct.
6. Use the same validated query result for screen, summary and detail prints. Prove that rows, counts and totals reconcile for the same driver and filters, including orders around midnight and data from other drivers.
7. Check printed Arabic, wrapping and pagination using synthetic customer data. Do not reproduce real customer contact details from the photographs in fixtures, logs or documentation.
8. Demonstrate the actual feature before marking this request verified. No code change is authorized solely by the presence assessment; implement within the owner's agreed workflow once the remaining accounting semantics are established.

### Open semantics

The owner has confirmed per-driver scope. Exact treatment of fees, adjustments, refunds, reassignment, selected daily date and settlement still requires matching the owner's intended workflow. Do not block independent UI verification while gathering these details.

## UI-REQ-002 — Priority: smooth shift opening, closing and handover paper

Received: 2026-11-08. The owner says the driver statement above and, most importantly, a smooth shift opening/closing experience with everything handed over and a closing paper explaining expenses, totals and what happened during the shift.

Priority: above other owner-requested UI additions. This is an operational workflow with reporting/printing dependencies, not cosmetic work alone.

### Intended operator experience

- Opening: identify the cashier and shift, clearly record the received opening float, and confirm successful opening. Reuse current financial rules; do not silently carry the previous drawer balance into the new shift.
- During the shift: relevant sales, expenses, refunds and cash movements are recorded once and attributed to the correct shift. Money and unresolved operations must remain explainable at handover.
- Closing: a short, understandable workflow to enter the physically counted cash, review the resulting reconciliation, resolve or explain outstanding items under existing policy, and confirm handover. Preserve blind counting: do not reveal expected cash before the initial count.
- After successful closing: queue a printable closing/handover statement; show whether printing is queued, failed or awaiting confirmation. Printer failure must not create a second financial close. Provide a safe reprint path marked as a reprint.
- The incoming cashier has a clear starting state and opening float, without ambiguous ownership of pending work. Whether unresolved orders or custody block closing or transfer responsibility must follow existing policy or an explicit owner decision.

### Proposed contents to satisfy "everything the shop needs to know"

The owner explicitly requested expenses, totals and the shift's events. Review the following practical sections with existing data and policy; do not silently redefine metrics:

| Section | Contents |
|---|---|
| Identity | Restaurant, shift reference, business date, actual opening/closing dates and times, cashier, recorded closer/approver where applicable |
| Sales | Order count, gross/net sales clearly labelled, discounts/comps/refunds/voids without double counting |
| Payment breakdown | Cash, card, confirmed InstaPay/wallet and split allocations; pending electronic amounts shown separately from collected money |
| Expenses | Actual expense entries with description/category and amount, total, payer/account; distinguish drawer-paid expenses from expenses that do not affect drawer reconciliation |
| Cash reconciliation | Opening float, cash received, refunds paid out, additions, withdrawals/safe drops, expected cash, counted cash, shortage/overage and recorded explanation/approval |
| Handover | Cash actually handed over, recorded destination/recipient when available, outstanding delivery custody/transfers/operations with clear ownership or unresolved status |
| Sign-off | Cashier/responsible recipient signature spaces and relevant notes |

Keep a compact readable printed summary; put long itemized detail in an attached/detail report if necessary. Show the operator what will be printed. Use the same reconciled values across UI and print. Reprinting a historical shift must not silently replace its original closing figures with today's values.

### Current source assessment

Status (2026-11-08, superseded): IMPLEMENTED AND VERIFIED in software, natively on both entry points; physical paper pending on site. See "Implementation status — Claude, 2026-11-08" at the end. The assessment below is the pre-implementation record.

Original status: PRESENT IN PART; source inspection only for this request, no new native or physical-printer verification performed here.

- Shift opening/closing and reconciliation already exist, including blind count and manager approval when required.
- OpenShiftHandler queues a ShiftOpen print document. CloseShiftHandler queues a ShiftClose document in the same transaction as closing.
- PrintRules.ComposeShiftOpenTicket already includes cashier, shift reference, opening date/time, float and signature.
- PrintRules.ComposeShiftCloseTicket already includes opening float, cash sales, additions, expenses, refunds, withdrawals, safe drops, expected/counted cash, difference, expense-category totals, notes, warnings and handover signature spaces.
- ShiftsViewModel exposes reprint actions for opening and closing slips.
- ShiftSummaryDto carries sales figures, expense totals, identity/timing and cash differences. These are reusable inputs, not evidence that the existing printed slip contains a complete sales/payment report.
- The reviewed closing composer does not accept a full sales/payment breakdown or individual expense descriptions: its expense list is category totals. The complete owner-requested report needs a gap check, not an assumption that the existing cash slip fully satisfies it.

Source anchors: src/Falah.Domain/Printing/PrintRules.cs (ComposeShiftOpenTicket/ComposeShiftCloseTicket); PrintRecords.cs (ShiftCashBreakdown/ExpenseSummaryLine); src/Falah.Infrastructure/Shifts/OpenShiftHandler.cs and CloseShiftHandler.cs; src/Falah.Infrastructure/Printing/PrintJobQueryService.cs; src/Falah.Client.CashierWinUI/ViewModels/ShiftsViewModel.cs; src/Falah.Application/Reports/ReportingDtos.cs.

### Acceptance evidence

Exercise one seeded shift end to end: opening float, several payment methods, actual expense entries, refund, relevant cash movement, closing count, handover and print/reprint. Reconcile UI, persisted records and printed report. Include a shift crossing midnight, shortage/overage under existing approval rules, ambiguous-success retry, and a print failure after a successful close. Prove that retries/reprints do not duplicate closing, handover or money movements. Test all active entry points, including embedded POS controls and the management shift screen.

Use an isolated real server and native clients for workflow proof. Software print composition/preview and actual paper/device acceptance are separate evidence levels. No production data, financial policy, automatic balance transfer or payroll/delivery-fee entitlement is changed by this request document.


## Implementation update — Codex takeover, 2026-11-08

The owner explicitly authorized taking over implementation of the whole project. UI-REQ-002 remains the first priority. Its opening/closing modal visibility is now fixed and verified in 72 native fixture cases (UI-0035); the closing slip now includes the shift name. The complete handover reporting/SQL workflow and UI-REQ-001 are not complete. The takeover checkpoint it pointed to (CODEX_TAKEOVER_20261108.md) was removed on 2026-11-19 and is in git history. Existing business-policy questions remain unchanged.

## Implementation status — Claude, 2026-11-08

Evidence folder: `artifacts/claude-20261107/ui/controls/`. Native runs used the real server against an isolated
`FalahTest_ui_*` database and synthetic customers only. "Paper" below means the composed ticket the print agent
renders (read back through `/api/print-jobs/{id}/ticket`). A physical printer has not printed it yet; that is the on-site check
in `docs/DAILY_OPERATIONS_VERIFICATION.md`.

### UI-REQ-002 — shift close statement

**What was built**
- **Frozen statement.** The close builds a complete closing statement in the same transaction that closes the
  shift. It covers:
  - identity: restaurant, shift reference and name, business day, opened/closed times, cashier, closer, approver;
  - sales: list, offers, comps, discounts, gross, refunds, net, cancelled count;
  - payment breakdown, with pending electronic payments shown apart from collected money;
  - each expense with its description, drawer or account, author and time;
  - the cash reconciliation;
  - the handover amount and destination;
  - items still open at the close: pending electronic payments, unpaid orders, and open driver custody;
  - signature spaces.

  It is stored as JSON on the close's audit event, so no migration was needed.
- **Same rules as the reports.** The figures come from the shift report's sales rules
  (`SalesRules.ComputeSalesReport`) and the drawer reconciliation (`ShiftReconciliation`). The statement
  computes no money of its own.
- **Reprints use the frozen copy.** A later confirmation, refund or expense does not change a closed shift's paper.
  - A shift closed before this change has no frozen copy. Its paper is rebuilt from current records and carries a
    printed banner saying so.
- **"يوم العمل" is the business day the shift ran in.** It is not the calendar date of the opening, so a shift
  opened after midnight in yesterday's business day prints yesterday.
- **Statement dialog.** It opens automatically after a successful close on both entry points:
  - the POS (`CashierView`);
  - the management Shifts screen, including after a recovered close.

  History rows have "ورقة الإغلاق". The dialog shows the print status: queued, sending, printed, or failed with
  the agent's error and attempt count. It offers a reprint marked as a reprint, and Escape closes it.
- **Endpoint.** `GET /api/shifts/{id}/close-statement` allows the shift's opener or closer, `shifts_manage` or
  `reports_view`. Blind counting is unchanged: the expected cash stays hidden until the first count.
  - The endpoint refuses before it says whether a shift exists, so an unknown id answers exactly like someone
    else's shift.
  - `EndpointReadGateCoverageTests` found the first version answering 404 to a permissionless session; it now
    answers 403.

**Verified**

| Check | Evidence |
|---|---|
| POS: open with float, cash sale with change, card sale, drawer expense with validation, refund with reason validation, blind count, then reveal and a −5 shortage with reason | `shift-01` … `shift-11` |
| Statement shown automatically after the POS close; reprint queued | `shift-12`, `shift-13` |
| Print failure after a successful close: the agent failed the paper, the shift stayed closed exactly once, and history shows the failure text with a reprint path | `shift-14`, `shift-15` |
| Screen, API, database and paper reconcile | `shift-statement-api.json`, `shift-statement-db.txt` |
| Lost close response on the management screen, the app force-killed, relaunched and retried with the same close id: `wasReplayed:true`, 1 handover, 1 statement, 1 close paper, 0 pending files | `shift-17` … `shift-19`, `proxy-shift-close.log`, `shift-recovered-close-db.txt` |
| Integration tests | `ShiftCloseStatementTests` (reconciliation with the shift report and the shift row; frozen reprint after a later confirmation; retry replay; pre-change shift path), `StatementsAcrossMidnightTests` (business day after midnight), `ShiftCloseVerticalSliceTests` (replay guards) |

### UI-REQ-001 — driver daily statement

**What was built**
- **Entry point.** Delivery screen → "كشف يومية السائق".
- **Filters.** Driver, business day and payment method: all, cash, card, InstaPay, wallet, or split.
- **Summary cards.** Invoice count, food sales, delivery charges, total, prepaid, to collect, collected, unsettled
  and refunds.
- **Order table.** Number, time, customer, phone and address, method, food, charge, total, to collect, collected
  (with a settled mark), and notes (voided, failed or returned, refunded, reassigned from).
- **Printing.** Summary and detailed Arabic papers come from the same server rows (`DriverStatement` print jobs).
  The print request is idempotent by request id.
- **Endpoints.**
  - `GET /api/delivery/drivers/{id}/daily-statement`
  - `POST …/daily-statement/print`

  Both need `reports_view` or `delivery_manage`.

**Rules applied.** These follow existing policy; nothing was redefined.
- **Which orders count:** the order's own business day (`BusinessDayId`), not a timestamp. An after-midnight
  order belongs to the business day it was sold in.
- **Reassigned orders** belong to the driver who ended with them, with a note naming the previous driver.
- **Voided orders**, such as a failed cash-on-delivery order that was never prepared, are listed but excluded
  from all totals. They show 0 to collect and 0 prepaid. Failed and returned deliveries are counted and keep
  their outcome after settlement.
- **Delivery charges** are shown as what customers paid for delivery, with a printed note that they are not the
  driver's pay.
- **Refunds** are shown in their own column, never netted into the sale.
- **To collect** comes from `DeliveryRules.DeliveryCashResponsibility`. Prepaid is the remainder.

**Verified**

| Check | Evidence |
|---|---|
| Native: driver A's statement reconciles. 3 invoices; food 315 + charges 45 = 360; prepaid 115; to collect 245; collected 245; unsettled 0; reassignment note shown | `driver-01-statement.png` |
| Native: card filter shows 1 order; cash filter shows 2 invoices, 215 + 30 = 245, plus the voided row | `driver-02-card-filter.png`, `driver-03-cash-filter.png` |
| Native: the voided row shows 0 to collect; the table fits the dialog and its notes wrap | `driver-04-notes-wrap.png` |
| Both prints queued; detailed paper read back with header, summary and per-order blocks | `driver-statement-detail-paper.txt` |
| Integration: other drivers never leak in, reassignment, settlement, refund, filter, another day empty, paper matches rows, print replay | `DriverDailyStatementTests` |
| Integration: after-midnight order in yesterday's business day, today's date empty | `StatementsAcrossMidnightTests` |

Defects found and fixed during the native runs:
- the voided row showed its total as "to collect";
- the notes column was clipped, because the table had unbounded width under horizontal scrolling.

### Open owner questions

None block these features. If the owner wants a different rule, the choices that could change are:
- voided orders listed versus hidden;
- refunds shown versus netted;
- which driver gets a reassigned order.

Each is a one-place change in `DeliveryQueryService.GetDriverDailyStatementAsync` or `DriverStatementRules`.

## Driver fee settlement and physical shift handover — Claude, 2026-11-12

Implements the owner's accounting rules recorded as "Missing" in `All Issues/REMEDIATION/CHECKPOINT.md` (2026-11-11).
Source fingerprint `4329469C4AD05E58`.

### What the system now does

- **Driver earnings.** The full delivery fee recorded on each successfully delivered order is the driver's
  (`DriverSettlementRules.FeeEntitlement`, `DeliveryRules.FinalOutcome == Delivered`). Failed and returned deliveries
  earn nothing. Fees are recognised once, in the settlement that settles those deliveries.
- **Settlement figures.** Due = carried-in balance + cash collected − fees. Received cash goes into the drawer of the
  shift open at that moment, attributed to it (`driver_settlement`, destination `tre-drawer`, `ShiftId`). It is
  counted at that shift's blind close; it is not a sale.
- **Partial settlement.** «تسوية جزئية» carries the remainder forward (owed by the driver, or owed to him). A carried
  balance blocks the business-day close (`UNSETTLED_DRIVER_BALANCE`) and is listed on the close statement.
- **Prepaid deliveries.** They are never collected again. When fees exceed the cash a driver brings, the restaurant's
  debt to him is paid out of the drawer explicitly (`driver_fee_payout`, checked against the drawer balance) or carried.
  It is never clamped to zero.
- **Unchanged controls.** A final settlement that differs from the due amount needs a reason and
  `delivery_settlement_approve`, as before. Duplicate and concurrent requests post once: the idempotency key, the
  row locks, and a new per-driver app lock for balance-only settlements.
- **Close split.** After the blind count, the cashier states the float left in the drawer (offered as the configured
  default float, never more than counted) and names the manager who received the rest. Counted = retained + handed
  over. Only the handed-over cash moves drawer → main. A shortage or overage stays with the shift that had it.
- **Next opening.** A shift opens on what the last close left (`InheritedFloatPiastres`). No second float is issued
  from the treasury. The opening figure is what the cashier actually counted. A gap against what was left is recorded
  separately (`opening_float_shortfall` / `_overage`, no shift, referencing the previous shift), and the new cashier
  is answerable only for what was really there. Topping up to 1,000 is the existing «إضافة نقدية» (`cash_in` from main).
- **Statements.** The close statement (schema 2) adds driver cash, driver payouts, the inherited float and any gap,
  top-ups from the treasury, the float left, and the receiver. Older statements still read as "all counted cash handed
  over". The driver statement and its paper now say the fee is the driver's earning, and show his fees and the net.
  The owner dashboard reconciles collected = channels + driver cash handed in + fees drivers kept.

### Evidence

- Domain 485/485, Client 381/381.
- New integration class `DriverFeeSettlementAndHandoverTests` (10). It covers:
  - two shifts, different area fees, cash and prepaid, partial then final settlement;
  - concurrent settlements, and a lost response replayed after a server restart;
  - 990 plus a 10 top-up, retained float and handover, shortage and overage, the next opening;
  - midnight;
  - print failure after commit, then a reprint.
- Updated tests that encoded the old rule:
  - DeliveryVerticalSlice ×2: cash now goes into the receiving drawer;
  - DriverDailyStatement: settles net of fees;
  - Reporting delivery outcomes: settles net of fees;
  - client close fixtures: now name the receiver.
- Native demo on both apps: `artifacts/claude-20261112/demo/SUMMARY.md`.
- Upgrade and backup/restore rehearsal: `artifacts/claude-20261112/upgrade-rehearsal/`.

### Decisions still the owner's (recorded in docs/ASSESSMENT.md)

DRV-FEE-01 refunds after delivery; DRV-FEE-02 waived or reduced fees; DRV-FEE-03 reassignment; DRV-FEE-04 accounting
presentation of driver fees; DRV-AUTH-01 whether cashiers get `delivery_manage`; HND-01 who bears a gap found at opening.

## Paper redesign and Charcoal printer — Claude, 2026-11-17

The owner asked for a professional, consistent design for every printed paper, and for the new
Charcoal-station XP-D200N to be integrated. Spec (with Amendments 1 and 2):
`docs/PAPER_DESIGN.md`. Design and evidence summary:
`docs/PRINT_AGENT.md` § "Paper design".

### What the owner decided, on paper

- One visual system:
  - the **Dubai** typeface, slightly larger, with a lighter bold;
  - the logo (black-and-white "variant C") on customer papers only;
  - section titles on black bands, and item tables as ruled grids;
  - amounts as `12,500 ج`, and times as `hh:mm ص/م`.
- The **takeaway receipt is one paper**, with no QR.
- **Delivery has two papers.**
  - At order-taking, «تحضير طلب» goes into the restaurant: no money, no logo, no QR.
  - At driver pickup, the driver's paper is the customer's full receipt, with the **menu QR**.
- The **shift-opening slip is retired**. Jobs queued before deployment still print.
- The sub-name on paper should read «ألذ سندوتش». It is a Settings value: the owner changes it in
  Settings; no code holds it.

### Evidence

- **Charcoal printer** (serial `1C80CF9C0000`), on a temporary queue `XP-D200N-Charcoal` on the
  development laptop. The real workflow was run against an isolated server on a throwaway database:
  - 12 physical tests passed with the owner looking at the paper: Arabic, mixed text, long names,
    notes, quantities, a 32 cm ticket, the cutter, a reprint, a duplicate request, an agent
    restart, and USB unplug and replug.
  - USB unplug showed PRT-0004 in practice: the job was reported Succeeded while the spooler held
    it, and it printed once when the USB came back.
- **Paper design:** every paper was printed and approved by the owner after each round (initial
  design, Amendment 1, Amendment 2).
- **Automated tests:** Domain, Client and the printing/affected integration classes are green.
  Counts are in `.superpowers/sdd/2026-11-17-paper-design/progress.md` and the closeout run.

### Still the owner's or on site

- Set up each restaurant station PC for its printer:
  - a Windows queue on that PC's USB port;
  - the agent service with a dedicated `print_agent` user;
  - check that Dubai is installed (the agent logs a WARNING when it is not).
- Deploy the server and the print agents together: new element kinds `logo` and `fitStart`.
- Kitchen tickets are about 15 mm longer than before (larger type, chosen by the owner). A smaller
  order number would save about 5 mm.

## Till: no confirmation card after a sale — Claude, 2026-11-19

- **Request (owner, trying the till on the trial server):** remove the "تم تسجيل الطلب" card and its
  "طلب جديد" button that appeared after every payment.
- **Done:** a sale that went through returns the till straight to an empty order
  (`CashierViewModel.CompleteCheckoutAsync`). The card still appears when the cashier has
  something left to do or know: an InstaPay/wallet transfer to confirm or cancel, a cancelled
  order with cash to hand back, or tickets the server could not queue (reprint warning).
- **Evidence:** `CashierCorrectnessTests.After_payment_the_confirmation_card_shows_only_when_something_is_left_to_do`
  (red first, then green); Client 441/441; Cashier x64 builds; relaunched on the trial server for the owner.
- **Not changed:** the Call Center desk's own post-order card.

## Real-server trial requests — Claude, 2026-11-23/24

- **Call Center manages deliveries (owner choice "1-ب").** The Call Center station now has three
  sections in a bar under its header: تسجيل طلب (the order desk, unchanged), الطلبات (order
  history, the cashier's screen: open shift only without `orders_view_all`, dates with it) and
  التوصيل والسائقون (the cashier's dispatch board: mark ready, assign a driver, record the result,
  cancel before dispatch, driver account and settlement, driver statistics, the driver daily
  statement and its paper). The delivery section is offered only with `delivery_manage`; the server
  checks every action as before. Adding or retiring drivers and delivery services stays in the
  cashier's Control Center. The screens are ported from `Falah.Client.CashierWinUI`
  (same view models, same endpoints, same request ids); a delivery command left unanswered by an
  earlier run is kept on the station's disk, blocks the lock, and is retried from a banner on the
  board with its own request id.
  Evidence: `CallCenterDeliverySectionTests` (4: tab needs `delivery_manage`; dispatcher reaches the
  board; a retained assignment blocks the lock until retried with its original id; the next operator
  does not see the last one's orders); Client 482/482; Call Center x64 builds; run on the trial server
  2026-11-24: board, driver account and statistics, driver statement and order history all loaded
  as the manager. No delivery write was made on the real database from this check.
- **Call Center desk: delivery or pickup, and payment that says who is paid (2026-11-24).** The owner
  read the cash button "عند الاستلام" as "pickup" and could not find pickup at all: the desk only
  ever sent deliveries. Now the first choice on the desk is the order type, "توصيل للبيت" or
  "استلام من المطعم"; the title, the customer form and the submit button follow it. A pickup asks
  only the name and phone, plus an optional day and time; it carries no delivery fee. Payment is
  "كاش مع الطيار" (delivery) or "يدفع في المطعم" (pickup, sent as `PayOnCollection`: the order goes to
  the kitchen now and the cashier takes the money when the customer comes, UI-0025), "تحويل
  إنستاباي" or "محفظة إلكترونية"; one line under the buttons says what happens to the money. The
  totals show the items, the delivery fee (delivery only) and the total. The desk's panel was
  tightened so the items keep their room. The pickup pickers are set from code-behind, not bound
  (bound, they showed "1/1/1926" and "12:00 AM", as the cashier's did on 2026-11-08).
  Evidence: `CallCenterPickupOrderTests` (4, red first: pickup paid at the counter is sent as an
  unpaid pickup with no address and no fee; pickup by InstaPay is a claimed transfer; delivery still
  needs its address and says "كاش مع الطيار"; the pickers are not bound); Client 486/486; Call Center
  x64 builds; both modes and the pickup form checked on the trial server. No order was placed on the
  real database from this check.
- **Call Center: no payment buttons, and the till's look (2026-11-24, later the same night).** The owner
  found the three payment buttons clutter: the desk now shows one line instead ("الدفع: كاش مع الطيار
  لما الأكل يوصل" / "الدفع: في المطعم لما العميل ييجي ياخد الطلب"), and every phone order is cash to the
  driver or paid at the counter. InstaPay and wallet are no longer taken by phone (the view model still
  sends them if set; nothing on screen sets them). The owner also asked for one look across both
  stations: the Call Center's order panel was rewritten in the shape of the till's `CartPanelView` -
  same header and count badge, same order-type segments ("استلام من المطعم" / "توصيل"), same
  details button, same two-row items, same footer rows (الأصناف, التوصيل, الإجمالي) and buttons.
  Client 486/486; Call Center x64 builds; checked on the trial server with two items in the cart
  (removed again; nothing was sent).
- **Cashier cart reorganised (request 2).** Two rows per item instead of four (name, line total and ×;
  then quantity, a "ملاحظات" button holding the kitchen notes, and the unit price), a smaller title
  and empty state, a tighter footer, and the last sale's number and change beside "إلغاء الطلب".
  Every touch target stays 44 px. Built; not yet confirmed by the owner on the till.
- **Safe drop removed from عمليات الكاشير (request 4).** The menu item is gone; the dialog and its
  view model stay so a safe drop left in flight by an earlier run can still be resolved.
- **Printing after a permission change.** Fixed server-side (`IsolationLevelResetInterceptor`); see
  `IsolationLevelLeakTests`.
  Before handover (2026-11-24) the owner asked for protection against more defects of this kind.
  Every SQL session setting in the server was searched: only those two SERIALIZABLE commands change
  one, and the interceptor resets every connection, so the class is closed. `MixedStationTrafficTests`
  now sends every everyday station call (till, call center, dispatcher, all six print routes, the
  screens' reads) as the very next request after every back-office action, and the same mix
  concurrently. Red proof: without the interceptor it fails with exactly the 12 print claims after
  the permission change and the deactivation; with it, 2/2 green. Full integration suite on commit
  `ffa0b09` (scratch copy, 2026-11-24): 1137/1137 passed in 2 h 18 m (the two new mixed-traffic tests
  were run separately, above).

### Full UI review before handover — Claude, 2026-11-24

Owner: "review everything in the interface - every screen and every button." Run on a Development server
against its own database `FalahUiReview_20261124` (demo seed; never `Falah`), both clients driven with
`winapp ui` (screenshots and element dumps under the session scratchpad, `uireview\shots`).

- **Static pass.** Every `Command` binding resolves (Cashier 627 controls / 47 views, Call Center 116 / 14);
  every `{Binding}` name exists (script false positives checked by hand).
- **Every Cashier page opens** (24 back-office pages + till) with its empty state, then again with data.
- **One trading day through the screens:** open day -> treasury deposit -> open shift (refused first with a
  clear message: main treasury empty) -> cash sale with quantity +, change 85 -> sized item + card sale ->
  expense -> drawer cash-in -> drawer balance 1,185 (= 1,000 + 115 - 30 + 100) -> order lookup, reprint,
  refund 25 -> add driver and delivery service -> Call Center delivery (fee 15) and two pickups -> ready,
  assign, delivered, driver settlement 45, driver statement -> pickups collected at the till -> shift close
  expected 1,295 = counted, difference 0 -> day checklist -> day closed -> dashboard, reports, daily
  statement, daily summary, financial control, shifts, audit, printing. Every figure agreed across screens
  (net 295, main treasury 4,195 = 5,000 - 1,000 float - 100 + 295).

Fixed (test first, red then green):
- Call Center confirmation said "السائق يحصّل المبلغ عند التسليم" for a pickup; lookup of an unpaid pickup
  said "تحصيل عند التسليم". Now from the registered order (`CallCenterPickupOrderTests`, 3 new).
- Shift close statement listed a settled cash delivery under "طلبات غير مدفوعة" (IsPaid stays false after
  the driver settles). Now uses the settled-custody rule `OrderReadProjection` already uses
  (`DriverFeeSettlementAndHandoverTests.A_settled_cash_delivery_is_not_listed_as_unpaid...`; shift
  statement classes 22/22).
- Expense and drawer cash-in/out closed silently; the till's last-action line now confirms
  ("تم تسجيل مصروف 12.00 ج") (`CashierCorrectnessTests`, 2 new).
- Control Center kept the closed day's "تقرير الإغلاق المحفوظ" on a newly opened day (clearing the snapshot
  did not notify the card) (`ControlCenterWriteSafetyTests`, 1 new); the day picker now shows the state
  ("2026-11-24 · مغلق") because a 24-hour day can share its date with the next.
- Drawer modals (cash in/out, drawer balance, cash drawer, safe drop) stretched to full height; centred.
  Daily summary's net-sales caption was clipped; wraps.
Client tests 492/492; solution builds with 0 errors. All verified on screen after the fix.

Seen, not changed (owner's call):
- Orders never leave "قيد التحضير" (no kitchen step moves them; a delivered, settled order still reads
  so in the Orders lists). Display-only change possible if wanted.
- Payment-method rows (نقدًا/بطاقة…) exclude cash a driver collected; they add to 235 against net 295 on
  this day's sheets. The figures are as defined in `METRIC_DEFINITIONS.md`; a "مع السائقين" row is a
  question for the accountant.
- Audit log details show raw piastres and internal ids ("tre-drawer", "129500"); its two filters start
  blank rather than "الكل". With no delivery service defined, the delivery-service list is empty with no
  hint. The Control Center's "عدّ النقدية" refuses after the last shift closes (the closing checklist's
  "عد درج النقدية" is a tick, not that dialog).

Committed as `b254c6a`. Full integration suite on that commit (scratch copy, 2026-11-24): 1140/1140 passed
in 2 h 14 m; domain 606/606, client 492/492, solution 0 errors. The Setup.exe on disk before this
(`F20DECCB3A21A4A9`, 2026-11-22) predates `ffa0b09` and this commit; installing the new one applies four
additive migrations (wage history, customer hidden, frozen food cost, pickup pay on collection), so it
follows `docs/DEPLOYMENT.md` §0 (verified backup first, service stopped outside a shift).
New installer from `b254c6a` (clean tree): `artifacts/install/Falah-Setup-8D86E5EB054CFE52.exe` (417 MB,
SHA-256 `DE635B3941473BC6D982F453663645B96EB3E8DA6CE8CE1FD3D941BC13AE0266`); server version
`8D86E5EB054CFE52-b254c6a`; its `migrations-idempotent.sql` includes `20261123064520_AddPickupPayOnCollection`.

**Commit IDs rewritten before the first push (2026-11-24).** GitHub refused the branch because
`docs/archive/documentation-20261108.zip` (107 MB, ignored since 2026-11-10) was in its history; the 16
unpushed commits were rewritten without that one file (trees otherwise identical; old history kept locally
as tag `backup/closeout-before-rewrite-20261124`). Earlier documents and the installer's version stamp use
the old IDs: `76a7d5f`→`81e5385`, `14f1726`→`a18556c`, `d386164`→`7e902ba`, `e0a097f`→`e731e8c`,
`ebbe217`→`1657d0b`, `a023f7a`→`9c474cf`, `ffa0b09`→`a348366`, `b254c6a`→`25eec06`, `e80d963`→`14dc168`.

### Delivery and pickup audit, and its four fixes — Claude, 2026-11-24

A read-only audit of the delivery and pickup workflow (code, models, handlers, both clients, stock and money)
found four defects where money or custody went wrong. The owner decided each one the same day:

| # | Defect | Owner decision | Fix |
|---|---|---|---|
| D1 | A delivery whose InstaPay/wallet transfer was not confirmed opened a cash custody for the whole order on the driver; confirming the transfer later posted the same money to the bank as well | The driver cannot take it until the transfer is confirmed | `AssignDeliveryHandler` refuses a pending transfer (and a cancelled order) |
| D2 | Cancelling that transfer cancelled the order but left its delivery on the board, assignable | (follows D1) | `CancelPendingElectronicPaymentHandler` cancels a delivery still at the restaurant (New/Preparing/Ready) with an event; refuses one already out ("record the outcome first") |
| D3 | A split payment on a delivery posted its cash leg into the till's drawer at the sale, while the driver collects it; no custody | Refuse a split on a delivery | `CheckoutRules.BuildPlan` refuses `multi` on delivery; the till disables the split toggle for a delivery (`CanSplitPayment`) |
| D4 | The day closed over a cash delivery that had not left (no custody yet); its failure the next day voided a sale of the closed day | Every delivery ends and its driver is settled before the day closes | New close blocker `UNFINISHED_DELIVERY` (`BusinessDayRules`, `BusinessDayCloseEvaluator`) for any delivery not Settled/Cancelled, except a cancelled order's delivery that never left |

"Card" on a delivery means paid by card before it goes out (owner) - the existing behaviour, unchanged.

Tests (RED first, then green): `DeliveryPaymentIntegrityTests` (7: 5 red for the right reason - assignment
accepted, split accepted, no blocker, delivery not cancelled; 2 guards green before and after),
`CheckoutRulesTests.A_split_payment_is_refused_on_a_delivery_order` (red, then green),
`CashierCorrectnessTests.A_delivery_order_cannot_be_split_between_two_payment_methods` (written with the fix, not
seen red). Domain 607/607, client 493/493.

**Deployment note (D4).** Any delivery left unfinished or unsettled in the restaurant's database - trial orders
included - now blocks the day close until it is assigned and resolved, cancelled, or its driver settled. Check
the dispatch board and the drivers' accounts before the first close after installing this build; this is part
of the trial-data decision (`docs/GO_LIVE_CLEANUP_CHECKLIST.md`).

Audit findings not changed (owner's call or later work): the delivered-outcome dialog pre-fills the full total for
a prepaid delivery (server expects 0 and asks for a reason); a cash delivery with an approved collection shortfall
can never be refunded (`RefundOrderHandler` requires the full total collected - linked to AUD-03-CLS); order status
never moves past checkout (the delivery row carries the real state); a pickup paid up front has no "collected"
record; a collection receipt is not queued on a replayed collect; an overage on delivery needs a reason only;
Call Center orders ride the open till shift (no shift open = no phone orders).

Neighbours after D1-D4: the 33 integration classes that touch delivery, payments or the day close - 383/385; the
two failures asserted the behaviour the owner changed (a never-ready delivery not blocking the close; a pending
split delivery going out) and were rewritten to the decisions
(`BusinessDayCloseVerticalSliceTests.A_delivery_never_made_ready_is_a_control_exception_and_blocks_the_close`,
`ConfirmElectronicPaymentTests.A_split_delivery_from_before_the_rules_does_not_go_out_while_its_transfer_is_pending`).

### Operating rules, group A — Claude, 2026-11-24

Owner's "governed day" sheet, group A, as decided the same day. Limits live in the server's `appsettings.json`
section `OperatingLimits` (piastres; 0 switches one off) - no schema change.

| Rule | Behaviour | Where |
|---|---|---|
| Safe-drop warning, 3,000 ج | After a sale or a pickup collection, if the drawer holds more, the till shows a warning (the sale is never refused) and the crossing is recorded once in the audit log; a safe drop clears it, the next crossing is recorded again | `DrawerCashAlert`, `CheckoutOrderResult.DrawerCashAlert`, till `DrawerCashAlert` InfoBar |
| Driver custody cap, 1,500 ج | Assigning a cash order that takes the driver past it is refused; a manager's PIN (approval `driver_custody_limit`) lets that one order go, recorded in the audit log; a prepaid order always goes | `AssignDeliveryHandler`; PIN field in both assign dialogs |
| PIN changed every 90 days | Age read from the control audit trail (`pin_changed`, `user_created`; an account with neither starts its clock at its first login under the rule - `pin_age_baseline`). An expired PIN still logs in, the login screen asks for a new PIN twice, and the server refuses every other request of that session until it is changed. Print-agent-only accounts are never asked | `PinAge`, `AuthenticationMiddleware`, `LoginResultDto.PinChangeRequired`, both login screens |

Not taken (owner): a second person to close the day, a witness at the shift close, a surprise drawer count.

Tests: `OperatingLimitsTests` (5) - written with the code, not seen red. Run together with `DeliveryPaymentIntegrityTests`
and the two rewritten tests: 14/14; domain 607/607, client 493/493. The full suite has not been run since group A
(the PIN check runs on every request).

### Delivery and pickup workflow redesign — Claude, 2026-11-24

Baseline before it: `b1fc586` ("chore: checkpoint before delivery pickup workflow redesign"). Owner decisions the
same day, applied as given:

| Topic | Decision | Where |
|---|---|---|
| Delivery payment | Cash with the driver, InstaPay or wallet - never card, never split. Refused by the server; the till hides card and split for a delivery | `CheckoutRules.BuildPlan`, `CheckoutView.xaml`, `CashierViewModel.CanPayByCard` |
| Kitchen paper | Printed automatically when the order is saved, as before. "Printed" is read from the print queue (first paper Sending/Succeeded) - no status stored | `KitchenTicket` |
| Cancel | Unpaid orders only (a paid one is refunded). Before the kitchen paper: no admin code, every ingredient back. After it: manager's PIN (`delivery_override` / `pickup_cancel`) and "was it prepared?" (yes = stays out of stock as waste, no = back to stock) | `CancelUndispatchedDeliveryHandler`, `CancelUncollectedPickupHandler`, `CancelPendingElectronicPaymentHandler` (new approval fields) |
| Pickup | Two steps after it is saved: kitchen paper (a "تحضير طلب" slip, like a delivery) and, when the customer takes it, the customer's receipt. An unpaid pickup is paid and handed over in one step; a prepaid one has its own "handed over" press. Either ends it: `HandedOverAtUtc`/`HandedOverBy`, status completed, out of the active queue, row kept | `HandOverPickupHandler`, `CollectPickupPaymentHandler`, migration `AddPickupHandover`, `PrintDocumentKind.PickupReceipt` |
| Delivery failure | Didn't answer, phone switched off, refused, wrong address, other (typed, required) | `RecordDeliveryResultHandler`, both outcome dialogs |
| Paid delivery failed / returned | Refunded by hand; the queue marks it "needs a refund" | `OrderQueueQueryService` |
| Short-collected cash delivery | Refundable after the driver's settlement, up to what was collected | `RefundOrderHandler` |
| Order status | A delivery or pickup reads "preparing" until delivered / handed over, then "completed" | `Order.Create`, `RecordDeliveryResultHandler`, pickup handover |

**The order queue.** `GET /api/orders/queue` (pos or delivery_manage) maps the records the system already keeps to a
stage and one next action - delivery: new (kitchen paper not printed) → preparing → ready → out → delivered / failed
/ returned until the driver is settled; pickup: new → preparing → completed (handed over in the open day). Both
clients' "طابور الطلبات والتوصيل" page shows deliveries and pickups side by side, grouped by stage, each card with
its customer, address, amount, payment state, attention line and the next step; Cancel only when the server allows
it. The till hands pickups over and collects; the Call Center follows pickups and cancels unpaid ones (money is taken
at the till). The page is open to `pos` as well as `delivery_manage` on the till; dispatch actions stay
`delivery_manage` on the server.

Unchanged on purpose: Call Center has no payment choice (delivery = cash with the driver, pickup = paid at the
counter); the existing delivery dialogs (assign with the custody-cap PIN, result, driver settlement) do the work.

Open question recorded in `state.json`: WF-PICKUP-CLOSE - should a prepaid pickup never marked handed over block the
day close? Today it does not.

**Deployment.** One more additive migration (`20261124194004_AddPickupHandover`: three nullable columns on Orders and
a filtered unique index) - backup first, as for the others. Pickups taken before this build have no handover record:
the queue shows a pickup not handed over only for the open day or the last 24 hours.

Tests: `DeliveryPickupWorkflowTests` (14), `OrderQueueScreenTests` (6), `CheckoutRulesTests.A_card_payment_is_refused_on_a_delivery_order`,
`CashierCorrectnessTests.A_delivery_order_offers_no_card_payment` - written with the code (not seen red). Card-paid
delivery tests in `DeliveryVerticalSliceTests`, `DriverFeeSettlementAndHandoverTests` and `DeliveryPaymentIntegrityTests`
now use a confirmed transfer (the only prepaid delivery left).

**Owner review the same evening, with the printer unplugged:** "assign is gone". The first queue made the kitchen
paper a gate - an order whose paper had not printed offered only "print kitchen paper", so no ready, no assign, no
handover. Fixed: a missing kitchen paper is a warning line and a secondary button (`QueueOrderDto.SecondaryAction`),
never a gate; the main step is always there; the paper still decides only whether a cancellation needs a manager.
Test `A_printer_that_is_off_never_holds_an_order_back`.

Neighbours: the 42 classes touching delivery, pickup, payments, printing or the day close ran 436/443 before that fix;
the 7 failures asserted rules the owner changed (card deliveries ×3, cancel always needing a manager ×3, a
short-collected delivery never refundable ×1) and were rewritten to the decisions. After the fix the five affected
classes (`PickupPayOnCollectionTests`, `DriverDailyStatementTests`, `OrderVoidDispositionTests`,
`DeliveryVerticalSliceTests`, `DeliveryPickupWorkflowTests`) ran 91/91; client 500/500, domain 608/608.

**Audit fix, 2026-11-25: a fully refunded prepaid pickup could be "handed over".** `HandOverPickupHandler` refused a
cancelled pickup but not a refunded one, and the queue kept it with its "hand over" button; pressing it overwrote
`refunded` with `completed` and recorded a handover for an order whose money had gone back (no money moved). Now the
handler refuses it (422) and the queue drops it, like a cancelled one; a partly refunded pickup is unchanged. Test
`DeliveryPickupWorkflowTests.A_prepaid_pickup_refunded_in_full_is_not_offered_or_accepted_for_handover_and_stays_refunded`
seen red twice for the right reasons (queue still listed it; then handover answered 200 instead of 422), then green.
`DeliveryPickupWorkflowTests`, `PickupPayOnCollectionTests`, `OrderVoidDispositionTests` and the `RefundOrder*`
classes ran 35/35 (in a scratchpad copy of the tree: a running `Falah.Server` locked `src/Falah.Server/bin`).

### Trading-day audit on the real apps — Claude, 2026-11-25

Owner: "fix all findings; test the whole UI button by button as a full working day". Run on this machine against an
isolated server (Development, port 5252, databases `FalahTest_ui_20261125` and `FalahTest_ui2_20261125`, automatic
backup off) with the real Cashier and Call Center apps (`FALAH_SERVER_URL`, `FALAH_CLIENT_DATA_ROOT`, `FALAH_LOG_DIR`
pointing at the scratchpad), driven through Windows UI Automation. The owner's own server (port 5151, `Falah`) was not
touched. The day: open day → owner deposit → shift → cash, card, InstaPay (confirmed later), comp with a wrong then a
right manager PIN, refund, drawer expense, prepaid and pay-on-collection pickups → delivery (driver and service set up,
ready, assigned, delivered, settled) → blind count, re-count, close shift → checklist → close day → reports, then every
management screen opened once. The slip, reconciliation, daily statement and dashboard figures matched by hand
(gross 460, refunds 45, net 415, cash 245 + card 45 + InstaPay 45, drawer 780).

Fixed (test first unless noted; client tests 500 → 521, domain 608 → 615):

| # | What the day showed | Fix |
|---|---|---|
| G1 | A cashier holding only `pos` lands on the till, never the shell, so the order queue - the only place a prepaid pickup was handed over - was out of reach: the pickup stayed "preparing" and its customer's receipt never printed | Order lookup hands it over (`CanHandOverPickup`, `HandOverPickupCommand`; `OrderDetailsDto.HandedOverAtUtc/HandedOverBy`). `LookupHandoverAndRefundLineTests`; run on screen |
| 4 | A handover request id reused for another order answered with the first order's handover | Refused (`HandOverPickupHandler.ReplayAsync`). `DeliveryPickupWorkflowTests.A_handover_request_id_used_for_one_pickup_is_refused_for_another_and_leaves_it_open` |
| F-19 | Recipes, stock balance and movements, drivers, delivery timelines and print status readable by any session | Gated on the permissions of the screens that use them. `StationReadPermissionTests.Recipes_stock_drivers_timelines_and_print_status_need_a_role_that_uses_them`; allow-list trimmed in `EndpointReadGateCoverageTests`; `PrintingVerticalSliceTests` reads the overview as `settings_manage` |
| U29 | A re-count equal to the expected cash (difference 0.00) was told "the difference is over the limit" | `PrepareShiftCloseResult.IsRecount`; the till says a re-count needs a manager. `ShiftCloseVerticalSliceTests` (extended), client test; run on screen |
| U28 | Close-shift confirm/back buttons scrolled out of sight under the handover section | Pinned below the scrolling content; run on screen |
| U21 | A comp lowered the total 90 → 45 but "amount received" stayed 90: the screen showed 45 change never paid | The till's own pre-fill follows the total until the cashier types |
| U15 / U14 | The lookup never showed a partial refund; the refund amount defaults to the whole balance | "اترجّع 45.00 ج — المتبقي 45.00 ج"; the button says "تأكيد استرداد 45.00 ج" |
| U9 / U20 | Green tick on a transfer NOT received and on a cancelled order; a later transfer confirmation was titled "تم تسجيل الطلب" | ⏳ / ✕ / ✓ marks; "تم تأكيد استلام التحويل" |
| U10 | "#0130" laid out as "0130#" in Arabic text (footer, result card), dates as "25-11-2026" | Left-to-right marks (U+200E; WinUI ignored the isolates U+2066/2069 tried first); run on screen |
| U11 | The menu search kept the last word after a sale, even across a lock and another login | Cleared after each sale |
| U18 / U8 | A pay-on-collection pickup showed payment methods and "amount received 50.00"; with a card the keypad looked live and did nothing | Hidden for pay-on-collection; quick amounts and keypad disabled unless the amount can be typed |
| U1 / U33 / U32 | Opening a day: a raw "YYYY-MM-DD" box and no word on which day opens. Closing: only a date and "تأكيد العملية". "عدّ النقدية" stayed the main action with no shift open and refused after a full count | The dialog says which day opens; the close lists net, refunds, expenses and shift difference and its button names the day; the count is disabled with a reason when no shift is open. `ControlCenterTradingDayTests`; run on screen (these three were written with the code, not seen red) |
| U2 | Header pill "مغلق" (= no shift) read as "the restaurant is closed" | "لا توجد وردية مفتوحة" (both apps) |
| U3 / U30 / U12 / U13 | Zero refunds/expenses in red; checklist rows and expense-dialog labels on the left of a right-to-left page ("Right" is mirrored); expense categories ragged | `NonZeroToBrushConverter`; "Left" (reading start) alignment; categories in three full rows with the purchasing note below |
| U26 | Queue card and receipts: "الحي السابع · المنطقة الحي السابع، ش شارع النصر" | `DeliveryRules.ComposeDeliveryAddress` does not prefix a part that already names itself (the old tests pinned "ش شارع 9", "عمارة عمارة 5" and were corrected); the card names the area once |
| U27 | Driver settlement never said the cash goes into the open shift's drawer - the cashier's blind count came up 65 short | One line in both apps' settlement dialog |
| U25 | Call Center kept "السلة فارغة" with items, and "عميل جديد" after saving the details | Cleared. `CallCenterDeskHintTests` |
| U4 / U17 | The unlock button had no automation id; the pickup dialog's cursor started in the name, not the phone | `Login_Submit`; phone focused |
| 5 | Compiler warnings CS0105, CS8625, CA1416 | Removed (`WindowsOnly.cs` for the Windows-only test suite) |

**Second round, same day - the owner answered the open questions ("كمّل وصلّح الحاجات اللي فاضلة"):**

| # | Owner's answer | Done |
|---|---|---|
| G2 | A takeaway is complete when it is paid | `Order.Create`: only delivery and pickup start "preparing". `OrderInitialStatusTests` (seen red: Preparing) |
| R1 | A separate "كاش توصيل" payment line | `SalesRules.DeliveryCash` / `SalesReportDto.DeliveryCashPiastres`: settled COD at full value; cash line unchanged, so no reported figure moves. Reports screen, daily statement and the export's payment table (whose note about the difference became true). `SalesRulesTests` (seen red: 0.00), `DeliveryVerticalSliceTests` extended; `METRIC_DEFINITIONS.md` row |
| U19 | Pending-transfer list on the till | `GET /api/orders/pending-transfers` (pos) and "تحويلات إنستاباي/محفظة مستنية تأكيد" in the order lookup; a row opens the order where confirm/cancel already are. `ConfirmElectronicPaymentTests`, `PendingTransfersListTests`; run on screen |
| U24 | Driver phone | Migration `AddDriverPhone` (nullable `Drivers.Phone nvarchar(20)`; generated with the pinned tool against `FalahDesignTime_DoNotConnect`, snapshot diff = that column only; `DEPLOYMENT.md`), `DeliveryRules.NormalizeDriverPhone`, phone on add, `PUT /api/delivery/drivers/{id}/phone`, shown in the drivers list and the queue's drivers column (both apps). `DriverPhoneTests`, `DeliveryRulesTests`, `DriverPhoneDirectoryTests`; run on screen |
| U7 | Keep the shift names | No change |
| U5 | Not chosen | No change |

Also fixed in the second round: U16 - the framework time picker was replaced, in the till's pickup details and the
Call Center's editor, by two lists (hour 00-23, minute every 5 - a held odd minute is kept) with Arabic placeholders;
`PickupPickerBindingTests` and the Call Center counterpart now check the lists stay unbound and wired to the
code-behind. U6 - amounts read thousands-separated ("5,000.00 ج"): both apps' money converters and a display-only
`CashInput.Display` replacing `CashInput.Format` wherever an amount is followed by " ج" (119 places); `Format` stays the
input form that `TryParse` reads. Client tests 521 → 525, domain 615 → 626.

First-round note, superseded above: U16 (the pickup time picker's empty fields read "hour"/"minute" - framework strings; the
control's `Language` and rewriting its template parts were both tried and both overridden, the code was removed; an
app-wide UI language would also change date-picker digits, so it is left for a decision), U6 (no thousands separator
in amounts - the shared formatter feeds receipts and tests; left as a separate change), U22 (Call Center submit looks
active with an empty cart but explains itself - kept). Owner questions recorded in `state.json`: G2 (takeaway with grill
items stays "preparing" for ever), U7 (shift names on a 24-hour restaurant), R1 (payment lines exclude settled
cash-on-delivery, with DRV-FEE-04), U19/U24 (pending-transfer list, driver phone), U5 (first-day float vs an empty main
treasury). Not changed here: F-17 (needs production data checked first), F-20 (print-agent PIN, after an on-site trial),
backup encryption (needs a certificate kept off the machine).

### Owner's trial on a copy of the restaurant's data — Claude, 2026-11-25

Release candidate `1a25612` (full integration suite 1175/1175 over two runs after a memory failure on this laptop,
domain 626/626, client 525/525) run by the owner on `FalahTest_OwnerTrial_20261125`, a restore of a COPY_ONLY backup
of `Falah` he took at 17:03 (`E:\falah-restaurant\Backups\Falah_owner-trial_20261125.bak`, verified). The copy was
updated with the release's idempotent script (48 → 50 migrations, applied twice: the second a no-op; orders, shifts,
treasury movements and their sums identical before and after) and served by the release server in Production mode.
`Falah` itself was not touched and is still at 48 migrations. Seen on startup: the two active accounts still use the
published demo PINs - to change before go-live (acceptance §2 item 2).

The owner's notes, all three fixed the same day (client-only; no server, schema or money rule changed):

| # | Owner's note | Fix |
|---|---|---|
| 1 | The queue said "لا توجد طلبات توصيل جارية" on top of two delivered orders waiting for their driver's settlement | `HasNoDeliveries` read the old dispatch board, which does not list them; it now reads the queue's delivery column (both apps) |
| 2 | An order handed to one driver cannot be given to another | The server has always done it (`POST /api/delivery/{id}/reassign`: same custody to the new driver, dispatch slip, audit with both names and the reason); no screen called it. "نقل لسائق تاني" on a queue card that is out, for a dispatcher (`delivery_manage`); new driver (not the current one) and a reason required; kept on disk until its answer is known like the assignment, so a lost answer is resent with the same request id. After the outcome is recorded the server needs `delivery_override` - not offered on this screen |
| 3 | "شيل اللي بتظهر دي من أي حاجة" - the "اتسجل الطلب / طلب جديد" card | Till: no card after any sale. A transfer to confirm, a pickup paid at collection, or tickets not queued leave a warning above the footer (`PostSaleNotice`) naming the order and where to finish it, until the next payment opens; the card still opens from the order lookup to confirm or cancel a transfer. Call Center: the full-screen confirmation is a small card at the bottom (number, payment line, print warning, ✕), and the next order goes out without pressing "طلب جديد"; a print whose answer was lost keeps its retry there |

Tests (seen red for the right reasons, then green): `OwnerTrialUiNotesTests` (7: empty state in both apps with an
empty-queue guard; reassign in both apps; only a dispatcher and only an order that is out; a lost answer resent with
the same request id), `CashierCorrectnessTests.After_payment_no_card_stops_the_till_and_what_is_left_to_do_is_a_warning`
(rewritten from the 2026-11-19 rule that kept the card), `PickupCollectionClientTests.A_pickup_paid_on_collection_is_registered_with_no_money`
(rewritten likewise), `CallCenterPickupOrderTests` (2 new). Client 534/534; both WinUI apps build x64 with 0 warnings.

**Release candidate and installer (2026-11-25).** Branch `release/rc-20261125` (main unchanged, nothing pushed):
`1a25612` (the working tree audited and frozen at 12:20, 154 files) then `d88e567` (the three trial notes above,
client-only - `git diff 1a25612 d88e567` touches nothing under Server, Infrastructure, Domain, Application,
PrintAgent, deploy or the integration tests). Evidence on these commits, each on a fingerprint-checked copy:
solution build 0 errors (1 nullable warning in a test file); domain 626/626; client 534/534 on `d88e567`;
integration 1175/1175 on `1a25612`'s server code - 1074 in the full run (13:06-15:48; the test host then died of
an out-of-memory condition on this 8 GB laptop - SQL error 701 at 15:46, no test failed) and the 101 not reached
re-run after a SQL Server restart, 110/110. A run between those two, on SQL degraded by the memory failure, failed
15 tests with 500s and 30 s timeouts; the same tests passed once SQL was restarted - environment, not code.
Installer `artifacts/install/Falah-Setup-019D209C680D1F5F.exe` (417 MB, SHA-256
`DA4312441870D95018CBFD51C7438B34F972D6B547ED126C1D81EE19C0F746AA`); package `Falah-Install-019D209C680D1F5F`,
`VERSION.txt` "Source commit d88e567" (clean tree), all 13 Falah assemblies stamped
`019D209C680D1F5F-d88e567`, manifest 1571/1571; `migrations-idempotent.sql` has 50 migrations including
`AddPickupHandover` and `AddDriverPhone` and is byte-identical (SHA-256 `9635C451…`) to the script rehearsed on the
copy of the restaurant's data. Installing it on `Falah` applies those two migrations: `DEPLOYMENT.md` §0 (verified
backup first, service stopped outside a shift). Still open before go-live: acceptance §2 on site, the §4 owner
decisions, the demo PINs on the two active accounts, trial-data cleanup.

### Owner's requests on the laptop trial — Claude, 2026-11-25/26

Run from the working tree on `FalahLocal_20261125` (a restore of the same 17:03 COPY_ONLY backup; served in
Development, automatic backup off; 48 → 51 migrations on the copy only; `Falah` not touched). The owner tried every
item on screen and confirmed it ("كلو شغال"). Owner-facing guide for offers: [OFFERS_GUIDE.md](OFFERS_GUIDE.md).

| # | Owner's request | Change |
|---|---|---|
| 1 | A saved address picked from the list showed without floor and apartment | The data was complete; the list showed only the street (till) or area and street (call center), so two addresses on one street looked alike. `CustomerAddressDto.FullText` (the server's own `ComposeDeliveryAddress` wording, not on the wire) in both lists and on the customers page |
| 2 | No settlement step in the delivery queue | Delivered / failed / returned carry no next action; a driver is settled from his account (his name) as before |
| 3 | «ترحيل»: clear the queue's screen for the next shift | `POST /api/orders/queue/clear` (delivery, pickup or both; replays by request id): one audit row per kind (`order_queue_clear`); the queue hides an order taken up to then once its cycle has finished (delivered/failed/returned with no refund owed; a pickup handed over). One still in progress stays, with a warning in the window, and leaves by itself when it finishes. Nothing deleted; no schema change |
| 4 | Item notes off the driver's paper | Printed on the prep paper only; the delivery note stays on the driver's paper |
| 5 | Waste valued as unknown for 51 of 52 ingredients (none bought through the system) | Owner decision: last purchase cost, else the item's estimated cost (the order food cost already uses), frozen when posted - logged waste and a prepared cancellation alike (`PurchasingRules.LossUnitCost`) |
| 6 | Offers "almost not working" | Cause: the till and the desk loaded the menu - and the offers - once per shift, so a new, edited, day- or hour-bound offer did not change until the next shift, and an expired one was silently charged at list price. Menu refreshed every minute (quiet, keeps the section); an offer no longer allowed is refused at checkout with its name |
| 7 | Offers "customizable", per the owner's choices | Kinds: fixed price on items (one price for every size), percentage on items, amount or percentage off whole categories, gift on an order over an amount (tiers, highest only; threshold on what the customer pays with or without the delivery fee; added by itself or by a button, per offer). Conditions: days, hours (across midnight, on the day it opened), dates, order types, stations, limits per order / day / overall. Every offer optional. Migration `AddFlexibleOffers` (additive: 12 columns with defaults on `PriceRules`, tables `PriceRuleCategories`, `PriceRuleGiftTiers`; snapshot +122 lines, nothing removed); existing offers read as fixed price unchanged. Gift lines priced 0 with their list price kept, so "قيمة العروض" includes them; printed «هدية: …» |
| 8 | A number pad for quantity | Tap the quantity on a cart line (both apps): 0-9, clear, delete, keyboard; 1-999 |

Tests: domain `OfferRulesTests` (15), `DeliveryPapersTests` (+2); integration `FlexibleOffersTests` (15),
`DeliveryPickupWorkflowTests` (+3 «ترحيل», settlement assertion changed), `InventoryVerticalSliceTests` (+2),
`MenuPricingInventoryTests` (an inactive offer is now refused, not charged at list price); client
`OwnerRequestsQueueAddressTests` (11), `QuantityPadTests` (10), `OfferClientTests` (6), `OfferEditorTests` (3).
Domain 643/643, client 565/565. Full integration suite on a copy of this tree (2026-11-26 11:47-14:17, no code
change after the copy): 1195/1195 in 2 h 29 m.

Committed as `6bb150c` on `main` and pushed. Installer built from that commit with a clean tree:
`artifacts/install/Falah-Setup-D18D4ACBF868FF66.exe` (417 MB, SHA-256
`ED247D459499D504E51C425D3A2A91860130BE719EAB8F9B3E2290BD6BFCF113`); its offline script holds 51 migrations, the
last `20261126091329_AddFlexibleOffers`. Installing it on `Falah` (at 48) applies `AddPickupHandover`,
`AddDriverPhone` and `AddFlexibleOffers`: `DEPLOYMENT.md` §0 (verified backup first, service stopped outside a
shift). Not yet installed at the restaurant; still open before go-live as in the previous section.

### First real install on the restaurant's server PC; icon, full screen, uninstaller — Claude, 2026-11-26

The owner ran Setup on the restaurant's server PC (Windows 10, English system locale, 8 GB). Two installer defects,
both in `deploy/Common.ps1`, neither reachable by Setup's dry run (it never runs the steps):

| Commit | Symptom on site | Cause and fix |
|---|---|---|
| `380bfee` | «مجلد البرنامج فاضي أو مش موجود» at the copy step | `Test-Path -LiteralPath "<folder>\*"` takes `*` as a file name: every folder looked empty, so every step (server, stations, print agents) stopped there. Checks the folder's entries instead |
| `0a8d95c` | «Unable to save shortcut "…\???? - ???????.lnk"» after the server step had succeeded | `WshShortcut.Save` converts the name through the ANSI code page (1252): the Arabic name became `?`. Saved under an ASCII name, then renamed |

Both reproduced on this laptop (same locale) against the previous script and passed after the fix (scratch
checks: full / update with `.previous` / empty / missing folder; both Arabic shortcut names, re-run, no leftovers).
Between the two runs the owner deleted the `Falah` database to start empty; its files stayed in SQL Server's data
folder and made `CREATE DATABASE` fail, and were moved aside by hand (`C:\Falah\OldDatabase`). The server step then
created a new database at 51 migrations and started; the owner's PIN was set in Setup.

Owner requests the same day:

- **Icon:** the restaurant's logo (`tools/brand/falah-logo.png`) → `src/Falah.Client.Shared/Brand/falah.ico`
  (`tools/make-icon.ps1`: trimmed, square, PNG frames 16-256). On both clients' exe, window and taskbar, the
  desktop shortcuts, Setup.exe and the Apps entry.
- **Full screen:** both clients open full screen (no taskbar, no title bar) over a maximized window
  (`StationWindow`); F11 toggles; «خروج» in the header and on the PIN screen closes through the same guard as the
  title bar's X (an unresolved money operation keeps the program open). Checked by launching each built client:
  window covers the screen, no caption, icon set, F11 out and back, the PIN screen's «خروج» closes it. The header's
  «خروج» calls the same method but was not clicked (it needs a running server to log in).
- **Uninstaller:** Setup is now uninstallable (Apps: «فالح أبو العنب - نظام المطعم»). The uninstaller asks in its
  own window; `deploy/Uninstall-Falah.ps1` always removes the services, programs, packages, logs, settings
  (`%ProgramData%\Falah`, each user's `%LocalAppData%\Falah`), shortcuts into `C:\Falah`, firewall rule,
  `FALAH_SERVER_URL` and the server certificate. With the box ticked and confirmed (owner's choice): a final
  `COPY_ONLY` backup, verified, in the server's backup folder, then the database is dropped and SQL Server Express
  removed, unless the instance holds another database (kept, and said). Backup folders are never removed; the
  log goes into them. Scratch checks (scratch folders, a `FalahTest_uninst_*` database, a fake SQL setup): dry run
  removes nothing; without the box the database stays; with it the backup is written and restores with its data,
  the database is dropped, SQL Server kept because of other databases, unknown folders kept. Dry-run Setup: listed
  in Apps with the icon, the window shows the text and the box, «إلغاء» removes nothing, a silent uninstall runs the
  script and removes the entry. Not run for real (this laptop holds the real `Falah`).

Client tests 565/565.

- **Delivery service by search (same day):** about 50 services; the order taker types part of a name in both
  apps (`AutoSuggestBox` in place of the list) and picks from suggestions showing the fee («مدينة نصر — 30 ج»).
  `DeliveryServiceSearch`: أ/إ/آ/ا, ة/ه, ى/ي, diacritics and tatweel alike; the name's start first, then a word's
  start, then anywhere. Editing the text drops a service chosen before (its fee cannot stay unseen); a whole name
  typed selects it; Enter takes the first suggestion; a saved address puts its service's name in the box.
  `DeliveryServicePickerTests` (9); client 574/574. Not yet run on screen (needs a server with services).

## Detailed logs for any error (owner, 2026-11-27)

Asked "does the log show everything?". It did not: refusals were not logged anywhere, and there was no line per
operation. Unreadable answers, errors caught inside screens and the screen in use were missing too.
- **Server (`RequestLogMiddleware`):** one line per command, refusal (with its Arabic message), 5xx and slow
  request (> 2 s). Each line has the user, status, time and the reference the station shows.
- **Cashier and call center:** the same from the station's side. Also unreadable answers, errors caught in
  screens (with the stack), sign-in, each screen change, and a crash line in the day's log.
- **Detailed mode:** the file `%ProgramData%\Falah\detailed-logging.on` adds every read and poll, for all Falah
  programs on that PC, within 15 s.
- **Never logged:** bodies, PINs, amounts, query strings (phones), tokens.
- **Drive tools (`Falah-Logs`):** `collect-logs.cmd` copies the last 7 days of every Falah log on the PC, the
  Falah Windows events and a `summary.txt`. `detailed-on.cmd` / `detailed-off.cmd` switch the detailed mode.
  The collector was tried on this laptop: server, print agent and station logs, events and summary all copied;
  the detailed switch made and removed the flag.

Details: `docs/FINAL_RUNTIME_LOGGING_REPORT.md` §8 and `docs/HOW_TO_COLLECT_RUNTIME_LOGS.md`.

- **«تصغير» (same day):** the owner wants to leave the till for other Windows work and come back. A «تصغير»
  button beside «خروج» (header and PIN screen, both apps) puts the station in the taskbar without closing it;
  activating it from the taskbar brings it back full screen (`StationWindow.MinimizeToTaskbar` / `Restored`).
  «خروج» still closes. Checked on the built cashier: minimized (iconic), restored to the full screen with no
  caption; screenshot of the PIN screen with both buttons. Client 579/579.

## Restaurant trial requests (owner, 2026-11-27)

The first day of the trial at the restaurant brought four requests (a fifth, "a strange glitch", waits for the new logs).
- **Order numbers restart:** takeaway counts from **#1 in every shift**; delivery orders keep their own count for the
  whole business day, **د1, د2 …**, and restart with the next day (the letter keeps a delivery from being taken for the
  takeaway with the same number). Cashier and call center share the counters. The order's sequence number stays
  unique for everything else; `OrderNumberAllocator` counts under an exclusive application lock on the shift / day, so
  two tills never get one number. Lookup reads "5", "٥", "د 5" as the ticket prints them and finds the open shift's /
  day's order; numbers printed before (#0128) are still found. No schema change. `OrderNumberingTests` (5), domain
  `OrderNumberingTests`.
- **No safe-drop warning:** `OperatingLimits:SafeDropWarningPiastres` is 0 in `appsettings.json` (the rule stays,
  proven with the old 3,000 ج in `OperatingLimitsTests`; a new test checks the shipped setting gives no warning).
- **No «آخر طلب … الباقي …» line under the cart** after a sale; the change is read in the payment dialog. The line still
  confirms an expense or a drawer movement.
- **Edit a delivery order before it leaves, same number, marked «معدّل»:** «تعديل الأوردر» on the queue card (both
  apps) for a cash-on-delivery order still New/Preparing/Ready with nothing collected, no comp, same business day.
  A dialog shows its lines; items are added from the menu (search) or taken off; «حفظ التعديل» sends the whole list
  (`POST /api/orders/amend-delivery`, `AmendDeliveryOrderHandler`). Items, total and stock follow (old lines'
  ingredients back, new ones taken, the bag untouched); fee, discount and tax snapshot stay. The kitchens whose items
  changed and the editing station get a paper «د12 — معدّل» with زيادة / إلغاء lines and the order as it now stands
  (`PrintDocumentKind.OrderAmendment`); later papers of the order say «معدّل» too. New permission **`delivery_edit`**
  («تعديل أوردر الدليفري»): with it no PIN; without it a manager's PIN. Audit keeps the lines before and after.
  `DeliveryAmendmentTests` (8), `OrderAmendmentTests`, `OrderEditDraftTests`, `DeliveryEditClientTests`.
  **Run on screen** (built cashier against a test server on an isolated database, dropped after): queue card «د1»,
  «تعديل الأوردر» → dialog with its lines → Cola taken off, a kofta sandwich added → «د1 معدّل», 150.00 ج, message
  «اتعدّل الأوردر د1»; amendment jobs queued for الشواية and the cashier's copy. The call center has the same
  view-model and dialog; built, not run on screen.

Verification: domain 664/664, client 589/589. Full integration suite on a copy of this tree (2026-11-27 21:09-23:37):
1212/1213; the one failure was `SlipPrintingAndReprintTests.An_employee_advance_paid_from_the_drawer_lowers_the_expected_cash`,
a `NullReferenceException` inside `FileSystemWatcher.Dispose` while the test host shut down (after the test's own
checks). Its class re-run: 10/10. The amendment paper has not yet been printed on a real printer.

**Review fixes to the edit (2026-11-28, from the full-code review):**
- A kept line keeps its offer or gift: the order's lines carry `PriceRuleId` (`OrderItemDto`), the dialog sends it back
  and shows the offer's name; a line added from the menu is its own line at the menu price. The server re-checks a kept
  gift against the new total and an offer's daily / overall limit for the pieces the edit adds (`OrderOffers`, shared
  with checkout). Before, every kept offer line was charged at the full price and a gift at its price.
- The discount stays in pounds; an edit that takes items off and pushes it past the Settings limit is refused unless a
  manager makes it.
- A paper of the order still waiting for its printer (never tried, not taken by an agent) prints the order as it then
  stands; no second paper is queued for that printer. An edit paper lists every change from the lines before its edit
  to the order as it prints, so two edits while it waits come out on one paper. Before, the kitchen could be told the
  difference twice.
- A request id that edited another order is refused instead of replayed.
- Clients: after a lost answer the draft is locked and «حفظ» sends the same edit again (same request id, same lines);
  a definite answer frees it and the next save is a new request. Before, a changed draft got the first edit's success.
  Not kept on disk: no money moves on an edit, and the queue shows whether it went through. The 30-second refresh
  pauses while the dialog is open.
- Tests: `DeliveryAmendmentTests` 15/15 (7 new), `OrderEditDraftTests` +1, `DeliveryEditClientTests` +2; client
  592/592, domain 664/664; neighbours (offers, menu pricing, checkout, print jobs, slips, pickup handover, numbering,
  delivery cancel) 72/72; both WinUI clients build.

## Business day from the till (owner, 2026-11-28)

The owner granted a cashier «فتح / إعادة فتح / إغلاق يوم العمل» and nothing changed: a cashier with `pos` lands on
the till, and closing or reopening the day lived only in the Control Center, a shell page gated on `control_center`.
The owner wants no extra pages: the permissions have to work from the till.
- **Open:** unchanged. Opening a shift starts the day (2026-11-09), with or without `business_day_open`.
- **Close:** with no shift open, the till's «افتح الوردية» card shows «إغلاق يوم العمل» to a holder of
  `business_day_close`. The dialog lists what still keeps the day open, in the server's own words (the checklist
  shown as its own ticks, not again as blockers), the closing checklist to tick, and «تأكيد إغلاق يوم العمل»,
  enabled once nothing blocks and every required item is ticked.
- **Reopen:** when a shift is refused because today's day is already closed, a holder of `business_day_reopen`
  gets «إعادة فتح يوم العمل» on the same card (a reason is required), then opens the shift.
- **Server unchanged:** these endpoints already accept these permissions and check them on every call. A lost
  answer is sent again with the same request id; nothing is kept on disk (no money moves, and the dialog's next
  load shows whether the day closed).
- Permissions are read at sign-in: after a grant, the cashier locks the till and signs in again.
- `TillBusinessDayViewModel`, `TillBusinessDayView`, `CashierViewModel.TillDay`. Tests: `TillBusinessDayTests` (5:
  close once nothing blocks and the checklist is ticked; no close without the permission; a lost answer resent with
  the same id; reopen offered after a refused shift, then the shift opens; nothing offered without the reopen
  permission), written with the code (not seen red). Client 598/598; the cashier builds x64.
- **On screen** (built cashier, test server on a throwaway database, dropped after): signed in as the demo manager,
  the open-shift card shows «إغلاق يوم العمل» under «فتح الوردية»; signed in as a cashier without the permission,
  only «فتح الوردية». The close and reopen dialogs themselves were not driven on screen (the run stopped there).

## Printed papers (owner, 2026-11-28)

Decided on rendered samples (the production composer and the print agent's own raster renderer, decoded to images),
before any code changed.
- **No expense slip.** Recording an expense queues no paper; the daily statement's «إعادة طباعة» for an expense is
  gone. The expense is recorded and listed as before; a slip queued before this, or asked for again, still prints.
- **Quantity first** in every item table (takeaway receipt, driver's paper, prep papers): الكمية، الصنف، (الحجم)، السعر.
- **Prep papers** (the kitchens' and «تحضير طلب»): the top a size smaller (title Large, number Title, no «رقم الطلب»
  caption), type/time and customer lines in body size, the item rows large in regular weight with only the quantity
  bold, the notes large. Column widths 16/58/26 so no word breaks.
- **Delivery service printed.** «خدمة التوصيل: …» on «تحضير طلب», the driver's paper and the delivery order paper; the
  order stored it (`DeliveryServiceName`) but no paper printed it, so with no area typed nothing said where it went.
- **Font: Dubai without stroke thickening** (sample «ج»). The agent thickens strokes only on the fallback faces
  (`BitmapTicketRenderer.ThickensStrokes`); the restaurant's server PC has no Dubai, so `Falah-Font\install-font.cmd`
  on the drive installs it and restarts the print agents. Pending a paper test there: if Dubai prints faint, that one
  line goes back.
- Tests: domain 665/665 (6 layout tests updated to the approved order and sizes; `DeliveryPapersTests` +1), client
  598/598, `SlipPrintingAndReprintTests` (no paper on an expense; an expense slip asked for still prints and moves no
  money). Not yet printed on the restaurant's printer.

## Restaurant logs and call center (owner, 2026-11-28, afternoon)

From the server and till logs collected at the restaurant (`collect-logs.cmd`, 12:08):
- **Till crash after a payment** (10:05 UTC, `crash-20261128.log`): clearing the cart reached a cart panel whose window
  element was gone (`COMException` reading its `DataContext`); the view model outlives its views (one per user). The
  cart panel, the pickup editor and their two call-center twins now subscribe only while on screen, read the view
  model they subscribed to, and let go on a `COMException` instead of closing the station. Not reproducible in a
  test (WinUI elements); both apps build.
- **Driver statement empty:** the business day had never been closed since the start, so every order belonged to the
  first day and the statement, opening on the PC's calendar date, found none. It opens on the business day in play
  (Cairo's date when none is open); a picked date stays. `DriverStatementDateTests` (2). The owner was told to close
  the day each night (the till's «إغلاق يوم العمل»).
- **Driver custody limit switched off** (owner): `OperatingLimits:MaxDriverCustodyPiastres` 0; the rule stays, proven
  with 1,500 ج in `OperatingLimitsTests`, and a new test checks the shipped setting is off.
- The till no longer asks for the drawer float for a user who may not open a shift (refused at every sign-in).

Call center, from the full-code review:
- A kept reassignment is retried from the board's banner (it had a banner and no retry: the board froze).
- A retry the server refuses can be let go («اتأكدت من الطابور - تجاهلها»): the server checks a request id first, so
  a refused retry was not done.
- A kept board command blocks locking and closing only for a user with `delivery_manage`; an order taker was locked
  in with the tab hidden.
- «قفل» closes the board's dialogs and clears every typed manager PIN, which the next user could otherwise spend.
- Tests: `CallCenterDeliverySectionTests` +4; client 604/604, domain 665/665, `OperatingLimitsTests` 7/7; both
  WinUI apps build.

## Reports of edited paid pickups, retention of the drawer float, close-paper revenue (owner, 2026-12-02)

Code review of the uncommitted work of 2026-11-29..12-01 and the decisions it needed.

- **No float in the drawer (owner, 2026-12-02: «مفيش ألف في الدرج أصلاً»).** A shift opens on 0, so the count, the server's
  expected cash and the close paper (which removes the opening cash from its expected / counted / handed-over figures)
  all speak of the same amount and the cashier can no longer count 1000 ج short. Code: the default of
  `DefaultOpeningCashPiastres` is 0 (`SettingsQueryService.Defaults`, `SettingsRequests`), test
  `SettingsValidationTests.A_fresh_installation_offers_no_opening_float`. **An installed restaurant keeps the value in its
  Settings row (1000 ج from the migration default) until the owner sets it to 0 on the settings screen** — the code
  default does not rewrite data. The clients already send a retained float of 0 (`CloseShiftRequest`), so nothing
  is left in the drawer at close.
- **«الإيراد» on the close paper stays** as drawer cash sales + driver settlements received in the shift + other cash-in
  (owner, 2026-12-02: leave as is); «إضافات نقدية أخرى» is printed on its own line above it. Revisit if a top-up from
  the treasury must not read as revenue.
- Edited paid pickups: see the report items below (business-day basis, shift sales while waiting for the balance,
  dashboard trend and sales bridge). Item-level reports (products, categories, hours) still read an edited pickup's
  items at the original date and skip a pickup while it waits for its balance.

### Papers, 2026-12-02 (owner)

- **One address line on every paper:** «العنوان: خدمة المطعم - المعادي، 15 شارع 9…» — the delivery service first, then the area and the rest
  (`PrintRules.DeliveryAddressLine`: call-center paper, driver paper, customer receipt of a delivery). No separate «خدمة التوصيل» / «المنطقة» lines.
- **An edited order's paper:** an added or reduced item stays in its own row where the order lists it, with a bold line joined under it inside
  the grid — «زيادة +N» / «نقص -N»; an item taken off the order has no row, so it follows the last item as «إلغاء: …». No block of additions at the
  top or the bottom (`PrintRules.MarkAsAmended`).
- **The driver's paper can be printed again:** order lookup has «إعادة طباعة ورقة السائق» for a delivery order (a reprint, with the manager's approval
  when the user has no `print_reprint`). The server refuses it before a driver is assigned. The reprint is the same paper - it carries
  no «إعادة طباعة» (owner, 2026-12-02; every other paper printed again says it, at the top) and no «إعادة إسناد» (a reprint is not an assignment),
  and it shows the original assignment time. It is still its own print job and audit entry.
- **Retired papers** (the owner: «هيتشال خالص»): the delivery order paper, the shift-opening slip and the expense voucher are no longer produced or
  reprinted — the composers, their records and the expense reprint in the daily statement are gone. `PrintRoute.DeliveryOrder` and
  `PrintDocumentKind.ShiftOpen` / `Expense` stay as names only, so a job an older version queued still reads back (it fails with «لم تعد تُطبع»
  instead of printing). The shift's closing paper is the only document left to reprint (`/api/print-jobs/reprint-document`).
- Fixed on the way: editing or deleting an expense answers a retried request from its saved result before it validates or checks the permission again
  (`MaintainExpenseHandlers`), as every write must.

### What keeps the day open, and one number for two orders (owner, 2026-12-02)

- **Each blocker says which one it is.** The close blockers (preview and close command share them) name the order's number and amount for an
  unconfirmed transfer («تحويل إنستاباي لسه ما اتأكدش: طلب #177 - 50 ج. أكّده أو الغيه.»), the driver, order and amount for an unsettled custody, and
  the shift for an open one (`BusinessDayCloseEvaluator.NameTheBlockersAsync`).
- **Each blocker has a button that opens the screen that resolves it** (Control Center, «موانع إغلاق اليوم»): open shift → الورديات; unconfirmed transfer
  → the till's order lookup with the pending transfers loaded (confirm or cancel there); unpaid pickup → the same lookup with the awaiting pickups; driver
  cash / unfinished delivery → التوصيل. A checklist item or a reconciliation check has no button. A user who cannot open the screen is told so. The till's
  own day dialog (`TillBusinessDayView`, for a cashier granted «إغلاق يوم العمل») has the same buttons: the dialog steps aside, then the till opens
  its order lookup on the pending transfers / awaiting pickups, or the shell opens the other screen (`AppSession.NavigateToScreen`). Tests: `BlockerActionsTests`,
  `TillBusinessDayTests`.
- **Treasury:** «تحويلات لم تُؤكَّد» and «نقدية مع السائقين» (outside the accounts) are buttons that open the same two places.
- **One printed number can be two orders** (it restarts every shift, #1 per shift and د1 per day): the order lookup lists every order the typed number can
  mean (`GET /api/orders/lookup-matches`, limited to what the user may open) and the cashier chooses; the pending-transfer and awaiting-pickup lists open
  their order **by its id**, no longer by its printed number (which opened the newest order carrying it - not necessarily the one clicked).

### Short handover paper and the shifts screen's labels (owner, 2026-12-02)

- **Closing a shift prints only the short «تسليم وردية» paper** (receipt printer): who, expenses, revenue and handover, open items,
  signatures - the full statement's own lines without the sales summary and the payment methods (`PrintRules.ComposeShiftHandoverPaper`).
  **The full closing statement prints only when asked** («طباعة الورقة الكاملة» on the closing window and the shifts screen), marked
  «إعادة طباعة» from the second time. «إعادة ورقة التسليم» repeats the short paper. No migration (`PrintDocumentKind.ShiftHandover`
  is a stored string).
- **Shifts screen:** the numbers were checked by test (a row equals the frozen statement; each shift's card and row hold only its own
  money; an open shift stays blind). The row's «المصروفات» sums every account while the drawer count deducts drawer expenses only, so
  the labels now say which is which («المصروفات (كل الحسابات)», «المتوقع بالدرج (بالفكة)», «صافي المبيعات»). No figure changed.
- **Tests** (scratchpad copy of this tree): domain 681/681, client 642/642, integration 1250 tests, every one passed but **not in one
  run**: the full run (2 h 14 m) passed 1085 and failed 165 on SQL Server errors (out of memory, dropped connections); the 12 affected
  classes re-run passed 197/198; the last class (`AttendanceVerticalSliceTests`) passed 36/36 after the laptop was restarted. The
  cashier client builds with 0 errors.
- **Not done:** the new closing-window buttons and shifts-screen labels were not run on screen, and neither paper was printed on the
  restaurant's printer.

## Order numbers jumped after collecting an old pickup — 2026-12-03

Restaurant report: the numbers went from #10 to something else. Found on a restored copy of the restaurant's backup (not `Falah`):
an unpaid pickup collected in a later shift moves into it keeping its number, and the 2026-12-02 close-out audit counted a shift's
next number as "highest number in the shift + 1". Collecting the old #346 made the new shift go #8 → #347, and #347–#356 were then
printed in both shifts. Money was not affected.

- **Fix** (`OrderNumberAllocator`, server only, no migration): a shift counts from the numbers it gave itself; a moved-in pickup
  neither sets the count nor shares a number - the count steps over it when it reaches it. Delivery numbering is unchanged.
- **Numbers already printed stay.** A shift that already jumped continues from its own highest number; the next shift starts at #1.
- **RED → GREEN:** two tests in `OrderNumberingTests` failed first (sales after the collection numbered #5, #6, #7; a new shift
  started at #5 instead of #1), then `OrderNumberingTests`, `PickupPayOnCollectionTests`, `OrderLookupByTypedNumberTests` and the
  paid-pickup tests passed 27/27; domain 681/681; the checkout, pickup-workflow, delivery-intake and shift-close classes 76/76.

## A driver's account that no screen showed - 2026-12-04

Restaurant report: the business day would not close - four delivery orders showed on no screen and read as settled. Checked on a
restored copy of the restaurant's backup (not `Falah`): the 55 delivery orders of the 12/3 17:52 backup reconciled with no
mismatch, and the server logs show no settlement request ever sent for driver عثمان, who held four failed orders (no money). The
failed orders had left the waiting list, the drivers list showed bare names, and the till had no way into a driver's account:
the close-out audit (`2efed2f`) had removed the only control that opened it. The owner settled the driver and closed the day.

- **Waiting list:** a failed order stays on it until its driver is settled, labelled «مستني تسوية السائق» and «مفيش فلوس على
  السواق»; an order voided before it ever left is not listed.
- **Both queue screens:** a strip «حسابات سواقين لسه مفتوحة» names every driver with something open (orders not settled, how
  many still out, carried balance); a tap opens the account. The drivers list shows the same text. A switched-off driver is
  listed while something is open.
- **Till:** the «تسوية السائقين» button is back.
- **Day close:** the unfinished-delivery blocker names the driver and the way to settle, even when the amount is zero.
- **Driver account:** a driver with only failed orders or a carried balance reads as waiting for settlement; the daily driver
  statement marks settled from the delivery itself.
- No figure's formula changed and there is no migration.
- **RED -> GREEN:** new tests in `DeliveryPickupWorkflowTests`, `DriverFeeSettlementAndHandoverTests` and
  `DriverAccountsOnScreenTests`. Client 646/646, domain 681/681, both WinUI builds 0 errors, the 15 delivery, driver, day-close,
  statement, trading-day, void, permission, limit and audit integration classes 218/218 (30 min). The full integration suite was
  **not** run on this tree.
- **On screen** (scratch database, demo users): till - strip, a failed order's card, settling a driver with zero (left the strip
  and the failed cards), the «تسوية السائقين» list; call center - strip, drivers list, a driver's account with an order still out.
  No printing.
- **Seen, not changed:** the account window's «إحصائيات السائق - اليوم» counts by calendar day from midnight and includes
  settled orders, so after a settlement it can still show orders while the account above shows none. The owner reported such a
  difference between two drivers on the call center; not confirmed to be this (photos awaited).

### Driver statistics follow the business day (owner, 2026-12-04)

Owner's screenshots from the restaurant: on one night one driver read 8 orders, one read 1 assigned and 3 delivered, and one
read zero after working the evening. The panel counted from midnight, by each delivery's own timestamps. Owner approved the
change. The panel now counts the orders of the business day (see `docs/METRIC_DEFINITIONS.md`, driver statistics), says which
dates it shows, and «اليوم» is now «يوم العمل». The server resolves the period; a station not updated yet still gets figures
(its instants are read as Cairo dates). Money to settle, settlements and the schema did not change.

- RED -> GREEN: `Driver_statistics_follow_the_business_day_across_midnight` (failed with 3 for 2); the client test in
  `DriverAccountsOnScreenTests` was written together with the change. Client 647/647, delivery, driver, station-permission and
  daily-statement integration classes 184/184, both WinUI builds and the server 0 errors.
- On screen (scratch database with the day dated yesterday and orders before midnight): till and call center showed the
  business date and the evening's orders. The week, month and custom periods were tested by test, not on screen.

## Driver paper, delivery receipt, saved-address service, service search, call center look - 2026-12-08

From the restaurant's logs and backup of 2026-12-07 (reviewed on a restored copy, `FalahReview_20261207`, not `Falah`) and the
owner's report: order د25 was edited after it was taken (4 items added); the total became about 630 ج but the driver's paper
asked for 80 ج. The owner approved eight changes, all in one Setup. No migration; no figure's formula changed.

1. **Driver's paper - amount to collect.** The till sends the order total as «paid» on a cash-on-delivery order (the call center
   sends 0); the paper printed total − paid, so an edited till order asked only for the difference, and an unedited one for 0.
   The paper now uses the same rule as the delivery board (`DeliveryFactsComposer.AmountToCollect`: the pending electronic part
   of an unpaid split, otherwise total − refunds). RED -> GREEN:
   `The_drivers_paper_asks_for_the_whole_order_when_the_till_sent_the_total_as_paid_and_the_order_was_edited` (read 150 ج for 300).
2. **Delivery receipt.** An unpaid cash-on-delivery paper prints «عند الاستلام» and no «المدفوع»/«الباقي».
   RED -> GREEN: `An_unpaid_cash_on_delivery_paper_prints_no_paid_amount`.
3. **Call center crash on switching screens** (Application Error at 13:15 on 12/7): the order panel subscribed to the cart again
   from `Unloaded`; it now only unsubscribes there, and subscribes while loaded. Run on screen: 18 switches, no crash.
4. **Editing an order - delivery service by typing** (some 350 services): the list became a search box in both apps (same
   spelling rules as the new-order screen, the fee in each suggestion, a whole name typed is a choice). RED -> GREEN:
   `The_delivery_service_of_an_order_being_edited_is_found_by_typing`.
5. **Saved address brings its service.** At the till, picking an address while the services list was loading put the service
   back to nothing; at the call center an address saved without a service kept the previous call's service. Now the address's
   own service, or for one saved without a service the service named exactly like its area, or none
   (`DeliveryServiceSearch.ForSavedAddress`). RED -> GREEN: 4 tests in `SavedAddressServiceTests`.
6. **Address without «المنطقة».** The area is printed as typed (`DeliveryRules.ComposeDeliveryAddress`); tests updated.
7. **English digits on the call-center PC.** Both apps already format money with the invariant culture; the Arabic-Indic digits
   come from that PC's Windows setting (Region → Additional settings → Numbers → «Use native digits»). To be set to «Never» on
   that PC; not a code change.
8. **Call center item cards like the till's.** The «الأكثر مبيعًا» mark on the card, the till's card width and price size, and the
   till's category-chip text colour and scroll bar. RED -> GREEN: `Call_center_marks_a_best_seller_on_its_card_as_the_till_does`.
   Screen scale, monitor contrast and the «المظهر» choice are set on the PCs by the owner.

- **Tests:** domain 682/682, client 653/653, both WinUI builds and the solution 0 errors, the 13 delivery, customer, driver,
  statement and printing integration classes 221/221 (26 min). The full integration suite was **not** run on this tree.
- **On screen** (scratch database `FalahUiReview_20261208`, dropped afterwards): call center - the item card with its mark; the
  edit dialog's service box (typed «الحى», chose «الحي السابع — 20 ج», saved; the order total went 50 → 70 ج); 18 screen
  switches without a crash. Till - the edit dialog's service box (typed «مدينه», «مدينة نصر — 30 ج» offered). Not run on screen:
  the saved-address pick, the papers (nothing printed).
- **Open:** whether خالد collected 635 or 80 for د25; whether the «فيزا» expense of 2,600 ج was card money; the owner's question
  on the delivery area.
- **Installer:** `Falah-Setup-0FF68F67FBFE44DB.exe` (SHA-256 `1035607D…3BEFA09`, 51 migrations - none new), from `0f1b756`
  plus these uncommitted changes. **Not yet installed** at the restaurant.

## Login stop raised, and a way in to dish costs - 2026-12-09 to 2026-12-11 (no new migration)

**Login stop.** Print agents holding an old print PIN stopped the call-center PC (14 h) and then the server PC itself
(22 h): every wrong PIN counts against the whole machine. The owner asked for the stop to stop happening, at the price of
the protection. `deploy/Install-Server.ps1` now writes `Security__Login__*` limits of 1000/5000 per machine and
5000/20000 server-wide (the ten-logins-a-minute rate limit is unchanged); `tools/Relax-LoginLock.ps1` does the same on
an installed server (`-Undo` removes it), `tools/Set-PrintAgentPin.ps1` checks a print PIN once and saves it for the
agents of a PC, `tools/Release-LockedMachine.ps1` releases a stopped machine. The code defaults are unchanged. The
scripts' parts were run against a stand-in server on the laptop; none was run here as administrator against a real
service. The owner ran `Release-LockedMachine` at the restaurant (it released); `Relax-LoginLock` not yet confirmed run.

**Dish costs.** No screen could create an ingredient, give it a price, or start a recipe, so none of the restaurant's 112
dishes had a cost (52 of them are sold in sizes). On «الوصفات والتكلفة»: «الخامات وأسعارها» (name, unit, estimated unit
price) and «+ تكلفة صنف جديد» (a dish or one size; ingredients, or one direct cost kept as a one-piece ingredient). A
recipe saved for a size is linked on the size only, measured against that size's price, and the coverage line counts a
sized dish as covered when every size has a recipe (`SaveRecipeRequest.VariantId`).

Evidence: `RecipeForSizeTests` 6/6 (watched failing first), `RecipeAuthoringTests` in client 665/665, domain 682/682.
Run on screen against a scratch database (since dropped): ingredient 400/kg, a size recipe of 0.05 kg (cost 20.00 on 40.00),
a direct cost 9.00 on 25.00, then a sale of the costed size - it went through and the ingredient balance went to -0.1 kg
(sales are not blocked by stock; balances stay negative until purchases are recorded).
The recipe, inventory, costing, menu, profitability, waste, yield, owner-dashboard and station-permission integration classes:
154/154 (17 min).

**Edit papers (owner, 2026-12-11).** «لم بعمل تعديل على اوردر عايز الذياده بس الى تطلع مش يطلع الاوردر تانى», then: «الزياده بتطبع
هي بس بملاحظاتها فقط بدون باقي الاصناف القديمه او ملاحظاتهم و لما يتلغي حاجه يتطبع الاوردر المعدل بدون ما يكتب ايه ملغي». This
replaces the in-place «زيادة +n» / «نقص» / «إلغاء» marks of 2026-12-02. Each edit paper is decided by its own changes (a kitchen by
its own items, the cashier's or call center's copy by all of them): only additions -> the added items alone, each with the
added quantity and its own notes, under «زيادة على الأوردر»; anything taken off (an item or part of a quantity) -> the whole
order as it now is under «الأوردر بعد التعديل», with nothing saying what went (`OrderAmendment.OnlyAdditions`,
`PrintRules.MarkAsEditPaper`, `PrintJobQueryService`). A priced customer receipt is never cut down to the additions; the
driver's paper and the pickup receipt still carry the whole order and its total. A first paper still waiting when the order
is edited prints once, as before, with the edited order.

Evidence: 4 integration tests in `DeliveryAmendmentTests` watched failing first (no title on the papers), then the class 21/21;
domain `OrderAmendmentTests` 11/11, domain 684/684. Nothing was printed on a real printer.

**Call center: a failed lookup is not a new customer, and «كرّر آخر أوردر» (owner, 2026-12-11, «اعمل 1 و 2»).**
1. The call center said «عميل جديد» for any failed phone lookup (no answer, 429, 401, 5xx), cleared the saved addresses, and the
   operator typed the address again - the likely cause of «العناوين المحفوظة اختفت» (2026-12-02). Now only a 404 is a new
   customer; anything else is a red «تعذر البحث عن العميل - مش معناه إنه عميل جديد» with the search button to retry
   (`CustomerLookupFailed`). The note now shows under the phone box in the order panel (it was only a tooltip). The till already
   told a 404 from a failure.
2. The phone lookup carries the caller's history (`CustomerDto.History`: orders made, cancelled ones not counted; the last
   order's date, number and lines - no money). The call center shows «عميل معروف - 5 أوردر، آخر واحد 10/12 (د25)» and a
   «كرّر آخر أوردر (د25)» button: the same items, sizes, quantities and notes go into the cart at today's menu prices, without
   that day's offers; gift lines are left out (the gift follows the new total); an item no longer on the menu or stopped today is
   left out and named. Wire change is additive (an older client ignores `History`); no new migration. Orders keep the phone as
   typed and the column is not indexed, so the lookup counts by a scan of `Orders` - fine at this restaurant's volume.

Evidence: client `CallCenterCustomerHistoryTests` 7/7 (written before the view-model change; they did not compile against the old
view model), client 672/672; integration `CustomerLastOrderTests` 3/3 (watched failing first with the history left out of the
lookup), with `CustomerVerticalSliceTests` and `DeliveryAmendmentTests` 40/40; the printing, pickup and delivery classes 301/301
(32 min, on the edit-paper change, before the customer change); call-center build 0 errors. Not run on screen. The full
integration suite was not run on this tree.

**Installer:** `Falah-Setup-61F7B7AA01D671E2.exe` (SHA-256 `C5D72EF9…875996`, 51 migrations - none new; supersedes `E523E4E3D03288E8`, adds the cash drawer on every cash order below), from `0f1b756` plus the
uncommitted work of 2026-12-08 to 2026-12-11 (login stop raised, dish costs, edit papers, call-center lookup and repeat). Solution
build 0 errors. **Not yet installed** at the restaurant.

**Checked, not changed (owner asked before switching them on, 2026-12-11).** Cash drawer: the till's «فتح الدرج» records the
request, but the pulse is sent only by a print agent with `CashDrawerKickEnabled` on, which Setup never sets - so no drawer opens
today; it opens on that button only, never by itself on a cash sale; the pulse bytes were never tried on the restaurant's
XP-80C. Fingerprint: nothing reads an attendance device; `/api/attendance/check-in` exists but no program calls it, so a device
switched on today puts nothing in Falah. Both need the owner's answer (device model; drawer on the button only or also on each
cash sale).

**Cash drawer on every cash order (owner, 2026-12-11: «كمان لوحده مع كل أوردر كاش يتدفع على الكاشير، وكل مره ولو كان زحمه
ومفتوح ولسه بيضرب اوردرات»).** Every order paid in cash at the till - a sale, or a pickup's collection, alone or as the cash part
of a split - queues a drawer opening in the same save as the sale (`CashSaleDrawer`, ids `cash-drawer-sale-<request>` /
`cash-drawer-collect-<request>`, so a replayed sale never queues a second one). Every time, even when the drawer is already
open. Card, transfer, cash on delivery, a pickup left to pay later and the call center open nothing. No reason, no manager, no
audit line of its own (the sale is the record); never touches money. It is sent like a hand-asked opening: only by the print
agent with `CashDrawerKickEnabled`, and only within `CashDrawer:KickMaxAgeSeconds` (30 s). `tools/Enable-CashDrawer.cmd` (new) is
run on the PC the receipt printer is plugged into: it sends one test pulse, asks whether the drawer opened, tries pin 5 and
DLE DC4 if not, then saves the one that worked, switches the drawer on and restarts that agent; none works -> nothing changes;
`Enable-CashDrawer.cmd off` switches it off.

Evidence: `CashDrawerOnCashSaleTests` 5 (4 watched failing first: no opening queued), with `CashDrawerVerticalSliceTests` 23/23;
checkout, pickup, shift-close, cash-flow, idempotency and split classes 136/136 (15 min);
`Enable-CashDrawer.ps1` run under Windows PowerShell 5.1 with the new build's print agent and a file in place of the printer:
"opened on the 2nd pulse" -> on with pin 5; "off" -> off; "none opened" -> settings unchanged; the agent accepts the switched-on
settings. **Not tried on the restaurant's XP-80C and drawer.**

On site, 2026-12-11 (server PC, XP-80C on USB, Windows printer "XP-80C", RAW): the tool now tries 8 pulses (pin 2 and pin 5 at
50/200/110 ms, DLE DC4 on both pins). None opened the drawer; the spooler took every one. The drawer ("seething", 12/24 V,
80-200 ms, pulse on pins 2 and 4) is in the printer's only RJ drawer port, its key at "Under Control", the tray latched. It opens
and closes with the key, but **no solenoid click** on any pulse: no current reaches the solenoid. The owner said the drawer had
been taken apart and put back. Likely an internal solenoid lead or the interface cable; a technician to check. Drawer opening
stays off (config restored by the tool) until a pulse opens it.

## Addresses and orders on both stations (owner, 2026-12-21)

Asked: «في حاجات بتفضل موجودة مابتتشالش بتلخبط في خدمة التوصيل», «مفيش مسح من العناوين المحفوظة ولا تعديل، ولو دوست على واحد
لازم تطلع». Same on the till and the call center; no new migration.

1. **Another phone, another customer.** Changing the phone used to keep the previous caller's name, address, notes and delivery
   service (with its fee). Now a different number clears all of them; the items stay. Details typed for a new caller survive the
   number being typed, a digit or two corrected, or the name typed first (`CallerPhone.MayBeSame`: up to two digits apart, the
   missing end free); an emptied box or a known caller's number changed clears at once.
2. **Known caller.** The till looks the customer up by itself once the phone is complete (as the call center did). The address
   used last is filled in with its service and fee, only into an empty form. A parked basket comes back with what was typed for
   it; its cards come back when the form is opened.
3. **Saved addresses as cards** (`SavedAddressCard`, both editors): the full address, its service and today's fee (or «محتاج
   تختار له خدمة التوصيل»), the one in the form marked. Pressing a card fills everything, even if it was chosen before.
   «تعديل» loads it into the form with a banner («حفظ التعديل» / «إلغاء»; closing the form also cancels and puts back what was
   there); «حفظ البيانات» saves a running edit first. «مسح» asks on the card («أيوه، امسح» / «لأ»); deleting the address in the
   form puts the next saved one in (or empties it), one typed over it stays. Server: `PUT` and `DELETE /api/customers/{id}/addresses/{addressId}`
   (`CustomerAddressHandler`): `pos` or `delivery_manage`, actor from the session, a deleted customer or another customer's
   address refused, area and street required, the service's name taken from the server, an edit equal to another saved address
   merges them, repeating either is harmless, an audit line with who and the address before/after. Orders keep their own address.
4. **Area from the service.** Choosing the delivery service fills an empty area with its name and follows a later change; an
   area typed by hand is never replaced.
5. **Waiting list quieter.** Finished orders (delivered or collected, no step left, no refund) fold into one line per column,
   «اللي خلصوا (N) - اعرضهم», which stays open across refreshes. Failed, returned, refund owed and anything with a step stay in
   sight; a search shows everything. Driver accounts unchanged. The call-center order panel shows where the order goes and the
   fee under the phone (it was only in a tooltip).

- **Tests:** client 696/696 (the 10 `CallerDetailsStaleTests` and the queue fold test written first and watched failing for the
  right reason; the refill after deleting the address in use was found on screen, its test watched failing, then fixed); domain
  684/684; solution and both WinUI builds 0 errors; integration `CustomerAddressEditTests` 10/10 with `CustomerVerticalSliceTests`
  and `CustomerLastOrderTests` (30 in all). The server tests were written after `CustomerAddressHandler`, not before it. The full
  integration suite was **not** run.
- **On screen** (scratch database `FalahUiReview_20261222`, demo users, dropped afterwards): call center - a known phone filled
  name, last address and fee (20 ج) and the panel line; the cards; pressing the other card (fee 30 ج); «تعديل» floor 1 -> 5 and
  «حفظ التعديل» (audit line written); Mona's phone left nothing of Ahmed's; a new phone emptied everything («عميل جديد»);
  «مسح» -> «أيوه، امسح» (one card left, audit line). Till - the lookup without «بحث», the card, address and fee 30 ج; a new phone
  emptied everything. Waiting list (call center) - «اللي خلصوا (2) - اعرضهم», opened, stayed open after «تحديث»; the driver's
  open account still shown. Not run on screen: the area filled from the service (unit tests only), the till's waiting list.
- **Installer:** not built - the owner said not to build it now (2026-12-22). Nothing committed or pushed.

## Addresses that correct themselves, with one-tap suggestions (owner, 2026-12-22)

Asked: «عايز ميكانيزم يظبط العناوين ويصحح ويرتبها... واحد أخد العنوان غلط السيستم يظبطه لوحده». Told first that without a map
the system cannot know the true address, only what it has already seen; six items proposed, owner: «كله، والاقتراحات بدوسة
تمام». No new migration. Old orders are never changed.

1. **Silent cleanup** (`AddressText`, Domain). A saved address is stored with single spaces, no tatweel, 0-9 digits, and the
   word a box already means taken off («عمارة ١٣» -> 13, «الدور 3» -> 3, «شقه 4» -> 4). The letters are kept as typed. A
   name that only begins like a label keeps every letter («عمر بن الخطاب», «عمارات العبور»). The order's address and every
   paper print each label once (it printed «دور الدور 3»); clean input prints exactly as before.
2. **One address, not two.** `CustomerRules.AddressMatches` compares `AddressText.Key`: أ/إ/آ/ا, ة/ه, ى/ي, «شارع»/«ش»,
   spacing and punctuation alike. «مدينه نصر، ش ورقه، ١٣» is the same saved address as «مدينة نصر، شارع ورقة، عمارة 13».
3. **Street suggestions** (`AddressSuggestions`, shared by both stations; streets from `GET /api/customers/address-hints`,
   `pos`/`delivery_manage`, read only, customers the owner deleted left out). «تقصد شارع عباس العقاد؟» for a close spelling
   used in the same area; while typing, the three most used streets of the area that begin with what was typed. A spelling saved
   once by mistake still gets the spelling most addresses use (found on screen, see below).
4. **Service suggestion.** «العنوان ده عادةً بيتبعت بخدمة مدينة نصر — 30 ج» when another or no service is chosen: the street's
   habit if it has two saved addresses or more, else the area's; at least two addresses and two thirds of them agree; a service
   switched off is never offered. Choosing it keeps an area typed by hand.
5. **Split the street.** «ورقة عمارة 13 دور 1 شقة 4» in the street box offers «وزّعهم» (only into empty boxes; «برج»/«مبنى»
   only with a number; a label inside a name such as «الدورة» is left alone). Each suggestion has «✕»; a dismissed one stays
   away for that caller. If the streets do not load, only the split is offered and no error is shown.
6. **Owner cleanup** (till, customers page, owner only; `GET /api/customers/duplicate-addresses` and
   `POST /api/customers/{id}/addresses/merge`, both `all`): each customer's addresses that look like one place
   (`AddressText.SamePlace`: same area, same or close street, no building/floor/flat that differs) side by side; «خلّي ده» then
   «أيوه، ادمج» keeps that one, takes any part it lacks from the others, keeps the latest use, removes the others and writes an
   audit line with who and both addresses. Repeating it changes nothing. Never automatic.

- **Tests:** domain 731/731 (`AddressTextTests` 47, written first, RED by compile; the label edge cases and the doubled paper label
  watched failing for the right reason before the fix); integration `AddressCleanupTests` 6/6 (watched failing: 404/405 and
  uncleaned values) and, with `CustomerAddressEditTests`, `CustomerVerticalSliceTests`, `CustomerLastOrderTests`,
  `DeliveryAmendmentTests` and `DeliveryOrderIntakeTests`, 72/72; client 713/713 (`AddressSuggestionTests` 13 and
  `AddressCleanupViewModelTests` 4 written first but RED only by compile, except the once-saved misspelling, watched failing);
  solution and both WinUI builds 0 errors. The full integration suite was **not** run.
- **On screen** (scratch database `FalahUiReview_20261222b`, demo users, dropped afterwards): the seed itself showed «شارع
  ورقة / عمارة ١٣ / الدور 1 / شقه 4» and «ش ورقه / 13 / 1 / 4» saved as one address «13, 1, 4». Call center, new caller:
  «عباس العقااد عمارة 9 دور 2 شقة 5» offered «وزّعهم» and the service; «وزّعهم» filled 9 / 2 / 5. Then the street alone offered
  nothing, because the misspelling had been saved once (Ahmed's twin) - test written, watched failing, fixed; after the fix
  «تقصد شارع عباس العقاد؟» -> «أيوه» corrected the street and «اختارها» chose «مدينة نصر» with its 30 ج, the typed area kept.
  Till, customers page as owner: «دوّر على العناوين المتكررة» showed Ahmed's two addresses; «خلّي ده» -> «أيوه، ادمج» left one
  address («عباس العقاد») with its service, one audit line, and no duplicates left. Not run on screen: the suggestions in the
  till's delivery form (same code and tests as the call center), the street list while typing.
- **Installer:** not built (owner, 2026-12-22). Nothing committed or pushed.

## Customer record and a warning for orders that never arrived (owner, 2026-12-22)

Proposed after the address work («فيه تطويرات تانية؟»); owner: «نبدأ بـ 1 و2». No new migration.

1. **Customers page record.** The page promised «سجل طلباته» and showed only addresses. Now: number of orders, first and last
   order (with its number), and what the orders came to after refunds, cancelled ones left out (`CustomerHistoryDto`:
   `FirstOrderAtUtc`, `OrdersTotalPiastres`; defined in `docs/METRIC_DEFINITIONS.md` «Customer record»; not a sales figure).
2. **Warning while taking an order.** When deliveries of this customer failed or came back before (final states, counted from
   the delivery rows because a failed cash order is voided), the call center (under the phone and in the form), the till's
   delivery form and cart, and the customers page show in red «⚠ العميل ده فيه أوردر ما اتسلمش قبل كده (التاريخ: السبب)» or
   «... فيه N أوردرات ما اتسلمتش قبل كده - آخر مرة ...». It goes with the next caller. The text is `CustomerRecordText`
   (shared by both stations).

- **Tests:** integration `CustomerLastOrderTests` 6/6 (three new, watched failing for the right reason), with
  `CustomerVerticalSliceTests`, `CustomerAddressEditTests` and `AddressCleanupTests` 38/38; client 719/719 (`CustomerRecordTests`
  6, RED by compile first); domain 731/731; solution and both WinUI builds 0 errors. Full integration suite **not** run.
- **On screen** (scratch database `FalahUiReview_20261222c`, dropped afterwards; orders through the real checkout and delivery
  calls: one delivered, one failed «العميل رفض الاستلام», one open): the lookup answered 2 orders (the failed one voided),
  150.00 ج, 1 undelivered with its reason. Call center: the red warning under the phone; another number removed it. Till
  customers page: the record lines and the red warning. Not run on screen: the warning in the till's delivery form and cart.
- **Installer:** not built. Not committed yet.


## The customer bar: one place for a delivery's customer, on both stations (owner, 2026-12-25)

Reported: «الخدمة القديمة بتفضل» (the previous caller's delivery service stayed, on both stations), then «نعيد ترتيب جزء ده ...
خليك انت مكان اللي بيستخدم». Owner chose the customer bar, the one-line address and the keyboard («اعمل التلاته»), and allowed
any order taker to merge look-alike addresses («أي موظف»), audited. Design `docs/superpowers/specs/2026-12-25-delivery-customer-bar-design.md`,
plan `docs/superpowers/plans/2026-12-25-delivery-customer-bar.md`. No new migration.

1. **The stale service.** The service boxes bound their text one way, so focusing the box brought the old service back. All four
   service boxes are two-way now; a new number empties the name, the address, the service and the area.
2. **The bar.** Above the menu on both stations, for a delivery: one search box (digits = the phone, letters = a name or a
   street; `GET /api/customers/search`), the name, «العناوين المحفوظة (N)» with the cards (pick / «صلّح» / «مسح», look-alike pairs with
   «خليهم عنوان واحد», «+ عنوان جديد»), the address in one line as the caller says it with what was understood under it as chips
   (`AddressLine.Parse/Compose`), the service and the area. Fixing a saved card is «صلّح العنوان ده» (changes it in place) or «احفظه عنوان
   جديد»; while a fix is open the order waits («ناقص: احفظ تصليح العنوان الأول»). The till's delivery dialog is gone.
3. **Ready or missing.** Above the register / pay button: «✓ جاهز • التوصيل N ج» or «ناقص: ...» naming the first missing part (the
   server's order: phone, name, service, area, street). The call center's «تسجيل» and the till's payment open only when ready.
4. **Keyboard.** Enter in the search takes the first row (or starts a new customer and goes to the name); Enter moves name → address
   → service; after the customer the cursor is in the menu search, where Enter adds the first item; F12 registers (call center) or
   opens payment (till); Esc closes the search list.
5. **Merge** is allowed to `pos` / `delivery_manage` (was owner-only) and audited with who merged.

Found on screen and fixed (each with a test watched failing first):
- the saved-addresses list opened **empty**: the flyout bound through `ElementName=Root`, which finds nothing in a popup; its buttons
  now go through the bar's code-behind (`The_saved_addresses_list_binds_nothing_through_an_element_name`, both bars); the list was
  also wider than a flyout allows (456) and cut «مسح» off — now up to 560;
- no service suggestion for a new customer: suggestions needed the area, which only comes from the service, and the bar takes the
  address first; with no area the street's own habit in any area now suggests the service
  (`Before_a_service_gives_the_area_the_streets_own_habit_suggests_the_service`);
- after «خليهم عنوان واحد» the kept address in use gained «عمارة 7» but the line kept the old text; it is shown again when the form
  still shows it untouched (`The_kept_address_in_use_shows_the_parts_the_merge_brought`).

- **Tests:** client 781/781; domain 776/776; solution build 0 errors, both WinUI x64 builds 0 errors / 0 warnings. Integration
  `Customer|AddressCleanup|Delivery` classes 209/210 in one run (38 m) - the one failure a 500 in `AddressCleanupTests` setup after
  13 s while builds and the apps ran; that class alone 8/8. Full integration suite **not** run.
- **On screen** (scratch database `FalahUiReview_20261225`, dropped afterwards). Call center: a known number + Enter filled name,
  address, service and «✓ جاهز • التوصيل 30.00 ج», cursor in the menu search; the service changed by typing, then another number - the
  bar empty (the reported bug gone); a new customer typed «الطيران عمارة 9 دور 3» - chips and «العنوان ده عادةً بيتبعت بخدمة مدينة نصر»,
  «اختارها» made it ready; «كبدة» + Enter added the item, F12 registered «د1»; «صلّح» on a card + «صلّح العنوان ده» changed it (still one
  card); «خليهم عنوان واحد» as the cashier left one card «ش الطيران، عمارة 7». Till (dark theme): the same fill and focus, delivery →
  takeaway → delivery gave an empty bar, the list showed the merged card, item + F12 opened payment at 75.00 ج and the order was
  saved (scratch DB: building 7, fee 30.00, total 75.00). Not run on screen: the merge refill fix (client tests only), deleting a card
  from the new list, the till's search by name. Screenshots under `artifacts/ui-20261225-customer-bar/`.
- **Installer:** not built. Not committed yet.

### The bar folds into one line when it is ready (owner, 2026-12-25: «شايف انها اخده جزء كبير فوق»)

*Superseded the next day by the customer window below; kept as the record of what was run.*

The owner chose «يتلم لوحده» over a smaller two-row bar. A ready bar not in use is one line - «✓ name • phone • address، area • خدمة X
N ج» (and «ملاحظات: ...» when there are notes) - with «✎ تعديل»; the menu moves up by about two thirds of the bar. Rules
(`CustomerBarRules.Summary`, `IsCustomerBarCollapsed` / `CustomerBarFocusChanged` / `ExpandCustomerBarCommand` in the shared
`*ViewModel.SavedAddresses.cs`): it folds when it becomes ready while the focus is outside it (a known customer found after Enter) or
when the focus leaves a ready bar; it never folds while it is being typed in or while the saved-addresses list is open; it opens on
«تعديل» (cursor in the search box) and by itself as soon as anything is missing (another number, a new order, takeaway, a service taken
off). The red warnings (failed lookup, undelivered orders), the saved-address and service errors and «كرّر آخر أوردر» (call center)
stay in sight when folded; the chips, suggestions and the look-alike hint only when open.

Found on screen and fixed:
- the call center **crashed** (`Microsoft.UI.Xaml.dll`, 0xc000027b) when Enter on a known number moved the cursor to the menu: the bar
  was folded inside the focus-change event, hiding the element losing the focus. The fold now waits until the focus has moved
  (`DispatcherQueue`); run again on screen, no crash. No unit test can reach this (view code-behind); checked on screen only.
- the till's bar always had an **empty line under it** (from the bar work above): its error line was shown by `DeliveryServicesError`,
  which the till does not have, so the binding failed and the line stayed visible. It is now shown by its own `DeliveryError`
  (`A_message_line_shows_only_with_its_own_text`, watched failing first on the till's bar).

- **Tests:** client 793/793 (6 view-model tests and 2 rules tests watched failing first - missing members; 4 XAML checks); both WinUI x64
  builds 0 errors / 0 warnings. No server change; domain and integration not rerun.
- **On screen** (scratch database `FalahUiReview_20261225b`, dropped afterwards). Call center: known number + Enter - folded line, cursor
  in the menu search; «تعديل» - open with the cursor in the search box, stayed open; «العناوين المحفوظة» opened while ready - no fold;
  an item clicked - folded; F12 registered «د1»; the next order started open and empty; a new customer typed by hand stayed open
  while typing and folded when the menu was clicked; «د2» saved (الطيران 9/3/5, مصر الجديدة, fee 25.00, total 50.00). Till: Sara's
  number folded the bar with no gap under it; «تعديل» showed the look-alike hint; an item folded it; F12 opened payment at 75.00 ج,
  «د3» saved; the next order open and empty. Not run on screen: a folded bar with a red warning (XAML check only), «كرّر آخر أوردر» on
  the folded line (no customer with orders), keyboard-only Tab to «تعديل». Screenshots `fold*.png`, `tfold*.png` in
  `artifacts/ui-20261225-customer-bar/`.
- **Installer:** not built. Not committed yet.

### The bar back in its old place, as a window (owner, 2026-12-26: «حلو الى انت عامله بس خليه زى مكان مش فى الشاشه فوق»)

Asked where, the owner chose «زي ما كان قبل كده». Nothing of the customer is above the menu any more: the menu starts at the top
again. Where the delivery details button was (till cart panel, call-center order panel) there is one line, «name • phone • address،
area • خدمة X N ج» (`CustomerBarRules.SideLine`; «دوس هنا واكتب بيانات الزبون» while empty) with «✎ تعديل», and the red warning
under it. Pressing it opens «بيانات الزبون والتوصيل», a window with the bar of 2026-12-25 inside, unchanged (search, name, address line
with chips, saved cards, suggestions, look-alike merge, «كرّر آخر أوردر»), and the readiness line with «تم» at the bottom.

Rules (`IsCustomerWindowOpen`, `OpenCustomerWindow` / `FinishCustomerWindow` / `CloseCustomerWindow` in the shared
`*ViewModel.SavedAddresses.cs`; the fold of 2026-12-25 is removed):
- it opens by itself when delivery is chosen, on a new order after a delivery, on the call center's first delivery once the shift is
  open, when something goes missing after it was ready, and on pay / «تسجيل» with something missing (the button is usable again and
  opens the window on what is missing, as the old dialog did; 2026-12-25 it was greyed out). Nothing opens while an operation is in
  flight; the window opens as soon as it ends (`RefreshOperationState`). A put-back basket does not open it.
- it closes on «تم» once nothing is missing (with something missing it stays and says what), on × or Esc (an open list first),
  on a known customer chosen with Enter when nothing is missing, on F12 when ready (which goes on to the payment / registers), and
  on takeaway.
- the typing goes into it when it opens (search box, or the first missing field) and back to the menu search when it closes.

Found on screen and fixed:
- after login the first window opened before the order screen existed, so the cursor was on a header button: the screen now puts
  the focus in the window when it loads and retries for about two seconds;
- after «د1» the window did not open for the next order (the order is cleared while it is still being sent) -
  `After_a_delivery_is_sent_the_window_opens_for_the_next_one`, watched failing first;
- Esc did nothing in the window (the search box takes it before the screen's shortcut; on the till the window is outside the grid
  that holds the shortcuts, so F12 would not have worked either): the window takes Esc and the till's F12 itself
  (`OnCustomerWindowKeyDown`); run again on screen.
- the content touched the window's edges (margin).
Superseded test: `Choosing_delivery_on_the_till_opens_no_dialog` (the 2026-12-25 ruling) removed; `Choosing_delivery_opens_the_window`
says the opposite.

- **Tests:** client 799/799 (new view-model and rules tests failed first on missing members; the reopen test failed first on its
  assertion); both WinUI x64 builds 0 errors / 0 warnings. No server change; domain and integration not rerun.
- **On screen** (scratch database `FalahUiReview_20261226`, dropped afterwards). Call center: the window opened by itself after login
  with the cursor in the search; a known number filled it, Enter closed it and the typing went to the menu search; F12 registered
  «د1» and «د2», each time the window opened for the next order; a new number with Enter went to the name box; «تم» with the name
  missing stayed open; name, address line (chips) and service typed - stayed open while ready; «تم» closed it; «✎ تعديل» opened it;
  Esc closed it. Till: «توصيل» opened it; Sara's number + Enter closed it; «تعديل» showed the look-alike hint; Esc closed it; F12
  inside the window opened the payment at 75.00 ج; «د3» paid, the window opened for the next delivery. Orders in the database: د1, د2
  أحمد عباس العقاد 12/1/4 مدينة نصر, fee 30.00, total 75.00; د3 سارة الطيران, fee 30.00, total 75.00. Not run on screen: the red
  warning under the line, «كرّر آخر أوردر» in the window, pay with something missing (view-model tests only). Seen, not changed:
  when the program comes back to the front the cursor can land on a header button, not in the window. Screenshots in
  `artifacts/ui-20261226-customer-window/`.
- **Installer:** not built. Not committed yet.

### The whole program redrawn, baskets at the call center, and what the video had (owner, 2026-12-26)

Owner: «عايز اقوى الديزاين», not like anyone, no food photos, every screen's arrangement kept («الدليفرى سيبو بنفس التقسيمه»),
baskets at the till **and** the call center, and «لو فى حاجه فى الفيديو وناقصه عندنا اعملها» (a competitor's advert). Six drawings
were approved before any code.

- **Look:** one idea, the sandwich's layers, drawn in code (`Falah.Client.Shared/Design`: `IngredientPalette`, `LayerPainter`,
  `LayersView`). An item's card, its section, the open order above its total, the payment window, the login screen, the dashboard's
  first figure and each stage of the waiting list carry their own layers. Font Alexandria (OFL, `Brand/Fonts`), house green with gold
  for the one button that commits, light and dark. The three style files stay identical in both clients. WinUI's own accent
  (check marks, the line under a focused box) is the house green instead of the Windows accent. **The colours were inferred from item
  names; the owner has to look at them, «مكس فالح» first.**
- **Call-center baskets** (`CallCenterViewModel.Baskets.cs`): several orders open, each with its items, caller, address and service;
  switching is refused while an operation is in flight or an address is being edited.
- **From the video:** «الأقل مبيعًا» beside «الأكثر مبيعًا» in the reports (`GET /api/reports/slow-items`, `reports_view`: the ten
  slowest items now on sale, starting from the menu so an item with no sale is listed with zero, and how many sold nothing; same sales
  as the best-seller list, matched by product id); the count of items at or under their minimum on «المخزون» in the bar; four
  shortcuts on the dashboard (till, waiting list, stock, daily statement) with the bar's own counts, only for screens the user has.
- **In the video and not done:** kitchen screen (cancelled by the owner 2026-09-12), dine-in tables, priced add-ons per item, several
  branches with stock transfer, reading a menu from a photo by AI (needs internet and a paid service). Asked, answer awaited.
- **Found on screen and fixed:** a style for Expander closed the till and «كشف اليوم» on opening; a converter that exists only at the
  till closed the call center (`XamlResourceKeyTests` now checks every key a view names in both clients); dark text on green footers;
  the menu editor's open tab could not be seen and its item names stood on the left.
- **Tests:** client 828/828, domain 776/776, both WinUI x64 builds 0 errors, report classes (`ReportingVerticalSliceTests`,
  `PeriodTotalsConsistencyTests`) 27/27. No migration. Full integration suite not run.
- **On screen** (scratch database `FalahUiReview_20261226b`, dropped afterwards): all 26 till screens in light and dark; takeaway
  «#5» paid in cash (115.00 ج); delivery «د4» registered at the call center (90.00 ج) with a second basket kept beside it; orders
  list, waiting list, customer window, menu editor. Switching menu sections 44 times: median 111-112 ms against 108-111 ms for the
  old look. Not opened in the new look: refund, shift close, edit order, driver settlement and purchasing windows. Nothing printed.
  Pictures in `artifacts/ui-20261226-redesign/`.
- **Installer:** not built. Not committed.

### Design and code review before approval (owner, 2026-12-26: «تراجع على الديزاين كلو ... وبعد كده تراجع ملفات الكود»)

After the redesign was finished, every screen of both clients was opened again on a scratch database (`FalahUiReview_20261226r`)
and the whole uncommitted change was reviewed for mistakes, duplicates and speed.

- **Fixed on screen:** a floating «F11» key tip over every screen (older than the redesign; `KeyboardAcceleratorPlacementMode`
  hidden on the window's root); square hover/press rectangles behind the rounded item cards and section pills; small windows
  (order lookup, order details, shift close, add expense, PIN change, purchasing and stock windows) sized to their content instead
  of filling the screen's height; table column titles wrap instead of being cut; check-box labels level with the box; the stock and
  recipe search hints centred; the drivers window («تسوية السائقين» / «السائقون») has a title, an × and closes on Esc; the refund
  amount's label no longer grows with its large box; after login the till's focus is on «البحث عن صنف» (it was on «قفل», whose tip
  covered the search box); order details show «التوصيل» and «الخصم» above the total when there are any (د7: 120 + 30 = 150.00 ج);
  the address hint names all its parts. A shared header template for every text box was tried and taken back: boxes without a
  label showed a type name.
- **Fixed from the code review** (each with a test that failed first):
  - the one-line address: a saved landmark written without «جنب/أمام…» was lost or joined to the street on the first edit (it is now
    written after «علامة», which opens a landmark and is not kept); a building or floor said after the landmark stayed in the landmark
    (now taken out, unless the landmark is itself a building: «جنب عمارة 12»); «عمارة 12 دور 3» with no street became the street and
    the order counted as ready (the parts are kept and the line says «ناقص: الشارع») - `AddressLineTests`,
    `CustomerBarViewModelTests.Parts_typed_without_a_street_are_kept_and_the_street_is_missing`;
  - call center: F12 registered the order behind «مسح الأوردر؟», the size picker, the quantity pad or the order lookup
    (`CanRegisterByKey`); a basket's payment (cash / wallet) went with the next basket; switching back to a basket put the saved name
    back over the name typed for that call - `CallCenterBasketTests`;
  - both stations: Enter after a search that failed cleared its warning and started a new customer; now the warning stays -
    `CustomerSearchViewModelTests.Enter_after_a_failed_search_keeps_the_warning_and_starts_no_new_customer`;
  - till: the customer of a delivery is saved after the sale; a save that failed was shown nowhere, now it is said under the order -
    `CustomerBarViewModelTests.A_customer_not_saved_after_a_delivery_sale_is_said_under_the_order`;
  - server: a phone searched with a dash or a plus («0101-234», «+010…») was searched as a name and found nobody -
    `CustomerSearchTests.A_phone_written_with_dashes_spaces_or_a_plus_searches_phones`;
  - speed: «الأقل مبيعًا» added its sales up in memory from every line sold in the range; the database adds them up now (same result,
    `ReportingVerticalSliceTests` 25/25).
- **Seen and left as they are:** a building of two words («12 أ») reads back as «12» in the one-line address (rare; the separate
  boxes keep it); the call center has always saved the customer after the order without saying when that fails (older than this
  work); the customer search compares names in memory over all customers (fine for one restaurant's customers); the two clients keep
  their own copies of the same view-model code, as before (the bar and search files are kept identical). The item-card drawing is
  painted once per size and shared by every card. Pending owner decisions are unchanged.
- **Tests:** client 834/834, domain 781/781, solution build 0 warnings / 0 errors, both WinUI x64 builds 0 errors; integration
  classes `CustomerSearchTests` 9/9 and `ReportingVerticalSliceTests` 25/25. Full integration suite on a scratchpad copy taken
  before the review fixes: 1299/1300 in 3 h 24 m; the one failure (`ReportExportTests`, the client aborted after 100 s while
  seeding) passed when rerun alone. After the review fixes, in the repository: `ReportExportTests` and every `Customer*` class
  71/71.
- **Not done:** no installer, not committed. Nothing printed. Pictures in `artifacts/ui-20261226-design-review/`.

### One copy of each program on a computer (owner, 2026-12-26: «مش عايزه يتفتح، يقوله فى واحد مفتوح»)

Clicking the till or the call center while it is already open used to open a second copy. Now the second start shows
«نقطة البيع مفتوحة بالفعل على الجهاز ده.» / «الكول سنتر مفتوح بالفعل على الجهاز ده.», brings the open copy to the front once OK is
pressed (a copy put in the taskbar by «تصغير» comes back) and ends before it reads anything, so two copies can no longer share one
queue of unfinished money commands. `Falah.Client.Shared/SingleInstance.cs` (a named Windows mutex per session, released by Windows
even after a crash), called first in each `App()`. The till and the call center have separate names: a computer that runs both keeps
both. The print agent is unchanged.

- **Tests:** `SingleInstanceTests` 3/3 (failed first: the file did not exist); client 837/837; both WinUI x64 builds 0 errors.
- **On screen:** till opened twice - the message, one process left after OK; again with the message left open (it stays until OK);
  call center opened twice while the till was open - the message, one call-center process left after OK. Picture
  `artifacts/ui-20261226-design-review/r_single.png`. The «OK» button follows the Windows language.
- Committed and pushed as `9a077b5` with everything above it from 2026-12-25/26. Installer `Falah-Setup-9F75D713FA1EDD3F.exe`
  (from clean `9a077b5`, SHA-256 `502FCDCC25720FB815667AE055C568C1641B8BBE42B4E73BA2985F1CE8231C2B`, 51 migrations, none new),
  copied to `D:\Fale7\Falah-Setup-9F75D713FA1EDD3F\` and checked against its hash there. Not yet installed.

### No more sudden reload of the menu and the waiting list (owner, 2026-12-26: «حل مشكلة الريلود المفاجئ اللي بيحصل كل شوية»)

The owner asked whether the background check could stay while the screen reload goes («منأثرش على الفحص ... ونلغي ريلود الـ UI»). The
checks are unchanged: the menu is still read every minute (`MenuRefreshInterval`), the waiting list every 30 seconds
(`AutoRefreshInterval`), each timer started on `Loaded` and stopped on `Unloaded`. What changed is what a reading does to the screen:

- **Cause.** The minute menu reading cleared and refilled every section chip and item card (`Categories`/`CategoryTiles`/
  `VisibleProducts`); the 30-second reading covered the list with «جاري تحميل الطلبات...» and rebuilt every column and card
  (`QueueColumns`, the driver rows). The drawn cards made this visible as a reload, and the lists jumped back to the top.
- **Now.** `Falah.Client.Shared/CollectionSync.cs`: a server answer is fingerprinted (its JSON); a list is brought to the new answer
  in place, and an item whose answer did not change keeps its object, so it is not cleared or redrawn. Till and call center:
  - menu: the same menu and taxes as last time change nothing (no list event, no selection change); one changed item replaces only
    its own card; the selected section is matched by id; the in-order counts stay.
  - waiting list: «جاري تحميل الطلبات» shows only for the first reading, while nothing is on screen; the five columns are made once;
    an order the server describes as before keeps its card (`QueueCard.Key`), a moved order leaves one column and enters another,
    column headers and «اللي خلصوا» follow by property notifications, the minutes on a kept card still move (`QueueCard.Tick`), a
    driver whose account did not change keeps his row.
  - audit 2026-12-27: because the list is no longer covered during a reading, a press can land while a reading holding the old
    answer is still running; the reading after the press used to be dropped (the card showed the old step for up to 30 s). It now
    runs as soon as the running one ends (`_readAgain`).
- **Tests:** `CollectionSyncTests` 6, `MenuQuietRefreshTests` 5, `QueueQuietRefreshTests` 10 (all failed first for the reason under
  test; `Till_a_card_still_counts_what_is_in_the_order_after_a_change` passed first and is kept as a guard); client 858/858; both
  WinUI apps build in Release x64 with 0 errors and 0 warnings.
- **Not done:** not run on screen yet (the running demo apps held the Debug build); scroll position kept is expected from the code,
  not seen. Not committed, no installer.

### Delivery back as it was before 25 December (owner, 2026-12-27: «رجع الديلفري او التوصيل زي ما كان»)

The owner's answer on 2026-12-26 was «زي قبل 25 ديسمبر بالظبط», confirmed after the reload fix. The delivery customer is taken as at
`700d5ea` again; the customer bar and window of 2026-12-25/26 above are gone from both stations.

- **Till:** «بيانات التوصيل» in the order panel opens `DeliveryDetailsView` again (restored from `700d5ea`; the service box binds
  `DeliveryServiceQuery` two-way). The customer is saved when the dialog is saved, as before. Removed: `CustomerBarView`, the customer
  window in `CashierView`, its Esc and F12 handling, `CashierViewModel.CustomerSearch.cs`; the delivery/saved-address/hold/state/
  checkout view-model files are back to `700d5ea`. Kept from after it: going back to takeaway empties the address, the service and its
  fee (the stale-service fix), menu search takes the typing when the till comes on screen.
- **Call center:** phone and name in the order panel and the «بيانات العميل والتوصيل» dialog (`CallCenterDeliveryEditorView`, with
  the saved address cards), as at `700d5ea`. Removed: `CallCenterCustomerBarView`, the customer window, `CallCenterViewModel.CustomerSearch.cs`,
  the «جاهز / ناقص» line above «تسجيل». Kept: several baskets, F12 registers the order (not behind a dialog), «كرّر آخر أوردر», the red
  warning for orders that never arrived, the redesign.
- **Shared:** `Falah.Client.Shared/CustomerBar.cs` deleted; `AddressSuggestions.cs` back to `700d5ea`; the clients' unused
  `SearchCustomersAsync` removed. Left in place, unused by the clients: the server's `GET /api/customers/search`, Domain `AddressLine`
  (with their tests), and the look-alike merge for `pos`/`delivery_manage` on the customers page (owner decision of 2026-12-25).
- **Tests:** the bar's tests deleted (`CustomerBar*`, `CustomerSearchViewModelTests`, both `*CustomerBarXamlTests`); six test files
  restored from `700d5ea`; new `DeliveryLeftoverTests` (another number empties the address and the service on both stations; leaving
  delivery on the till and coming back starts empty). Client 778/778; both WinUI apps build in Release x64 with 0 errors and 0 warnings.
- **On screen (2026-12-27, scratch database `FalahDemo_20261227`, two delivery services added through the API as the demo owner):**
  till - takeaway → «توصيل» opens «العميل والتوصيل» with the old fields; phone, name, street, building/floor/flat typed, service picked
  from the suggestions («مدينة نصر – 30 ج»), saved; the order panel shows «زبون تجربة · 01012345678», the footer adds 30.00 ج; the
  customer and one address are on the server. Call center - the same phone in the order panel finds the customer, fills name, address
  and service; the details window shows the saved address card with «تعديل»/«مسح»; a sandwich registered as a delivery order of
  55.00 ج (30.00 ج delivery) with the full address. Pictures `artifacts/ui-20261227-delivery/`. Not committed, no installer.

### Section icons back on the tabs, a food drawing on cards without a photo (owner, 2026-12-27)

«رجع الأيقونات اللي كانت في التابات ... وغير الصورة الافتراضية لكروت المنتجات». Both stations: each section tab shows the icon set for
the section in the menu again (`Category.Icon`, as before the redesign) instead of the small layers circle. A card with no photo shows
a drawing of the kind of item instead of the coloured stripes - a sandwich, a rolled bread, a plate, a skewer or a drink
(`Falah.Client.Shared/Design/FoodKinds.cs` reads the item's name, then its section; `FoodView.cs` draws it in the item's colour from
`IngredientPalette.FirstLayer`). A photo the owner uploaded still covers it. Decoration only.
- **Tests:** `FoodPictureTests` 18 (all failed first: the rule returned «sandwich» for everything and the views had no icon or drawing);
  client 796/796; both WinUI apps build in Release x64 with 0 errors and 0 warnings.
- **On screen:** till and call center, sections «ساندوتشات فالح» and «مشويات فالح» (pictures `artifacts/ui-20261227-delivery/03_till.png`,
  `11_grill.png`, `20_cc.png`). Seen: a whole chicken in «مشويات» is drawn as a skewer; an offer pill covers the lower half of the
  rolled bread.

### Seven changes from the owner's trial (owner, 2026-12-27: «ابدأ في السبع تعديلات»)

From the owner's trial of the redesign: «هنشيل الجزء اللي فالسله اللي تحت ... شيل الوان الرينبو ... من اي شئ جوه السيستم», a test order
that came back in the basket, permissions that changed only after signing out and in, and the delivery service written into «المنطقة».
Option «ج» chosen for the lock (ask when an order is not registered).

1. **No strip under the basket** - `OrderStrata` gone from both order panels (`CartPanelView`, `CallCenterOrderPanelView`) and the
   coloured line marks with it; the checkout band gone from `CheckoutView`.
2. **Plain login background** - both `LoginView`s on `ShellBackgroundBrush`; no layers.
3. **No layers anywhere** - waiting-list column heads are a plain header colour (both `DeliveryView`s); the owner dashboard's
   shortcuts show a plain icon (🛒 ⏱ 📦 📋) and its headline has no layers. Kept: section icons and food drawings. `LayersView`,
   `LayerPainter`, `IngredientPalette` stay in the code (the food drawings use the palette) but no screen draws layers
   (`NoLayersOnScreenTests` reads every view).
4. **The service no longer fills «المنطقة»** (both stations' `*ViewModel.SavedAddresses.cs`); the area stays what was typed.
5. **Live permissions** - new `GET /api/auth/me` (the session's own user, read from the database each time). Both stations ask every
   minute and apply a change without signing out: the bar, the screens and the buttons follow; a screen whose permission went closes
   to the first allowed one; a user left with no screen on that station goes back to the login with the reason. Nothing is applied
   while a money operation is unresolved, the lock question is open or (till) the payment window is open - it waits for the next minute.
6. **«قفل» asks** when a basket holds an order that was not registered: «فيه أوردر مش متسجّل ... لو قفلت هيتمسح. تمسحه وتقفل؟» with
   «امسح واقفل» / «رجوع». Locking also forgets the last «اتسجل الطلب» card, so the next user does not see it.
7. **Quiet updates inside cards** - a product card keeps its place and changes only what changed (price, offers, picture, name); the
   same for section chips, waiting-list cards and driver rows. The order history (both stations) and the owner dashboard are now
   read again every minute while open, without the loading state: a row or card whose content did not change keeps its object;
   a changed order's row is replaced as one row; the dashboard's attention list stays open or folded as the owner left it; a failed
   reading leaves the screen as it is.

- **Tests (each failed first for the reason under test):** `NoLayersOnScreenTests`, `CallerDetailsStaleTests`
  (`Choosing_the_service_never_writes_into_the_area`), `LockAsksAboutUnregisteredOrderTests` 9, `LivePermissionsTests` 8,
  `MenuQuietRefreshTests` (+2), `QueueQuietRefreshTests` (+3), `HistoryQuietRefreshTests` 7; integration `CurrentUserEndpointTests` 2.
  Client 888/888, domain 781/781; integration `CurrentUserEndpointTests` + `AuthenticationTests` 12/12; `Falah.sln` builds with
  0 errors; both WinUI apps build in Release x64 with 0 errors.
- **On screen (scratch database `FalahDemo_20261227`, never `Falah`):** till and call-center login without the rainbow; call-center basket
  with two items and no strip; «قفل» shows the question, «امسح واقفل» then login shows an empty basket; waiting-list heads plain; the
  cashier's `delivery_manage` removed in the scratch database - within a minute, without signing out, the waiting-list tab went and
  the screen returned to «تسجيل طلب»; a price changed in the scratch database from 25 to 30 - within a minute the same card read
  «30.00 ج»; the till owner dashboard with plain shortcut icons. Both changes put back afterwards. Pictures
  `artifacts/ui-20261227-seven/`. Not seen on screen: the till's lock question and basket, the area field, the minute reading of the
  history and dashboard (covered by the tests).
- **Review before shipping (2026-12-27, `/code-review high` over everything since `9a077b5`):** two findings.
  1. «امسح واقفل» locked the station without emptying the basket while the payment window (till) or a saved-address edit
     (call center) was open, so the order came back at the next sign-in. Fixed: nothing is locked then; the question says
     «فيه نافذة دفع مفتوحة. اقفلها الأول وبعدين دوس «قفل» تاني.» (`DiscardUnregisteredOrders` returns whether it emptied).
     Tests `Till_discard_and_lock_with_the_payment_window_open_keeps_the_order_and_says_why`,
     `Call_center_discard_and_lock_while_a_saved_address_is_being_edited_keeps_the_order_and_says_why` failed first.
  2. Going back to a held delivery basket on the till does not look the customer up again (the red warning and saved cards show
     only once the delivery dialog is opened). Not changed: the till's `Restore` is the same as at `700d5ea`, the version the owner
     asked to have back and that runs in the restaurant. Recorded as an open point.
- **On screen after the fix (till, scratch database):** basket with two items and no strip; payment window open + «قفل» +
  «امسح واقفل» → the station stays open with the explanation; payment closed, «قفل», «امسح واقفل», sign-in → empty basket; delivery
  dialog, service «مدينة نصر — 30 ج» picked from the suggestions → «المنطقة» stays empty. Pictures 11-15 in the same folder.
- **Full integration suite (scratchpad copy taken before the review fix, which touched only the clients; 2026-12-27):** 1304/1305 in
  3 h 29 m. The one failure, `EndpointReadGateCoverageTests`, was the new `GET /api/auth/me` missing from the list of reads open to
  any session; added with its reason (the session's own user and permissions, as login returns them, no PIN). That class with
  `CurrentUserEndpointTests` and `AuthenticationTests` then 13/13.
- **Shipped:** committed as `bd2f9ef`; installer `Falah-Setup-DD43C4D3ECDE46A1.exe` built from that clean commit (SHA-256
  `212F77FEFAFFA8545FAFA2277D9DB5292345C5E2C61172DB4CC1EF19A856B3B2`, 51 migrations, none new), copied to
  `D:\Fale7\Falah-Setup-DD43C4D3ECDE46A1\`. Not yet installed on the restaurant PCs.

## Black and white with gold (owner, 2026-12-27)

- **Asked:** «خلي الديزاين ابيض واسود», then «خلي فيه حاجات دهبي», «الرسومات زي ما هي», and «أيقونات الأقسام الايموجي ... سيبها ملونة
  زي ما هي». Plan agreed before the change (owner: «اعمل»).
- **Done (both clients, colours only, no behaviour):** `Styles/Colors.xaml` (one file, both apps) - the house green is black, the
  green and cream surfaces white and light grey, text black and greys; payment-method and «في الطريق» colours greys; the dark theme
  the reverse. A quiet metal gold `#D4AF37` (was the bright `#FFB800`) on the last step of an order (pay/register buttons), the
  open screen's line on the top bar, the chosen category (black chip, gold name and border), the total under the basket, the
  shift dot when open, warnings, and a short gold line under the restaurant name on both sign-in screens. Red kept for errors,
  the undelivered-customer warning and delete. Food drawings and the sections' emoji keep their own colours. WinUI's own accent
  (focus line, check marks) in greys.
- **Tests:** `BlackWhiteGoldTests` 10 (every colour black/white/grey except gold and red keys; house colour black, surfaces
  white, gold `#D4AF37` in both themes; chosen category and total gold; gold line under the name; shift dot), all failed first.
  Client 898/898; both WinUI apps build in Release x64 with 0 errors. No server change.
- **On screen (scratch database `FalahDemo_20261227`, never `Falah`):** till sign-in, main screen, basket with two items (gold pay
  button), payment window, waiting list; call-center basket. Pictures `artifacts/ui-20261227-bw/`. During the run the till's basket
  once emptied while the window was also being used by hand (the log shows the window minimised by hand); the same steps repeated
  twice (payment open and back, the orders tab, the waiting list and back) kept the basket.
- **Shipped:** committed as `ef9d7b8`; installer `Falah-Setup-215940BD3EFDF94E.exe` built from that clean commit (SHA-256
  `9CFC7C9C04EA59F1510BCB1F83445A397A87AFBFFC372E9AE291F8FA65B693E0`, 51 migrations, none new; it also carries everything of
  `DD43C4D3ECDE46A1`), copied to `D:\Fale7\Falah-Setup-215940BD3EFDF94E\`. Not yet installed on the restaurant PCs.

## Charcoal printer after a power cut, and the close-shift difference in words (owner, 2026-12-30/31)

- **Charcoal stopped (2026-12-30):** «طابعه الفحم وقفت حاليا». Restaurant logs: power was lost at about 17:10 while the agent was
  replacing `unreported-print-attempts-Charcoal.json`; Windows left it as 329 zero bytes (the server log holds 38,525 zero bytes from
  the same moment). At 17:11:45 the agent read it, logged «Print-attempt journal is not usable» and exited (code 5). Recovered on site
  with `D:\Fale7\Falah-FixCharcoal\Fix-Charcoal.cmd` (renames a torn journal aside, keeps a copy, starts the service); owner chose to
  let the delayed papers print («خلى القديم») and reported «اشتغلت» on 2026-12-31. The script's report did not reach the drive that
  came back, so which papers printed is not confirmed from logs.
- **Fixed in the agent (owner: «اعمل»):** `UnreportedAttemptStore.Save` writes the temporary file with write-through and flushes it to
  the disk before moving it into place; `Load` treats an empty or all-zero journal as a torn write - renamed to `<file>.bad-<UTC time>`,
  logged by `Program.cs`, agent starts with an empty journal. Any other unreadable content still stops the agent. Why this cannot
  print a ticket twice: an attempt is written before `StartSendingAsync`; a job still Pending sent nothing, and a job in Sending is
  never handed out again by the server. Tests: `A_journal_torn_by_a_power_cut_is_set_aside_and_the_agent_carries_on` (329 and 0 zero
  bytes; failed first with the restaurant's exact message), `A_readable_journal_sets_nothing_aside`, the existing
  `Corrupt_attempt_journal_fails_closed`. `PrintAgentTests` + `PrintJobClaimTests` 44/44 (a first run had one claim-validation test
  fail under SQL slowness, 10 m 41 s for 44 tests; alone 1/1, then the classes again 44/44). The write-through itself cannot be
  proven by a test without cutting power; it is a code reading.
- **Close-shift difference (2026-12-31):** «فى جزاء بتاع الورديه بتاع القفل عايز يقول الفرق زياده وله نقص». The difference on the
  till's close-shift window, the shifts screen's close and the cash-count list now reads «عجز 1,969.00 ج», «زيادة 120.00 ج» or
  «مطابق» instead of a signed number (`DisplayLabels.CashDifference`, `CashDifferenceTextConverter`). The printed papers already said
  «الفرق - عجز/زيادة/مطابق». Tests: `CashDifferenceTextTests` 5, failed first; client 903/903; till Release x64 0 errors. On screen
  against `FalahDemo_20261227` (never `Falah`): close shift with 100 counted against 0 expected shows «الفارق: زيادة 100.00 ج»
  (`artifacts/ui-20261231-shift-difference/`); the shortage wording was seen only in the tests. The close was not confirmed.
- **Till crashes on FALAH-SERVER (2026-12-30 10:30, 14:41, 17:14, 17:19):** Windows Error Reporting names
  `Microsoft.InputStateManager.dll` (c0000409) and `combase.dll`, the same Windows App SDK component as the crashes of 12/7 and 12/8.
  Not investigated further: the drive with the till's own logs was gone before they were read. No change made.
- **Light/dark screen pass, partial (2026-12-31, owner: «صلح علطول متستناش منى»; stopped by the owner before the end):** every page of
  the till captured in light (26) and dark (26, switched live from Settings), plus login and the size, payment, expense and
  clear-basket windows in dark (`artifacts/ui-20261231-theme-pass/`, against `FalahDemo_20261227`). Fixed, colours and layout only,
  no rule or figure changed:
  - dashboard alert word (white on a light pill in dark) now on the `*PillBrush` colours (`SeverityToBrushConverter` `pill`);
  - overtime buttons 1–5 on the employees page: `BrandDeepBrush` (white text on #F2F2F2 in dark);
  - warning text on both delivery screens and the call-center desk: `WarningTextBrush` instead of the bar colour; the call
    center's recovered-request panel on `WarningBackgroundBrush` (its red error was unreadable);
  - printing page: the seventh route card («أوردر الدليفري») was cut off with no way to reach it; the cards now scroll sideways;
  - ticked boxes in dark (grey box, faint tick): `SystemAccentColorLight1/2/3` lightened in both apps' `Colors.xaml`.
  `ThemeContrastTests` (new) checks every explicit text colour in both apps against its background in both themes (WCAG ≥ 3), the
  dashboard pill and the dark tick; the text-colour test was red on 18 places before the fixes, the tick test failed first, the
  pill test was written after its fix. Client 908/908; both WinUI Release x64 builds 0 errors. Seen on screen after the fixes, in
  dark: dashboard pill, users' ticked boxes, the four windows above. **Not done:** the call center was only opened in light (home
  and login captured, not reviewed), not in dark; the printing scroll and the overtime buttons were not looked at after the fix;
  no light re-capture after the fixes; window resizing not checked; refund, order-details and delivery dialogs not opened.
- Committed and pushed 2026-12-31 (owner: «اعمل push واحفظ الى اتعمل لغايه دلواقتى»); no installer (owner: more changes first).
