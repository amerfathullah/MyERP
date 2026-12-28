import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder, FormArray, FormControl, FormGroup, Validators, FormsModule } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { InvoiceItemGridComponent } from '../sales-invoices/components/invoice-item-grid.component';
import { TaxCalculationService, DocumentTotals } from '../../shared/services/tax-calculation.service';
import { formatLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { TaxCategoryService } from '../../proxy/tax/tax-category.service';
import { TaxRuleService } from '../../proxy/tax/tax-rule.service';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { StockAvailabilityComponent } from '../../shared/components/stock-availability/stock-availability.component';
import { PaymentTermsTemplateService } from '../../proxy/accounting/payment-terms-template.service';
import { PriceListService } from '../../proxy/inventory/price-list.service';
import { PartyDetailsService } from '../../proxy/core/party-details.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { LinkPickerComponent } from '../../shared/components/link-picker/link-picker.component';
import type { CustomerDto } from '../../proxy/sales/models';
import { distinctUntilChanged, map, Observable } from 'rxjs';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-sales-order-form',
  standalone: true,
  imports: [
    AutoValidationDirective, SaveShortcutDirective, StockAvailabilityComponent, CommonModule, ReactiveFormsModule, FormsModule, PageModule, InvoiceItemGridComponent, LocalizationPipe, LinkPickerComponent],
  templateUrl: './sales-order-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./sales-order-form.component.scss'],
})
export class SalesOrderFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private taxCalc = inject(TaxCalculationService);
  private soService = inject(SalesOrderService);
  private customerService = inject(CustomerService);
  private companyContext = inject(CompanyContextService);
  private warehouseService = inject(WarehouseService);
  private paymentTermsService = inject(PaymentTermsTemplateService);
  private taxCategoryService = inject(TaxCategoryService);
  private taxRuleService = inject(TaxRuleService);
  private priceListService = inject(PriceListService);
  private partyDetailsService = inject(PartyDetailsService);
  private supplierService = inject(SupplierService);
  private toaster = inject(ToasterService);

  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  suppliers = signal<{ id: string; name: string }[]>([]);
  paymentTermsTemplates = signal<any[]>([]);
  priceLists = signal<any[]>([]);
  taxCategories = signal<any[]>([]);
  selectedTaxRules = signal<any[]>([]);
  selectedTaxCategoryId = signal<string>('');
  isEditMode = false;
  entityId: string | null = null;

  form = this.fb.group({
    orderNumber: [''],
    companyId: ['', Validators.required],
    orderDate: [new Date(), Validators.required],
    deliveryDate: [null as Date | null, Validators.required],
    customerId: ['', Validators.required],
    customerName: [''],
    warehouseId: [''],
    paymentTermsTemplateId: [''],
    priceListId: [''],
    currencyCode: [this.companyContext.currentCurrency?.() || 'MYR'],
    exchangeRate: [1],
    couponCode: [''],
    loyaltyPointsToRedeem: [0],
    items: this.fb.array([]),
  });

  calcResult: DocumentTotals = this.taxCalc.calculateDocument([], []);

  private loadWarehouses(companyId?: string | null): void {
    const cid = companyId || this.form.get('companyId')?.value || this.companyContext.currentCompanyId() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any)
      .subscribe(res => {
        this.allWarehouses = (res.items ?? []).filter((w: any) => !w.isGroup);
        this.applyCompanyWarehouseFilter();
      });
  }

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    if (!this.isEditMode) {
      const cid = this.companyContext.currentCompanyId();
      if (cid && !this.form.get('companyId')?.value) this.form.patchValue({ companyId: cid });
    }

    this.loadWarehouses(this.form.get('companyId')?.value);
    this.form.get('companyId')?.valueChanges.pipe(distinctUntilChanged()).subscribe((cid) => {
      this.loadWarehouses(cid);
    });

    this.supplierService.getList({ skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any)
      .subscribe({ next: res => this.suppliers.set((res.items ?? []).map((s: any) => ({ id: s.id, name: s.supplierName ?? s.name }))), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')) });

    this.paymentTermsService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'name asc' })
      .subscribe({ next: res => this.paymentTermsTemplates.set(res.items ?? []), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')) });

    this.priceListService.getList({ skipCount: 0, maxResultCount: 100, sorting: 'name asc' })
      .subscribe({ next: res => this.priceLists.set((res.items ?? []).filter((p: any) => p.isSelling && p.isActive)), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')) });

    this.taxCategoryService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'name asc' })
      .subscribe({ next: res => {
        const categories = (res.items ?? []).filter((c: any) => c.isActive !== false);
        this.taxCategories.set(categories);
        // Auto-select default (first active) tax category for new orders
        if (!this.isEditMode && categories.length > 0) {
          this.onTaxCategoryChanged(categories[0].id);
        }
      }, error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')) });

    if (this.isEditMode) {
      this.soService.get(this.entityId!).subscribe(so => {
        // Resolve warehouse from first item (header-level representation)
        const itemWarehouse = (so.items ?? []).find((i: any) => i.warehouseId)?.warehouseId ?? '';
        this.form.patchValue({
          orderNumber: so.orderNumber,
          companyId: so.companyId,
          orderDate: so.orderDate ? new Date(so.orderDate) : new Date(),
          deliveryDate: so.deliveryDate ? new Date(so.deliveryDate) : null,
          customerId: so.customerId,
          warehouseId: itemWarehouse,
          priceListId: so.priceListId ?? '',
          currencyCode: so.currencyCode || this.companyContext.currentCurrency?.() || 'MYR',
          exchangeRate: so.exchangeRate && so.exchangeRate > 0 ? so.exchangeRate : 1,
        });
        (so.items ?? []).forEach((item: any) => {
          this.items.push(this.fb.group({
            itemId: [item.itemId ?? ''],
            description: [item.description ?? ''],
            qty: [item.quantity ?? 1],
            rate: [item.unitPrice ?? 0],
            discountPercent: [0],
            amount: [{ value: this.taxCalc.calculateItemAmount({ qty: item.quantity ?? 1, rate: item.unitPrice ?? 0 }).amount, disabled: true }],
            taxRatio: [this.taxCalc.getTaxRatio(item)],
            blanketOrderId: [item.blanketOrderId ?? null],
            deliveredBySupplier: [item.deliveredBySupplier ?? false],
            supplierId: [item.supplierId ?? null],
          }));
        });
        this.recalculate();
      });
    }

    this.form.get('customerId')?.valueChanges.subscribe(cid => {
      if (cid && (!this.isEditMode || this.form.get('customerId')?.dirty)) {
        this.resolveCustomerDetails(cid);
      }
    });

    if (!this.isEditMode) {
      const qCustomerId = this.route.snapshot?.queryParamMap?.get('customerId')
        ?? this.route.snapshot?.queryParams?.['customerId'];
      if (qCustomerId && !this.form.get('customerId')?.value) {
        this.form.patchValue({ customerId: qCustomerId });
      }
    }
  }

  private resolveCustomerDetails(customerId: string): void {
    const companyId = this.form.get('companyId')?.value || undefined;
    this.partyDetailsService.getCustomerDetails({ partyId: customerId, companyId }).subscribe({
      next: (details) => {
        // Price list fallback reset (ERPNext PR #58893)
        this.form.patchValue({ priceListId: details.priceListId ?? '' });

        if (details.defaultPaymentTermsTemplateId && !this.form.get('paymentTermsTemplateId')?.value) {
          this.form.patchValue({ paymentTermsTemplateId: details.defaultPaymentTermsTemplateId });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  private applyCompanyWarehouseFilter(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || '';
    if (!companyId) {
      this.warehouses.set(this.allWarehouses);
      return;
    }
    this.warehouses.set(this.allWarehouses.filter((w: any) => !w.companyId || w.companyId === companyId));
  }

  get items(): FormArray { return this.form.get('items') as FormArray; }

  /** Rows added by the shared item grid don't carry the drop-ship controls; add them on first use. */
  private dropShipControl(row: any, name: 'deliveredBySupplier' | 'supplierId'): FormControl {
    const group = row as FormGroup;
    if (!group.get(name)) group.addControl(name, new FormControl(name === 'deliveredBySupplier' ? false : null));
    return group.get(name) as FormControl;
  }

  isDropShip(row: any): boolean { return !!row.get('deliveredBySupplier')?.value; }

  toggleDropShip(row: any, checked: boolean): void {
    this.dropShipControl(row, 'deliveredBySupplier').setValue(checked);
    if (!checked) this.dropShipControl(row, 'supplierId').setValue(null);
    this.form.markAsDirty();
  }

  setDropShipSupplier(row: any, supplierId: string): void {
    this.dropShipControl(row, 'supplierId').setValue(supplierId || null);
    this.form.markAsDirty();
  }

  customerSearchFn = (filter: string): Observable<CustomerDto[]> =>
    this.customerService.getList({ filter, skipCount: 0, maxResultCount: 20, sorting: '' } as any)
      .pipe(map(res => res.items ?? []));
  customerGetByIdFn = (id: string) => this.customerService.get(id);
  customerDisplayFn = (c: CustomerDto | null) => c?.name ?? '';

  onTaxCategoryChanged(categoryId: string): void {
    this.selectedTaxCategoryId.set(categoryId);
    if (!categoryId) {
      this.selectedTaxRules.set([]);
      this.items.controls.forEach(c => c.get('taxRatio')?.setValue(0));
      this.recalculate();
      return;
    }
    this.taxRuleService.getList(categoryId, { skipCount: 0, maxResultCount: 50, sorting: '' })
      .subscribe({
        next: (res) => {
          const orderDate = this.form.get('orderDate')?.value;
          this.selectedTaxRules.set(this.taxCalc.getApplicableTaxRules(
            res.items ?? [], orderDate instanceof Date ? formatLocalDate(orderDate) : orderDate || todayLocalDate()));
          this.recalculate();
        },
        error: (err: any) => { this.selectedTaxRules.set([]); this.recalculate(); this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')); },
      });
  }

  recalculate(): void {
    this.calcResult = this.taxCalc.calculateDocument(
      this.items.controls, this.taxCalc.toTaxRules(this.selectedTaxRules()), { serverAppliesPricingRules: true });
  }

  save(): void {
    if (this.form.invalid) return;
    this.recalculate();
    const raw = this.form.getRawValue() as any;
    // Map item fields from grid control names to DTO property names
    const warehouseId = raw.warehouseId || null;
    const dto = {
      ...raw,
      items: (raw.items ?? []).map((item: any, i: number) => ({
        itemId: item.itemId,
        description: item.itemName || item.description || '',
        quantity: item.qty ?? item.quantity ?? 0,
        unitPrice: this.calcResult.rows[i].unitPrice,
        taxAmount: this.calcResult.rows[i].taxAmount,
        uom: item.uom ?? 'Unit',
        warehouseId,
        blanketOrderId: item.blanketOrderId || null,
        deliveredBySupplier: !!item.deliveredBySupplier,
        supplierId: item.deliveredBySupplier ? (item.supplierId || null) : null,
      })),
    };
    const surfaceWarnings = (res: any) => {
      if (res?.overdueWarning) {
        this.toaster.warn(res.overdueWarning);
      }
      for (const warning of res?.quotationOverflowWarnings ?? []) {
        this.toaster.warn(warning);
      }
    };
    if (this.isEditMode) {
      this.soService.update(this.entityId!, dto).subscribe({
        next: (res) => { surfaceWarnings(res); this.form.markAsPristine(); this.router.navigate(['/sales/orders', this.entityId]); },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveSalesOrder')),
      });
    } else {
      this.soService.create(dto).subscribe({
        next: (res) => { surfaceWarnings(res); this.form.markAsPristine(); this.router.navigate(['/sales/orders']); },
        error: (err) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveSalesOrder')),
      });
    }
  }

  cancel(): void { this.router.navigate(['/sales/orders']); }

  hasUnsavedChanges(): boolean { return this.form.dirty; }

  /**
   * Validates that a sales partner / sales team commission rate is within [0, 100]
   * (per ERPNext commit 2a8c73991c).
   */
  validateCommissionRate(rate: number | null | undefined): boolean {
    if (rate === null || rate === undefined) return true;
    const numeric = Number(rate);
    return !Number.isNaN(numeric) && numeric >= 0 && numeric <= 100;
  }

  /**
   * Computes row margin amount coalescing null/undefined marginRateOrAmount to 0 so
   * calculations never yield NaN (per ERPNext commit 79ddc67a45).
   */
  calculateRowMarginAmount(
    priceListRate: number,
    marginType: 'Percentage' | 'Amount' | string | null | undefined,
    marginRateOrAmount: number | null | undefined,
  ): number {
    const rateOrAmount = Number(marginRateOrAmount ?? 0) || 0;
    if (!marginType) return 0;
    if (marginType === 'Percentage') {
      return Math.round(((Number(priceListRate || 0) * rateOrAmount) / 100 + Number.EPSILON) * 100) / 100;
    }
    if (marginType === 'Amount') {
      return Math.round((rateOrAmount + Number.EPSILON) * 100) / 100;
    }
    return 0;
  }
}
