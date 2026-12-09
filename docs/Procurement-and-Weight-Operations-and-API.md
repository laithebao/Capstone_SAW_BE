# Procurement and weight purchasing — operation, API and deployment contract

This document describes the uncommitted implementation. It does not authorize deployment or modification of an existing business database. See `Procurement-and-Weight-Verification.md` for the implementation record and `Procurement-Contract-Legal-Basis.md` for sources and legal limits.

## Versioned business rules

| Area | New behavior | Historical behavior |
| --- | --- | --- |
| Supply contract | `PREHARVEST_V2`, `DeliveryPeriod=ONCE`, one procurement over the complete agreement; simple form with start/deadline and quantity tolerance; harvest/delivery dates may be declared with the batch | `LEGACY_PERIODIC`, WEEK/MONTH quotas and immutable historical documents remain |
| Sale offer | `WEIGHT_V2`, explicit positive `PricePer100Kg` | Historical `WholeLotPrice` is retained; no inferred conversion or automatic new quote |
| Order | `PurchasingPolicy=WEIGHT_V2`, kg, agreed VND/100 kg and immutable original kg | Historical whole-lot orders retain their prices, quantities and fulfillment rules |
| Stock loss | Free stock first; deterministic allocation within the same batch; per-order consequences | Existing whole-lot incident/resolution workflow remains available for legacy orders |

The procurement price is VND/kg; the distributor sale price is VND/100 kg. They are distinct prices. For V2 order lines, the compatibility `UnitPrice` field stores the **line amount**, while `AgreedPricePer100Kg` stores the rate. SQL subtotal/total calculation branches on that rate; never multiply kg by this compatibility line amount.

MOQ is 100 kg and increment is 100 kg, with an exception for MAX = all currently available kg, including a decimal or a remainder below 100 kg. Quantity precision is three decimal places. Initial order line amount = kg × the manager-published rate / 100, rounded to two decimals away from zero. After approved stock loss, the manager explicitly enters a replacement line amount for customer confirmation. Available stock already subtracts reservations once.

Submit creates PENDING and its reservations in one transaction. Manager approval reuses those reservations; it does not reserve twice. Picking and issue require approval and the order's own allocation. A request ID replay must have the same payload, and a stale availability or rate requires reconfirmation. Saleable stock still requires active locations/crop, correct kg unit, QC, expiry/status and no blocking incident.

Positive physical stock after a V2 shipment remains IN_STOCK. Batch QR stays attached to the batch; it does not expose other buyers' orders. A V2 multi-line order follows the disclosed **all-lines-together** policy: one complete goods issue, or cancellation of the entire unissued order. Legacy issue behavior is preserved.

## Electronic procurement consent

1. Warehouse manager selects supplier/crop, quantity, unit price, start/deadline and quantity tolerance, with optional additional terms. No delivery-method selector, payment/packaging/authority text inputs or severe-shortfall input is required. The document includes the standard clauses, configured warehouse identity, creating manager's name/email and supplier profile. The server saves an immutable document revision and hash in PENDING_WAREHOUSE.
2. The creating manager reads and affirms the document and representative authority, requests an email OTP and confirms it. The exact revision/hash is sent to the supplier, state PENDING_SUPPLIER.
3. The owning supplier affirms and confirms the same revision/hash using their own current verified account email. State becomes PENDING_ADMIN.
4. Admin can approve only with both immutable confirmations for the current revision. Admin approval is internal approval, not a third party signature.
5. Editing a permissible contract creates another revision and invalidates pending challenges. Earlier confirmation history is retained and cannot approve a different document. The old supplier-confirm endpoint cannot bypass V2 OTP.

Challenges bind contract, revision, content hash, actor, current verified email, party and purpose. Six digits are generated cryptographically; only an HMAC is stored. Expiry is five minutes; resend delay is 60 seconds; limits are five sends per contract/account/hour, ten per account/hour and five incorrect attempts per challenge. A resend invalidates earlier challenges. Concurrent/replayed verification cannot create a second confirmation.

The API returns challenge metadata and a masked email, never the OTP. Failed SMTP delivery is not successful consent. The development log email sender is not allowed for contract consent. Do not log email bodies, OTPs, opaque email verification tokens or HMAC secrets.

Historical email verification without a current email snapshot is not silently promoted into consent eligibility. The user can request a real email verification link from the consent panel. The link expires in one hour and is subject to a separate 60-second/five-per-hour limit; changing email invalidates matching eligibility.

This is email OTP evidence, not a qualified/certified digital signature. Representative authority is attested and snapshotted; SAW does not validate an authority certificate or guarantee enforceability. Legal review and correct operator configuration remain operational responsibilities.

## Crop issues and receiving

New simplified contracts default to 10% quantity tolerance: at least 90% can be sent within tolerance; immediately below 90% requires a shortfall report with original evidence. A tolerance of 15% moves this boundary to 85%. New contracts do not introduce a separate 50% crop-yield rule. Historical agreements with an explicit severe-shortfall threshold retain that stored term. Zero yield never creates a zero-weight batch. Surplus needs another agreement. Do not infer a penalty, forced discount, automatic termination or waiver from a quantity threshold.

Report states: PENDING_REVIEW → APPROVED, REJECTED or NEED_MORE_EVIDENCE. Rejected/insufficient reports remain immutable; a resubmission is a new record linked to the prior report. Review requires one decision and a reason. APPROVED authorizes the reported delivery quantity and waives the corresponding shortfall together. REJECTED and PENDING_REVIEW cannot authorize a below-tolerance batch. NEED_MORE_EVIDENCE permits a linked resubmission. The server derives compatibility waiver/acceptance flags from the decision and does not allow contradictory client flags to override it. A zero-yield approval never permits a zero-weight batch.

One V2 contract permits one active, nonrejected/noncancelled/nondeleted product batch. Bags, cartons and pallets are packaging within that batch. Separate V2 contracts for the same crop do not replace one another. A rejected batch credits zero received kg and can be replaced. A nonrejected batch with a shortage does not grant permission for an automatic second declaration.

The supplier declaration screen shows the agreed delivery quantity rather than receipt/pending/outstanding counters. For example, a 1,000 kg contract with an approved 500 kg report shows 500 kg; the remaining 500 kg is waived. Detail and eligible-contract APIs expose `ApprovedDeliveryQuantityKg`, and the allowed declaration quantity is checked by the server before entering QC. Once receiving has been confirmed and the batch enters QC, inspection decides quality PASS/FAIL; goods receipt checks QC eligibility without reopening crop-evidence approval. Internal inventory accounting still credits only physically verified, committed receipts and never turns waived kg into stock. No automatic weekly/monthly overdue cancellation applies to V2.

Evidence is private and access-controlled: supplier owner, creating manager/reviewer, and authorized admin visibility. At most six JPG/PNG/PDF/MP4 files, 20 MB each, 130 MB request limit. Validate MIME/extension/header; images are decoded with a pixel limit. Immutable evidence stores size and SHA-256; read and approval recheck the content. Files are returned with no-store/nosniff/sandbox headers. Originals can be downloaded, images enlarged and MP4 played; PDFs are downloaded to a document reader.

**No malware scanning service is implemented.** Header/decode/checksum checks do not replace malware scanning. Storage must be durable and private. The cleanup worker only considers unreferenced GUID files older than 48 hours; DB uncertainty preserves files. SQL retry paths stage files once and retain referenced evidence.

## Approved loss and customer decisions

Unapproved stock adjustments do not change physical stock, cancel lines or propose a new payable amount. An outside-order suspected damaged quantity is quarantined immediately and excluded from saleable stock while it awaits a separate count decision. The manager sees physical before/after, allocation, per-line original/current/possible kg, cumulative loss and the original rate. Each PROPOSE line requires an explicit positive amount with at most two decimal places; NO_CHANGE and cancelled lines cannot receive a price. Missing, duplicate or unrelated line prices reject the whole review without inventory changes. The review payload includes `linePrices: [{ lineId, lineTotal }]`; the immutable amendment and audit save those amounts. Whole-order previews include unchanged sibling lines and other pending proposals.

For routine warehouse counts, use unreserved physical stock first after approval. Keep existing positions when sufficient and top up within the same batch deterministically. Do not replace goods from another crop/batch. Existing dispatched orders and their records remain unchanged.

- Less than 50% loss against **original** line kg: the manager must enter the new line total; approval creates PENDING_CUSTOMER with exactly that amount, without prorating from the original rate. The original rate remains historical evidence. Picking/issue/approval is held until response. Acceptance is recorded before updating the line; do not reapply MOQ to the agreed reduced quantity.
- At least 50% cumulative loss: cancel only the affected unissued line, preserve its original quantity/rate and decision evidence, and release only its holds. Healthy sibling lines and their picking history remain. AUTO_CANCELLED evidence is not a zero-price proposal.
- Each price belongs to an ordered line, never to the entire multi-lot order. For A=100 kg and B=200 kg, loss of 10 kg on A and 20 kg on B requires separate manager-entered totals for A=90 kg and B=180 kg. If only A loses stock, B keeps its existing quantity and amount. The order total is only the sum of the resulting lines. The customer reviews the entire current order once, choosing KEEP or REMOVE for each remaining line, or explicitly cancelling the whole remainder. A version check rejects stale responses. Declining one line does not cancel its siblings. The whole order cancels automatically only when no active line remains. Every active confirmed line ships together.
- On affected picking, preserve historical records, reset the effective picking baseline and invalidate stale draft issues. A new pick is needed after acceptance.

Repeated counts use the original baseline: 100 → 85 → 49 means 51% cumulative loss. Good residual stock remains stock, and a tail below 100 kg can be sold using MAX. Customer notifications and email outbox entries commit with the decision; external delivery/payment success is not inferred.

The 50% cancellation threshold is an explicit SAW policy, not a statutory/FAO rule. The complete order policy is disclosed at checkout. The implementation does not process online payment/refunds or create a physical return automatically.

Creation lookups only return batches with positive physical stock for stock adjustments. `GET /api/operation/goods-receipts/create-options` returns suppliers with an eligible unreceived QC-passed batch; `/filters` retains historical suppliers for existing receipt searches.

## Order-scoped counts and quarantine

The picking-page report links carry order and line IDs. The server validates the selected batch, order, active reservation, location and snapshot. At each location, SystemQuantity is the quantity held for that line, not the whole inventory position. A 400 kg order on a 1,000 kg lot is counted against 400 kg. If only 370 kg is good, approval subtracts 30 kg from physical stock (1,000 -> 970); uninspected free stock never silently covers the shortage. Scoped DISPOSAL removes that order portion without disposing the whole batch.

The picking count form contains only the order portion; staff handle damage outside that order through a separate warehouse adjustment after order processing. The form does not send an outside damaged quantity. Existing explicit remainder reports remain supported for historical evidence and safe reconciliation. If the 400 kg order portion is good and 600 kg outside it is suspected damaged, the report can quarantine the unreserved 600 kg immediately and create a linked REMAINDER request. The validated 400 kg can ship while that follow-up remains pending. Its approval subtracts the 600 kg once and releases its quarantine, whether approved before or after shipment. Another customer's reserved stock cannot be quarantined through this shortcut. A rejected remainder remains quarantined; staff can submit a linked recount and the manager can approve the newly verified good portion. Routine full-position counts are blocked while quarantine needs reconciliation.

Migration: `20261208132004_OrderLineLossAndScopedCounting`. It adds line cancellation metadata, order confirmation versions, count scope and inventory quarantine. It preserves old cancellations and immutable baseline/evidence; rollback refuses to discard new scope or line-decision data.

New routes: GET weight-amendments/review and POST weight-amendments/respond under /api/orders/{orderId}; orderId and lineId query context on the operation scope route; GET /api/operation/stock-adjustments/{id}/quarantine-scope for rejected outside counts. The existing create request accepts orderId/orderDetailId/outsideDamagedQuantityKg, or replacesStockAdjustmentId for a quarantine recount. All writes use the warehouse transaction gate and idempotency receipts.

## API surface

All routes below require authentication/role/ownership checks in addition to current DB account/role state where implemented. Amounts and snapshots are checked server-side; the UI is not an authorization boundary.

| Route relative to `/api` | Action / access |
| --- | --- |
| `supply-contracts` and existing detail/update/admin routes | Create/update terms, inspect immutable document and progress; existing roles with V2 guards |
| `supply-contracts/{id}/consent/send` POST | Manager creator or owning supplier; consent + expected content hash |
| `supply-contracts/{id}/consent/verify` POST | Challenge, code, consent, expected content hash; same actor/party |
| `supply-contracts/{id}/consent/verify-email` POST | Request current account email verification link; manager/supplier only |
| `supply-contracts/{id}/issues` GET / POST | Read visible history; supplier submits multipart `payload` JSON and `files` |
| `supply-contracts/{id}/issues/{requestId}/review` POST | Creating manager; decision, separate waiver/acceptance, reason, next action |
| `supply-contracts/{id}/issues/evidence/{fileId}` GET | Authorized private original; no public storage URL |
| Existing catalog/lot/cart/order endpoints | New fields `pricingMode`, `pricePer100Kg`, available kg; submit `lots[].requestedWeightKg`, expected price and accepted policy `WEIGHT_V2` |
| Existing sale offer endpoint | Manager explicitly sets `PricePer100Kg`; do not populate it with a legacy price |
| `orders/{orderId}/weight-amendments` GET | Owning distributor or authorized manager/admin |
| `orders/{orderId}/weight-amendments/{id}/respond` POST | Owning distributor; RequestId, ACCEPT/DECLINE, expected kg and optional reason |
| Existing operation/manager stock-adjustment endpoints | V2 per-order preview/automatic handling; existing snapshots/request IDs/authorization retained |

Wrong owner/role is denied; stale state, invalid revision/hash, used/expired OTP, stale request/snapshot or incompatible business state is rejected rather than silently changed. Existing legacy API fields remain for history compatibility, not for creating a new whole-lot purchase.

## Database and release sequence

Migration: **20261207192302_ProcurementAndWeightPurchasing**. Adds OTP challenges, immutable confirmations, crop issue/evidence, weight amendments, policy/rate/quantity/evidence fields, baseline picking history and current email snapshot. Restrict FKs, unique current request/confirmation/amendment keys, immutable history triggers, pending reservation checks and V2 subtotal logic enforce consistency.

Contract kg precision becomes decimal(19,3), preserving the integer capacity of historical decimal(18,2). Historical rows retain LEGACY modes. No confirmation, identity proof, legal authority or price conversion is fabricated. The new migration backs up replaced triggers for a verified pre-use rollback. Down **refuses rollback after V2/evidence/email-snapshot use**, since dropping those records would lose evidence; use a reviewed forward repair instead.

Release preparation: review generated SQL and backup; coordinate BE migration/code and FE policy release; configure the variables below; confirm durable storage and real email delivery; explicitly reprice eligible legacy offers; verify current-account email and legal information. Migration was verified on isolated GUID databases, including a guarded down/up cycle. On 2026-12-08, the user additionally authorized updating the existing local `SmartAgriWarehouseDB`; it was backed up, migrated and checked for preserved business row counts. Production migration, deployment, commit and push remain outside this execution.

The review script is `docs/sql/Procurement-and-Weight.sql`, generated from baseline `20261128005348_AddDistributorAiChatHistory` to the new migration using EF's installed CLI and `--no-build`. Generation used a nonconnecting dummy configuration; the local database update used EF's migration runner. The script targets that baseline; do not treat it as an arbitrary-schema repair or an idempotent all-history script.

### Required Azure App Service settings (BE)

| Setting | Required value / purpose |
| --- | --- |
| `SupplyContracts__Otp__HmacSecret` | Base64 random secret with at least 32 decoded bytes; secret manager/App Service secret reference; never commit a real value |
| `SupplyContracts__Buyer__Name` | Actual contracting buyer legal name |
| `SupplyContracts__Buyer__TaxCode` | Actual tax/identification number, kept as a string |
| `SupplyContracts__Buyer__Address` | Actual legal/contact address |
| `SupplyContracts__Buyer__Representative` | Optional legacy buyer representative; new document uses the actual creating warehouse manager |
| `SupplyContracts__Buyer__Contact` | Contact phone, kept as a string |
| `SupplyContracts__Buyer__InformationConfirmed` | Set true only after the operator has checked the actual legal data; not proof of authority by itself |
| `SupplyContracts__Evidence__RootPath` | Durable private mounted directory accessible by BE and backed up with the DB; never a public wwwroot directory or transient container filesystem |
| `Email__DeliveryMode` | `Smtp` for real outbound email |
| `Smtp__Host`, `Smtp__Port`, `Smtp__EnableSsl` | Actual authenticated provider endpoint and transport |
| `Smtp__Username`, `Smtp__Password`, `Smtp__FromEmail` | Provider credentials/sender; do not put them in FE/Vite environment variables |
| `Smtp__EmailVerificationUrl` | Actual FE email verification page URL |

The buyer transaction email is taken from the authenticated warehouse manager creating each contract and recorded in its revision snapshot together with the signing account ID/name. Preview and edits use that account; no global buyer email is required or used. OTP is sent to the signing account's current verified email. Multiple managers can therefore sign their own contracts using separate emails.

Reuse existing frontend/API origin, JWT, CORS and notification configuration. No OTP key belongs in FE. OTP/file limits above are enforced by code; align reverse-proxy request limits with 130 MB without exposing private files. Schedule private storage retention/backups with business requirements. The automated orphan cleanup is not a policy for deleting referenced legal evidence.

## Academic report synchronization checklist

No academic Report 3/4/5 files were silently rewritten. Update the following artifacts against actual implementation and the executed test record:

| Report | Required changes |
| --- | --- |
| Report 3 — requirements/analysis | Contract create/update/two-party consent/Admin approval; crop report/review/resubmit/private evidence; batch declare/receive/QC/receipt progress; sale quote/catalog/select kg/checkout/hold; approve/pick/issue; count/review/amend/respond/cancel; actor/ownership matrix; original-vs-actual weight; no implied online payment, legal signature or waiver |
| Report 4 — design | Versioned contract/offer/order state diagrams; OTP sequence and threat model; immutable document/evidence ERD and retention; concurrency/idempotency transactions; same-batch deterministic allocation; per-order amendment and all-lines-together issue/cancel; changed DTOs/routes; SQL guards/migration/legacy sequence; UI and deployment configuration |
| Report 5 — verification | Traceability from every new rule to actual unit/SQL/browser scenarios; exact precision boundaries 50.001/50/49.999; legacy regression; unauthorized owner/role/replay/expiry/SMTP failure; two buyers competing for stock; cumulative loss/dispatched isolation; migration Up/Down/Up/model check; screenshots and actual counts/failed reruns; external SMTP/durable deployment/legal-review limits |

UC numbers must follow the project's actual report catalog; do not invent or reuse UC12/13 as labels for unrelated workflows. Screenshots and test PASS counts must reference the verified revision, not an earlier build.
