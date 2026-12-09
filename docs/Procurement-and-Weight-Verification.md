# Procurement and weight purchasing — impact matrix and execution record

Audit started 2026-12-08 (Asia/Ho_Chi_Minh). The primary requirements, additional requirements and subsequent user corrections are recorded together. The initial implementation used isolated databases; later user instructions separately authorized the local database migration and branch pushes. Production deployment remains outside this record.

## Impact matrix (recorded before implementation)

| Area | Existing dependency and risk | Required implementation and verification |
| --- | --- | --- |
| Contracts | SupplyContractService/Repository, DeliveryPeriod WEEK/MONTH constraint, quota periods/usage, reminder worker, Supplier batch validation | Explicit legacy/new contract mode; single procurement; separate harvest/delivery/deadline; actual accepted/received quantities; preserve historical snapshots and quotas |
| Electronic consent | Revision ContentHash, direct supplier confirm/admin approve endpoints, account verified email, SMTP/outbox | Immutable revision before consent, HMAC OTP challenges distinct from immutable confirmations, account/email/revision/hash/purpose binding, atomic attempts/expiry/replay/resend limits, no direct API bypass |
| Legal document | ContractDocument.cs and FE document renderer, configurable Buyer with hardcoded fallback | Verified/configured party and representative data; seasonal procurement template; legal research with effective dates; preserve legacy documents |
| Crop issues | No dedicated contract issue request identified; Supplier file storage and authorization exist | Separate append-only request/evidence/review records, protected image/video/PDF, separate waiver and reception decisions, reasons/resubmission, receiving/QC/receipt gates |
| Pricing/catalog | BatchSaleOffer.WholeLotPrice, Saleable requires zero reservations/no issue/no processing orders/exact original weight | PricePer100Kg canonical decimal; explicit pricing version; require manager repricing ambiguous legacy offers; valid QC/expiry/hold/location gates retained; expose current available kg |
| Order creation | PENDING currently no reservation; requested quantity=1, Unit=Lô; UnitPrice represents whole line | New order policy snapshot, kg quantities and agreed rate; MOQ/increment/MAX; serializable price/stock validation and idempotency; reserve on submit |
| Reservation | OrderReservationAllocator, TR_INVENTORY_RESERVATION_SYNC, computed AvailableQuantity/counters | Reserve once, approve existing pending allocation, reject/cancel own allocations only, deterministic locks; no double subtraction |
| Picking/issue | WholeLotFulfillment, PickingRepository queries, GoodsIssue repository/triggers | Branch legacy/weight fulfillment; only own approved reservation; partial batch shipments; retain IN_STOCK until physical depletion; no cross-order release |
| Stock loss | StockAdjustment partial repositories, handling holds, resolutions, proposals, immutable amendments | Allocate loss against free stock first and actual affected reservations; original line baseline; <50% manager-entered price proposal, >=50% cancellation; preserve dispatched orders and good residual stock |
| Returns/refusal | DeliveryRefusalRules, protected evidence, GoodsIssue invalidation | Order-scoped weight and actions; no blanket batch cancellation; no invented physical return flow |
| FE | Contract pages/preview/timeline; catalog/detail/cart/checkout/floating bar; sale offers, orders, picking, issue, adjustments | Complete consistent Vietnamese UI, OTP/evidence review modals, indexed quantity slider incl decimal MAX, rate/total labels, responsive/loading/error/accessibility/browser evidence |
| AI/reporting | AiChatService, AiToolExecutor, knowledge base, dashboards, notification/email hooks | New availability/rate/quantity policy; correct historical totals and order-scoped messages |
| Database | EF configurations/snapshot, computed line totals, SQL triggers/check constraints | Additive migrations; explicit safe legacy backfill; immutable evidence; isolated SQL Up/Down/Up and pending-model-change checks |
| Testing | Existing SQL/browser fixtures and local SQL Express available; Docker unavailable on this host | Preserve legacy tests, new unit/integration/concurrency/security tests; real API+SQL browser scenarios; no fabricated PASS or production test data |

## Implementation record

Baseline: both worktrees were clean on `chore/DE180547-develop-sync-20261208`; BE `9b7e561`, FE `e1b6652`. Both requirement attachments apply together. No main/production database migration, commit, push, merge or deployment was performed.

Implemented across BE and FE:

- PREHARVEST_V2 / ONCE procurement, arbitrary agreement duration and separate dates, full terms, real configured party information and immutable twelve-article document. WEEK/MONTH history remains versioned.
- Current-email-bound two-party OTP consent followed by internal Admin approval; revision/hash/actor/purpose binding, HMAC, real SMTP requirement, expiry/rate/attempt/replay/concurrency guards and immutable confirmation evidence. Old direct confirmation cannot bypass V2.
- Private image/video/PDF crop reports, evidence integrity, independent waiver/reception decisions, required reasons, linked resubmission, supplier result/history, one active batch, actual committed receipt progress and receiving-weight rechecks.
- Explicit VND/100 kg pricing, MOQ/100 kg increments/decimal MAX; selected kg throughout catalog/detail/cart/checkout; request/payload idempotency and transactional PENDING reservations; old-rate compatibility is explicitly historical.
- Own approved-weight picking and issue; new multi-line orders issue all lines together; positive remaining physical stock stays IN_STOCK; existing QR remains attached to the batch.
- Approved per-order stock-loss allocation using free stock first, original immutable baseline, customer proposals with manager-entered amounts below 50%, cancellation at/above 50%, independent ownership, preserved dispatched records/picking history and private evidence. Manager preview includes line and whole-order amounts; customer can accept/decline and sees a reason/apology for cancellation. No zero-price cancellation proposal or implied online refund.
- AI catalog tool fields and knowledge base match current stock/rate/reservation rules. Forecasting already reads current physical inventories. Legacy manual-price incident flow remains versioned.
- Additive migration `20261207192302_ProcurementAndWeightPurchasing`, precision/index/check/FK/trigger updates, safe historical defaults, no fabricated consent/price/email proof, guarded rollback and pending-model verification.

## Verification record

The authoritative machine-readable record is `test-results/PROCUREMENT_AND_WEIGHT_VERIFICATION.json`. It includes the latest result per unique browser test, failed attempts, configuration limits and changed-file inventories. Logs and screenshots are under `D:/SAWAuditArtifacts/`; failed attempts are retained rather than relabelled PASS.

## Local database update and naming

### Simplified contract form correction

The subsequent crop-review correction replaces independent waiver/receiving controls with one evidence decision and reason. Pending/rejected evidence cannot authorize a below-tolerance declaration. Approval sets the reported delivery quantity and waives its shortfall; the 1,000 → 500 kg case is covered by a real SQL test, including attempts to forge legacy flags or declare a different quantity. The supplier screen now displays approved kg instead of inventory progress; contract lists omit the redundant effective-state caption, and report dialogs omit receipt/empty harvest/delivery rows. Programmatic contract/unit updates do not validate untouched fields, and invalid numeric input uses Vietnamese messages. The real browser scenario additionally verifies a single review selector and no premature NaN/date errors while switching Kg/Bao/Thùng. Goods receipt relies on QC eligibility after intake and does not reopen evidence review.

Latest verification of that correction: **88 feature/model/SQL tests passed, 0 failed, 0 skipped**, including a later pending crop report not preventing storage of an already accepted QC-passed delivery; **94 FE tests passed**; BE/FE builds and typecheck passed. The updated real browser case passed through OTP, evidence rejection/resubmission/approval, permitted delivery display and package-unit switches. Changed files have no new lint findings; the contract page retains its existing 2 errors/2 warnings. Initial SQL attempts exposed a case-sensitive assertion against the translated evidence message; it was corrected without changing the shipment rule, and final runs passed. Logs: `D:/SAWAuditArtifacts/procurement-crop-decision-*`; screenshots: `D:/SAWAuditArtifacts/PROCUREMENT_CROP_DECISION_BROWSER/`. Fixture database cleanup was verified at zero remaining databases; no rewrite of signed documents or additional main-database migration was performed.

The form now retains supplier/crop, quantity, unit price, effective/deadline dates, tolerance and optional additional terms. Standard payment, delivery, packaging and quality clauses stay in the document. Warehouse identity comes from configuration; the creating manager's name/email identifies the buyer actor. Harvest/delivery dates are optional rather than empty strings sent to DateOnly parameters. Preview displays the full draft immediately on opening the form, updates partial selections/inputs, retains the document while updating, cancels stale requests and exposes a retry for real API failures. Completing the form is required only when creating the contract.

For new contracts, tolerance 10% permits a 90 kg declaration on a 100 kg commitment; 89.999 kg needs evidence. Tolerance 15% similarly permits 85 kg and requires evidence at 84.999 kg. A new contract has no separate 50% crop threshold; previously stored contract thresholds are preserved. No schema migration or rewrite of signed historical documents was required.

Verification after this correction: BE build passed; feature/model/SQL suite **87 passed, 0 failed, 0 skipped**; FE typecheck/build passed and **92 unit tests passed**. The real contract browser scenario passed with only two date fields, one optional text area and no delivery selector. It confirmed preview, two-party OTP, Admin approval and crop-evidence review. Changed auxiliary files have no ESLint findings; the contract page retains its baseline 2 errors/2 warnings. Evidence: `D:/SAWAuditArtifacts/procurement-simple-contract-*` and `D:/SAWAuditArtifacts/PROCUREMENT_SIMPLE_CONTRACT_BROWSER/`.

### Authorized local migration

On 2026-12-08, the user authorized updating the existing local database. The migration is now named `20261207192302_ProcurementAndWeightPurchasing`; configuration classes, SQL helpers, test namespaces, browser scripts and document names use feature terminology.

The unused preview database was first returned to its baseline using the guarded migration rollback. The main `SmartAgriWarehouseDB` then received the renamed migration after a verified COPY_ONLY backup. Existing row counts were preserved: 16 accounts, 3 suppliers, 37 batches, 18 contracts and 23 orders. The API now uses the main local database; the unused preview copy was removed after verification and its backup retained. No production database was updated.

The rebuilt feature suite passed **84 tests, 0 failed, 0 skipped**, including up/down/up migration and two managers using separate signing emails. The contract browser scenario also passed again after the rename, using the real isolated API/SQL and loopback SMTP through two-party consent, Admin approval, crop evidence and independent review. Current migration, startup and test evidence is recorded under `D:/SAWAuditArtifacts/PROCUREMENT_AND_WEIGHT_LOCAL/`. Original implementation logs below remain historical evidence and were not renamed or relabelled.

Earlier implementation verification results:

| Profile | Actual result | Evidence |
| --- | --- | --- |
| BE build 23 | Success, 0 errors; 5 pre-existing CropTypeWorkbook nullable warnings | the verification record |
| BE non-SQL regression 4 | 1,531 passed, 0 failed, 0 skipped | the verification record |
| Core Procurement and weight purchasing profile 5 | 83 passed, 0 failed, 0 skipped, including real SQL and migration | the verification record |
| Complete SQL regression 4 | 279 passed, 0 failed, 0 skipped | the verification record |
| FE unit final | 92 passed, 0 failed, 0 skipped | the verification record |
| Contract browser 9 | Passed: UI creates agreement; actual SMTP sender through loopback; both OTPs; Admin approval; upload; rejection/reason; resubmission; protected evidence; separate decisions | the verification record, browser evidence listed in the verification record |
| Weight browser 5 | Passed: manager quote; 100 kg purchase; another buyer MAX 12.375; manager reviews 85 kg; customer accepts; cancellation/apology at exact cumulative 50%; post-SQL assertions | the verification record, browser evidence listed in the verification record |
| New/changed feature lint after fixes | Zero findings in procurement/OTP/issues/amendments/cart features | the verification record |
| Historical FE lint with clean explicit configuration | 40 errors and 4 warnings in baseline source | the verification record |

Final browser verification: **10 unique cases passed on their latest relevant runs, 0 failed, 0 skipped**. This combines the completed sweep and explicit failed-case reruns; it does not relabel the initially failed sweep as successful. The case-to-log mapping is in the verification JSON. It covers procurement creation/consent/evidence/rejection/resubmission, two buyers/decimal MAX/amendment/cancellation, existing receipt/picking/issue/detail/incident workflows, responsive views and authorization.

The earlier FE production build succeeded, with a bundle-size warning. Full lint remained **40 errors/4 warnings**, exactly matching baseline rule/severity counts per source file, with **zero new finding groups**. Exact logs are listed in the verification JSON. These baseline findings are not recorded as PASS. No lint rules were weakened.

Two named Cloudinary integration tests were not run, as they require external upload/download credentials; their names and reasons are in the verification JSON. External SMTP/provider delivery, Azure durable storage, production legal configuration, a Linux container build and live AI model accuracy were not exercised. Docker is unavailable on this host. Loopback SMTP is explicitly a test fixture. After final browser teardown, the SQL catalog contained no remaining fixture databases matching the task's test prefixes.

Generated review SQL: `docs/sql/Procurement-and-Weight.sql`, from `20261128005348_AddDistributorAiChatHistory` to the new migration. The local database update used EF's migration runner. Reference inventory: 72 files / 277 matching lines, recorded and classified alongside the rationale guide.

## Failures found and corrected

- SQL OUTPUT metadata on immutable-trigger tables, invalid fixture audit JSON and a reservation guard that scanned unrelated orders; corrected mappings/JSON/affected-row scope.
- Historical fixtures inserting detail into already-committed issues or approving adjustments without review metadata; corrected lifecycle fixtures without weakening checks.
- Old periodic/whole-lot assumptions in current-flow fixtures and AI expectations; fixtures now exercise explicit policy fields while legacy tests remain.
- A previously shared migration rollback test was isolated from unrelated V2 business data, preserving the rollback evidence guard.
- Customer response success feedback disappeared when the page unmounted during refresh; detail resources now retain the current order while refreshing.
- Crop evidence upload inherited JSON Content-Type and background polling erased its error; multipart upload and stable error feedback fixed it.
- Browser selectors counted images inside closed nested image dialogs; assertions now target actual preview thumbnails. Failed browser logs remain available.
- New React lint findings were corrected with keyed consent state, asynchronous/cancellable initial loads, derived cart validation state, modal state and cleanup of temporary object URLs; no lint rules were weakened.
- Pre-existing obfuscated executable ESLint configuration suffix was removed and quarantined. See `Frontend-Configuration-Integrity.md`; this is an additional security finding, not a claim that the host is clean.

## Multi-lot orders and order-scoped counting — 8 December 2026

The approved replacement policy cancels only an affected line at the cumulative 50% loss boundary. Healthy lines keep their holds and picking history. The customer reviews all current lines in one versioned response, keeping/removing individual lines or explicitly cancelling the remainder. Totals, approval, picking, receipt confirmation and issue validation exclude cancelled lines; all remaining confirmed lines ship together.

Order report links now carry the order and line context. Real SQL cases verify that a 400 kg order on a 1,000 kg batch is counted against 400 kg; 370 kg good causes a 30 kg physical decrement and a manager-priced proposal. An unreserved 600 kg outside that order can be quarantined immediately and processed separately, before or after shipment, without a second debit. Rejected outside counts remain quarantined until a linked verified recount. Other customers' reservations cannot be included in that shortcut. A multi-position case also checks the selected reservation, shipment of the remaining confirmed amount, and refusal to roll back a migration containing new count evidence.

Verification: **315 distinct relevant BE cases passed, 0 failed, 0 skipped**, combining the broad focused run with corrected-case reruns; this includes three real browser flows using the API and isolated SQL. **94 FE tests passed**; TypeScript, targeted lint and production build passed. Existing production bundle-size warnings remain. The browser harness now selects the exact supplier code instead of the first supplier with a shared display name. Real browser screenshots cover the 400/1,000 kg report, linked quarantine, manager preview and grouped customer choices; no business API responses were mocked. All temporary GUID test databases were removed.

Local database `SmartAgriWarehouseDB` was backed up with COPY_ONLY/CHECKSUM and verified before applying `20261208132004_OrderLineLossAndScopedCounting`. Before/after values matched: 16 accounts, 38 batches, 20 contracts, 24 orders, 4,745 kg physical stock and 2,055 kg reserved. The migration did not cancel historical lines or create quarantined stock. Local API readiness returned Healthy; FE and API run on ports 5173 and 5252. Detailed logs, backup metadata and screenshots are kept outside the repository in the local audit artifact directory.

The subsequent UI correction loads the checkout phone from the authenticated distributor profile (business contact first, personal phone as fallback), displays it read-only and sends that value on order submission. The order count form no longer asks for outside-order damage or sends that quantity; staff process outside stock separately. Two real browser/API/SQL cases passed after this correction: profile phone is saved on the order even when the personal phone differs, and the scoped count creates no outside follow-up or quarantine. FE validation again passed 94 tests, TypeScript, targeted lint and production build.

## Operational limits and handover

See `Procurement-and-Weight-Operations-and-API.md` for workflows, endpoints, Azure settings, migration/release sequence and Report 3/4/5 synchronization checklist. See `Procurement-and-Weight-Reference-Classification.md` for replaced versus retained legacy references. See `Procurement-Contract-Legal-Basis.md` for checked official sources, effective dates and legal limits.

Production needs a secret HMAC key, actual SMTP and current verified emails, confirmed legal party data, and durable private evidence storage. No malware scanner is implemented. OTP is not a certified digital signature or a legal guarantee. Actual deployment and production configuration remain outside this authorized local implementation.
