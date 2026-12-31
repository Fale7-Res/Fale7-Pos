# Falah Restaurant POS — working notes

Restaurant point of sale and back office for one restaurant (Arabic UI, Cairo time, EGP). A .NET 8
server on SQL Server Express, two WinUI 3 desktop clients and a print agent, all on the restaurant's
LAN. Owner-facing text and server error messages are Arabic; code, comments and docs are English.

## Map

| Project | What lives there |
|---|---|
| `src/Falah.Domain` | Pure rules, no I/O: `Money` (integer piastres), `BusinessClock` (Cairo), authorization policy and approvals, PIN hashing, checkout / refund / delivery / payroll / inventory / sales-report rules |
| `src/Falah.Application` | Request and DTO records shared by server and clients (the wire contract) |
| `src/Falah.Infrastructure` | EF Core `FalahDbContext`, migrations, one handler class per command, query services for reads, guards (`ApprovalPinAttemptGuard`, `LoginAttemptGuard`, `PinChoiceGuard`) |
| `src/Falah.Server` | Minimal-API host: `Program.cs` (every endpoint, DI, startup migrate + demo seed), `AuthenticationMiddleware` (session token = identity) |
| `src/Falah.Client.CashierWinUI` | Main WinUI 3 client (till, Control Center, owner dashboard, reports, back office). MVVM (CommunityToolkit), x64, unpackaged |
| `src/Falah.Client.CallCenterWinUI` | Call-center WinUI 3 client (order taking, delivery) |
| `src/Falah.Client.Cashier` | Older WPF client kept as reference; not updated by remediation work |
| `src/Falah.PrintAgent` | Per-station worker: logs in, claims print jobs for its route, renders ESC/POS (raster for Arabic), reports results |
| `tests/Falah.Domain.Tests` | xUnit, pure, ~1 s |
| `tests/Falah.Client.Tests` | xUnit view-model tests for the WinUI clients (no UI), ~1 s |
| `tests/Falah.Server.IntegrationTests` | xUnit + `WebApplicationFactory` against a real SQL Server database per test |

## Commands (PowerShell, repo root)

```powershell
dotnet build Falah.sln                                    # 0 errors expected; NU1900 warnings = NuGet feed offline
dotnet build src/Falah.Client.CashierWinUI/Falah.Client.CashierWinUI.csproj -p:Platform=x64
dotnet test tests/Falah.Domain.Tests
dotnet test tests/Falah.Client.Tests
dotnet test tests/Falah.Server.IntegrationTests --filter "FullyQualifiedName~RefundDateBasisTests"
```

- The full integration suite takes about 1.5–2.5 hours on this laptop (last full run 2026-11-22:
  1062/1066 in 2 h 9 m; the 4 failures were reprint tests whose users lacked the new `print_reprint`
  permission, green after the test fix). It needs the local
  `.\SQLEXPRESS` instance and space on `E:\SqlData\Tests`. Run it at milestones, not after every
  change, and never two runs at once in the same tree (they share bin/obj).
- This machine is a laptop that sleeps on lid/button even with a keep-awake request; a run that
  spans a sleep shows SQL timeouts in test setup. Re-run the affected class before calling it a
  code failure.
- To run a long suite while continuing to work, copy the tree without `bin`/`obj`/`.git` into the
  session scratchpad and run it there. Publish the WinUI clients from the repository itself: a
  long scratchpad path pushes Windows App SDK intermediates past the 260-character limit.
- Migrations: `dotnet ef` 8.0.11 is pinned in `.config/dotnet-tools.json`. Generate with
  `$env:ConnectionStrings__Falah` pointed at a non-existent database (e.g.
  `FalahDesignTime_DoNotConnect`); `migrations add` builds the host but never connects.

## Rules that are not optional

**Database.** Never connect to, migrate, seed or delete the real `Falah` database. Integration
tests get `FalahTest_<guid>` from `FalahApiFactory` (created in the constructor, dropped on dispose,
files under `E:\SqlData\Tests`); automatic backup is forced off in test hosts. The server runs
`Database.Migrate()` at startup, so every migration is a production deployment event: additive,
reviewed, snapshot diff checked, and applied only after a verified backup (see `docs/DEPLOYMENT.md`).
Never edit an existing migration or the snapshot by hand.

**Git.** The working tree carries a large amount of uncommitted owner work and untracked migrations.
No `reset --hard`, `clean`, `stash`, destructive checkout, commit, push or deploy unless the owner
asks. Read a file's current diff before editing it.

**Money.** Integer piastres everywhere (`long`, `Money`); 1 ج = 100. No floating point in amounts.

**Time.** Instants are stored in UTC; Cairo dates only when grouping (`BusinessClock`). Three report
bases — calendar day, business day, shift — defined in `docs/METRIC_DEFINITIONS.md`. A sale counts
in the period it was made and a refund in the period it was made; closed periods never move.

**Identity.** The session token is the identity (`AuthenticationMiddleware`). Request bodies still
carry `actorUserId`-style fields; the middleware rejects any that differ from the session. Read the
actor from `HttpContext` for anything new. Permissions are plain strings (`all` grants everything),
checked server-side in handlers (`AuthorizationPolicy`), never only in a client.

**Manager approvals.** Issued by `/api/approvals/issue` from a manager's PIN typed at the till;
single-use (concurrency token on `Consumed`), bound to one action, spent only by the user whose
session asked for it, and only within `Approvals:LifetimeMinutes`.

**PINs.** PBKDF2 per user. Login is PIN-only, so PINs are unique among active users; every place a
PIN is checked or chosen is guarded (`LoginAttemptGuard`, `ApprovalPinAttemptGuard`,
`PinChoiceGuard`). Never log or audit a PIN value.

**Commands.** Every write carries a request id and replays idempotently (replay check first, before
any validation). Clients keep an in-flight money command on disk until its outcome is known
(`RetainedRequest`, `CashierViewModel.Durability`).

**Business policy.** VAT treatment, payroll proration, refund policy, permission grants and hardware
behaviour are the owner's or the accountant's decisions. Record the question in
`docs/ASSESSMENT.md` and the pending decisions in `All Issues/REMEDIATION/state.json`; leave the behaviour unchanged.

## How work is tracked

- `All Issues/01_MASTER_ISSUE_REGISTRY.md` and its issue files hold defect status and evidence;
  `All Issues/REMEDIATION/state.json` holds the remediation state and the owner's pending questions.
  Pre-2026-11-08 documentation is in `docs/archive/`; documents removed on 2026-11-19 (old task
  prompts, takeover checkpoint, superseded verification reports) are in git history before that date.
- Defects: failing test first, watch it fail for the right reason, fix, run the class and its
  neighbours. "Done" means tests ran green and the evidence is written down; a screen is done when
  it has been run, not when it compiles; hardware behaviour is done only after an on-site test
  (`docs/DAILY_OPERATIONS_VERIFICATION.md`).
- Other references: `docs/LAN_DEPLOYMENT.md` (multi-PC, HTTPS), `docs/PRINT_AGENT.md`,
  `docs/DEPLOYMENT.md`, `docs/GO_LIVE_CLEANUP_CHECKLIST.md`.

## Current checkpoint

Release candidate `6bb150c` (2026-11-26), on `main` and pushed: the owner's laptop-trial requests (flexible
offers, queue «ترحيل», full addresses, number pad, waste at estimated cost) on top of RC `d88e567`. Installer
`Falah-Setup-D18D4ACBF868FF66.exe` (SHA-256 `ED247D45…BFCF113`, 51 migrations - adds `AddPickupHandover`,
`AddDriverPhone` and `AddFlexibleOffers` to the restaurant's 48). Integration 1195/1195, domain 643/643, client
565/565. Evidence is in `docs/UI_OWNER_REQUESTS.md` (last section); owner guide for offers in `docs/OFFERS_GUIDE.md`. Production stays NO-GO until the on-site gates of
`docs/GO_LIVE_ACCEPTANCE_20261114.md` §2 and the §4 owner decisions. SQL/DPAPI capability depends on the execution
account: owner-account passes do not establish sandbox-account access. Preserve the evidence limits.

Commit `2efed2f` after RC `6bb150c` (2026-12-02, on `main`, pushed 2026-12-11, no new migration): close-out audit and fixes - paid-pickup
accounting across every report, named close-day blockers with action buttons, order-number allocation, pickup search/edit,
retired papers (expense, shift-open, delivery order), driver-paper reprint, queue search. Full run on this tree
(scratchpad copy): integration 1248/1248 (2 h 37 m), domain 679/679, client 642/642. Four owner questions (three decided on 2026-12-02: leave as is) are in
`docs/ASSESSMENT.md` and `state.json` (EDIT-CLOSED-SHIFT, PAID-PICKUP-DELETE, EDITED-PICKUP-ITEMS, CLOSE-PAPER-REVENUE).
Settings "opening float" must be 0 on the restaurant PC. A live-UI smoke pass (till, Control Center, Treasury, queue) ran
against a scratch database, not `Falah`.

Work after `2efed2f` (2026-12-03, no new migration; committed 2026-12-04 with the items below): closing a shift prints the short «تسليم وردية»
paper and the full statement only on request; shifts-screen labels say which expenses they count. Domain 681/681, client
642/642, integration 1250 passed across three runs, not one (SQL memory failures on this laptop; see the last section of
`docs/UI_OWNER_REQUESTS.md`). The new buttons and labels were not run on screen. Open, from the restaurant 2026-12-02: saved
addresses reported missing on both the till and the call center - cause unknown, station and server logs awaited. Seen in
code, not changed: the call center shows «عميل جديد» for any failed customer lookup, not only a 404.

2026-12-03, first trading day on the restaurant PCs (wiped, menu and customers kept; installed
`Falah-Setup-B746A33581FE2178`): order numbers jumped after an old unpaid pickup was collected in a new shift. Fixed in
`OrderNumberAllocator` (server only, no new migration): domain 681/681, the numbering/pickup classes 27/27
and checkout/pickup-workflow/intake/shift-close 76/76. Built `Falah-Setup-A4800D775744124F.exe` (SHA-256
`DED870C1…26F05`, 51 migrations; B746 plus this fix only), **not yet confirmed installed**. The restaurant server backs up
to `E:\FalahBackups`. A 1,969 ج shift deficit that day: server data and logs showed no counting error; the owner later
reported it found. Restaurant logs of 2026-12-04 show the stations run `B746A33581FE2178-2efed2f-dirty`.

2026-12-04 (no new migration): a driver holding only failed orders kept the day from closing and no screen
showed it. Failed orders now stay on the waiting list, both queue screens name every driver with an open account, and the
till's «تسوية السائقين» button is back (removed in `2efed2f`). Client 646/646, domain 681/681, delivery/day-close
integration classes 218/218 (full suite not run); till and call center run on screen against a scratch database. The same
day the owner's screenshots showed the driver statistics counting from midnight; they now follow the business day (owner
approved; client 647/647, delivery/statement classes 184/184, both screens run). Latest installer
`Falah-Setup-5B9745FBB40DE4EF.exe` (SHA-256 `7619426D…B1603E`, 51 migrations), **not yet confirmed installed**; the full
integration suite was not run on this tree and nothing was printed.

2026-12-08 (no new migration; committed and pushed 2026-12-11): the driver's paper asks for the whole amount to collect (it showed 80 for a 630
order the till had edited), an unpaid cash-on-delivery receipt prints no «المدفوع», the call-center crash on switching screens,
service search in the edit-order dialog, a saved address brings its own service, no «المنطقة» in addresses, call-center item
cards like the till's. Domain 682/682, client 653/653, delivery/printing integration classes 221/221 (full suite not run);
edit dialog run on screen in both apps against a scratch database. Arabic digits on the call-center PC are its Windows Region
setting («Use native digits»), not the code. Evidence: last section of `docs/UI_OWNER_REQUESTS.md`. The review copy
`FalahReview_20261207` (and its .bak under `E:\SqlData\Tests\Review-20261207`) is to be dropped when the review ends. Installer
`Falah-Setup-0FF68F67FBFE44DB.exe` (SHA-256 `1035607D…3BEFA09`, 51 migrations), **not yet installed**.

2026-12-09 to 2026-12-11 (no new migration; committed and pushed 2026-12-11): the per-machine login stop raised by Setup
(`Security__Login__*`) plus `tools/Relax-LoginLock`, `Set-PrintAgentPin`, `Release-LockedMachine`; dish costs (ingredients and
prices, a recipe per size, a direct cost); an edit paper prints only the added items, or the whole edited order when anything was
taken off; the call center no longer calls a failed lookup «عميل جديد» and offers «كرّر آخر أوردر». Domain 684/684, client 672/672,
recipe/inventory classes 154/154, printing/pickup/delivery classes 301/301, customer and amendment classes 40/40 (full suite not
run; nothing run on screen for the last two). Installer `Falah-Setup-61F7B7AA01D671E2.exe` (SHA-256 `C5D72EF9…875996`, adds the cash drawer on every cash order; supersedes `E523E4E3D03288E8`,
51 migrations), **not yet installed**. Open: the cash drawer pulse is off (no agent has `CashDrawerKickEnabled`) and no
fingerprint device feeds attendance - owner asked, answers awaited.

2026-12-21/22 (no new migration; not committed, no installer - the owner said not to build one yet): addresses and orders on
both stations - another phone clears the previous caller's details, a known caller's last address fills itself, saved addresses
as cards with «تعديل»/«مسح» (`PUT`/`DELETE /api/customers/{id}/addresses/{addressId}`), area from the service, finished orders
folded on the waiting list. Client 696/696, domain 684/684, customer integration classes 30/30 (full suite not run); both apps
run on screen against a scratch database. Evidence: last section of `docs/UI_OWNER_REQUESTS.md`.

2026-12-22 (no new migration; committed and pushed as `5221cd0`, no installer): addresses correct themselves - stored cleaned and matched by
`AddressText.Key` (one address for two spellings), one-tap suggestions on both stations (street «تقصد؟», usual service,
splitting «عمارة/دور/شقة» out of the street; `GET /api/customers/address-hints`), and an owner-only merge of look-alike saved
addresses on the till's customers page (`GET /api/customers/duplicate-addresses`, `POST /api/customers/{id}/addresses/merge`).
Domain 731/731, client 713/713, address/customer/delivery integration classes 72/72 (full suite not run); both apps run on screen
against a scratch database. Evidence: last section of `docs/UI_OWNER_REQUESTS.md`.

`700d5ea` (2026-12-22, no new migration, pushed, no installer): the customers page shows the customer's record (orders, first and
last, total after refunds) and both stations warn in red when this customer's deliveries failed or came back before
(`CustomerHistoryDto` additions, `CustomerRecordText`). Client 719/719, customer integration classes 38/38; run on screen.
Full integration run on `700d5ea` (scratchpad copy, 2026-12-22) was cut off at 3 h 27 m when the session ended, with no
summary line: 5 failures seen (UserManagement 1, Delivery 2, MenuManagement 2), all SQL slowness under load (setup timeout,
35 s / 3 min tests). Rerun alone in the repo: MenuManagement 29/29, UserManagement + Delivery 115/115. A complete full run
on this tree is still owed. Installer `Falah-Setup-7DEB66F684AB6D0D.exe` (2026-12-23, from clean `700d5ea`, SHA-256
`E3CC6FFF…B16D7C`, no new migration since `61F7B7AA01D671E2`), copied to the owner's drive `D:\Fale7\`, installed on the restaurant PCs (owner's word, 2026-12-25).

2026-12-25 (no new migration; not committed, no installer): the customer bar on both stations - one search box (phone, name or
street; `GET /api/customers/search`), the address in one line with chips (`AddressLine`), saved cards fixed in place, look-alike
merge for any order taker (`pos`/`delivery_manage`, audited), «جاهز / ناقص» above register/pay, Enter/F12 keyboard; the till's
delivery dialog removed; the previous caller's service no longer stays. 2026-12-26 (owner: «خليه زي ما كان»): the bar is no
longer above the menu - a line in the order panel opens it in a window, which also opens by itself for a new delivery or a missing
field. Client 799/799, domain 776/776,
customer/address/delivery integration classes 210/210 (one class rerun alone after a 500 under load; full suite not run); both
apps run on screen against a scratch database. Evidence: last section of `docs/UI_OWNER_REQUESTS.md`.

2026-12-26 (no new migration; not committed, no installer): the approved redesign of both clients (sandwich layers drawn in code,
`Falah.Client.Shared/Design`; arrangement of every screen kept), several baskets at the call center, and from the owner's video
«الأقل مبيعًا» (`GET /api/reports/slow-items`), the low-stock count on the bar and four dashboard shortcuts. Client 828/828, domain
776/776, report classes 27/27 (full suite not run); both apps run on screen against a scratch database, some dialogs not opened.
Never add an implicit style for `Expander`: screens that hold one then fail to open. Evidence: last section of
`docs/UI_OWNER_REQUESTS.md`.

2026-12-26, design and code review before approval (no new migration; with the redesign, the customer window and one copy per
station committed and pushed as `9a077b5`): every screen of both clients
reopened and fixed (key tip «F11», hover squares, windows sized to content, wrapped column titles, drivers window ×/Esc, delivery
fee in order details), and the review's findings fixed with failing tests first (one-line address landmark/parts, call-center F12
behind dialogs, basket payment and name, failed search + Enter, till customer save failure shown, phone search with «-»/«+»,
slow-items summed in SQL). Client 834/834, domain 781/781, `CustomerSearchTests` 9/9, `ReportingVerticalSliceTests` 25/25; full integration suite (copy taken before the review fixes) 1299/1300 in 3 h 24 m, the one
timeout (`ReportExportTests`) green alone, then `ReportExportTests` + `Customer*` 71/71 after the fixes. Never set
`HeaderTemplate` in the implicit TextBox style: boxes without a header then show a type name. A second start of a station now says
it is already open (`SingleInstance`). Installer `Falah-Setup-9F75D713FA1EDD3F.exe` (from clean `9a077b5`, SHA-256
`502FCDCC…8231C2B`, 51 migrations, none new), copied to `D:\Fale7\Falah-Setup-9F75D713FA1EDD3F\`, **not yet installed**.

2026-12-26/27 (no new migration; not committed, no installer): no more sudden reload - the minute menu reading and the 30-second
waiting-list reading keep every unchanged chip, card and driver row (`Falah.Client.Shared/CollectionSync.cs`), and a press during a
reading is no longer lost (`_readAgain`); then, at the owner's word, delivery is back as at `700d5ea` on both stations (till
`DeliveryDetailsView`, call-center phone/name plus `CallCenterDeliveryEditorView`; customer bar/window removed; baskets, F12, repeat
order, red warning and redesign kept). Client 778/778, both WinUI Release x64 builds 0 errors, concurrency integration selection 83/83
(full suite not run); both stations run on screen against a scratch database (delivery taken and registered). 2026-12-27: section
icons back on the tabs and a food drawing (sandwich/bread/plate/skewer/drink, `Design/FoodKinds.cs`, `FoodView.cs`) on cards with no
photo; client 796/796. Six design proposals (till screen, artifact) await the owner's choice. Evidence: last sections of
`docs/UI_OWNER_REQUESTS.md`.

2026-12-27, the owner's seven changes (no new migration; committed and pushed as `bd2f9ef`): no strip under the basket, plain login, no
layers on any screen (section icons and food drawings kept), the service no longer fills «المنطقة», live permissions every minute
(`GET /api/auth/me`; not applied while a money operation is open), «قفل» asks when a basket holds an unregistered order and forgets the
last confirmation (and does not lock while the payment window holds the order), cards/chips/queue rows update in place, order history
and owner dashboard read quietly every minute. Client 888/888, domain 781/781, full integration suite 1304/1305 (3 h 29 m; the one failure,
the read-gate list missing `/api/auth/me`, fixed and 13/13 with the auth classes), both WinUI Release x64 builds 0 errors; both stations
run on screen against `FalahDemo_20261227`. Open (as at `700d5ea`): the till does not look the customer up again when a held delivery
basket is reopened. Evidence: last section of `docs/UI_OWNER_REQUESTS.md`. Installer `Falah-Setup-DD43C4D3ECDE46A1.exe` (from clean
`bd2f9ef`, SHA-256 `212F77FE…A856B3B2`, 51 migrations, none new), copied to `D:\Fale7\Falah-Setup-DD43C4D3ECDE46A1\`, **not yet installed**.

2026-12-27, black and white with gold (no new migration; committed and pushed as `ef9d7b8`): `Styles/Colors.xaml` black/white/greys, gold
`#D4AF37` on the last step of an order, the chosen place, the total, warnings and a line under the name on sign-in; red kept; food
drawings and section emoji keep their colours (owner). `BlackWhiteGoldTests` holds every colour to that. Client 898/898, both WinUI
Release x64 builds 0 errors; both stations run on screen against `FalahDemo_20261227`. Evidence: last section of `docs/UI_OWNER_REQUESTS.md`.
Installer `Falah-Setup-215940BD3EFDF94E.exe` (from clean `ef9d7b8`, SHA-256 `9CFC7C9C…65B693E0`, 51 migrations, none new; supersedes
`DD43C4D3ECDE46A1`), copied to `D:\Fale7\Falah-Setup-215940BD3EFDF94E\`, **not yet installed**.

2026-12-30/31 (no new migration; committed and pushed 2026-12-31, no installer - owner: more changes first): the Charcoal agent stopped after a power cut
tore its journal (329 zero bytes); recovered on site with `D:\Fale7\Falah-FixCharcoal`. The agent now flushes the journal to disk before
the move and sets an empty/all-zero journal aside (`.bad-<time>`) instead of exiting; other unreadable journals still stop it. The
close-shift difference reads «عجز / زيادة / مطابق» on the till and shifts screens. Print agent/claim classes 44/44, client 903/903, till
run on screen against `FalahDemo_20261227`. Evidence: last section of `docs/UI_OWNER_REQUESTS.md`. Till crashes of 12-30 (Windows
`InputStateManager`) not investigated: their logs were not read. Same days, a partial light/dark pass (owner stopped it): till pages in both themes, contrast fixes in both
apps (`ThemeContrastTests`), printing route cards scroll; client 908/908, both WinUI Release builds 0 errors; call center not reviewed in dark.

## Documentation navigation

Start with the root `README.md` to find the active references. Update the existing reference that
owns a topic (owner requests, acceptance, deployment, the issue file) rather than creating a new
progress/handoff file for every change. Generated logs and screenshots go under `artifacts/`
(ignored) and are linked from the evidence. Imported audits are historical references; do not
read the entire archive or reopen old findings without checking the current registry and code.
