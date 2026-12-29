import { Component, inject, OnInit, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormsModule, FormBuilder, Validators } from '@angular/forms';
import { Router, ActivatedRoute } from '@angular/router';
import { CurrencyExchangeService } from '../../proxy/accounting/currency-exchange.service';
import { ProjectService } from '../../proxy/projects/project.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { PaymentEntryService } from '../../proxy/accounting/payment-entry.service';
import { BankAccountService } from '../../proxy/accounting/bank-account.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import type { AccountDto, BankAccountDto, CreatePaymentEntryDto, PaymentEntryTaxDto } from '../../proxy/accounting/models';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { PaymentTaxChargeType } from '../../proxy/accounting/payment-tax-charge-type.enum';
import { TaxAddDeduct } from '../../proxy/accounting/tax-add-deduct.enum';

import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { hasAccount } from '../../shared/utils/quick-payment.util';
import { shortId } from '../../shared/utils/short-id.util';

@Component({
  selector: 'app-payment-entry-form',
  standalone: true,
  imports: [
    CommonModule, ReactiveFormsModule, FormsModule, PageModule, AutoValidationDirective, SaveShortcutDirective, LocalizationPipe],
  templateUrl: './payment-entry-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./payment-entry-form.component.scss'],
})
export class PaymentEntryFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private paymentService = inject(PaymentEntryService);
  private accountService = inject(AccountService);
  private customerService = inject(CustomerService);
  private supplierService = inject(SupplierService);
  private toaster = inject(ToasterService);
  private localization = inject(LocalizationService);
  private companyContext = inject(CompanyContextService);
  private currencyExchangeService = inject(CurrencyExchangeService);
  private projectService = inject(ProjectService);
  private costCenterService = inject(CostCenterService);
  private bankAccountService = inject(BankAccountService);

  accounts = signal<AccountDto[]>([]);
  bankAccounts = signal<BankAccountDto[]>([]);
  parties = signal<{ id: string; name: string }[]>([]);
  costCenters = signal<{ id: string; name: string }[]>([]);
  projects = signal<{ id: string; name: string }[]>([]);
  linkedDocLabel = signal('');
  outstandingInvoices = signal<any[]>([]);
  outstandingOrders = signal<any[]>([]);
  allocations = signal<Map<string, number>>(new Map());
  totalInvoiceOutstanding = signal(0);
  totalOrderPending = signal(0);
  isEditMode = false;
  entityId: string | null = null;
  companyCurrency = computed(() => this.companyContext.currentCurrency?.() || 'MYR');
  paidFromAccountCurrency = signal<string>(this.companyContext.currentCurrency?.() || 'MYR');
  paidToAccountCurrency = signal<string>(this.companyContext.currentCurrency?.() || 'MYR');

  // Payment Entry tax/charge rows — PE has its own tax engine, separate from SI/PI.
  taxRows = signal<PaymentEntryTaxDto[]>([]);
  chargeTypes = PaymentTaxChargeType;
  addDeductOptions = TaxAddDeduct;
  totalTaxAmount = computed(() =>
    this.taxRows().reduce((sum, t) => sum + (t.taxAmount ?? 0), 0)
  );
  // Per ERPNext PR #70338 (get_included_taxes): signed included taxes deducted from party unallocated share
  signedIncludedTaxAmount = computed(() =>
    this.taxRows()
      .filter(t => !!t.includedInPaidAmount)
      .reduce((sum, t) => sum + (t.addDeductTax === TaxAddDeduct.Deduct ? -(t.taxAmount ?? 0) : (t.taxAmount ?? 0)), 0)
  );

  // Filtered account lists by sub-type (per ERPNext PE account resolution)
  private allAccounts: AccountDto[] = [];
  private allCostCenters: any[] = [];
  private allBankAccounts: any[] = [];
  private allProjects: any[] = [];
  private refreshCompanyAccounts(companyId?: string | null): void {
    const cid = companyId || this.companyContext.currentCompanyId() || '';
    this.accounts.set(
      this.allAccounts.filter((a: any) => !a.isGroup && (!cid || !a.companyId || a.companyId === cid))
    );
  }
  private refreshCompanyCostCenters(companyId?: string | null): void {
    const cid = companyId || this.companyContext.currentCompanyId() || '';
    this.costCenters.set(
      this.allCostCenters
        .filter((cc: any) => !cc.isGroup && (!cid || !cc.companyId || cc.companyId === cid))
        .map((cc: any) => ({ id: cc.id, name: cc.name }))
    );
  }
  private refreshCompanyBankAccounts(companyId?: string | null): void {
    const cid = companyId || this.companyContext.currentCompanyId() || '';
    this.bankAccounts.set(
      this.allBankAccounts.filter((ba: any) => !ba.isDisabled && (!cid || !ba.companyId || ba.companyId === cid))
    );
  }
  private refreshCompanyProjects(companyId?: string | null): void {
    const cid = companyId || this.companyContext.currentCompanyId() || '';
    this.projects.set(
      this.allProjects
        .filter((p: any) => !cid || !p.companyId || p.companyId === cid)
        .map((p: any) => ({ id: p.id, name: p.projectName ?? p.name }))
    );
  }
  bankCashAccounts = computed(() =>
    this.accounts().filter(a => a.accountSubType === AccountSubType.BankAccount || a.accountSubType === AccountSubType.CashAccount)
  );
  receivableAccounts = computed(() =>
    this.accounts().filter(a => a.accountSubType === AccountSubType.AccountsReceivable)
  );
  payableAccounts = computed(() =>
    this.accounts().filter(a => a.accountSubType === AccountSubType.AccountsPayable)
  );

  // Dynamic account lists based on payment type (Receive: party=receivable, bank=paid_to; Pay: party=payable, bank=paid_from)
  partyAccountOptions = computed(() => {
    const type = this.form?.get('paymentType')?.value;
    return type === 'Pay' ? this.payableAccounts() : this.receivableAccounts();
  });
  bankAccountOptions = computed(() => this.bankCashAccounts());

  // Linked bank accounts for Internal Transfer (per ERPNext PR #60585)
  paidFromBankAccount = computed(() => {
    const acctId = this.form?.get('paidFromAccount')?.value;
    if (!acctId) return null;
    return this.bankAccounts().find(b => b.accountId === acctId && !b.isDisabled) || null;
  });

  paidToBankAccount = computed(() => {
    const acctId = this.form?.get('paidToAccount')?.value;
    if (!acctId) return null;
    return this.bankAccounts().find(b => b.accountId === acctId && !b.isDisabled) || null;
  });

  // Per ERPNext PR #69626 (invoice-first payment entry): track when paid amount is derived from selected invoices
  amountFromReferences = signal(false);

  totalAllocated = computed(() => {
    let sum = 0;
    this.allocations().forEach(v => sum += v);
    return Math.round(sum * 100) / 100;
  });

  selectedTotalOutstanding = computed(() => {
    const selected = this.allocations();
    let sum = 0;
    for (const inv of this.outstandingInvoices()) {
      if (selected.has(inv.invoiceId)) {
        sum += Number(inv.outstanding) || 0;
      }
    }
    return Math.round(sum * 100) / 100;
  });

  // Reactive mirror of form 'amount' so unallocatedAmount recomputes on amount/tax changes (PR #70338)
  paidAmountValue = signal(0);

  unallocatedAmount = computed(() => {
    const paid = this.paidAmountValue() || Number(this.form?.get('amount')?.value ?? 0);
    return Math.round(Math.max(0, paid - this.totalAllocated() - this.signedIncludedTaxAmount()) * 100) / 100;
  });

  form = this.fb.group({
    companyId: ['', Validators.required],
    paymentType: ['Receive', Validators.required],
    paymentDate: [todayLocalDate(), Validators.required],
    amount: [0, [Validators.required, Validators.min(0.01)]],
    paidFromAccount: ['', Validators.required],
    paidToAccount: ['', Validators.required],
    modeOfPayment: [''],
    partyType: ['Customer'],
    partyId: [''],
    reference: [''],
    referenceDate: [null as Date | string | null],
    costCenterId: [''],
    projectId: [''],
    remarks: [''],
    againstInvoiceId: [''],
    againstOrderId: [''],
    againstOrderType: [''],
    paymentRequestId: [null as string | null],
    currency: [this.companyContext.currentCurrency?.() || 'MYR'],
    exchangeRate: [1, [Validators.min(0.0001)]],
  });

  isMultiCurrency = computed(() => {
    const currency = this.form?.get('currency')?.value;
    const companyCurrency = this.companyContext.currentCurrency?.() || 'MYR';
    return !!currency && currency !== companyCurrency;
  });

  baseAmount = computed(() => {
    const amount = this.form?.get('amount')?.value || 0;
    const rate = this.form?.get('exchangeRate')?.value || 1;
    return amount * rate;
  });

  private loadCompanyLookups(companyId?: string | null, resolveOnLoad = false): void {
    const cid = companyId || this.form?.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.accountService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any)
      .subscribe({ next: (res) => {
        this.allAccounts = res.items ?? [];
        this.refreshCompanyAccounts(cid);
        if (resolveOnLoad) { this.resolveAccounts(); }
      }, error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')) });

    this.bankAccountService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500 } as any)
      .subscribe({ next: (res) => {
        this.allBankAccounts = res.items ?? [];
        this.refreshCompanyBankAccounts(cid);
      }, error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')) });

    this.costCenterService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: (res) => {
        this.allCostCenters = res.items ?? [];
        this.refreshCompanyCostCenters(cid);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
    this.projectService.getList({ companyId: cid, skipCount: 0, maxResultCount: 500, sorting: '' } as any).subscribe({
      next: (res) => {
        this.allProjects = res.items ?? [];
        this.refreshCompanyProjects(cid);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    if (!this.isEditMode) {
      const cid = this.companyContext.currentCompanyId();
      if (cid && !this.form.get('companyId')?.value) this.form.patchValue({ companyId: cid });
    }

    // Auto-resolve accounts once list is loaded (only for new entries)
    this.loadCompanyLookups(this.form.get('companyId')?.value, !this.isEditMode);

    this.form.get('companyId')?.valueChanges.subscribe((companyId) => {
      this.loadCompanyLookups(companyId, false);
    });

    // Load parties based on initial party type
    this.loadParties(this.form.get('partyType')?.value ?? 'Customer');

    // Reload parties when party type changes
    this.form.get('partyType')?.valueChanges.subscribe((type) => {
      if (type) {
        this.loadParties(type);
        this.form.patchValue({ partyId: '' });
        this.outstandingInvoices.set([]);
        this.allocations.set(new Map());
        this.resolveAccounts();
      }
    });

    // Auto-resolve accounts when payment type changes
    this.form.get('paymentType')?.valueChanges.subscribe(() => {
      this.resolveAccounts();
    });

    // Auto-resolve bank account when mode of payment changes
    this.form.get('modeOfPayment')?.valueChanges.subscribe(() => {
      this.resolveBankAccount();
    });

    // Per ERPNext PR #70338: keep paidAmountValue and OnPaidAmount tax rows synced whenever amount changes
    this.form.get('amount')?.valueChanges.subscribe((val) => {
      const numericAmount = Number(val ?? 0);
      this.paidAmountValue.set(numericAmount);
      this.recalculateOnPaidAmountTaxes(numericAmount);
    });

    // Auto-fetch exchange rate when currency changes
    this.form.get('currency')?.valueChanges.subscribe((currency) => {
      const baseCurrency = this.companyContext.currentCurrency?.() || 'MYR';
      if (!currency || currency === baseCurrency) {
        this.form.patchValue({ exchangeRate: 1 });
      } else {
        this.fetchExchangeRate(currency);
      }
    });

    // Re-derive bank side amount when bank account changes currency (ERPNext PR #59582)
    this.form.get('paidFromAccount')?.valueChanges.subscribe((acctId) => {
      this.handlePaidFromAccountChange(acctId);
    });

    this.form.get('paidToAccount')?.valueChanges.subscribe((acctId) => {
      this.handlePaidToAccountChange(acctId);
    });

    if (this.isEditMode) {
      this.paymentService.get(this.entityId!).subscribe(pe => {
        this.form.patchValue({
          companyId: pe.companyId,
          paymentType: pe.paymentType,
          paymentDate: pe.postingDate ?? '',
          amount: pe.paidAmount,
          paidFromAccount: '',
          paidToAccount: '',
          partyType: 'Customer',
          reference: pe.referenceNumber ?? '',
          referenceDate: pe.referenceDate ? String(pe.referenceDate).substring(0, 10) : null,
          remarks: '',
        });
        this.taxRows.set(pe.taxes ?? []);
      });
      return;
    }

    // Pre-fill from query params (from "Make Payment" buttons on SI/PI/SO/PO/Dunning detail)
    const params = this.route.snapshot.queryParams;
    if (params['dunningId']) {
      this.linkedDocLabel.set(`Against Dunning: ${shortId(String(params['dunningId']))}...`);
      this.paymentService.getPaymentEntryTemplate('Dunning', params['dunningId']).subscribe({
        next: (tpl) => {
          const emptyGuid = '00000000-0000-0000-0000-000000000000';
          this.form.patchValue({
            companyId: tpl.companyId ?? '',
            paymentType: 'Receive',
            amount: tpl.paidAmount ?? 0,
            paidFromAccount: tpl.paidFromAccountId && tpl.paidFromAccountId !== emptyGuid ? tpl.paidFromAccountId : (this.form.get('paidFromAccount')?.value ?? ''),
            paidToAccount: tpl.paidToAccountId && tpl.paidToAccountId !== emptyGuid ? tpl.paidToAccountId : (this.form.get('paidToAccount')?.value ?? ''),
            partyType: tpl.partyType ?? 'Customer',
            partyId: tpl.partyId ?? '',
            costCenterId: tpl.costCenterId ?? '',
            currency: tpl.paymentCurrency ?? (this.companyContext.currentCurrency?.() || 'MYR'),
            exchangeRate: tpl.exchangeRate ?? 1,
          }, { emitEvent: false });
          if (tpl.paidFromAccountCurrency) {
            this.paidFromAccountCurrency.set(tpl.paidFromAccountCurrency);
          }
          if (tpl.paidToAccountCurrency) {
            this.paidToAccountCurrency.set(tpl.paidToAccountCurrency);
          }
          this.taxRows.set(tpl.taxes ?? []);
          const allocMap = new Map<string, number>();
          for (const ref of tpl.references ?? []) {
            if (ref.referenceId) {
              allocMap.set(ref.referenceId, ref.allocatedAmount ?? 0);
            }
          }
          this.allocations.set(allocMap);
          this.loadParties(tpl.partyType ?? 'Customer');
          if (tpl.partyId) {
            this.loadOutstandingInvoices(tpl.partyType ?? 'Customer');
          }
        },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
      return;
    }

    if (params['partyType']) {
      this.form.patchValue({ partyType: params['partyType'] });
      if (params['partyType'] === 'Supplier') {
        this.form.patchValue({ paymentType: 'Pay' });
      }
    }
    if (params['partyId']) {
      this.form.patchValue({ partyId: params['partyId'] });
    }
    if (params['amount']) {
      this.form.patchValue({ amount: parseFloat(params['amount']) });
    }
    if (params['companyId']) {
      this.form.patchValue({ companyId: params['companyId'] });
    }
    if (params['currency'] && params['currency'] !== (this.companyContext.currentCurrency?.() || 'MYR')) {
      this.form.patchValue({ currency: params['currency'] });
    }
    if (params['paymentRequestId']) {
      this.form.patchValue({ paymentRequestId: params['paymentRequestId'] });
    }
    if (params['againstInvoiceId']) {
      this.form.patchValue({ againstInvoiceId: params['againstInvoiceId'] });
      this.linkedDocLabel.set(`Against ${params['againstInvoiceType'] ?? 'Invoice'}: ${shortId(params['againstInvoiceId'])}...`);
      if (params['againstInvoiceType']) {
        this.applyInvoiceAccounts(params['againstInvoiceType'], params['againstInvoiceId']);
      }
    }
    const rawBatchIds = params['batchInvoiceIds'] || params['invoiceIds'];
    if (rawBatchIds) {
      this.pendingBatchInvoiceIds = String(rawBatchIds)
        .split(',')
        .map(s => s.trim())
        .filter(Boolean);
      if (this.pendingBatchInvoiceIds.length > 0) {
        this.linkedDocLabel.set(`Batch ${params['batchInvoiceType'] ?? 'Invoices'} (${this.pendingBatchInvoiceIds.length})`);
      }
    }
    if (params['againstOrderId']) {
      this.form.patchValue({
        againstOrderId: params['againstOrderId'],
        againstOrderType: params['againstOrderType'] ?? '',
      });
      this.linkedDocLabel.set(`Advance against ${params['againstOrderType'] ?? 'Order'}`);
    }

    // Fetch outstanding invoices when party info is available from query params
    // partyId is now pre-filled, so loadOutstandingInvoices will succeed
    if (params['partyType'] && params['partyId'] && params['partyType'] !== 'InternalTransfer') {
      this.loadOutstandingInvoices(params['partyType']);
    }
  }

  /**
   * Takes the accounts from the server's template: the party's own account, or the one a discounted
   * invoice was moved to, instead of the first receivable or payable account of the company.
   */
  private applyInvoiceAccounts(invoiceType: string, invoiceId: string): void {
    this.paymentService.getPaymentEntryTemplate(invoiceType, invoiceId).subscribe({
      next: (tpl) => {
        if (hasAccount(tpl.paidFromAccountId)) this.form.patchValue({ paidFromAccount: tpl.paidFromAccountId });
        if (hasAccount(tpl.paidToAccountId)) this.form.patchValue({ paidToAccount: tpl.paidToAccountId });
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private pendingBatchInvoiceIds: string[] = [];

  /**
   * After outstanding invoices load, auto-select the specific invoice (or batch of invoices)
   * if navigated from "Make Payment" or "Batch Payment" button.
   * Sets allocation to each invoice's outstanding amount and auto-fills the payment amount.
   */
  private autoSelectInvoiceFromParams(): void {
    const invoices = this.outstandingInvoices();
    if (this.pendingBatchInvoiceIds.length > 0) {
      const batchSet = new Set(this.pendingBatchInvoiceIds);
      const newMap = new Map<string, number>();
      let matchedTotal = 0;
      for (const inv of invoices) {
        if (batchSet.has(inv.invoiceId)) {
          newMap.set(inv.invoiceId, inv.outstanding);
          matchedTotal += inv.outstanding;
        }
      }
      if (newMap.size > 0) {
        this.allocations.set(newMap);
        const currentAmount = this.form.get('amount')?.value ?? 0;
        if (currentAmount <= 0) {
          this.form.patchValue({ amount: Math.round(matchedTotal * 100) / 100 });
        }
        this.linkedDocLabel.set(`Batch Payment: ${newMap.size} invoice(s)`);
      }
      return;
    }

    const invoiceId = this.form.get('againstInvoiceId')?.value;
    if (!invoiceId) return;

    const match = invoices.find((inv: any) => inv.invoiceId === invoiceId);
    if (match) {
      const newMap = new Map<string, number>();
      // Auto-fill amount if not already set by user or query param
      const currentAmount = this.form.get('amount')?.value ?? 0;
      // A payment request can ask for part of the invoice: never allocate more than is paid
      newMap.set(match.invoiceId, currentAmount > 0 ? Math.min(currentAmount, match.outstanding) : match.outstanding);
      this.allocations.set(newMap);
      if (currentAmount <= 0) {
        this.form.patchValue({ amount: match.outstanding });
      }
      this.linkedDocLabel.set(`Against ${match.invoiceType ?? 'Invoice'}: ${match.invoiceNumber}`);
    }
  }

  loadOutstandingInvoices(partyType: string): void {
    const companyId = this.form.get('companyId')?.value;
    const partyId = this.form.get('partyId')?.value;
    if (!partyId) {
      this.outstandingInvoices.set([]);
      this.outstandingOrders.set([]);
      return;
    }
    this.paymentService.getPartyOutstanding(partyType, partyId, companyId || '').subscribe({
      next: (result) => {
        this.outstandingInvoices.set(result?.invoices ?? []);
        this.outstandingOrders.set(result?.orders ?? []);
        this.totalInvoiceOutstanding.set(result?.totalInvoiceOutstanding ?? 0);
        this.totalOrderPending.set(result?.totalOrderPending ?? 0);
        this.autoSelectInvoiceFromParams();
      },
      error: (err: any) => {
        this.outstandingInvoices.set([]);
        this.outstandingOrders.set([]);
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  fetchExchangeRate(fromCurrency: string): void {
    const companyCurrency = this.companyContext.currentCurrency?.() || 'MYR';
    if (!fromCurrency || fromCurrency === companyCurrency) {
      this.form.patchValue({ exchangeRate: 1 });
      return;
    }
    const date = this.form.get('paymentDate')?.value || todayLocalDate();
    this.currencyExchangeService.getRate(fromCurrency, companyCurrency, date).subscribe({
      next: (res: any) => {
        if (res?.rate) {
          this.form.patchValue({ exchangeRate: res.rate });
        }
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  selectInvoice(inv: any): void {
    // Legacy single-invoice path (from "Make Payment" button with single target)
    const newMap = new Map(this.allocations());
    newMap.clear();
    newMap.set(inv.invoiceId, inv.outstanding);
    this.allocations.set(newMap);
    this.form.patchValue({
      againstInvoiceId: inv.invoiceId,
      amount: inv.outstanding,
    });
    this.linkedDocLabel.set(`Against ${inv.invoiceType}: ${inv.invoiceNumber}`);
  }

  onManualAmountInput(): void {
    // Per ERPNext PR #69626: typing a manual amount detaches amount from reference-derived mode
    this.amountFromReferences.set(false);
  }

  /**
   * Keeps allocations within a changed payment amount: a single document takes as much of it as it
   * can, several are lowered from the last one. The server refuses to submit anything above it.
   */
  fitAllocationsToAmount(): void {
    const amount = Number(this.form.get('amount')?.value) || 0;
    const entries = Array.from(this.allocations().entries());
    if (amount <= 0 || entries.length === 0) return;

    if (entries.length === 1) {
      const [id, allocated] = entries[0];
      const outstanding = this.outstandingInvoices().find((inv: any) => inv.invoiceId === id)?.outstanding ?? allocated;
      this.allocations.set(new Map([[id, Math.min(amount, outstanding)]]));
      return;
    }

    let remaining = amount;
    const fitted = new Map<string, number>();
    for (const [id, allocated] of entries) {
      const next = Math.round(Math.min(allocated, Math.max(remaining, 0)) * 100) / 100;
      remaining -= next;
      if (next !== 0) fitted.set(id, next);
    }
    this.allocations.set(fitted);
  }

  toggleInvoice(inv: any, event: Event): void {
    const checked = (event.target as HTMLInputElement).checked;
    const newMap = new Map(this.allocations());
    const currentAmount = Number(this.form.get('amount')?.value) || 0;
    const deriveFromRefs = this.amountFromReferences() || currentAmount <= 0;

    if (checked) {
      if (deriveFromRefs) {
        // Per ERPNext PR #69626: invoice-first mode allocates full outstanding and derives payment amount
        newMap.set(inv.invoiceId, inv.outstanding);
        this.amountFromReferences.set(true);
      } else {
        // Allocate remaining unallocated or full outstanding (whichever is less)
        const remaining = currentAmount - this.totalAllocated();
        const allocateAmount = Math.min(Math.max(remaining, 0), inv.outstanding);
        newMap.set(inv.invoiceId, allocateAmount > 0 ? allocateAmount : inv.outstanding);
      }
    } else {
      newMap.delete(inv.invoiceId);
      if (newMap.size === 0 && this.amountFromReferences()) {
        this.amountFromReferences.set(false);
      }
    }

    if (deriveFromRefs) {
      let nextTotal = 0;
      newMap.forEach(v => nextTotal += v);
      this.form.patchValue({ amount: Math.round(nextTotal * 100) / 100 });
    }
    this.allocations.set(newMap);
    this.syncAllocationsToForm();
  }

  updateAllocation(invoiceId: string, event: Event): void {
    const value = parseFloat((event.target as HTMLInputElement).value) || 0;
    const newMap = new Map(this.allocations());
    if (value <= 0) {
      newMap.delete(invoiceId);
    } else {
      newMap.set(invoiceId, Math.max(0, value));
    }
    if (this.amountFromReferences()) {
      let nextTotal = 0;
      newMap.forEach(v => nextTotal += v);
      this.form.patchValue({ amount: Math.round(nextTotal * 100) / 100 });
      if (newMap.size === 0) {
        this.amountFromReferences.set(false);
      }
    }
    this.allocations.set(newMap);
    this.syncAllocationsToForm();
  }

  isInvoiceSelected(invoiceId: string): boolean {
    return this.allocations().has(invoiceId);
  }

  getAllocatedAmount(invoiceId: string): number {
    return this.allocations().get(invoiceId) ?? 0;
  }

  private syncAllocationsToForm(): void {
    // If single invoice selected, set legacy field for backward compat
    const entries = Array.from(this.allocations().entries());
    if (entries.length === 1) {
      this.form.patchValue({ againstInvoiceId: entries[0][0] });
      this.linkedDocLabel.set(`Against 1 invoice`);
    } else if (entries.length > 1) {
      this.form.patchValue({ againstInvoiceId: '' });
      this.linkedDocLabel.set(`Against ${entries.length} invoices`);
    } else {
      this.form.patchValue({ againstInvoiceId: '' });
      this.linkedDocLabel.set('');
    }
  }

  /**
   * Auto-resolve paid_from and paid_to accounts based on payment type.
   * Per ERPNext PE: Receive → FROM party receivable, TO bank; Pay → FROM bank, TO party payable
   */
  private resolveAccounts(): void {
    const paymentType = this.form.get('paymentType')?.value;
    const bankAccounts = this.bankCashAccounts();
    const receivable = this.receivableAccounts();
    const payable = this.payableAccounts();

    if (paymentType === 'Receive') {
      // Receive: FROM customer receivable → TO bank
      if (receivable.length > 0 && !this.form.get('paidFromAccount')?.value) {
        this.form.patchValue({ paidFromAccount: receivable[0].id });
      }
      if (bankAccounts.length > 0 && !this.form.get('paidToAccount')?.value) {
        this.form.patchValue({ paidToAccount: bankAccounts[0].id });
      }
    } else if (paymentType === 'Pay') {
      // Pay: FROM bank → TO supplier payable
      if (bankAccounts.length > 0 && !this.form.get('paidFromAccount')?.value) {
        this.form.patchValue({ paidFromAccount: bankAccounts[0].id });
      }
      if (payable.length > 0 && !this.form.get('paidToAccount')?.value) {
        this.form.patchValue({ paidToAccount: payable[0].id });
      }
    }
  }

  /**
   * Auto-resolve bank/cash account when Mode of Payment changes.
   * Per ERPNext: Cash MoP → cash account, Bank Transfer → bank account
   */
  private resolveBankAccount(): void {
    const mop = this.form.get('modeOfPayment')?.value;
    const paymentType = this.form.get('paymentType')?.value;
    if (!mop) return;

    const bankAccounts = this.bankCashAccounts();
    // Try to find account matching mode type (Cash→CashAccount, Wire Transfer→BankAccount)
    const isCash = mop.toLowerCase().includes('cash');
    const targetAccounts = bankAccounts.filter(a =>
      isCash ? a.accountSubType === AccountSubType.CashAccount : a.accountSubType === AccountSubType.BankAccount
    );
    const resolvedAccount = targetAccounts.length > 0 ? targetAccounts[0].id : '';

    if (resolvedAccount) {
      if (paymentType === 'Receive') {
        this.form.patchValue({ paidToAccount: resolvedAccount });
      } else if (paymentType === 'Pay') {
        this.form.patchValue({ paidFromAccount: resolvedAccount });
      }
    }
  }

  handlePaidFromAccountChange(acctId: string | null): void {
    if (!acctId) return;
    const acct = this.accounts().find(a => a.id === acctId);
    const newCurrency = acct?.currency || 'MYR';
    const oldCurrency = this.paidFromAccountCurrency();
    this.paidFromAccountCurrency.set(newCurrency);

    const paymentType = this.form.get('paymentType')?.value;
    // Per ERPNext PR #59582:
    // In Pay: paidFromAccount is bank side. When bank account currency changes and amount is set,
    // re-derive bank side amount from party side amount using exchange rate.
    if (paymentType === 'Pay' && oldCurrency && oldCurrency !== newCurrency) {
      this.rederiveBankSideAmount(this.paidToAccountCurrency(), newCurrency);
    }
  }

  handlePaidToAccountChange(acctId: string | null): void {
    if (!acctId) return;
    const acct = this.accounts().find(a => a.id === acctId);
    const newCurrency = acct?.currency || 'MYR';
    const oldCurrency = this.paidToAccountCurrency();
    this.paidToAccountCurrency.set(newCurrency);

    const paymentType = this.form.get('paymentType')?.value;
    // Per ERPNext PR #59582:
    // In Receive: paidToAccount is bank side. When bank account currency changes and amount is set,
    // re-derive bank side amount from party side amount using exchange rate.
    if (paymentType === 'Receive' && oldCurrency && oldCurrency !== newCurrency) {
      this.rederiveBankSideAmount(this.paidFromAccountCurrency(), newCurrency);
    }
  }

  rederiveBankSideAmount(partyCurrency: string, bankCurrency: string): void {
    const currentAmount = this.form.get('amount')?.value ?? 0;
    if (currentAmount <= 0) return;

    if (partyCurrency === bankCurrency) {
      this.form.patchValue({ currency: bankCurrency, exchangeRate: 1 });
      return;
    }

    const date = this.form.get('paymentDate')?.value || todayLocalDate();
    this.currencyExchangeService.getRate(partyCurrency, bankCurrency, date).subscribe({
      next: (res: any) => {
        const rate = res?.rate ?? 1;
        this.form.patchValue({
          currency: bankCurrency,
          exchangeRate: rate,
        });
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  loadParties(partyType: string): void {
    const service$: any = partyType === 'Customer'
      ? this.customerService.getList({ skipCount: 0, maxResultCount: 200 } as any)
      : this.supplierService.getList({ skipCount: 0, maxResultCount: 200 } as any);

    service$.subscribe({
      next: (res: any) => {
        const items = res.items ?? [];
        this.parties.set(items.map((p: any) => ({
          id: p.id,
          name: p.customerName ?? p.name ?? p.supplierName ?? p.id,
        })));
      },
      error: (err: any) => { this.parties.set([]); this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')); },
    });
  }

  onPartySelected(): void {
    const partyId = this.form.get('partyId')?.value;
    const partyType = this.form.get('partyType')?.value;
    if (partyId && partyType) {
      this.loadOutstandingInvoices(partyType);
      this.resolveAccounts();
    } else {
      this.outstandingInvoices.set([]);
      this.outstandingOrders.set([]);
      this.allocations.set(new Map());
    }
  }

  selectOrder(order: any): void {
    this.form.patchValue({
      againstOrderId: order.orderId,
      againstOrderType: order.orderType,
      amount: order.pendingAdvance,
    });
    this.allocations.set(new Map());
    this.linkedDocLabel.set(`Advance against ${order.orderType}: ${order.orderNumber}`);
  }

  isAutoAllocating = signal(false);
  writeOffSuggestion = signal(0);

  /** Auto-allocate payment amount FIFO across outstanding invoices (oldest due date first).
   * Calls backend for accurate allocation with write-off tolerance detection. */
  autoAllocate(): void {
    const paymentAmount = this.form.get('amount')?.value ?? 0;
    if (paymentAmount <= 0) return;

    const partyType = this.form.get('partyType')?.value;
    const partyId = this.form.get('partyId')?.value;
    const companyId = this.form.get('companyId')?.value;
    if (!partyId || !companyId) return;

    this.isAutoAllocating.set(true);
    this.paymentService.autoAllocate({
      partyType, partyId, companyId, paymentAmount, writeOffThreshold: 1.0
    } as any).subscribe({
      next: (result) => {
        const newMap = new Map<string, number>();
        for (const alloc of result.allocations ?? []) {
          newMap.set(alloc.invoiceId, alloc.allocatedAmount);
        }
        this.allocations.set(newMap);
        this.syncAllocationsToForm();
        this.writeOffSuggestion.set(result.writeOffAmount ?? 0);
        this.isAutoAllocating.set(false);

        const count = newMap.size;
        let msg = this.localization.instant('::AllocatedToInvoices', count.toString());
        if (result.writeOffAmount > 0) {
          msg += ` (${this.localization.instant('::WriteOffSuggested')}: ${result.writeOffAmount.toFixed(2)})`;
        }
        this.toaster.success(msg);
      },
      error: () => {
        this.isAutoAllocating.set(false);
        // Fallback: client-side FIFO allocation
        this.autoAllocateClientSide(paymentAmount);
      }
    });
  }

  private autoAllocateClientSide(paymentAmount: number): void {
    const invoices = this.outstandingInvoices();
    if (invoices.length === 0) return;

    const sorted = [...invoices].sort((a: any, b: any) =>
      (a.dueDate ?? a.issueDate ?? '').localeCompare(b.dueDate ?? b.issueDate ?? '')
    );

    const newMap = new Map<string, number>();
    let remaining = paymentAmount;

    for (const inv of sorted) {
      if (remaining <= 0) break;
      const allocate = Math.min(remaining, inv.outstanding ?? 0);
      if (allocate > 0) {
        newMap.set(inv.invoiceId, allocate);
        remaining -= allocate;
      }
    }

    this.allocations.set(newMap);
    this.syncAllocationsToForm();
    this.writeOffSuggestion.set(remaining > 0 && remaining <= 1 ? remaining : 0);
    this.toaster.success(this.localization.instant('::AllocatedToInvoices', newMap.size.toString()));
  }

  addTaxRow(): void {
    this.taxRows.set([...this.taxRows(), {
      accountId: '',
      chargeType: PaymentTaxChargeType.Actual,
      rate: 0,
      taxAmount: 0,
      includedInPaidAmount: false,
      addDeductTax: TaxAddDeduct.Add,
      description: '',
      costCenterId: null,
    }]);
  }

  removeTaxRow(index: number): void {
    const rows = [...this.taxRows()];
    rows.splice(index, 1);
    this.taxRows.set(rows);
  }

  updateTaxRow(index: number, patch: Partial<PaymentEntryTaxDto>): void {
    const rows = [...this.taxRows()];
    const row = { ...rows[index], ...patch };
    if (row.chargeType === PaymentTaxChargeType.OnPaidAmount) {
      row.taxAmount = Math.round(((this.form.get('amount')?.value ?? 0) * (row.rate ?? 0) / 100) * 100) / 100;
    }
    rows[index] = row;
    this.taxRows.set(rows);
  }

  /**
   * Recalculates all OnPaidAmount tax rows when paid amount changes so included-in-paid-amount
   * taxes and unallocatedAmount stay consistent in a single edit/submit pass (ERPNext PR #70338).
   */
  recalculateOnPaidAmountTaxes(paidAmount: number): void {
    const current = this.taxRows();
    if (!current.some(r => r.chargeType === PaymentTaxChargeType.OnPaidAmount)) {
      return;
    }
    this.taxRows.set(current.map(row =>
      row.chargeType === PaymentTaxChargeType.OnPaidAmount
        ? { ...row, taxAmount: Math.round((paidAmount * (row.rate ?? 0) / 100) * 100) / 100 }
        : row
    ));
  }

  /**
   * Validates payment type against net allocated reference total per ERPNext PR #70340:
   * blocks Receive against Customer and Pay against Payable parties (Supplier, Employee)
   * when total allocated amount across references is negative.
   */
  static hasInvalidNegativeReferenceAllocation(
    paymentType: string | null | undefined,
    partyType: string | null | undefined,
    totalAllocated: number
  ): boolean {
    if (totalAllocated >= 0) {
      return false;
    }
    if (paymentType === 'Receive' && partyType === 'Customer') {
      return true;
    }
    if (paymentType === 'Pay' && (partyType === 'Supplier' || partyType === 'Employee')) {
      return true;
    }
    return false;
  }

  /**
   * Converts a company-currency deduction amount into the payment's paid currency
   * using sourceExchangeRate (Receive) or targetExchangeRate (Pay) so reallocation
   * after deductions includes company-currency deduction rows without currency mismatch
   * (ERPNext commit b4d2d8651d).
   */
  calculateDeductionInPaidCurrency(
    deductionAmountInCompanyCurrency: number,
    paymentType: 'Receive' | 'Pay' | string,
    sourceExchangeRate = 1,
    targetExchangeRate = 1
  ): number {
    if (!deductionAmountInCompanyCurrency) {
      return 0;
    }
    const rate = paymentType === 'Pay'
      ? (targetExchangeRate > 0 ? targetExchangeRate : 1)
      : (sourceExchangeRate > 0 ? sourceExchangeRate : 1);
    return Math.round((deductionAmountInCompanyCurrency / rate) * 10000) / 10000;
  }

  /**
   * Converts an early payment discount from party currency into the paid/bank currency
   * and company currency when bank currency differs from party currency
   * (ERPNext commit bb60f4696b).
   */
  calculateEarlyPaymentDiscountInPaidCurrency(
    paidAmountBeforeDiscount: number,
    discountInPartyCurrency: number,
    paymentType: 'Receive' | 'Pay' | string,
    sourceExchangeRate = 1,
    targetExchangeRate = 1
  ): { paidAmountAfterDiscount: number; discountInPaidCurrency: number; discountInCompanyCurrency: number } {
    const srcRate = sourceExchangeRate > 0 ? sourceExchangeRate : 1;
    const tgtRate = targetExchangeRate > 0 ? targetExchangeRate : 1;

    const discountInCompanyCurrency = paymentType === 'Receive'
      ? Math.round(discountInPartyCurrency * srcRate * 10000) / 10000
      : Math.round(discountInPartyCurrency * tgtRate * 10000) / 10000;

    const discountInPaidCurrency = paymentType === 'Receive'
      ? discountInPartyCurrency
      : Math.round((discountInCompanyCurrency / srcRate) * 10000) / 10000;

    return {
      paidAmountAfterDiscount: Math.max(0, Math.round((paidAmountBeforeDiscount - discountInPaidCurrency) * 10000) / 10000),
      discountInPaidCurrency,
      discountInCompanyCurrency,
    };
  }

  cancel(): void {
    this.router.navigate(['/accounting/payments']);
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }

    const raw = this.form.getRawValue();
    if (raw.paymentType === 'InternalTransfer' && raw.paidFromAccount && raw.paidFromAccount === raw.paidToAccount) {
      this.toaster.error(this.localization.instant('::MyERP:02091'));
      return;
    }

    if (PaymentEntryFormComponent.hasInvalidNegativeReferenceAllocation(raw.paymentType, raw.partyType, this.totalAllocated())) {
      const detail = raw.paymentType === 'Pay'
        ? `Cannot pay ${raw.partyType} against a net negative outstanding. Receive the balance against the negative documents on their own.`
        : 'Cannot receive payment from Customer with negative total allocated amount.';
      this.toaster.error(detail);
      return;
    }

    const dto: any = {
      ...raw,
      postingDate: raw.paymentDate,
      paidAmount: raw.amount,
      paymentCurrency: raw.currency || 'MYR',
      paidFromAccountId: raw.paidFromAccount,
      paidToAccountId: raw.paidToAccount,
      paidFromBankAccountId: this.paidFromBankAccount()?.id ?? null,
      paidToBankAccountId: this.paidToBankAccount()?.id ?? null,
      paidFromAccountCurrency: this.paidFromAccountCurrency(),
      paidToAccountCurrency: this.paidToAccountCurrency(),
      referenceNumber: raw.reference,
      referenceDate: raw.referenceDate || null,
    };

    // Multi-invoice or split-charge allocation (e.g. Dunning fee/interest alongside single invoice): include references array
    const allocs = Array.from(this.allocations().entries());
    const hasDunningCharges = this.taxRows().some(t => !!t.dunningId);
    if (allocs.length > 1 || (allocs.length === 1 && (hasDunningCharges || Math.abs(allocs[0][1] - (raw.amount ?? 0)) > 0.009))) {
      dto.references = allocs.map(([invoiceId, amount]) => ({
        referenceType: raw.partyType === 'Customer' ? 'SalesInvoice' : 'PurchaseInvoice',
        referenceId: invoiceId,
        allocatedAmount: amount,
        exchangeRate: raw.exchangeRate ?? 1,
      }));
      dto.againstInvoiceId = null; // Clear single-invoice field
    } else if (allocs.length === 1) {
      dto.againstInvoiceId = allocs[0][0];
      dto.againstInvoiceType = raw.partyType === 'Customer' ? 'SalesInvoice' : 'PurchaseInvoice';
    }

    dto.taxes = this.taxRows().filter(t => t.accountId);

    if (this.isEditMode) {
      this.paymentService.update(this.entityId!, dto).subscribe({
        next: () => {
          this.form.markAsPristine();
          this.toaster.success(this.localization.instant('::SuccessfullyUpdated'));
          this.router.navigate(['/accounting/payments', this.entityId]);
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, this.localization.instant('::FailedToCreate')));
        },
      });
    } else {
      this.paymentService.create(dto).subscribe({
        next: () => {
          this.form.markAsPristine();
          this.toaster.success(this.localization.instant('::SuccessfullyCreated'));
          this.router.navigate(['/accounting/payments']);
        },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, this.localization.instant('::FailedToCreate')));
        },
      });
    }
  }
  hasUnsavedChanges(): boolean { return this.form.dirty; }

  /**
   * Resolves the account form control corresponding to the company's Bank Account for a Payment Type
   * per ERPNext PR #62093 (<c>payment_entry.js: bank_account</c>): <c>paidFromAccount</c> for Pay,
   * <c>paidToAccount</c> for Receive, and <c>null</c> for Internal Transfer.
   */
  static resolveBankAccountTargetField(paymentType: string | null | undefined): 'paidFromAccount' | 'paidToAccount' | null {
    if (paymentType === 'Pay') return 'paidFromAccount';
    if (paymentType === 'Receive') return 'paidToAccount';
    return null;
  }

  /**
   * Applies a selected company Bank Account's GL account to <c>paidFromAccount</c> (Pay) or
   * <c>paidToAccount</c> (Receive) per ERPNext PR #62093:
   * - Explicit user selection of a company bank account always updates the corresponding account field.
   * - Auto-filled default bank account from party details preserves an existing Mode of Payment default account.
   */
  applyCompanyBankAccountSelection(
    bankAccountId: string | null | undefined,
    options?: {
      autoFilledFromParty?: boolean;
      modeOfPaymentHasDefaultAccount?: boolean;
    },
  ): boolean {
    if (!bankAccountId) return false;
    const paymentType = this.form.get('paymentType')?.value;
    const targetField = PaymentEntryFormComponent.resolveBankAccountTargetField(paymentType);
    if (!targetField) return false;

    const bankAccount = this.bankAccounts().find(b => b.id === bankAccountId && !b.isDisabled);
    if (!bankAccount?.accountId) return false;

    const modeOfPayment = this.form.get('modeOfPayment')?.value;
    if (options?.autoFilledFromParty && modeOfPayment && options?.modeOfPaymentHasDefaultAccount) {
      return false;
    }

    this.form.patchValue({ [targetField]: bankAccount.accountId });
    return true;
  }
}
