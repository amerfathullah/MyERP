import { Component, computed, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule, DatePipe, DecimalPipe } from '@angular/common';
import { ReactiveFormsModule, FormsModule, FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { TaxChargesTemplateService } from '../../proxy/tax/tax-charges-template.service';
import { TaxTemplateType } from '../../proxy/tax/tax-template-type.enum';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { InvoiceItemGridComponent } from './components/invoice-item-grid.component';
import { TaxCalculationService, DocumentTotals } from '../../shared/services/tax-calculation.service';
import { SalesInvoiceService } from '../../proxy/sales/sales-invoice.service';
import { SalesOrderService } from '../../proxy/sales/sales-order.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SalesPersonService } from '../../proxy/sales/sales-person.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { PaymentTermsTemplateService } from '../../proxy/accounting/payment-terms-template.service';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import { PartyDetailsService } from '../../proxy/core/party-details.service';
import { TaxCategoryService } from '../../proxy/tax/tax-category.service';
import { TaxRuleService } from '../../proxy/tax/tax-rule.service';
import { PriceListService } from '../../proxy/inventory/price-list.service';
import { LoyaltyProgramService } from '../../proxy/sales/loyalty-program.service';
import type { CreateSalesInvoiceDto, CustomerLoyaltyDetailsDto, SalesInvoiceItemDto, SalesOrderDto, SalesTeamAllocationInputDto } from '../../proxy/sales/models';
import type { TaxRuleDto as TaxRuleModel } from '../../proxy/tax/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { formatLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { distinctUntilChanged } from 'rxjs/operators';

/**
 * Determines whether the frontend should fetch a fresh exchange rate when currency triggers fire
 * per ERPNext PR #63808 (<c>transaction.js</c>): a mapped document preserves its source exchange
 * rate on initial load, UNLESS it is inter-company, configured to use transaction-date rate, or
 * its currency actually changed from the previously loaded currency.
 */
export function shouldFetchExchangeRateForCurrency(
  currency: string | null | undefined,
  companyCurrency: string,
  options?: {
    loadAfterMapping?: boolean;
    isInterCompany?: boolean;
    useTransactionDateExchangeRate?: boolean;
    previousCurrency?: string | null;
  },
): boolean {
  if (!currency || currency === companyCurrency) {
    return false;
  }
  if (!options?.loadAfterMapping) {
    return true;
  }
  return Boolean(
    options.isInterCompany
    || options.useTransactionDateExchangeRate
    || (options.previousCurrency != null && options.previousCurrency !== currency),
  );
}

@Component({
  selector: 'app-sales-invoice-form',
  standalone: true,
  imports: [
    CommonModule,
    ReactiveFormsModule,
    FormsModule,
    RouterLink,
    PageModule,
    LocalizationPipe,
    InvoiceItemGridComponent,
    AutoValidationDirective,
    SaveShortcutDirective],
  templateUrl: './sales-invoice-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./sales-invoice-form.component.scss'],
})
export class SalesInvoiceFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private taxCalc = inject(TaxCalculationService);
  private service = inject(SalesInvoiceService);
  private salesOrderService = inject(SalesOrderService);
  private customerService = inject(CustomerService);
  private salesPersonService = inject(SalesPersonService);
  private companyContext = inject(CompanyContextService);
  private warehouseService = inject(WarehouseService);
  private paymentTermsService = inject(PaymentTermsTemplateService);
  private currencyExchangeService = inject(CurrencyExchangeService);
  private partyDetailsService = inject(PartyDetailsService);
  private taxCategoryService = inject(TaxCategoryService);
  private taxRuleService = inject(TaxRuleService);
  private taxTemplateService = inject(TaxChargesTemplateService);
  private priceListService = inject(PriceListService);
  private loyaltyProgramService = inject(LoyaltyProgramService, { optional: true });
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);

  isMultiCurrency = signal(false);
  isMappedDocument = false;
  private lastDocumentCurrency: string | null = null;
  customers = signal<any[]>([]);
  priceLists = signal<any[]>([]);
  taxCategories = signal<any[]>([]);
  taxTemplates = signal<any[]>([]);
  selectedTaxRules = signal<TaxRuleModel[]>([]);
  /** Template the rules came from; empty when tax comes from a category or from copied rows. */
  selectedTaxTemplateId = signal<string>('');
  billingAddress = signal<string>('');
  partyTin = signal<string>('');
  customerOutstanding = signal<number>(0);
  customerLoyalty = signal<CustomerLoyaltyDetailsDto | null>(null);

  get loyaltyRedemptionPreview(): number {
    const pts = Number(this.form.get('loyaltyPointsToRedeem')?.value ?? 0);
    const factor = this.customerLoyalty()?.redemptionFactor ?? 0;
    const fx = Number(this.form.get('exchangeRate')?.value ?? 1) || 1;
    if (pts <= 0 || factor <= 0) return 0;
    return Math.round(((pts * factor) / fx) * 100) / 100;
  }
  customerCreditLimit = signal<number>(0);
  creditUtilizationPct = computed(() => {
    const limit = this.customerCreditLimit();
    if (limit <= 0) return 0; // 0 = unlimited
    return Math.min(100, Math.round((this.customerOutstanding() / limit) * 100));
  });
  showCreditWarning = computed(() => this.creditUtilizationPct() >= 80);
  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  private lastTaxTemplateCompanyId: string | null = null;
  paymentTermsTemplates = signal<any[]>([]);
  isLoadingSoItems = signal(false);
  isLoadingDnItems = signal(false);
  showBillableSoPicker = signal(false);
  billableSalesOrders = signal<SalesOrderDto[]>([]);
  selectedBillableSoIds = signal<Set<string>>(new Set());
  paymentSchedulePreview = signal<{ dueDate: string; portion: number; amount: number }[]>([]);
  returnAgainstNumber = signal<string>('');

  // Sales Team (commission split)
  salesPersons = signal<{ id: string; name: string; commissionRate: number }[]>([]);
  salesTeamRows = signal<{ salesPersonId: string; allocatedPercentage: number; commissionRate: number | null }[]>([]);
  salesTeamTotalPercentage = computed(() =>
    Math.round(this.salesTeamRows().reduce((s, r) => s + (r.allocatedPercentage || 0), 0) * 100) / 100);

  // Document-level discount
  discountOn: 'GrandTotal' | 'NetTotal' = 'GrandTotal';
  discountPercent = 0;
  discountAmount = signal(0);
  /** Set while the discount is a share of the total; a typed amount stays fixed when rows change. */
  private discountRatio: number | null = null;

  form = this.fb.group({
    invoiceNumber: [''],
    companyId: ['', Validators.required],
    customerId: ['', Validators.required],
    customerName: [''],
    buyerTin: [''],
    issueDate: [todayLocalDate(), Validators.required],
    dueDate: [''],
    paymentTermsTemplateId: [''],
    priceListId: [''],
    currencyCode: [this.companyContext.currentCurrency?.() || 'MYR'],
    exchangeRate: [1],
    notes: [''],
    isReturn: [false],
    isDebitNote: [false],
    isReturnRefund: [false],
    eInvoiceDocType: [1 as number | null],
    isSubmitToLhdn: [true],
    returnAgainstId: [null as string | null],
    originalInvoiceNumber: [''],
    originalInvoiceUuid: [''],
    updateStock: [false],
    warehouseId: [''],
    couponCode: [''],
    loyaltyPointsToRedeem: [0],
    items: this.fb.array([]),
  });

  isEditMode = false;
  entityId: string | null = null;

  calcResult: DocumentTotals = this.taxCalc.calculateDocument([], []);

  get items(): FormArray {
    return this.form.get('items') as FormArray;
  }

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    // Auto-set companyId from context for new documents
    if (!this.isEditMode) {
      const companyId = this.companyContext.currentCompanyId();
      if (companyId) this.form.patchValue({ companyId });
    }

    // Auto-sync e-Invoice doc type based on isReturn (01/03 vs 02/04) and transaction flags
    this.form.get('isReturn')?.valueChanges.subscribe((isRet) => {
      const current = this.form.get('eInvoiceDocType')?.value;
      if (isRet) {
        if (current !== 2 && current !== 4) {
          this.form.patchValue({ eInvoiceDocType: 2, isDebitNote: false });
        }
      } else {
        if (current !== 1 && current !== 3) {
          this.form.patchValue({ eInvoiceDocType: 1, isReturnRefund: false });
        }
      }
    });

    this.form.get('eInvoiceDocType')?.valueChanges.subscribe((docType) => {
      const numType = docType != null ? Number(docType) : null;
      const isRet = numType === 2 || numType === 4;
      const isDebit = numType === 3;
      const isRefund = numType === 4;
      const patch: Record<string, unknown> = {};
      if (this.form.get('isReturn')?.value !== isRet) {
        patch['isReturn'] = isRet;
      }
      if (this.form.get('isDebitNote')?.value !== isDebit) {
        patch['isDebitNote'] = isDebit;
      }
      if (this.form.get('isReturnRefund')?.value !== isRefund) {
        patch['isReturnRefund'] = isRefund;
      }
      if (isDebit && this.form.get('updateStock')?.value) {
        patch['updateStock'] = false;
      }
      if (Object.keys(patch).length > 0) {
        this.form.patchValue(patch);
      }
    });

    const onLookupError = (err: any) => this.toaster.error(
      extractAbpErrorMessage(err, '::FailedToLoadData'));

    // Load customer list for dropdown
    this.customerService.getList({ skipCount: 0, maxResultCount: 200, sorting: 'name asc' })
      .subscribe({ next: res => this.customers.set(res.items ?? []), error: onLookupError });

    this.priceListService.getList({ skipCount: 0, maxResultCount: 100, sorting: 'name asc' })
      .subscribe({ next: res => this.priceLists.set((res.items ?? []).filter((p: any) => p.isSelling && p.isActive)), error: onLookupError });

    // Load warehouses for UpdateStock option (filtered by current invoice company)
    this.loadWarehouses(this.form.get('companyId')?.value);

    // Load payment terms templates
    this.paymentTermsService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'name asc' })
      .subscribe({ next: res => this.paymentTermsTemplates.set(res.items ?? []), error: onLookupError });

    // Load sales persons for commission split
    this.salesPersonService.getList({ skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any)
      .subscribe({
        next: (res: any) => this.salesPersons.set((res.items ?? [])
          .filter((sp: any) => sp.isEnabled && !sp.isGroup)
          .map((sp: any) => ({ id: sp.id, name: sp.name, commissionRate: sp.commissionRate ?? 0 }))),
        error: onLookupError,
      });

    // Load tax categories for tax template selector
    this.taxCategoryService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'name asc' })
      .subscribe({ next: res => this.taxCategories.set((res.items ?? []).filter((c: any) => c.isActive)), error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')) });

    // Load tax charges templates (selling type) and refresh when invoice company changes (PR #70992)
    this.loadTaxTemplates();
    this.form.get('companyId')?.valueChanges.pipe(distinctUntilChanged()).subscribe((companyId) => {
      this.loadWarehouses(companyId);
      // An asset belongs to one company
      if (!this.form.get('isReturn')?.value) {
        this.items.controls.forEach(row => row.patchValue({ assetId: null }));
      }
      const effectiveCompanyId = companyId || this.companyContext?.currentCompanyId?.() || '';
      if (effectiveCompanyId && effectiveCompanyId !== this.lastTaxTemplateCompanyId) {
        this.loadTaxTemplates();
      }
    });

    // Listen for customer changes to auto-fill party details
    this.form.get('customerId')?.valueChanges.subscribe(customerId => {
      if (customerId) {
        this.resolveCustomerDetails(customerId);
      } else {
        this.customerLoyalty.set(null);
      }
    });

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe((invoice) => {
        const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
        this.form.patchValue({
          invoiceNumber: invoice.invoiceNumber,
          companyId: invoice.companyId,
          customerId: invoice.customerId,
          customerName: invoice.customerName,
          buyerTin: invoice.buyerTin ?? '',
          issueDate: invoice.issueDate,
          dueDate: invoice.dueDate,
          currencyCode: invoice.currencyCode || baseCurrency,
          exchangeRate: invoice.exchangeRate && invoice.exchangeRate > 0 ? invoice.exchangeRate : 1,
          notes: invoice.notes ?? '',
          priceListId: invoice.priceListId ?? '',
          isReturn: invoice.isReturn ?? false,
          isDebitNote: invoice.isDebitNote ?? false,
          isReturnRefund: invoice.isReturnRefund ?? false,
          eInvoiceDocType: invoice.eInvoiceDocType ?? (invoice.isDebitNote ? 3 : (invoice.isReturn ? (invoice.isReturnRefund ? 4 : 2) : 1)),
          isSubmitToLhdn: invoice.isSubmitToLhdn ?? true,
          returnAgainstId: invoice.returnAgainstId ?? null,
          originalInvoiceNumber: invoice.originalInvoiceNumber ?? '',
          originalInvoiceUuid: invoice.originalInvoiceUuid ?? '',
        });
        if (invoice.currencyCode && invoice.currencyCode !== baseCurrency) {
          this.isMultiCurrency.set(true);
        }
        // Per MyInvois public/js/sales.js: disable isSubmitToLhdn when already merged into a Consolidated Invoice
        if ((invoice as any).consolidatedSalesInvoiceId) {
          this.form.get('isSubmitToLhdn')?.disable({ emitEvent: false });
        }
        // Rebuild child FormArray from loaded items
        invoice.items?.forEach((item) => this.addItemRow(item));
        this.loadDiscount(invoice);
        this.recalculate();

        if (invoice.returnAgainstId) {
          this.service.get(invoice.returnAgainstId).subscribe({
            next: (source) => this.returnAgainstNumber.set(source.invoiceNumber ?? ''),
            error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
          });
        }
      });
    } else {
      // Check for duplicate-from, returnAgainst, or customerId quick-create params
      const qp = this.route.snapshot?.queryParams ?? {};
      const duplicateFrom = qp['duplicateFrom'];
      const returnAgainst = qp['returnAgainst'];
      const qCustomerId = this.route.snapshot?.queryParamMap?.get('customerId') ?? qp['customerId'];
      if (duplicateFrom) {
        this.service.get(duplicateFrom).subscribe((source) => {
          const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
          this.isMappedDocument = true;
          this.lastDocumentCurrency = source.currencyCode ?? null;
          this.form.patchValue({
            companyId: source.companyId,
            customerId: source.customerId,
            customerName: source.customerName,
            buyerTin: source.buyerTin ?? '',
            issueDate: todayLocalDate(),
            currencyCode: source.currencyCode || baseCurrency,
            exchangeRate: source.exchangeRate && source.exchangeRate > 0 ? source.exchangeRate : 1,
            notes: source.notes ?? '',
            priceListId: source.priceListId ?? '',
          });
          if (source.currencyCode && source.currencyCode !== baseCurrency) {
            this.isMultiCurrency.set(true);
          }
          this.clearTax();
          this.loadDiscount(source);
          source.items?.forEach((item) => this.addItemRow({
            ...item,
            salesOrderItemId: null,
            deliveryNoteItemId: null,
            // The source invoice sold its asset; the copy has to name another one
            assetId: null,
          }));
          this.recalculate();
        });
      } else if (returnAgainst) {
        this.service.get(returnAgainst).subscribe((source) => {
          const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
          this.isMappedDocument = true;
          this.lastDocumentCurrency = source.currencyCode ?? null;
          this.form.patchValue({
            companyId: source.companyId,
            customerId: source.customerId,
            customerName: source.customerName,
            buyerTin: source.buyerTin ?? '',
            issueDate: todayLocalDate(),
            currencyCode: source.currencyCode || baseCurrency,
            exchangeRate: source.exchangeRate && source.exchangeRate > 0 ? source.exchangeRate : 1,
            notes: `Credit Note against ${source.invoiceNumber}`,
            isReturn: true,
            isDebitNote: false,
            isReturnRefund: false,
            eInvoiceDocType: 2,
            returnAgainstId: returnAgainst,
            originalInvoiceNumber: source.invoiceNumber ?? '',
            originalInvoiceUuid: source.lhdnUuid ?? '',
            priceListId: source.priceListId ?? '',
          });
          if (source.currencyCode && source.currencyCode !== baseCurrency) {
            this.isMultiCurrency.set(true);
          }
          this.returnAgainstNumber.set(source.invoiceNumber ?? '');
          // Per ERPNext PR #66918: return keeps taxes of source document; clear if source had no taxes
          if (!(source.taxAmount > 0) && (source.items ?? []).every(i => !(i?.taxAmount > 0))) {
            this.selectedTaxRules.set([]);
          }
          // Return items have negative quantities
          source.items?.forEach((item) => {
            if (item) {
              this.addItemRow({ ...item, quantity: -(item.quantity ?? 0) } as any);
            }
          });
          this.loadDiscount(source);
          this.recalculate();
        });
      } else if (qCustomerId) {
        this.form.patchValue({ customerId: qCustomerId });
      }
    }
  }

  addItemRow(item?: any): void {
    this.items.push(this.fb.group({
      itemId: [item?.itemId ?? '', Validators.required],
      description: [item?.description ?? '', Validators.required],
      // Control names of the shared item grid, which edits these rows
      qty: [item?.quantity ?? 1, [Validators.required]],
      rate: [item?.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
      discountPercent: [0, [Validators.min(0), Validators.max(100)]],
      amount: [{ value: this.taxCalc.calculateItemAmount({ qty: item?.quantity ?? 1, rate: item?.unitPrice ?? 0 }).amount, disabled: true }],
      blanketOrderId: [null as string | null],
      itemName: [''],
      taxRatio: [this.taxCalc.getTaxRatio(item)],
      uom: [item?.uom ?? 'EA'],
      salesOrderItemId: [item?.salesOrderItemId ?? null],
      deliveryNoteItemId: [item?.deliveryNoteItemId ?? null],
      classificationCode: [item?.classificationCode ?? ''],
      isFixedAsset: [item?.isFixedAsset ?? false],
      assetId: [item?.assetId ?? null],
      assetDisplayName: [item?.assetDisplayName ?? ''],
      enableDeferred: [!!item?.enableDeferredRevenue],
      deferredAccountId: [item?.deferredRevenueAccountId ?? ''],
      serviceStartDate: [item?.serviceStartDate ? String(item.serviceStartDate).slice(0, 10) : ''],
      serviceEndDate: [item?.serviceEndDate ? String(item.serviceEndDate).slice(0, 10) : ''],
    }));
  }

  recalculate(): void {
    this.calcResult = this.taxCalc.calculateDocument(this.items.controls, this.taxCalc.toTaxRules(this.selectedTaxRules()), {
      discount: this.discountRatio != null
        ? { applyOn: this.discountOn, ratio: this.discountRatio }
        : { applyOn: this.discountOn, amount: this.discountAmount() },
      serverAppliesPricingRules: !this.form.get('isReturn')?.value,
    });
    this.discountAmount.set(this.calcResult.discountAmount);
    // Update payment schedule preview when grand total changes
    this.onPaymentTermsChanged();
  }

  /**
   * Computes automatic write-off amount using rounded total when available.
   * Per ERPNext commit f2219cf5b9 (write_off_outstanding_amount_automatically):
   * uses rounded_total || grand_total rather than unrounded grand_total.
   */
  computeAutomaticWriteOffAmount(
    writeOffAutomatically: boolean,
    paidAmount = 0,
    totalAdvance = 0,
    roundedTotal?: number | null,
    disableRoundedTotal = false,
  ): number {
    if (!writeOffAutomatically) {
      return 0;
    }
    const effectiveGrandTotal = !disableRoundedTotal && roundedTotal
      ? roundedTotal
      : (this.calcResult?.grandTotal ?? 0);
    return Math.round((effectiveGrandTotal - paidAmount - totalAdvance + Number.EPSILON) * 100) / 100;
  }

  /**
   * Computes company-currency baseRoundedTotal and baseRoundingAdjustment keeping ledger consistency
   * on multi-currency invoices per ERPNext PR #62530 (taxes_and_totals.js: set_rounded_total).
   */
  computeBaseRoundedTotals(
    roundedTotal: number,
    roundingAdjustment: number,
    baseGrandTotal: number,
    exchangeRate: number,
  ): { baseRoundedTotal: number; baseRoundingAdjustment: number } {
    const rate = exchangeRate > 0 ? exchangeRate : 1;
    const round2 = (n: number) => Math.round((n + Number.EPSILON) * 100) / 100;
    let baseRoundedTotal = round2(roundedTotal * rate);
    let baseRoundingAdjustment = round2(roundingAdjustment * rate);

    if (roundingAdjustment !== 0) {
      baseRoundingAdjustment = round2(baseRoundedTotal - baseGrandTotal);
    } else if (roundedTotal !== 0) {
      baseRoundedTotal = round2(baseGrandTotal + baseRoundingAdjustment);
    }

    return { baseRoundedTotal, baseRoundingAdjustment };
  }

  /** Discount percentage changed → compute amount */
  onDiscountPercentChanged(): void {
    this.discountPercent = Math.min(100, Math.max(0, this.discountPercent || 0));
    this.discountRatio = this.discountPercent / 100;
    this.recalculate();
  }

  /** Discount amount directly entered → back-calculate percentage */
  onDiscountAmountChanged(value: string): void {
    this.discountRatio = null;
    this.discountAmount.set(Math.max(0, parseFloat(value) || 0));
    this.recalculate();
    this.updateDiscountPercent();
  }

  /** Discount-On mode changed → same percentage of the other total, or same amount */
  onDiscountChanged(): void {
    this.recalculate();
    if (this.discountRatio == null) this.updateDiscountPercent();
  }

  private updateDiscountPercent(): void {
    const base = this.calcResult.discountBase;
    this.discountPercent = base > 0 ? Math.round(this.discountAmount() / base * 100 * 100) / 100 : 0;
  }

  /** A return gives back its share of the original discount; the server derives it the same way. */
  private loadDiscount(source: any): void {
    if (!source.discountAmount) return;
    this.discountOn = source.applyDiscountOn === 'NetTotal' ? 'NetTotal' : 'GrandTotal';
    this.discountPercent = source.additionalDiscountPercentage ?? 0;
    const ratio = this.taxCalc.getDiscountRatio(source);
    if (this.form.get('isReturn')?.value) {
      this.discountRatio = ratio;
    } else if (Math.abs(ratio * 100 - this.discountPercent) < 0.005) {
      this.discountRatio = this.discountPercent / 100;
    } else {
      this.discountAmount.set(source.discountAmount);
    }
  }

  onTaxCategoryChanged(categoryId: string): void {
    if (!categoryId) {
      this.clearTax();
      return;
    }
    // Load tax rules for the selected category
    this.taxRuleService.getList(categoryId, { skipCount: 0, maxResultCount: 50, sorting: 'priority asc' })
      .subscribe({
        next: res => {
          const rules = this.taxCalc.getApplicableTaxRules(res.items ?? [], this.form.get('issueDate')?.value || todayLocalDate());
          this.selectedTaxRules.set(rules);
          this.selectedTaxTemplateId.set('');
          this.recalculate();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
  }

  private isReturnAgainst(): boolean {
    return (!!this.form?.get('isReturn')?.value && !!this.form?.get('returnAgainstId')?.value)
      || !!this.route.snapshot.queryParams['returnAgainst'];
  }

  private loadWarehouses(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any)
      .subscribe({
        next: res => {
          this.allWarehouses = (res.items ?? []).filter((w: any) => !w.isGroup);
          this.applyCompanyWarehouseFilter();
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

  /** Load available tax charges templates (Selling type) for this company. */
  private loadTaxTemplates(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext.currentCompanyId();
    this.lastTaxTemplateCompanyId = companyId || null;
    const skipDefault = this.isEditMode || this.isReturnAgainst();
    if (!companyId) {
      this.taxTemplateService.getList({ skipCount: 0, maxResultCount: 100, templateType: TaxTemplateType.Selling } as any).subscribe({
        next: res => {
          const templates = (res.items ?? []).filter((t: any) => t.isEnabled && (t.templateType == null || t.templateType === TaxTemplateType.Selling));
          this.taxTemplates.set(templates);
          if (!skipDefault) {
            const defaultTmpl = templates.find((t: any) => t.isDefault);
            if (defaultTmpl) this.applyDefaultTaxTemplate(defaultTmpl);
          }
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
      return;
    }

    this.taxTemplateService.getActiveTemplates(companyId, TaxTemplateType.Selling).subscribe({
      next: list => {
        const templates = list ?? [];
        this.taxTemplates.set(templates);
        if (!skipDefault) {
          this.taxTemplateService.getDefault(companyId, TaxTemplateType.Selling).subscribe({
            next: def => {
              const target = def ?? templates.find((t: any) => t.isDefault);
              if (target && !this.isReturnAgainst()) this.applyDefaultTaxTemplate(target);
            },
            error: (err: any) => {
              const fallback = templates.find((t: any) => t.isDefault);
              if (fallback && !this.isReturnAgainst()) this.applyDefaultTaxTemplate(fallback);
              this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
            },
          });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });
  }

  /** Apply a tax charges template — populates tax rules from template rows. */
  onTaxTemplateChanged(templateId: string): void {
    if (!templateId) {
      this.clearTax();
      return;
    }
    const template = this.taxTemplates().find((t: any) => t.id === templateId);
    if (template) {
      this.applyTaxTemplate(template);
    }
  }

  private clearTax(): void {
    this.selectedTaxRules.set([]);
    this.selectedTaxTemplateId.set('');
    this.items.controls.forEach(c => c.get('taxRatio')?.setValue(0));
    this.recalculate();
  }

  private applyDefaultTaxTemplate(template: any): void {
    // Rows copied from another document keep the tax charged there, including none
    if (this.isMappedDocument) return;
    this.applyTaxTemplate(template);
  }

  /** Maps template rows to the tax rules signal for calculation. */
  private applyTaxTemplate(template: any): void {
    const rules = [...(template.rows ?? [])].sort((a: any, b: any) => (a.rowIndex ?? 0) - (b.rowIndex ?? 0)).map((row: any) => ({
      id: row.id,
      rate: row.rate,
      description: row.description || `Tax @ ${row.rate}%`,
      chargeType: row.chargeType,
      taxCategory: row.taxCategory,
      accountId: row.accountId,
      accountName: row.accountName,
      referenceRowIndex: row.referenceRowIndex,
      includedInPrintRate: row.includedInPrintRate,
      isActive: true,
    }));
    this.selectedTaxRules.set(rules);
    this.selectedTaxTemplateId.set(template.id ?? '');
    this.recalculate();
  }

  private resolveCustomerDetails(customerId: string): void {
    const companyId = this.form.get('companyId')?.value || undefined;
    this.partyDetailsService.getCustomerDetails({ partyId: customerId, companyId }).subscribe({
      next: (details: any) => {
        if (details.tin) {
          this.form.patchValue({ buyerTin: details.tin });
          this.partyTin.set(details.tin);
        }
        if (details.billingAddress) {
          const addr = details.billingAddress;
          const parts = [addr.addressLine1, addr.city, addr.state, addr.postalCode].filter(Boolean);
          this.billingAddress.set(parts.join(', '));
        }
        // Price list fallback reset (ERPNext PR #58893)
        this.form.patchValue({ priceListId: details.priceListId ?? '' });

        // Credit exposure tracking
        this.customerOutstanding.set(details.outstandingAmount ?? 0);
        this.customerCreditLimit.set(details.creditLimit ?? 0);
        if (details.defaultPaymentTermsTemplateId && !this.form.get('paymentTermsTemplateId')?.value) {
          this.form.patchValue({ paymentTermsTemplateId: details.defaultPaymentTermsTemplateId });
          this.onPaymentTermsChanged();
        }
        if (companyId && !this.isEditMode && !this.isReturnAgainst() && details.taxCategoryId) {
          this.taxTemplateService.getDefault(companyId, TaxTemplateType.Selling, details.taxCategoryId).subscribe({
            next: def => { if (def && !this.isReturnAgainst()) this.applyDefaultTaxTemplate(def); },
            error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
          });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
    });

    const issueDate = this.form.get('issueDate')?.value || undefined;
    this.loyaltyProgramService?.getCustomerProgramDetails(customerId, companyId, issueDate).subscribe({
      next: details => this.customerLoyalty.set(details?.isEnrolled ? details : null),
      error: () => this.customerLoyalty.set(null),
    });
  }

  loadFromSalesOrders(): void {
    const customerId = this.form.get('customerId')?.value;
    const companyId = this.form.get('companyId')?.value;
    if (!customerId) return;
    this.isLoadingSoItems.set(true);
    this.salesOrderService.getBillableSalesOrders(customerId, companyId || undefined).subscribe({
      next: (orders: SalesOrderDto[]) => {
        const list = orders ?? [];
        if (list.length === 0) {
          this.isLoadingSoItems.set(false);
          this.showBillableSoPicker.set(false);
          this.billableSalesOrders.set([]);
          this.toaster.info(this.l.instant('::NoBillableSalesOrders'));
          return;
        }
        if (list.length === 1 && list[0].id) {
          this.fetchUnbilledSoItems(customerId, companyId || undefined, new Set([list[0].id]));
          return;
        }
        this.isLoadingSoItems.set(false);
        this.billableSalesOrders.set(list);
        this.selectedBillableSoIds.set(new Set(list.map(o => o.id).filter((id): id is string => !!id)));
        this.showBillableSoPicker.set(true);
      },
      error: () => this.isLoadingSoItems.set(false),
    });
  }

  toggleBillableSo(soId: string, checked: boolean): void {
    const next = new Set(this.selectedBillableSoIds());
    if (checked) next.add(soId);
    else next.delete(soId);
    this.selectedBillableSoIds.set(next);
  }

  loadSelectedBillableOrders(): void {
    const customerId = this.form.get('customerId')?.value;
    const companyId = this.form.get('companyId')?.value;
    const selectedIds = this.selectedBillableSoIds();
    if (!customerId || selectedIds.size === 0) return;
    this.isLoadingSoItems.set(true);
    this.fetchUnbilledSoItems(customerId, companyId || undefined, selectedIds);
  }

  closeBillableSoPicker(): void {
    this.showBillableSoPicker.set(false);
  }

  private fetchUnbilledSoItems(customerId: string, companyId?: string, filterOrderIds?: Set<string>): void {
    this.service.getUnbilledOrderItems(customerId, companyId).subscribe({
      next: (items: any[]) => {
        this.isLoadingSoItems.set(false);
        this.showBillableSoPicker.set(false);
        const scopedItems = filterOrderIds?.size
          ? (items ?? []).filter((item: any) => !item.salesOrderId || filterOrderIds.has(item.salesOrderId))
          : (items ?? []);
        if (!scopedItems.length) {
          this.toaster.info(this.l.instant('::NoUnbilledOrderItems'));
          return;
        }

        // Compute quantities already mapped into the target form to prevent duplicate rows (ERPNext PR #58617)
        const mappedQtyBySoItem = new Map<string, number>();
        this.items.controls.forEach(c => {
          const soItemId = c.get('salesOrderItemId')?.value;
          const qty = Number(c.get('qty')?.value) || 0;
          if (soItemId) {
            mappedQtyBySoItem.set(soItemId, (mappedQtyBySoItem.get(soItemId) || 0) + qty);
          }
        });

        let loadedCount = 0;
        scopedItems.forEach((item: any) => {
          const soItemId = item.salesOrderItemId ?? item.id;
          const alreadyMapped = mappedQtyBySoItem.get(soItemId) || 0;
          const totalPending = item.unbilledQty ?? item.quantity ?? 0;
          const remainingQty = totalPending - alreadyMapped;

          if (remainingQty > 0) {
            this.addItemRow({
              itemId: item.itemId,
              description: item.itemName ?? item.description,
              quantity: remainingQty,
              unitPrice: item.rate ?? item.unitPrice ?? 0,
              uom: item.uom ?? 'EA',
              salesOrderItemId: soItemId,
            } as any);
            mappedQtyBySoItem.set(soItemId, alreadyMapped + remainingQty);
            loadedCount++;
          }
        });

        if (loadedCount > 0) {
          this.recalculate();
          this.toaster.success(this.l.instant('::ItemsLoadedFromSO', loadedCount.toString()));
        } else {
          this.toaster.info(this.l.instant('::AllItemsAlreadyBilled'));
        }
      },
      error: () => this.isLoadingSoItems.set(false),
    });
  }

  loadFromDeliveryNotes(): void {
    const customerId = this.form.get('customerId')?.value;
    const companyId = this.form.get('companyId')?.value;
    if (!customerId) return;
    this.isLoadingDnItems.set(true);
    this.service.getUnbilledDeliveryItems(customerId, companyId || undefined).subscribe({
      next: (items: any[]) => {
        this.isLoadingDnItems.set(false);
        if (!items?.length) {
          this.toaster.info(this.l.instant('::NoUnbilledDeliveryItems'));
          return;
        }

        // Compute quantities already mapped into the target form to prevent duplicate rows (ERPNext PR #58617)
        const mappedQtyByDnItem = new Map<string, number>();
        this.items.controls.forEach(c => {
          const dnItemId = c.get('deliveryNoteItemId')?.value;
          const qty = Number(c.get('qty')?.value) || 0;
          if (dnItemId) {
            mappedQtyByDnItem.set(dnItemId, (mappedQtyByDnItem.get(dnItemId) || 0) + qty);
          }
        });

        let loadedCount = 0;
        items.forEach((item: any) => {
          const dnItemId = item.deliveryNoteItemId ?? item.id;
          const alreadyMapped = mappedQtyByDnItem.get(dnItemId) || 0;
          const totalPending = item.unbilledQty ?? item.quantity ?? 0;
          const remainingQty = totalPending - alreadyMapped;

          if (remainingQty > 0) {
            this.addItemRow({
              itemId: item.itemId,
              description: item.itemName ?? item.description,
              quantity: remainingQty,
              unitPrice: item.rate ?? item.unitPrice ?? 0,
              uom: item.uom ?? 'EA',
              deliveryNoteItemId: dnItemId,
            } as any);
            mappedQtyByDnItem.set(dnItemId, alreadyMapped + remainingQty);
            loadedCount++;
          }
        });

        if (loadedCount > 0) {
          // Per ERPNext PR #60230 / commit 637fadfee9: disable update stock for sales invoice created from DN
          this.form.patchValue({ updateStock: false });
          this.recalculate();
          this.toaster.success(this.l.instant('::ItemsLoadedFromDN', loadedCount.toString()));
        } else {
          this.toaster.info(this.l.instant('::AllItemsAlreadyBilled'));
        }
      },
      error: () => this.isLoadingDnItems.set(false),
    });
  }

  hasDeliveryNoteItems(): boolean {
    return this.items.controls.some(c => !!c.get('deliveryNoteItemId')?.value);
  }

  addSalesTeamRow(): void {
    this.salesTeamRows.update(rows => [...rows, { salesPersonId: '', allocatedPercentage: 0, commissionRate: null }]);
  }

  removeSalesTeamRow(index: number): void {
    this.salesTeamRows.update(rows => rows.filter((_, i) => i !== index));
  }

  updateSalesTeamRow(index: number, patch: Partial<{ salesPersonId: string; allocatedPercentage: number; commissionRate: number | null }>): void {
    this.salesTeamRows.update(rows => rows.map((r, i) => i === index ? { ...r, ...patch } : r));
  }

  /** Used by unsaved-changes route guard */
  hasUnsavedChanges(): boolean {
    return this.form.dirty;
  }

  /** Fetches exchange rate when currency differs from active company base currency (PR #63808). */
  onCurrencyChanged(): void {
    const currency = this.form.get('currencyCode')?.value;
    const previousCurrency = this.lastDocumentCurrency;
    this.lastDocumentCurrency = currency ?? null;
    const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
    if (!currency || currency === baseCurrency) {
      this.isMultiCurrency.set(false);
      this.form.patchValue({ exchangeRate: 1 });
      return;
    }
    this.isMultiCurrency.set(true);
    if (!shouldFetchExchangeRateForCurrency(currency, baseCurrency, {
      loadAfterMapping: this.isMappedDocument,
      previousCurrency,
    })) {
      return;
    }
    const issueDate = this.form.get('issueDate')?.value || todayLocalDate();
    this.currencyExchangeService.getRate(currency, baseCurrency, issueDate).subscribe({
      next: (result) => {
        if (result?.rate) {
          this.form.patchValue({ exchangeRate: result.rate });
        }
      },
      error: (err: any) => {
        // Non-blocking: user can manually enter exchange rate
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
      },
    });
  }

  /** Recalculates payment schedule preview when template or grand total changes */
  onPaymentTermsChanged(): void {
    const templateId = this.form.get('paymentTermsTemplateId')?.value;
    if (!templateId) {
      this.paymentSchedulePreview.set([]);
      return;
    }
    const template = this.paymentTermsTemplates().find((t: any) => t.id === templateId);
    if (!template?.terms?.length) {
      this.paymentSchedulePreview.set([]);
      return;
    }

    const issueDate = this.form.get('issueDate')?.value || todayLocalDate();
    const grandTotal = this.calcResult.grandTotal;
    const schedule: { dueDate: string; portion: number; amount: number }[] = [];

    for (const term of template.terms) {
      const dueDateObj = new Date(issueDate);
      dueDateObj.setDate(dueDateObj.getDate() + (term.creditDays ?? 0));
      const amount = grandTotal * (term.invoicePortion ?? 0) / 100;
      schedule.push({
        dueDate: formatLocalDate(dueDateObj),
        portion: term.invoicePortion ?? 0,
        amount: Math.round(amount * 100) / 100,
      });
    }

    this.paymentSchedulePreview.set(schedule);

    // Auto-set due date to the latest scheduled date (per ERPNext: DueDate = MAX(schedule dates))
    if (schedule.length > 0) {
      const maxDueDate = schedule.reduce((max, s) => s.dueDate > max ? s.dueDate : max, schedule[0].dueDate);
      this.form.patchValue({ dueDate: maxDueDate });
    }
  }

  /** Only the percentage when that was entered, so the server resolves it against its own totals. */
  private getDiscountInput() {
    if (this.form.get('isReturn')?.value || !(this.discountAmount() > 0)) return {};
    return {
      additionalDiscountPercentage: this.discountPercent,
      discountAmount: this.discountRatio == null ? this.discountAmount() : undefined,
      applyDiscountOn: this.discountOn,
    };
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    if (this.isEditMode) {
      // Invoices are immutable — use Amendment workflow instead of edit
      this.router.navigate(['/sales/invoices', this.entityId]);
      return;
    }
    const salesTeamRows = this.salesTeamRows().filter(r => r.salesPersonId);
    if (salesTeamRows.length > 0 && this.salesTeamTotalPercentage() !== 100) {
      return;
    }
    this.recalculate();

    const raw = this.form.getRawValue() as any;
    const dto: CreateSalesInvoiceDto = {
      ...raw,
      eInvoiceDocType: raw.eInvoiceDocType != null ? Number(raw.eInvoiceDocType) : undefined,
      isDebitNote: raw.eInvoiceDocType != null ? Number(raw.eInvoiceDocType) === 3 : (raw.isDebitNote ?? false),
      isReturnRefund: raw.eInvoiceDocType != null ? Number(raw.eInvoiceDocType) === 4 : (raw.isReturnRefund ?? false),
      paymentTermsTemplateId: raw.paymentTermsTemplateId || undefined,
      dueDate: raw.dueDate || undefined,
      warehouseId: raw.warehouseId || undefined,
      returnAgainstId: raw.returnAgainstId || undefined,
      originalInvoiceNumber: raw.originalInvoiceNumber || undefined,
      originalInvoiceUuid: raw.originalInvoiceUuid || undefined,
      ...this.getDiscountInput(),
      items: (raw.items ?? []).map((item: any, i: number) => ({
        itemId: item.itemId,
        description: item.description || item.itemName || '',
        quantity: item.qty ?? 0,
        unitPrice: this.calcResult.rows[i].unitPrice,
        taxAmount: Math.abs(this.calcResult.rows[i].taxAmount),
        uom: item.uom ?? 'Unit',
        salesOrderItemId: item.salesOrderItemId || undefined,
        deliveryNoteItemId: item.deliveryNoteItemId || undefined,
        classificationCode: item.classificationCode || undefined,
        isFixedAsset: !!item.isFixedAsset,
        assetId: item.assetId || undefined,
        enableDeferredRevenue: !!item.enableDeferred,
        deferredRevenueAccountId: item.enableDeferred && item.deferredAccountId ? item.deferredAccountId : undefined,
        serviceStartDate: item.enableDeferred && item.serviceStartDate ? item.serviceStartDate : undefined,
        serviceEndDate: item.enableDeferred && item.serviceEndDate ? item.serviceEndDate : undefined,
      })),
      salesTeam: salesTeamRows.length > 0
        ? salesTeamRows.map((r): SalesTeamAllocationInputDto => ({
            salesPersonId: r.salesPersonId,
            allocatedPercentage: r.allocatedPercentage,
            commissionRate: r.commissionRate,
          }))
        : undefined,
    };

    this.service.create(dto).subscribe({
      next: () => { this.form.markAsPristine(); this.router.navigate(['/sales/invoices']); },
      error: (err) => { this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveInvoice')); },
    });
  }

  cancel(): void {
    this.router.navigate(['/sales/invoices']);
  }
}
