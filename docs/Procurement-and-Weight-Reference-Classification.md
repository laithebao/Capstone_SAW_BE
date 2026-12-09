# Procurement and weight purchasing — legacy reference classification

Scope: source search for `WholeLotPrice`, `WholeLotFulfillment`, `DeliveryPeriod`, `WEEK`, `MONTH` and Vietnamese whole-lot copy in API/Application/Domain/Infrastructure and FE src. Historical migrations, snapshots, tests and documents are also retained deliberately; names are not mass-renamed.

## Replaced for new flows

| Reference / area | Current implementation |
| --- | --- |
| Catalog and public catalog rate | `PricePer100Kg`, WEIGHT_V2 and current available kg; old price is zero/null compatibility data on these new responses |
| Cart/checkout/floating bar | Explicit selected kg, MOQ/step/MAX, final rounded line amounts, stale stock/rate reconfirmation and accepted policy |
| New order creation | kg RequestedQuantity/RequestedWeightKg, immutable OriginalAgreedWeightKg and AgreedPricePer100Kg; submit-time holds |
| Sale offer management | Manager enters an explicit VND/100 kg quote; no inferred whole-lot conversion |
| Picking/goods issue UI | Approved weight of this order; new orders issue all lines together; remaining batch stock can continue selling |
| Stock-loss handling | WeightLossAllocation, WeightLossPlan, WeightOrderWorkflow and WeightAmendmentService; actual affected orders, original baseline, manager-entered proposal amounts, customer confirmation and threshold-based line cancellation |
| New contract creation/preview | ProcurementTerms, ONCE, PreharvestDocument; separate dates, immutable two-party consent and independent issue review |
| Supplier/contract quota and reminders | V2 one-procurement branches, one active batch, actual receipts/waivers; no recurring period or automatic overdue cancellation |
| AI catalog tools/knowledge | Explicit rate/available kg and versioned order/reservation/partial issue/loss explanations; forecasting input already sums current physical inventory |

## Retained deliberately

| Files / reference family | Reason and guard |
| --- | --- |
| Domain BatchSaleOffer.WholeLotPrice, StockAdjustmentProposal, OrderAmendment | Preserve historical prices, proposals and immutable legacy amendment evidence. Canonical V2 rate has separate fields/entities. |
| DistributorOrderContracts/FE order types and detail | Existing `wholeLotPrice` response names remain compatibility **line amounts**; V2 exposes agreed rate explicitly and displays them as thành tiền. Original history is preserved. |
| OrderReturnsController.ReturnLot | Read-only historical return records. New return creation endpoint is already retired (410). It does not create a V2 quote. |
| OrderDeliveryRefusalPanel | Uses the line amount/weight belonging to the customer's own delivered order; copy now says the delivered part of the order rather than ownership of the entire physical batch. |
| WholeLotFulfillment | Internal class name retained. An early AgreedPricePer100Kg branch validates only the V2 line's own approved reservations/picking; exact whole-batch constraints remain below it for legacy orders. |
| WarehouseInventoryRepository saleOrder lookup | Ownership lock from whole-lot purchases applies only where PurchasingPolicy=LEGACY_WHOLE_LOT. V2 pending/issued orders do not monopolize positive remaining batch stock. |
| StockAdjustmentRepository.Proposals / OrderResolution / legacy UI panels | Existing explicit manager whole-lot proposals remain for historical orders; server rejects manual proposal actions for WEIGHT_V2. V2 uses its automatic engine and response panel. |
| ContractDocument | Chooses PreharvestDocument for PREHARVEST_V2. The old periodic template and historical revisions remain unchanged. |
| SupplyContractQuotaPeriod / SupplyContractService / repository / supplier repository | WEEK/MONTH support is for LEGACY_PERIODIC. ONCE applies across the new agreement, and separate V2 contracts are not replaced by later same-crop contracts. |
| FE DeliveryPeriod unions and contract list/detail labels | Read old WEEK/MONTH records; ONCE displays one procurement/whole agreement. New form fixes ONCE. Old edit forms remain versioned. |
| SupplyContractDeliveryReminderWorker | Explicit V2 branch uses expected delivery and whole-agreement progress. The legacy weekly/monthly loop is kept for old agreements. |
| BatchSaleOffer/SupplyContract EF configuration and new migration | Mode-conditional constraints, compatibility precision/defaults, legacy row preservation and safe rollback guard. Old applied migrations are not edited. |
| AppDbContext.Notifications legacy whole-lot rate message | The V2 positive rate-change case is handled first and names VND/100 kg. Legacy messages remain for old prices. Detailed weight decisions suppress duplicate generic customer status notifications in that same transaction. |
| Tests and historical migrations | Legacy fixtures/assertions remain where verifying historical behavior. New fixtures use the explicit V2 policy/rate; invalid historical seeds are corrected to obey real lifecycle constraints. |

No remaining reference in this audit is intentionally used to interpret an ambiguous historical price as a new VND/100 kg quote. Storage names and compatibility DTO property names alone are not evidence of an unresolved business rule. Future changes must preserve the policy/rate branches and tests; removing all old names would destroy historical compatibility.

## Verification pointers

The verification JSON records actual test commands/counts and limitations. Policy tests cover MOQ/MAX/precision and exact loss boundaries; SQL tests cover concurrent submit, own holds, partial issues, original baseline immutability, cumulative loss, all-lines-together issue/cancel, dispatched-order isolation and migration preservation. Browser checks cover both current flows and retained legacy workflows. An executed test is required before recording PASS; successful search/type checking alone does not verify a workflow.
