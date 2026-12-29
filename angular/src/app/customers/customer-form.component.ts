import { Component, computed, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterModule } from '@angular/router';
import { CustomerService } from '../proxy/sales/customer.service';
import { CompanyService } from '../proxy/core/company.service';
import { PaymentReconciliationService } from '../proxy/accounting/payment-reconciliation.service';
import { HierarchyMasterDataService } from '../proxy/core/hierarchy-master-data.service';
import { MasterDataService } from '../proxy/core/master-data.service';
import { AccountService } from '../proxy/accounting/account.service';
import { EInvoiceService } from '../proxy/einvoice/einvoice.service';
import { PriceListService } from '../proxy/inventory/price-list.service';
import { LoyaltyProgramService } from '../proxy/sales/loyalty-program.service';
import type { LoyaltyProgramDto } from '../proxy/sales/models';
import { StatementFrequency } from '../proxy/sales/statement-frequency.enum';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyContextService } from '../shared/services/company-context.service';
import type { HierarchyNodeDto, PaymentTermsLookupDto } from '../proxy/core/models';
import type { AccountDto } from '../proxy/accounting/models';

import { AutoValidationDirective } from '../shared/directives/auto-validation.directive';
import { SaveShortcutDirective } from '../shared/directives/save-shortcut.directive';
import { CompanyRestrictionComponent } from '../shared/components/company-restriction/company-restriction.component';
import { extractAbpErrorMessage } from '../shared/utils/abp-error.util';

@Component({
  selector: 'app-customer-form',
  standalone: true,
  imports: [
    AutoValidationDirective, SaveShortcutDirective, CompanyRestrictionComponent, CommonModule, PageModule, LocalizationPipe, ReactiveFormsModule, RouterModule],
  templateUrl: './customer-form.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./customer-form.component.scss'],
})
export class CustomerFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private companyService = inject(CompanyService);
  private reconciliationService = inject(PaymentReconciliationService);
  private hierarchyService = inject(HierarchyMasterDataService);
  private masterDataService = inject(MasterDataService);
  private accountService = inject(AccountService);
  private einvoiceService = inject(EInvoiceService);
  private service = inject(CustomerService);
  private toaster = inject(ToasterService);
  private priceListService = inject(PriceListService);
  private loyaltyProgramService = inject(LoyaltyProgramService, { optional: true });
  private companyContext = inject(CompanyContextService, { optional: true });

  outstandingInvoices = signal<any[]>([]);
  totalOutstanding = signal(0);
  companies = signal<any[]>([]);
  customerGroups = signal<HierarchyNodeDto[]>([]);
  territories = signal<HierarchyNodeDto[]>([]);
  paymentTerms = signal<PaymentTermsLookupDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  priceLists = signal<any[]>([]);
  loyaltyPrograms = signal<LoyaltyProgramDto[]>([]);
  searchingTaxpayer = signal(false);

  filteredLoyaltyPrograms = computed(() => {
    const companyId = this.form.get('companyId')?.value;
    return this.loyaltyPrograms().filter(p =>
      p.isEnabled !== false && (!companyId || !p.companyId || p.companyId === companyId)
    );
  });

  filteredAccounts = computed(() => {
    const companyId = this.form.get('companyId')?.value;
    const billingCurrency = (this.form.get('defaultCurrency')?.value || '').trim();
    const selectedCompany = this.companies().find((c: any) => c.id === companyId);
    const companyCurrency = selectedCompany?.currencyCode || 'MYR';
    const targetCurrency = billingCurrency || companyCurrency;

    return this.accounts().filter((acc: AccountDto) => {
      if (companyId && acc.companyId && acc.companyId !== companyId) return false;
      if (acc.isGroup) return false;
      if (acc.isActive === false) return false;
      if (acc.accountType !== undefined && acc.accountType !== null && acc.accountType !== 0) return false;
      const accCurrency = (acc.currency || companyCurrency).trim();
      // Per ERPNext PR #64936 (commit 9ecfac159f): offer only accounts matching the party's billing currency (or company currency without one)
      return !targetCurrency || accCurrency.toLowerCase() === targetCurrency.toLowerCase();
    });
  });

  form = this.fb.group({
    companyId: ['', Validators.required],
    name: ['', [Validators.required, Validators.maxLength(200)]],
    customerCode: [''],
    customerGroupId: [null as string | null],
    territoryId: [null as string | null],
    loyaltyProgramId: [null as string | null],
    representsCompanyId: [null as string | null],
    creditLimit: [0, [Validators.min(0)]],
    defaultPaymentTermsTemplateId: [null as string | null],
    defaultPriceListId: [null as string | null],
    defaultReceivableAccountId: [null as string | null],
    defaultCurrency: ['', Validators.maxLength(3)],
    tin: [''],
    registrationNumber: [''],
    sstRegistrationNumber: [''],
    idType: ['BRN'],
    idValue: [''],
    contactPerson: [''],
    phone: ['', Validators.maxLength(20)],
    email: ['', Validators.email],
    address: [''],
    city: [''],
    state: [''],
    postalCode: ['', Validators.maxLength(10)],
    country: ['MYS'],
    isActive: [true],
    restrictToCompanies: [false],
    soRequired: [false],
    isFrozen: [false],
    onHold: [false],
    releaseDate: [null as string | null],
    dnRequired: [false],
    statementFrequency: [null as StatementFrequency | null],
    statementStartDate: [null as string | null],
  });

  /** Statement date of the last scheduled statement email that went out. */
  lastStatementDate = signal<string | null>(null);

  readonly statementFrequencies = [
    { value: StatementFrequency.Daily, label: '::Daily' },
    { value: StatementFrequency.Weekly, label: '::Weekly' },
    { value: StatementFrequency.Biweekly, label: '::EveryTwoWeeks' },
    { value: StatementFrequency.Monthly, label: '::Monthly' },
    { value: StatementFrequency.Quarterly, label: '::Quarterly' },
  ];

  isEditMode = false;
  entityId: string | null = null;

  /** Per MyInvois public/js/customer.js: dynamic label for registration/IC/passport number based on selected ID type. */
  get idValueLabel(): string {
    const type = (this.form.get('idType')?.value || '').trim().toLowerCase();
    switch (type) {
      case 'brn':
        return 'Business Registration Number';
      case 'nric':
      case 'mykad':
        return 'MyKad Number';
      case 'mykas':
        return 'MyKas Number';
      case 'army':
      case 'my tentera':
        return 'My Tentera Number';
      case 'passport':
        return 'Passport Number';
      default:
        return 'Registration / IC / Passport Number';
    }
  }

  ngOnInit(): void {
    this.entityId = this.route.snapshot.paramMap.get('id');
    this.isEditMode = !!this.entityId;

    this.form.get('onHold')?.valueChanges.subscribe(onHold => {
      if (!onHold) {
        this.form.get('releaseDate')?.setValue(null);
      }
    });

    // Scheduled statements need an address to go to and a date to start from
    this.form.get('statementFrequency')?.valueChanges.subscribe(frequency => {
      const scheduled = frequency !== null;
      const email = this.form.get('email')!;
      email.setValidators(scheduled ? [Validators.required, Validators.email] : Validators.email);
      email.updateValueAndValidity();
      const startDate = this.form.get('statementStartDate')!;
      startDate.setValidators(scheduled ? Validators.required : null);
      if (!scheduled) {
        startDate.setValue(null);
      } else if (!startDate.value) {
        startDate.setValue(new Date().toLocaleDateString('en-CA'));
      }
      startDate.updateValueAndValidity();
    });

    const onLookupError = (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));

    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe({ next: res => this.companies.set(res.items ?? []), error: onLookupError });

    this.hierarchyService.getCustomerGroups()
      .subscribe({ next: groups => this.customerGroups.set(groups ?? []), error: onLookupError });

    this.hierarchyService.getTerritories()
      .subscribe({ next: t => this.territories.set(t ?? []), error: onLookupError });

    this.masterDataService.getPaymentTerms()
      .subscribe({ next: terms => this.paymentTerms.set(terms ?? []), error: onLookupError });

    const initialCompanyId = this.form.get('companyId')?.value || this.companyContext?.currentCompanyId?.() || undefined;
    this.loadAccounts(initialCompanyId, onLookupError);

    this.form.get('companyId')?.valueChanges.subscribe(companyId => {
      this.loadAccounts(companyId || undefined, onLookupError);
    });

    this.priceListService.getList({ skipCount: 0, maxResultCount: 100, sorting: 'name asc' })
      .subscribe({ next: res => this.priceLists.set((res.items ?? []).filter((p: any) => p.isSelling && p.isActive)), error: onLookupError });

    this.loyaltyProgramService?.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe({ next: res => this.loyaltyPrograms.set(res.items ?? []), error: () => {} });

    if (this.isEditMode) {
      this.service.get(this.entityId!).subscribe({
        next: (customer) => {
          const patch: any = { ...customer };
          if (customer.releaseDate) {
            patch.releaseDate = customer.releaseDate.split('T')[0];
          }
          patch.statementFrequency = customer.statementFrequency ?? null;
          patch.statementStartDate = customer.statementStartDate?.split('T')[0] ?? null;
          this.lastStatementDate.set(customer.lastStatementDate ?? null);
          this.form.patchValue(patch);
        },
        error: onLookupError,
      });
      // Load outstanding invoices for this customer
      this.reconciliationService.getOutstandingInvoices('Customer', this.entityId!)
        .subscribe({
          next: invoices => {
            const items = invoices ?? [];
            this.outstandingInvoices.set(items);
            this.totalOutstanding.set(items.reduce((sum: number, i: any) => sum + (i.outstandingAmount ?? 0), 0));
          },
          error: onLookupError,
        });
    }
  }

  private loadAccounts(companyId?: string, onError?: (err: any) => void): void {
    this.accountService.getList({ companyId: companyId || undefined, skipCount: 0, maxResultCount: 200, sorting: '' })
      .subscribe({ next: res => this.accounts.set((res.items ?? []).filter((a: any) => !a.isGroup)), error: onError });
  }

  save(): void {
    if (this.form.invalid) {
      this.form.markAllAsTouched();
      return;
    }
    const value = this.form.getRawValue() as any;

    const op = this.isEditMode
      ? this.service.update(this.entityId!, value)
      : this.service.create(value);

    op.subscribe({
      next: () => {
        this.form.markAsPristine();
        this.toaster.success(this.isEditMode ? '::CustomerUpdated' : '::CustomerCreated');
        this.router.navigate(['/customers']);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed')),
    });
  }

  verifyTaxpayer(): void {
    const idType = (this.form.get('idType')?.value || '').trim();
    const idValue = (this.form.get('idValue')?.value || '').trim();
    const taxpayerName = (this.form.get('name')?.value || '').trim();
    const hasIdPair = !!idType && !!idValue;
    if (!hasIdPair && !taxpayerName) {
      this.toaster.warn('::EnterIdTypeAndValueFirst');
      return;
    }
    this.searchingTaxpayer.set(true);
    const customerId = this.isEditMode && this.entityId ? this.entityId : undefined;
    this.einvoiceService.searchTaxpayer({
      idType: hasIdPair ? idType : undefined,
      idValue: hasIdPair ? idValue : undefined,
      taxpayerName: taxpayerName || undefined,
      customerId,
    }).subscribe({
      next: (res) => {
        this.searchingTaxpayer.set(false);
        if (res.isSuccess && res.tin) {
          this.form.patchValue({ tin: res.tin });
          if (res.name && !this.form.get('name')?.value) {
            this.form.patchValue({ name: res.name });
          }
          const tinDisplay = res.name ? `${res.tin} (${res.name})` : (res.tin ?? '');
          this.toaster.success(
            res.isPersisted ? '::TinVerifiedAndSavedMessage' : '::TinVerifiedMessage',
            undefined,
            { messageLocalizationParams: [tinDisplay] }
          );
        } else {
          this.toaster.error(res.errorMessage || '::TaxpayerNotFoundWithId');
        }
      },
      error: (err: any) => {
        this.searchingTaxpayer.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::TaxpayerVerificationFailed'));
      }
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty; }
}
