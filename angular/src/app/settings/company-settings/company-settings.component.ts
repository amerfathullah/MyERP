import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { ReactiveFormsModule, FormBuilder } from '@angular/forms';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { CompanyService } from '../../proxy/core/company.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import type { CompanyDto } from '../../proxy/core/models';
import type { AccountDto, CostCenterDto } from '../../proxy/accounting/models';
import { AutoErrFrequency } from '../../proxy/accounting/auto-err-frequency.enum';
import { ValuationMethod } from '../../proxy/inventory/valuation-method.enum';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

@Component({
  selector: 'app-company-settings',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, PageModule, LocalizationPipe],
  templateUrl: './company-settings.component.html',
  changeDetection: ChangeDetectionStrategy.Eager,
  styleUrls: ['./company-settings.component.scss'],
})
export class CompanySettingsComponent implements OnInit {
  private fb = inject(FormBuilder);
  private companyService = inject(CompanyService);
  private accountService = inject(AccountService);
  private costCenterService = inject(CostCenterService);
  private toaster = inject(ToasterService);

  companies = signal<CompanyDto[]>([]);
  accounts = signal<AccountDto[]>([]);
  costCenters = signal<CostCenterDto[]>([]);
  selectedCompany = signal<CompanyDto | null>(null);
  isLoading = signal(false);
  readonly AutoErrFrequency = AutoErrFrequency;

  form = this.fb.group({
    defaultCurrency: ['MYR'],
    fiscalYearStartMonth: [1],
    stockFrozenUpto: [''],
    accountsFrozenTillDate: [''],
    enablePerpetualInventory: [true],
    defaultValuationMethod: ['FIFO'],
    overDeliveryAllowance: [0],
    overBillingAllowance: [0],
    defaultReceivableAccountId: [''],
    defaultPayableAccountId: [''],
    defaultIncomeAccountId: [''],
    defaultExpenseAccountId: [''],
    defaultTaxPayableAccountId: [''],
    defaultBankAccountId: [''],
    roleAllowedForFrozenEntries: [''],
    defaultInventoryAccountId: [''],
    expensesAddedToStockAccountId: [''],
    expensesAddedToStockContraAccountId: [''],
    depreciationExpenseAccountId: [''],
    accumulatedDepreciationAccountId: [''],
    disposalAccountId: [''],
    exchangeGainLossAccountId: [''],
    unrealizedExchangeGainLossAccountId: [''],
    autoExchangeRateRevaluation: [false],
    autoErrFrequency: [AutoErrFrequency.Daily],
    submitErrJournals: [false],
    defaultCostCenterId: [''],
    roundOffAccountId: [''],
    roundOffForOpeningAccountId: [''],
  });

  ngOnInit(): void {
    this.companyService.getList({ skipCount: 0, maxResultCount: 100, sorting: '' })
      .subscribe(res => this.companies.set(res.items ?? []));
  }

  onCompanySelect(companyId: string): void {
    const company = this.companies().find(c => c.id === companyId);
    if (!company) return;
    this.selectedCompany.set(company);
    this.form.patchValue({
      defaultCurrency: company.currencyCode ?? 'MYR',
      stockFrozenUpto: company.stockFrozenUpto?.substring(0, 10) ?? '',
      accountsFrozenTillDate: company.accountsFrozenTillDate?.substring(0, 10) ?? '',
      enablePerpetualInventory: company.enablePerpetualInventory ?? true,
      defaultValuationMethod: company.defaultValuationMethod != null
        ? ValuationMethod[company.defaultValuationMethod]
        : 'FIFO',
      overDeliveryAllowance: company.overDeliveryReceiptAllowance ?? 0,
      overBillingAllowance: company.overBillingAllowance ?? 0,
      defaultReceivableAccountId: company.defaultReceivableAccountId ?? '',
      defaultPayableAccountId: company.defaultPayableAccountId ?? '',
      defaultIncomeAccountId: company.defaultIncomeAccountId ?? '',
      defaultExpenseAccountId: company.defaultExpenseAccountId ?? '',
      defaultTaxPayableAccountId: company.defaultTaxPayableAccountId ?? '',
      defaultBankAccountId: company.defaultBankAccountId ?? '',
      roleAllowedForFrozenEntries: company.roleAllowedForFrozenEntries ?? '',
      defaultInventoryAccountId: company.defaultInventoryAccountId ?? '',
      expensesAddedToStockAccountId: company.expensesAddedToStockAccountId ?? '',
      expensesAddedToStockContraAccountId: company.expensesAddedToStockContraAccountId ?? '',
      depreciationExpenseAccountId: company.depreciationExpenseAccountId ?? '',
      accumulatedDepreciationAccountId: company.accumulatedDepreciationAccountId ?? '',
      disposalAccountId: company.disposalAccountId ?? '',
      exchangeGainLossAccountId: company.exchangeGainLossAccountId ?? '',
      unrealizedExchangeGainLossAccountId: company.unrealizedExchangeGainLossAccountId ?? '',
      autoExchangeRateRevaluation: company.autoExchangeRateRevaluation ?? false,
      autoErrFrequency: company.autoErrFrequency ?? AutoErrFrequency.Daily,
      submitErrJournals: company.submitErrJournals ?? false,
      defaultCostCenterId: company.defaultCostCenterId ?? '',
      roundOffAccountId: company.roundOffAccountId ?? '',
      roundOffForOpeningAccountId: company.roundOffForOpeningAccountId ?? '',
    });
    // Load non-group accounts and cost centers for this company
    this.accountService.getList({ companyId, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any)
      .subscribe(res => this.accounts.set(
        (res.items ?? []).filter((a: any) => !a.isGroup && (!companyId || !a.companyId || a.companyId === companyId))
      ));
    this.costCenterService.getList({ companyId, skipCount: 0, maxResultCount: 200, sorting: 'name asc' } as any)
      .subscribe(res => this.costCenters.set(
        (res.items ?? []).filter((cc: any) => !cc.isGroup && (!companyId || !cc.companyId || cc.companyId === companyId))
      ));
  }

  save(): void {
    const company = this.selectedCompany();
    if (!company) return;
    this.isLoading.set(true);
    const values = this.form.getRawValue();
    this.companyService.updateSettings(company.id!, values as any).subscribe({
      next: () => { this.toaster.success('::SuccessfullySaved'); this.isLoading.set(false); },
      error: (err: any) => { this.toaster.error(extractAbpErrorMessage(err, '::SaveFailed')); this.isLoading.set(false); },
    });
  }
}
