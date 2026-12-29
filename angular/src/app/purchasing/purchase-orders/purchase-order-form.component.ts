import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, FormArray, FormGroup, Validators, FormsModule } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PurchaseOrderService } from '../../proxy/purchasing/purchase-order.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { SupplierQuotationService } from '../../proxy/purchasing/supplier-quotation.service';
import { CompanyService } from '../../proxy/core/company.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { ItemDetailsService } from '../../proxy/inventory/item-details.service';
import { PartyDetailsService } from '../../proxy/core/party-details.service';
import type { SupplierDto } from '../../proxy/purchasing/models';
import { SupplierHoldType } from '../../proxy/purchasing/supplier-hold-type.enum';
import type { CompanyDto } from '../../proxy/core/models';
import type { ItemDto } from '../../proxy/inventory/models';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import { TaxCategoryService } from '../../proxy/tax/tax-category.service';
import { TaxRuleService } from '../../proxy/tax/tax-rule.service';
import { TaxCalculationService, DocumentTotals } from '../../shared/services/tax-calculation.service';
import { PriceListService } from '../../proxy/inventory/price-list.service';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { formatLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';
import { ItemPickerComponent } from '../../shared/components/item-picker/item-picker.component';
import { LinkPickerComponent } from '../../shared/components/link-picker/link-picker.component';
import { distinctUntilChanged, map, Observable } from 'rxjs';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { ShortIdPipe } from '../../shared/pipes/short-id.pipe';

@Component({
  selector: 'app-purchase-order-form',
  standalone: true,
  imports: [
    ShortIdPipe,
    CommonModule, ReactiveFormsModule, FormsModule, PageModule, LocalizationPipe, AutoValidationDirective, SaveShortcutDirective, ItemPickerComponent, LinkPickerComponent],
  templateUrl: './purchase-order-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./purchase-order-form.component.scss'],
})
export class PurchaseOrderFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private service = inject(PurchaseOrderService);
  private supplierService = inject(SupplierService);
  private supplierQuotationService = inject(SupplierQuotationService);
  private companyService = inject(CompanyService);
  private itemDetailsService = inject(ItemDetailsService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);
  private companyContext = inject(CompanyContextService);
  private warehouseService = inject(WarehouseService);
  private partyDetailsService = inject(PartyDetailsService);
  private currencyExchangeService = inject(CurrencyExchangeService);
  private taxCategoryService = inject(TaxCategoryService);
  private taxRuleService = inject(TaxRuleService);
  private taxCalc = inject(TaxCalculationService);
  private priceListService = inject(PriceListService);

  /** Multi-currency: true when selected currency differs from company base (MYR) */
  isMultiCurrency = signal(false);

  companies = signal<CompanyDto[]>([]);
  priceLists = signal<any[]>([]);
  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  taxCategories = signal<any[]>([]);
  selectedTaxRules = signal<any[]>([]);
  selectedTaxCategoryId = signal<string>('');
  calcResult: DocumentTotals = this.taxCalc.calculateDocument([], []);
  isLoadingMrItems = signal(false);
  isLoadingSqItems = signal(false);
  supplierQuotations = signal<any[]>([]);
  supplierAddress = signal<string>('');
  supplierTin = signal<string>('');
  supplierScorecardWarning = signal<string>('');
  supplierBlocked = signal(false);
  blanketOrderInfo = signal<Record<number, { orderNumber: string; remainingQty: number }>>({});
  isEditMode = false;
  entityId: string | null = null;
  itemColumns = ['description', 'quantity', 'unitPrice', 'taxAmount', 'lineTotal', 'actions'];

  form = this.fb.group({
    companyId: ['', Validators.required],
    supplierId: ['', Validators.required],
    orderDate: [todayLocalDate(), Validators.required],
    expectedDeliveryDate: [''],
    currencyCode: [this.companyContext.currentCurrency?.() || 'MYR'],
    exchangeRate: [1],
    priceListId: [''],
    notes: [''],
    remarks: [''],
    shippingAddressId: [''],
    customerId: [''],
    warehouseId: [''],
    items: this.fb.array([], Validators.minLength(1)),
  });

  get items(): FormArray { return this.form.get('items') as FormArray; }

  supplierSearchFn = (filter: string): Observable<SupplierDto[]> =>
    this.supplierService.getList({ filter, skipCount: 0, maxResultCount: 20, sorting: '' } as any)
      .pipe(map(res => res.items ?? []));
  supplierGetByIdFn = (id: string) => this.supplierService.get(id);
  supplierDisplayFn = (s: SupplierDto | null) => s?.name ?? '';

  private loadWarehouses(companyId?: string | null): void {
    const cid = companyId || this.form?.get?.('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any)
      .subscribe(r => {
        this.allWarehouses = (r.items ?? []).filter((w: any) => !w.isGroup);
        this.applyCompanyWarehouseFilter();
      });
  }

  ngOnInit(): void {
    this.items.valueChanges.subscribe(() => this.recalculateTax());
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    // Auto-set companyId from company context for new documents
    if (!this.isEditMode && !this.form?.get?.('companyId')?.value) {
      const cid = this.companyContext.currentCompanyId();
      if (cid) this.form.patchValue({ companyId: cid });
    }

    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe(r => this.companies.set(r.items ?? []));
    this.loadWarehouses(this.form.get('companyId')?.value);
    this.form.get('companyId')?.valueChanges.pipe(distinctUntilChanged()).subscribe((companyId) => {
      this.loadWarehouses(companyId);
    });
    const onLookupError = (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));

    this.priceListService.getList({ skipCount: 0, maxResultCount: 100, sorting: 'name asc' })
      .subscribe({ next: res => this.priceLists.set((res.items ?? []).filter((p: any) => p.isBuying && p.isActive)), error: onLookupError });

    this.taxCategoryService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'name asc' })
      .subscribe({ next: res => {
        const categories = (res.items ?? []).filter((c: any) => c.isActive !== false);
        this.taxCategories.set(categories);
        if (!this.isEditMode && categories.length > 0) {
          this.onTaxCategoryChanged(categories[0].id);
        }
      }, error: onLookupError });

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe(po => {
        // Resolve warehouse from first item (header-level representation)
        const itemWarehouse = (po.items ?? []).find((i: any) => i.warehouseId)?.warehouseId ?? '';
        const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
        this.form.patchValue({
          companyId: po.companyId,
          supplierId: po.supplierId,
          orderDate: po.orderDate,
          expectedDeliveryDate: po.expectedDeliveryDate ?? '',
          currencyCode: po.currencyCode || baseCurrency,
          exchangeRate: po.exchangeRate && po.exchangeRate > 0 ? po.exchangeRate : 1,
          notes: (po as any).notes ?? '',
          remarks: (po as any).remarks ?? '',
          shippingAddressId: (po as any).shippingAddressId ?? '',
          customerId: (po as any).customerId ?? '',
          warehouseId: itemWarehouse,
          priceListId: po.priceListId ?? '',
        });
        if (po.currencyCode && po.currencyCode !== baseCurrency) {
          this.isMultiCurrency.set(true);
        }
        po.items?.forEach(item => this.addItemRow(item));
      });
    } else {
      const qp = this.route.snapshot?.queryParams ?? {};
      const fromMr = this.route.snapshot?.queryParamMap?.get('fromMr') ?? qp['fromMr'];
      const qSupplierId = this.route.snapshot?.queryParamMap?.get('supplierId') ?? qp['supplierId'];
      const qItemId = this.route.snapshot?.queryParamMap?.get('itemId') ?? qp['itemId'];

      if (qSupplierId) {
        this.form.patchValue({ supplierId: qSupplierId });
        this.onSupplierChanged();
      }

      if (fromMr) {
        this.addItemRow();
        this.loadItemsFromMaterialRequest(fromMr);
      } else if (qItemId) {
        this.addItemRow({ itemId: qItemId });
        this.onItemSelected(0, { id: qItemId } as any);
      } else {
        this.addItemRow();
      }
    }
  }

  private applyCompanyWarehouseFilter(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || '';
    if (!companyId) {
      this.warehouses.set(this.allWarehouses);
      return;
    }
    this.warehouses.set(this.allWarehouses.filter((w: any) => !w.companyId || w.companyId === companyId));
  }

  addItemRow(item?: any): void {
    this.items.push(this.fb.group({
      itemId: [item?.itemId ?? '', Validators.required],
      description: [item?.description ?? '', Validators.required],
      quantity: [item?.quantity ?? 1, [Validators.required, Validators.min(0.01)]],
      unitPrice: [item?.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
      taxAmount: [item?.taxAmount ?? 0, Validators.min(0)],
      uom: [item?.uom ?? 'Unit'],
      materialRequestItemId: [item?.materialRequestItemId ?? null],
      supplierQuotationItemId: [item?.supplierQuotationItemId ?? null],
      blanketOrderId: [item?.blanketOrderId ?? null],
    }));
  }

  removeItemRow(index: number): void {
    this.items.removeAt(index);
    this.blanketOrderInfo.update(m => {
      const next: Record<number, { orderNumber: string; remainingQty: number }> = {};
      for (const [key, value] of Object.entries(m)) {
        const i = Number(key);
        if (i < index) next[i] = value;
        else if (i > index) next[i - 1] = value;
      }
      return next;
    });
  }

  getBlanketOrderInfo(index: number): { orderNumber: string; remainingQty: number } | null {
    return this.blanketOrderInfo()[index] ?? null;
  }

  private clearStaleBlanketOrders(supplierId: string | null | undefined): void {
    this.blanketOrderInfo.set({});
    for (let i = 0; i < this.items.controls.length; i++) {
      const row = this.items.at(i) as FormGroup;
      row.patchValue({ blanketOrderId: null });
      const itemId = row.get('itemId')?.value;
      if (supplierId && itemId) {
        this.itemDetailsService.getItemDetails({
          itemId,
          transactionType: 'Buying',
          companyId: this.form.get('companyId')?.value || undefined,
          supplierId,
          priceListId: this.form.get('priceListId')?.value || undefined,
          transactionDate: this.form.get('orderDate')?.value || undefined,
          currencyCode: this.form.get('currencyCode')?.value || undefined,
          exchangeRate: this.form.get('exchangeRate')?.value || undefined,
        }).subscribe({
          next: (details) => {
            if (!details?.blanketOrderId) return;
            row.patchValue({ blanketOrderId: details.blanketOrderId });
            this.blanketOrderInfo.update(m => ({
              ...m,
              [i]: {
                orderNumber: details.blanketOrderNumber ?? '',
                remainingQty: details.blanketOrderRemainingQty ?? 0,
              },
            }));
          },
          error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
        });
      }
    }
  }

  onItemSelected(index: number, item: ItemDto | null): void {
    const itemId = item?.id;
    const row = this.items.at(index) as FormGroup;
    const hadBlanketOrder = !!row.get('blanketOrderId')?.value;

    // Per ERPNext commits 51df5c2ef0 & f6cca3f59e: clear stale Blanket Order link immediately on item change
    row.patchValue({ blanketOrderId: null });
    this.blanketOrderInfo.update(m => {
      if (!(index in m)) return m;
      const next = { ...m };
      delete next[index];
      return next;
    });

    if (item) {
      row.patchValue({ description: item.itemName || item.itemCode });
    }
    // Auto-resolve last purchase rate + UOM + Buying Blanket Order rate from backend
    if (itemId) {
      this.itemDetailsService.getItemDetails({
        itemId,
        transactionType: 'Buying',
        companyId: this.form.get('companyId')?.value || undefined,
        supplierId: this.form.get('supplierId')?.value || undefined,
        priceListId: this.form.get('priceListId')?.value || undefined,
        transactionDate: this.form.get('orderDate')?.value || undefined,
        currencyCode: this.form.get('currencyCode')?.value || undefined,
        exchangeRate: this.form.get('exchangeRate')?.value || undefined,
      }).subscribe({
        next: (details) => {
          if (details) {
            const patch: any = {};
            if (details.rate > 0 && (hadBlanketOrder || !row.get('unitPrice')?.value)) patch.unitPrice = details.rate;
            if (details.description && !row.get('description')?.value) patch.description = details.description;
            patch.blanketOrderId = details.blanketOrderId ?? null;
            if (Object.keys(patch).length > 0) row.patchValue(patch);

            if (details.blanketOrderId) {
              this.blanketOrderInfo.update(m => ({
                ...m,
                [index]: {
                  orderNumber: details.blanketOrderNumber ?? '',
                  remainingQty: details.blanketOrderRemainingQty ?? 0,
                },
              }));
            } else {
              this.blanketOrderInfo.update(m => {
                const next = { ...m };
                delete next[index];
                return next;
              });
            }
          }
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
    }
  }

  getLineTotal(row: FormGroup): number {
    const qty = row.get('quantity')?.value ?? 0;
    const price = row.get('unitPrice')?.value ?? 0;
    const tax = row.get('taxAmount')?.value ?? 0;
    return qty * price + tax;
  }

  onSupplierChanged(): void {
    const supplierId = this.form.get('supplierId')?.value;
    this.supplierAddress.set('');
    this.supplierTin.set('');
    this.supplierQuotations.set([]);
    this.supplierScorecardWarning.set('');
    this.supplierBlocked.set(false);
    this.clearStaleBlanketOrders(supplierId);
    if (!supplierId) return;

    // Check supplier scorecard standing (warn/block per ERPNext supplier_scorecard enforcement)
    this.supplierService.get(supplierId).subscribe({
      next: (supplier: SupplierDto) => {
        if (supplier?.preventPurchaseOrders) {
          this.supplierBlocked.set(true);
          this.supplierScorecardWarning.set(this.l.instant('::SupplierBlockedByScorecard'));
        } else if (supplier?.holdType === SupplierHoldType.All) {
          this.supplierBlocked.set(true);
          this.supplierScorecardWarning.set(this.l.instant('::SupplierOnHold'));
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });

    this.loadSupplierQuotations();

    const companyId = this.form.get('companyId')?.value || undefined;
    const isDropShip = (this.form.get('items')?.value as any[])?.some(i => i.deliveredBySupplier);
    this.partyDetailsService.getSupplierDetails({ partyId: supplierId, companyId }).subscribe({
      next: (details: any) => {
        if (details?.tin) this.supplierTin.set(details.tin);
        const parts = [details?.addressLine1, details?.city, details?.state, details?.postalCode].filter(Boolean);
        // Keep customer shipping address on drop ship purchase order (PR #59415)
        if (!isDropShip && parts.length > 0) this.supplierAddress.set(parts.join(', '));
        // Price list fallback reset (ERPNext PR #58893)
        this.form.patchValue({ priceListId: details?.priceListId ?? '' });
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  /** Fetches exchange rate when currency differs from active company currency. */
  onCurrencyChanged(): void {
    const currency = this.form.get('currencyCode')?.value;
    const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
    if (!currency || currency === baseCurrency) {
      this.isMultiCurrency.set(false);
      this.form.patchValue({ exchangeRate: 1 });
      return;
    }
    this.isMultiCurrency.set(true);
    const orderDate = this.form.get('orderDate')?.value || todayLocalDate();
    this.currencyExchangeService.getRate(currency, baseCurrency, orderDate).subscribe({
      next: (result) => {
        if (result?.rate) {
          this.form.patchValue({ exchangeRate: result.rate });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  get netTotal(): number { return this.calcResult.netTotal; }
  get taxTotal(): number { return this.calcResult.totalTax; }
  get grandTotal(): number { return this.calcResult.grandTotal; }

  onTaxCategoryChanged(categoryId: string): void {
    this.selectedTaxCategoryId.set(categoryId);
    if (!categoryId) {
      this.selectedTaxRules.set([]);
      this.items.controls.forEach(c => c.get('taxAmount')?.setValue(0, { emitEvent: false }));
      this.recalculateTax();
      return;
    }
    this.taxRuleService.getList(categoryId, { skipCount: 0, maxResultCount: 50, sorting: '' })
      .subscribe({
        next: (res) => {
          const orderDate: any = this.form.get('orderDate')?.value;
          this.selectedTaxRules.set(this.taxCalc.getApplicableTaxRules(
            res.items ?? [], orderDate instanceof Date ? formatLocalDate(orderDate) : orderDate || todayLocalDate()));
          this.recalculateTax();
        },
        error: (err: any) => {
          this.selectedTaxRules.set([]);
          this.recalculateTax();
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
        },
      });
  }

  /** Tax rules, when selected, fill the row tax the order is saved with; otherwise row tax is typed in. */
  recalculateTax(): void {
    const rules = this.taxCalc.toTaxRules(this.selectedTaxRules());
    this.calcResult = this.taxCalc.calculateDocument(this.items.controls, rules);
    if (rules.length > 0) {
      this.items.controls.forEach((c, i) =>
        c.get('taxAmount')?.setValue(this.calcResult.rows[i].taxAmount, { emitEvent: false }));
    }
  }

  /** Load pending items from Material Requests (Purchase type) for this company, optionally filtered to a single MR. */
  loadItemsFromMaterialRequest(materialRequestId?: string): void {
    const companyId = this.form.get('companyId')?.value || undefined;
    const supplierId = this.form.get('supplierId')?.value || undefined;
    if (!companyId) {
      this.toaster.warn('::PleaseSelectCompanyFirst');
      return;
    }
    this.isLoadingMrItems.set(true);
    this.service.getPendingMaterialRequestItems(companyId, supplierId).subscribe({
      next: (allMrItems: any[]) => {
        this.isLoadingMrItems.set(false);
        const mrItems = materialRequestId
          ? (allMrItems ?? []).filter(m => m.materialRequestId === materialRequestId)
          : (allMrItems ?? []);
        if (mrItems.length === 0) {
          this.toaster.info('::NoPendingMaterialRequestItems');
          return;
        }
        // Clear existing items and load from MR
        while (this.items.length > 0) this.items.removeAt(0);
        this.blanketOrderInfo.set({});
        const firstWarehouseId = mrItems.find(m => m.warehouseId)?.warehouseId;
        if (firstWarehouseId && !this.form.get('warehouseId')?.value) {
          this.form.patchValue({ warehouseId: firstWarehouseId });
        }
        mrItems.forEach(mrItem => {
          this.addItemRow({
            itemId: mrItem.itemId,
            description: mrItem.itemName,
            quantity: mrItem.pendingQty,
            unitPrice: 0,
            taxAmount: 0,
            uom: mrItem.uom || 'Unit',
            materialRequestItemId: mrItem.materialRequestItemId ?? null,
          });
        });
        this.toaster.success('::ItemsLoadedFromMaterialRequests', undefined, { messageLocalizationParams: [String(mrItems.length)] });
      },
      error: (err: any) => {
        this.isLoadingMrItems.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
      },
    });
  }

  /** Load items from a Supplier Quotation (SQ→PO pipeline). Per ERPNext: most common PO creation for negotiated purchases. */
  loadItemsFromSupplierQuotation(sqId: string): void {
    if (!sqId) return;
    this.isLoadingSqItems.set(true);
    this.supplierQuotationService.get(sqId).subscribe({
      next: (sq: any) => {
        this.isLoadingSqItems.set(false);
        if (!sq?.items || sq.items.length === 0) {
          this.toaster.info(this.l.instant('::NoItemsInQuotation'));
          return;
        }
        // Auto-fill supplier from SQ if not already set
        if (sq.supplierId && !this.form.get('supplierId')?.value) {
          this.form.patchValue({ supplierId: sq.supplierId });
          this.onSupplierChanged();
        }
        // Clear existing items and load from SQ
        while (this.items.length > 0) this.items.removeAt(0);
        this.blanketOrderInfo.set({});
        sq.items.forEach((sqItem: any) => {
          this.addItemRow({
            itemId: sqItem.itemId,
            description: sqItem.description || sqItem.itemName,
            quantity: (sqItem.pendingOrderQty && sqItem.pendingOrderQty > 0 ? sqItem.pendingOrderQty : undefined) ?? sqItem.qty ?? sqItem.quantity ?? 1,
            unitPrice: sqItem.rate || sqItem.unitPrice || 0,
            taxAmount: 0,
            uom: sqItem.uom || 'Unit',
            supplierQuotationItemId: sqItem.id ?? null,
          });
        });
        this.toaster.success(this.l.instant('::ItemsLoadedFromSQ', sq.items.length.toString()));
      },
      error: (err: any) => {
        this.isLoadingSqItems.set(false);
        this.toaster.error(extractAbpErrorMessage(err, this.l.instant('::FailedToLoad')));
      },
    });
  }

  /** Load submitted SQs for the selected supplier (for dropdown selection). */
  loadSupplierQuotations(): void {
    const supplierId = this.form.get('supplierId')?.value;
    const companyId = this.form.get('companyId')?.value;
    if (!supplierId) return;
    this.supplierQuotationService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'creationTime desc', status: 'Submitted', supplierId, companyId } as any).subscribe({
      next: (res) => this.supplierQuotations.set(res.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  save(): void {
    if (this.form.invalid || this.items.length === 0) {
      this.form.markAllAsTouched();
      if (this.items.length === 0) this.toaster.warn('::PleaseFillAllRequiredFields');
      return;
    }
    this.recalculateTax();
    const raw = this.form.getRawValue() as any;
    const warehouseId = raw.warehouseId || null;
    const dto = {
      ...raw,
      items: (raw.items ?? []).map((item: any) => ({
        ...item,
        warehouseId,
      })),
    };
    if (this.isEditMode) {
      this.service.update(this.entityId!, dto).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/purchasing/orders', this.entityId]); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    } else {
      this.service.create(dto).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/purchasing/orders']); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    }
  }

  cancel(): void {
    this.router.navigate(['/purchasing/orders']);
  }
  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
