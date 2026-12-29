import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormsModule, FormBuilder, FormArray, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { TaxChargesTemplateService } from '../../proxy/tax/tax-charges-template.service';
import { TaxTemplateType } from '../../proxy/tax/tax-template-type.enum';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { InvoiceItemGridComponent } from '../../sales/sales-invoices/components/invoice-item-grid.component';
import { TaxCalculationService, DocumentTotals } from '../../shared/services/tax-calculation.service';
import { PurchaseInvoiceService } from '../../proxy/purchasing/purchase-invoice.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { WarehouseService } from '../../proxy/inventory/warehouse.service';
import { PaymentTermsTemplateService } from '../../proxy/accounting/payment-terms-template.service';
import type { CreatePurchaseInvoiceDto } from '../../proxy/purchasing/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { PartyDetailsService } from '../../proxy/core/party-details.service';
import { TaxCategoryService } from '../../proxy/tax/tax-category.service';
import { TaxRuleService } from '../../proxy/tax/tax-rule.service';
import type { TaxRuleDto as TaxRuleModel } from '../../proxy/tax/models';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import { PriceListService } from '../../proxy/inventory/price-list.service';
import { Subject } from 'rxjs';
import { debounceTime, distinctUntilChanged, filter, switchMap } from 'rxjs/operators';

@Component({
  selector: 'app-purchase-invoice-form',
  standalone: true,
  imports: [
    CommonModule,
    ReactiveFormsModule,
    FormsModule,
    PageModule,
    LocalizationPipe,
    InvoiceItemGridComponent,
    AutoValidationDirective,
    SaveShortcutDirective,
    RouterLink],
  templateUrl: './purchase-invoice-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./purchase-invoice-form.component.scss'],
})
export class PurchaseInvoiceFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private taxCalc = inject(TaxCalculationService);
  private service = inject(PurchaseInvoiceService);
  private supplierService = inject(SupplierService);
  private companyContext = inject(CompanyContextService);
  private warehouseService = inject(WarehouseService);
  private paymentTermsService = inject(PaymentTermsTemplateService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);
  private partyDetailsService = inject(PartyDetailsService);
  private taxCategoryService = inject(TaxCategoryService);
  private taxRuleService = inject(TaxRuleService);
  private taxTemplateService = inject(TaxChargesTemplateService);
  private currencyExchangeService = inject(CurrencyExchangeService);
  private priceListService = inject(PriceListService);

  /** Multi-currency: true when selected currency differs from company base (MYR) */
  isMultiCurrency = signal(false);

  suppliers = signal<any[]>([]);
  priceLists = signal<any[]>([]);
  taxCategories = signal<any[]>([]);
  taxTemplates = signal<any[]>([]);
  selectedTaxRules = signal<TaxRuleModel[]>([]);
  /** Template the rules came from; empty when tax comes from a category or from copied rows. */
  selectedTaxTemplateId = signal<string>('');
  supplierAddress = signal<string>('');
  warehouses = signal<any[]>([]);
  private allWarehouses: any[] = [];
  private lastTaxTemplateCompanyId: string | null = null;
  paymentTermsTemplates = signal<any[]>([]);
  isLoadingPOItems = signal(false);
  isLoadingPRItems = signal(false);

  // Real-time duplicate supplier invoice detection
  duplicateWarning = signal<{ invoiceNumber: string; invoiceDate: string; amount: number } | null>(null);
  private invoiceNumberCheck$ = new Subject<string>();

  // Document-level discount
  discountOn: 'GrandTotal' | 'NetTotal' = 'GrandTotal';
  discountPercent = 0;
  discountAmount = signal(0);
  /** Set while the discount is a share of the total; a typed amount stays fixed when rows change. */
  private discountRatio: number | null = null;

  form = this.fb.group({
    invoiceNumber: [''],
    companyId: ['', Validators.required],
    supplierId: ['', Validators.required],
    supplierName: [''],
    supplierTin: [''],
    supplierInvoiceNumber: [''],
    issueDate: [todayLocalDate(), Validators.required],
    dueDate: [''],
    paymentTermsTemplateId: [''],
    priceListId: [''],
    currencyCode: [this.companyContext.currentCurrency?.() || 'MYR'],
    exchangeRate: [1],
    useTransactionDateExchangeRate: [false],
    notes: [''],
    isReturn: [false],
    isDebitNote: [false],
    isReturnRefund: [false],
    eInvoiceDocType: [11 as number | null],
    isSubmitToLhdn: [true],
    returnAgainstId: [null as string | null],
    originalInvoiceNumber: [''],
    originalInvoiceUuid: [''],
    updateBilledAmountInPurchaseOrder: [true],
    updateStock: [false],
    warehouseId: [''],
    items: this.fb.array([]),
  });

  isEditMode = false;
  entityId: string | null = null;

  calcResult: DocumentTotals = this.taxCalc.calculateDocument([], []);

  get items(): FormArray {
    return this.form.get('items') as FormArray;
  }

  ngOnInit(): void {
    // First: loading tax templates below must know not to apply the default to a saved invoice
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;
    this.supplierService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe(
      res => this.suppliers.set(res.items ?? [])
    );
    this.loadWarehouses(this.form.get('companyId')?.value);
    const onLookupError = (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));

    this.paymentTermsService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'name asc' })
      .subscribe({ next: res => this.paymentTermsTemplates.set(res.items ?? []), error: onLookupError });

    this.priceListService.getList({ skipCount: 0, maxResultCount: 100, sorting: 'name asc' })
      .subscribe({ next: res => this.priceLists.set((res.items ?? []).filter((p: any) => p.isBuying && p.isActive)), error: onLookupError });

    // Load tax categories for tax template selector
    this.taxCategoryService.getList({ skipCount: 0, maxResultCount: 50, sorting: 'name asc' })
      .subscribe({ next: res => this.taxCategories.set((res.items ?? []).filter((c: any) => c.isActive)), error: onLookupError });

    // Load purchase tax templates for initial company and refresh whenever invoice company changes (PR #70992)
    this.loadTaxTemplates();
    this.form.get('companyId')?.valueChanges.pipe(distinctUntilChanged()).subscribe((companyId) => {
      this.loadWarehouses(companyId);
      const effectiveCompanyId = companyId || this.companyContext?.currentCompanyId?.() || '';
      if (effectiveCompanyId && effectiveCompanyId !== this.lastTaxTemplateCompanyId) {
        this.loadTaxTemplates();
      }
    });

    // Auto-resolve supplier details when supplier selection changes
    this.form.get('supplierId')?.valueChanges.subscribe(supplierId => {
      if (supplierId) {
        this.onSupplierChanged(supplierId);
        this.resolveSupplierDetails(supplierId);
      }
    });

    // Auto-sync Self-Billed e-Invoice doc type based on isReturn (11/13 vs 12/14) and flags
    this.form.get('isReturn')?.valueChanges.subscribe((isRet) => {
      const current = this.form.get('eInvoiceDocType')?.value;
      if (isRet) {
        if (current !== 12 && current !== 14) {
          this.form.patchValue({ eInvoiceDocType: 12, isDebitNote: false });
        }
      } else {
        if (current !== 11 && current !== 13) {
          this.form.patchValue({ eInvoiceDocType: 11, isReturnRefund: false });
        }
      }
    });

    this.form.get('eInvoiceDocType')?.valueChanges.subscribe((docType) => {
      const numType = docType != null ? Number(docType) : null;
      const isRet = numType === 12 || numType === 14;
      const isDebit = numType === 13;
      const isRefund = numType === 14;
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

    // Debounced duplicate supplier invoice number check (500ms, advisory)
    this.invoiceNumberCheck$.pipe(
      debounceTime(500),
      distinctUntilChanged(),
      filter(v => v.length >= 2),
      switchMap(invoiceNo => {
        const supplierId = this.form.get('supplierId')?.value;
        const companyId = this.form.get('companyId')?.value;
        if (!supplierId || !companyId) return [];
        return this.service.checkDuplicateSupplierInvoice(supplierId, companyId, invoiceNo, this.entityId ?? '');
      })
    ).subscribe({
      next: (result) => {
        if (result?.isDuplicate) {
          this.duplicateWarning.set({
            invoiceNumber: result.existingInvoiceNumber,
            invoiceDate: result.existingInvoiceDate?.split('T')[0] ?? '',
            amount: result.existingInvoiceAmount ?? 0
          });
        } else {
          this.duplicateWarning.set(null);
        }
      },
      error: () => this.duplicateWarning.set(null)
    });

    // Refetch exchange rate when issue date changes on documents using transaction date rate (PR #60180)
    this.form.get('issueDate')?.valueChanges.subscribe(() => {
      if (this.form.get('useTransactionDateExchangeRate')?.value) {
        this.onCurrencyChanged();
      }
    });

    // Wire supplierInvoiceNumber input to the check stream
    this.form.get('supplierInvoiceNumber')?.valueChanges.subscribe(val => {
      if (val) this.invoiceNumberCheck$.next(val);
      else this.duplicateWarning.set(null);
    });

    // Auto-set companyId from company context for new documents
    if (!this.isEditMode && !this.form?.get?.('companyId')?.value) {
      const cid = this.companyContext.currentCompanyId();
      if (cid) this.form.patchValue({ companyId: cid });
    }

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe((invoice) => {
        this.form.patchValue({
          invoiceNumber: invoice.invoiceNumber,
          companyId: invoice.companyId,
          supplierId: invoice.supplierId,
          supplierTin: invoice.supplierTin,
          issueDate: invoice.issueDate,
          dueDate: invoice.dueDate,
          priceListId: invoice.priceListId ?? '',
          currencyCode: invoice.currencyCode ?? 'MYR',
          exchangeRate: invoice.exchangeRate ?? 1,
          useTransactionDateExchangeRate: invoice.useTransactionDateExchangeRate ?? false,
          isReturn: invoice.isReturn ?? false,
          isDebitNote: invoice.isDebitNote ?? false,
          isReturnRefund: invoice.isReturnRefund ?? false,
          eInvoiceDocType: invoice.eInvoiceDocType ?? (invoice.isDebitNote ? 13 : (invoice.isReturn ? (invoice.isReturnRefund ? 14 : 12) : 11)),
          isSubmitToLhdn: invoice.isSubmitToLhdn ?? true,
          returnAgainstId: invoice.returnAgainstId ?? null,
          originalInvoiceNumber: invoice.originalInvoiceNumber ?? '',
          originalInvoiceUuid: invoice.originalInvoiceUuid ?? '',
          updateBilledAmountInPurchaseOrder: invoice.updateBilledAmountInPurchaseOrder ?? true,
        });
        const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
        if (invoice.currencyCode && invoice.currencyCode !== baseCurrency) {
          this.isMultiCurrency.set(true);
        }
        invoice.items?.forEach((item: any) => this.addItemRow(item));
        this.loadDiscount(invoice);
        this.recalculate();
      });
    } else {
      const qp = this.route.snapshot?.queryParams ?? {};
      const returnAgainst = qp['returnAgainst'];
      const qSupplierId = this.route.snapshot?.queryParamMap?.get('supplierId') ?? qp['supplierId'];
      if (returnAgainst) {
        this.service.get(returnAgainst).subscribe((source: any) => {
          const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
          this.form.patchValue({
            companyId: source.companyId,
            supplierId: source.supplierId,
            supplierTin: source.supplierTin,
            issueDate: todayLocalDate(),
            currencyCode: source.currencyCode || baseCurrency,
            exchangeRate: source.exchangeRate && source.exchangeRate > 0 ? source.exchangeRate : 1,
            notes: `Debit Note against ${source.invoiceNumber}`,
            isReturn: true,
            isDebitNote: false,
            isReturnRefund: false,
            eInvoiceDocType: 12,
            returnAgainstId: returnAgainst,
            originalInvoiceNumber: source.invoiceNumber ?? '',
            originalInvoiceUuid: source.lhdnUuid ?? '',
            updateBilledAmountInPurchaseOrder: true,
            priceListId: source.priceListId ?? '',
          });
          if (source.currencyCode && source.currencyCode !== baseCurrency) {
            this.isMultiCurrency.set(true);
          }
          // Per ERPNext PR #66918: return keeps taxes of source document; clear if source had no taxes
          if (!(source.taxAmount > 0) && (source.items ?? []).every((i: any) => !(i?.taxAmount > 0))) {
            this.selectedTaxRules.set([]);
          }
          (source.items ?? []).forEach((item: any) => {
            if (item) this.addItemRow({ ...item, quantity: -(item.quantity ?? 0), purchaseInvoiceItemId: item.id });
          });
          this.loadDiscount(source);
          this.recalculate();
        });
      } else if (qSupplierId) {
        this.form.patchValue({ supplierId: qSupplierId });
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
      purchaseOrderItemId: [item?.purchaseOrderItemId ?? null],
      purchaseReceiptItemId: [item?.purchaseReceiptItemId ?? null],
      purchaseInvoiceItemId: [item?.purchaseInvoiceItemId ?? null],
      classificationCode: [item?.classificationCode ?? ''],
      enableDeferred: [!!item?.enableDeferredExpense],
      deferredAccountId: [item?.deferredExpenseAccountId ?? ''],
      serviceStartDate: [item?.serviceStartDate ? String(item.serviceStartDate).slice(0, 10) : ''],
      serviceEndDate: [item?.serviceEndDate ? String(item.serviceEndDate).slice(0, 10) : ''],
    }));
  }

  /**
   * Auto-resolves supplier TIN and name when supplier is selected.
   * Per LHDN: self-billed e-invoices require supplier TIN for submission.
   * Per ERPNext party.py: supplier details auto-populated on selection.
   */
  onSupplierChanged(supplierId: string): void {
    const supplier = this.suppliers().find((s: any) => s.id === supplierId);
    if (supplier) {
      this.form.patchValue({
        supplierName: supplier.name || supplier.supplierName || '',
        supplierTin: supplier.tin || supplier.taxIdentificationNumber || '',
      });
    }
  }

  /** Fetches exchange rate from backend when currency differs from active company currency. */
  onCurrencyChanged(): void {
    const currency = this.form.get('currencyCode')?.value;
    const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
    if (!currency || currency === baseCurrency) {
      this.isMultiCurrency.set(false);
      this.form.patchValue({ exchangeRate: 1 });
      return;
    }
    this.isMultiCurrency.set(true);
    const issueDate = this.form.get('issueDate')?.value || todayLocalDate();
    this.currencyExchangeService.getRate(currency, baseCurrency, issueDate).subscribe({
      next: (result) => {
        if (result?.rate) {
          this.form.patchValue({ exchangeRate: result.rate });
        }
      },
      error: () => { /* Non-blocking: user can manually enter exchange rate */ }
    });
  }

  recalculate(): void {
    this.calcResult = this.taxCalc.calculateDocument(this.items.controls, this.taxCalc.toTaxRules(this.selectedTaxRules()), {
      discount: this.discountRatio != null
        ? { applyOn: this.discountOn, ratio: this.discountRatio }
        : { applyOn: this.discountOn, amount: this.discountAmount() },
    });
    this.discountAmount.set(this.calcResult.discountAmount);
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
    this.taxRuleService.getList(categoryId, { skipCount: 0, maxResultCount: 50, sorting: 'priority asc' })
      .subscribe({
        next: res => {
          const rules = this.taxCalc.getApplicableTaxRules(res.items ?? [], this.form.get('issueDate')?.value || todayLocalDate());
          this.selectedTaxRules.set(rules);
          this.selectedTaxTemplateId.set('');
          this.recalculate();
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
  }

  private isReturnAgainst(): boolean {
    return (!!this.form?.get('isReturn')?.value && !!this.form?.get('returnAgainstId')?.value)
      || !!this.route.snapshot.queryParams['returnAgainst'];
  }

  private loadWarehouses(companyId?: string | null): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.warehouseService.getList({ companyId: cid, skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any).subscribe(
      res => {
        this.allWarehouses = (res.items ?? []).filter((w: any) => !w.isGroup);
        this.applyCompanyWarehouseFilter();
      }
    );
  }

  private applyCompanyWarehouseFilter(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || '';
    if (!companyId) {
      this.warehouses.set(this.allWarehouses);
      return;
    }
    this.warehouses.set(this.allWarehouses.filter((w: any) => !w.companyId || w.companyId === companyId));
  }

  /** Load available purchase tax templates for this company. */
  loadTaxTemplates(): void {
    const companyId = this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || '';
    this.lastTaxTemplateCompanyId = companyId || null;
    const skipDefault = this.isEditMode || this.isReturnAgainst();
    if (!companyId) {
      this.taxTemplateService.getList({ skipCount: 0, maxResultCount: 100, templateType: TaxTemplateType.Buying } as any).subscribe({
        next: res => {
          const templates = (res.items ?? []).filter((t: any) => t.isEnabled && (t.templateType == null || t.templateType === TaxTemplateType.Buying));
          this.taxTemplates.set(templates);
          if (!skipDefault) {
            const defaultTmpl = templates.find((t: any) => t.isDefault);
            if (defaultTmpl) this.applyTaxTemplate(defaultTmpl);
          }
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
      return;
    }

    this.taxTemplateService.getActiveTemplates(companyId, TaxTemplateType.Buying).subscribe({
      next: list => {
        const templates = list ?? [];
        this.taxTemplates.set(templates);
        if (!skipDefault) {
          this.taxTemplateService.getDefault(companyId, TaxTemplateType.Buying).subscribe({
            next: def => {
              const target = def ?? templates.find((t: any) => t.isDefault);
              if (target && !this.isReturnAgainst()) this.applyTaxTemplate(target);
            },
            error: () => {
              const fallback = templates.find((t: any) => t.isDefault);
              if (fallback && !this.isReturnAgainst()) this.applyTaxTemplate(fallback);
            },
          });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  /** Apply a tax charges template to populate tax rules. */
  onTaxTemplateChanged(templateId: string): void {
    if (!templateId) { this.clearTax(); return; }
    const template = this.taxTemplates().find((t: any) => t.id === templateId);
    if (template) this.applyTaxTemplate(template);
  }

  private clearTax(): void {
    this.selectedTaxRules.set([]);
    this.selectedTaxTemplateId.set('');
    this.items.controls.forEach(c => c.get('taxRatio')?.setValue(0));
    this.recalculate();
  }

  private applyTaxTemplate(template: any): void {
    const rules = [...(template.rows ?? [])].sort((a: any, b: any) => (a.rowIndex ?? 0) - (b.rowIndex ?? 0)).map((row: any) => ({
      id: row.id, rate: row.rate,
      description: row.description || `Tax @ ${row.rate}%`,
      chargeType: row.chargeType, taxCategory: row.taxCategory,
      accountId: row.accountId, accountName: row.accountName,
      referenceRowIndex: row.referenceRowIndex, includedInPrintRate: row.includedInPrintRate,
      isActive: true,
    }));
    this.selectedTaxRules.set(rules);
    this.selectedTaxTemplateId.set(template.id ?? '');
    this.recalculate();
  }

  private resolveSupplierDetails(supplierId: string): void {
    const companyId = this.form.get('companyId')?.value || undefined;
    this.partyDetailsService.getSupplierDetails({ partyId: supplierId, companyId }).subscribe({
      next: (details: any) => {
        if (details.tin) {
          this.form.patchValue({ supplierTin: details.tin });
        }
        if (details.billingAddress) {
          const addr = details.billingAddress;
          const parts = [addr.addressLine1, addr.city, addr.state, addr.postalCode].filter(Boolean);
          this.supplierAddress.set(parts.join(', '));
        }
        // Price list fallback reset (ERPNext PR #58893)
        this.form.patchValue({ priceListId: details.priceListId ?? '' });

        if (details.defaultPaymentTermsTemplateId && !this.form.get('paymentTermsTemplateId')?.value) {
          this.form.patchValue({ paymentTermsTemplateId: details.defaultPaymentTermsTemplateId });
        }
        if (companyId && !this.isEditMode && !this.isReturnAgainst() && details.taxCategoryId) {
          this.taxTemplateService.getDefault(companyId, TaxTemplateType.Buying, details.taxCategoryId).subscribe({
            next: def => { if (def && !this.isReturnAgainst()) this.applyTaxTemplate(def); },
            error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
          });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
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
    this.recalculate();
    const raw = this.form.getRawValue() as any;
    const dto: CreatePurchaseInvoiceDto = {
      ...raw,
      eInvoiceDocType: raw.eInvoiceDocType != null ? Number(raw.eInvoiceDocType) : undefined,
      isDebitNote: raw.eInvoiceDocType != null ? Number(raw.eInvoiceDocType) === 13 : (raw.isDebitNote ?? false),
      isReturnRefund: raw.eInvoiceDocType != null ? Number(raw.eInvoiceDocType) === 14 : (raw.isReturnRefund ?? false),
      paymentTermsTemplateId: raw.paymentTermsTemplateId || undefined,
      dueDate: raw.dueDate || undefined,
      warehouseId: raw.warehouseId || undefined,
      returnAgainstId: raw.returnAgainstId || undefined,
      originalInvoiceNumber: raw.originalInvoiceNumber || undefined,
      originalInvoiceUuid: raw.originalInvoiceUuid || undefined,
      updateBilledAmountInPurchaseOrder: raw.updateBilledAmountInPurchaseOrder ?? true,
      ...this.getDiscountInput(),
      items: (raw.items ?? []).map((item: any, i: number) => ({
        itemId: item.itemId,
        description: item.description || item.itemName || '',
        quantity: item.qty ?? 0,
        unitPrice: this.calcResult.rows[i].unitPrice,
        taxAmount: Math.abs(this.calcResult.rows[i].taxAmount),
        uom: item.uom ?? 'Unit',
        purchaseOrderItemId: item.purchaseOrderItemId || undefined,
        purchaseReceiptItemId: item.purchaseReceiptItemId || undefined,
        purchaseInvoiceItemId: item.purchaseInvoiceItemId || undefined,
        classificationCode: item.classificationCode || undefined,
        enableDeferredExpense: !!item.enableDeferred,
        deferredExpenseAccountId: item.enableDeferred && item.deferredAccountId ? item.deferredAccountId : undefined,
        serviceStartDate: item.enableDeferred && item.serviceStartDate ? item.serviceStartDate : undefined,
        serviceEndDate: item.enableDeferred && item.serviceEndDate ? item.serviceEndDate : undefined,
      })),
    };
    if (this.isEditMode) {
      this.service.update(this.entityId!, dto).subscribe({
        next: () => { this.form.markAsPristine(); this.router.navigate(['/purchasing/invoices', this.entityId]); },
        error: (err) => { this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveInvoice')); },
      });
      return;
    }
    this.service.create(dto).subscribe({
      next: () => { this.form.markAsPristine(); this.router.navigate(['/purchasing/invoices']); },
      error: (err) => { this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveInvoice')); },
    });
  }

  cancel(): void {
    this.router.navigate(['/purchasing/invoices']);
  }

  getItemsFromPO(): void {
    const supplierId = this.form.get('supplierId')?.value;
    if (!supplierId) return;
    this.isLoadingPOItems.set(true);
    const companyId = this.form.get('companyId')?.value || undefined;
    this.service.getUnbilledPurchaseOrderItems(supplierId, companyId).subscribe({
      next: (items: any[]) => {
        this.isLoadingPOItems.set(false);
        if (!items || items.length === 0) {
          this.toaster.info('::NoUnbilledOrderItems');
          return;
        }

        // Compute quantities already mapped into the target form to prevent duplicate rows (ERPNext PR #58617)
        const mappedQtyByPoItem = new Map<string, number>();
        this.items.controls.forEach(c => {
          const poItemId = c.get('purchaseOrderItemId')?.value;
          const qty = Number(c.get('qty')?.value) || 0;
          if (poItemId) {
            mappedQtyByPoItem.set(poItemId, (mappedQtyByPoItem.get(poItemId) || 0) + qty);
          }
        });

        let loadedCount = 0;
        items.forEach((item: any) => {
          const poItemId = item.purchaseOrderItemId ?? item.id;
          const alreadyMapped = mappedQtyByPoItem.get(poItemId) || 0;
          const totalPending = item.unbilledQty ?? item.quantity ?? 1;
          const remainingQty = totalPending - alreadyMapped;

          if (remainingQty > 0) {
            this.addItemRow({
              itemId: item.itemId,
              description: item.itemName || '',
              quantity: remainingQty,
              unitPrice: item.rate ?? item.unitPrice ?? 0,
              uom: item.uom ?? 'Unit',
              purchaseOrderItemId: poItemId,
            });
            mappedQtyByPoItem.set(poItemId, alreadyMapped + remainingQty);
            loadedCount++;
          }
        });

        if (loadedCount > 0) {
          this.recalculate();
          this.toaster.success(this.l.instant('::ItemsLoadedFromPO', loadedCount.toString()));
        } else {
          this.toaster.info(this.l.instant('::AllItemsAlreadyBilled'));
        }
      },
      error: (err: any) => {
        this.isLoadingPOItems.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  getItemsFromPR(): void {
    const supplierId = this.form.get('supplierId')?.value;
    if (!supplierId) return;
    this.isLoadingPRItems.set(true);
    const companyId = this.form.get('companyId')?.value || undefined;
    this.service.getUnbilledPurchaseReceiptItems(supplierId, companyId).subscribe({
      next: (items: any[]) => {
        this.isLoadingPRItems.set(false);
        if (!items || items.length === 0) {
          this.toaster.info('::NoUnbilledReceiptItems');
          return;
        }

        // Compute quantities already mapped into the target form to prevent duplicate rows (ERPNext PR #58617)
        const mappedQtyByPrItem = new Map<string, number>();
        this.items.controls.forEach(c => {
          const prItemId = c.get('purchaseReceiptItemId')?.value;
          const qty = Number(c.get('qty')?.value) || 0;
          if (prItemId) {
            mappedQtyByPrItem.set(prItemId, (mappedQtyByPrItem.get(prItemId) || 0) + qty);
          }
        });

        let loadedCount = 0;
        items.forEach((item: any) => {
          const prItemId = item.purchaseReceiptItemId ?? item.id;
          const alreadyMapped = mappedQtyByPrItem.get(prItemId) || 0;
          const totalPending = item.quantity ?? 1;
          const remainingQty = totalPending - alreadyMapped;

          if (remainingQty > 0) {
            this.addItemRow({
              itemId: item.itemId,
              description: item.itemName || '',
              quantity: remainingQty,
              unitPrice: item.rate ?? item.unitPrice ?? 0,
              uom: item.uom ?? 'Unit',
              purchaseReceiptItemId: prItemId,
              purchaseOrderItemId: item.purchaseOrderItemId ?? null,
            });
            mappedQtyByPrItem.set(prItemId, alreadyMapped + remainingQty);
            loadedCount++;
          }
        });

        if (loadedCount > 0) {
          // Mirror ERPNext PR #60230 / commit 637fadfee9: disable update stock for invoice created from receipt
          this.form.patchValue({ updateStock: false });
          this.recalculate();
          this.toaster.success(this.l.instant('::ItemsLoadedFromPR', loadedCount.toString()));
        } else {
          this.toaster.info(this.l.instant('::AllItemsAlreadyBilled'));
        }
      },
      error: (err: any) => {
        this.isLoadingPRItems.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  hasPurchaseReceiptItems(): boolean {
    return this.items.controls.some(c => !!c.get('purchaseReceiptItemId')?.value);
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
