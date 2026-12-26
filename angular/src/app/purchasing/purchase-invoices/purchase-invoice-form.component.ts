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
import { TaxCalculationService, TaxCalculationResult } from '../../shared/services/tax-calculation.service';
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

  calcResult: TaxCalculationResult = {
    netTotal: 0,
    taxLines: [],
    totalTax: 0,
    grandTotal: 0,
  };

  get items(): FormArray {
    return this.form.get('items') as FormArray;
  }

  ngOnInit(): void {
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
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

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
            if (item) this.addItemRow({ ...item, quantity: -(item.quantity ?? 0) });
          });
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
      quantity: [item?.quantity ?? 1, [Validators.required]],
      unitPrice: [item?.unitPrice ?? 0, [Validators.required, Validators.min(0)]],
      taxAmount: [item?.taxAmount ?? 0],
      uom: [item?.uom ?? 'EA'],
      purchaseOrderItemId: [item?.purchaseOrderItemId ?? null],
      purchaseReceiptItemId: [item?.purchaseReceiptItemId ?? null],
      classificationCode: [item?.classificationCode ?? ''],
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
    const itemValues = this.items.controls.map(c => ({
      qty: c.get('quantity')?.value ?? 0,
      rate: c.get('unitPrice')?.value ?? 0,
      discountPercent: 0,
    }));

    const taxRules = this.selectedTaxRules().map(r => ({
      taxName: r.description || `Tax ${r.rate}%`,
      rate: r.rate ?? 0,
      chargeType: 'OnNetTotal' as const,
    }));

    let result = this.taxCalc.calculate(itemValues, taxRules);

    // Apply document-level discount per ERPNext ApplyDiscountOn logic
    const discountAmt = this.discountAmount();
    if (discountAmt > 0) {
      if (this.discountOn === 'NetTotal') {
        const reducedNet = Math.max(0, result.netTotal - discountAmt);
        const ratio = result.netTotal > 0 ? reducedNet / result.netTotal : 0;
        const newTaxLines = result.taxLines.map(t => ({
          ...t,
          taxAmount: Math.round(t.taxAmount * ratio * 100) / 100,
        }));
        const totalTax = newTaxLines.reduce((s, t) => s + t.taxAmount, 0);
        result = { ...result, netTotal: reducedNet, taxLines: newTaxLines, totalTax, grandTotal: reducedNet + totalTax };
      } else {
        result = { ...result, grandTotal: Math.max(0, result.grandTotal - discountAmt) };
      }
    }

    this.calcResult = result;
  }

  /** Discount percentage changed → compute amount */
  onDiscountPercentChanged(): void {
    const base = this.discountOn === 'NetTotal' ? this.calcResult.netTotal : this.calcResult.grandTotal;
    const amount = Math.round(base * this.discountPercent / 100 * 100) / 100;
    this.discountAmount.set(amount);
    this.recalculate();
  }

  /** Discount amount directly entered */
  onDiscountAmountChanged(value: string): void {
    const amount = Math.max(0, parseFloat(value) || 0);
    this.discountAmount.set(amount);
    const base = this.discountOn === 'NetTotal' ? this.calcResult.netTotal : this.calcResult.grandTotal;
    this.discountPercent = base > 0 ? Math.round(amount / base * 100 * 100) / 100 : 0;
    this.recalculate();
  }

  /** Discount-On mode changed */
  onDiscountChanged(): void {
    if (this.discountPercent > 0) {
      this.onDiscountPercentChanged();
    } else {
      this.recalculate();
    }
  }

  onTaxCategoryChanged(categoryId: string): void {
    if (!categoryId) {
      this.selectedTaxRules.set([]);
      this.recalculate();
      return;
    }
    this.taxRuleService.getList(categoryId, { skipCount: 0, maxResultCount: 50, sorting: 'priority asc' })
      .subscribe({
        next: res => {
          const rules = (res.items ?? []).filter(
            (r: any) => r.isActive
          );
          this.selectedTaxRules.set(rules);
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
    if (!templateId) { this.selectedTaxRules.set([]); this.recalculate(); return; }
    const template = this.taxTemplates().find((t: any) => t.id === templateId);
    if (template) this.applyTaxTemplate(template);
  }

  private applyTaxTemplate(template: any): void {
    const rules = (template.rows ?? []).map((row: any) => ({
      id: row.id, rate: row.rate,
      description: row.description || `Tax @ ${row.rate}%`,
      chargeType: row.chargeType, taxCategory: row.taxCategory,
      accountId: row.accountId, accountName: row.accountName,
      isActive: true,
    }));
    this.selectedTaxRules.set(rules);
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

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    this.recalculate();
    const raw = this.form.getRawValue() as any;
    // Map item fields: handles both grid-added (qty/rate/itemName) and pre-loaded (quantity/unitPrice/description)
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
      discountAmount: this.discountAmount() > 0 ? this.discountAmount() : undefined,
      applyDiscountOn: this.discountAmount() > 0 ? this.discountOn : undefined,
      items: (raw.items ?? []).map((item: any) => ({
        itemId: item.itemId,
        description: item.description || item.itemName || '',
        quantity: item.quantity ?? item.qty ?? 0,
        unitPrice: item.unitPrice ?? item.rate ?? 0,
        taxAmount: item.taxAmount ?? 0,
        uom: item.uom ?? 'Unit',
        purchaseOrderItemId: item.purchaseOrderItemId || undefined,
        purchaseReceiptItemId: item.purchaseReceiptItemId || undefined,
        classificationCode: item.classificationCode || undefined,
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
          const qty = Number(c.get('quantity')?.value) || 0;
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
          const qty = Number(c.get('quantity')?.value) || 0;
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
