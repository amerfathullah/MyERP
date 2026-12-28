import { Component, inject, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterModule } from '@angular/router';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService, ConfirmationService, Confirmation } from '@abp/ng.theme.shared';
import { BreadcrumbComponent } from '../../shared/components/breadcrumb/breadcrumb.component';
import { LoadingOverlayComponent } from '../../shared/components/loading-overlay/loading-overlay.component';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { InvoiceDiscountingService } from '../../proxy/accounting/invoice-discounting.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { AccountSubType } from '../../proxy/accounting/account-sub-type.enum';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import type { AccountDto, InvoiceDiscountingDto, InvoiceForDiscountingDto } from '../../proxy/accounting/models';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

const STATUS = ['Draft', 'Sanctioned', 'Disbursed', 'Settled', 'Cancelled'] as const;

interface PledgeRow extends InvoiceForDiscountingDto {
  selected: boolean;
  pledgeAmount: number;
}

@Component({
  selector: 'app-invoice-discounting',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, LocalizationPipe, BreadcrumbComponent, LoadingOverlayComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <app-breadcrumb />
    <div class="container-fluid my-3">
      <div class="card mb-3">
        <div class="card-header d-flex justify-content-between align-items-center">
          <h5 class="mb-0"><i class="fa fa-percent me-2"></i>{{ '::InvoiceDiscounting' | abpLocalization }}</h5>
          @if (!showCreateForm) {
            <button class="btn btn-primary btn-sm" (click)="openCreateForm()">
              <i class="fa fa-plus me-1"></i>{{ '::New' | abpLocalization }}
            </button>
          }
        </div>
      </div>

      @if (showCreateForm) {
        <div class="card mb-3">
          <div class="card-header d-flex justify-content-between align-items-center">
            <h6 class="mb-0">{{ (editingId ? '::EditInvoiceDiscounting' : '::NewInvoiceDiscounting') | abpLocalization }}</h6>
            <button class="btn-close" (click)="closeForm()"></button>
          </div>
          <div class="card-body">
            <div class="row g-3 mb-3">
              <div class="col-md-3">
                <label class="form-label">{{ '::PostingDate' | abpLocalization }}</label>
                <input type="date" class="form-control" [(ngModel)]="draft.postingDate" />
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::ShortTermLoanAccount' | abpLocalization }}</label>
                <select class="form-select" [(ngModel)]="draft.shortTermLoanAccountId">
                  <option value="">-</option>
                  @for (a of loanAccounts; track a.id) { <option [value]="a.id">{{ formatAccount(a) }}</option> }
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::BankAccount' | abpLocalization }}</label>
                <select class="form-select" [(ngModel)]="draft.bankAccountId">
                  <option value="">-</option>
                  @for (a of bankAccounts; track a.id) { <option [value]="a.id">{{ formatAccount(a) }}</option> }
                </select>
              </div>
              <div class="col-md-3">
                <label class="form-label">{{ '::BankChargesAccount' | abpLocalization }}</label>
                <select class="form-select" [(ngModel)]="draft.bankChargesAccountId">
                  <option value="">-</option>
                  @for (a of expenseAccounts; track a.id) { <option [value]="a.id">{{ formatAccount(a) }}</option> }
                </select>
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::AccountsReceivableCreditAccount' | abpLocalization }}</label>
                <select class="form-select" [(ngModel)]="draft.accountsReceivableCreditAccountId">
                  <option value="">-</option>
                  @for (a of receivableAccounts; track a.id) { <option [value]="a.id">{{ formatAccount(a) }}</option> }
                </select>
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::AccountsReceivableDiscountedAccount' | abpLocalization }}</label>
                <select class="form-select" [(ngModel)]="draft.accountsReceivableDiscountedAccountId">
                  <option value="">-</option>
                  @for (a of receivableAccounts; track a.id) { <option [value]="a.id">{{ formatAccount(a) }}</option> }
                </select>
              </div>
              <div class="col-md-4">
                <label class="form-label">{{ '::AccountsReceivableUnpaidAccount' | abpLocalization }}</label>
                <select class="form-select" [(ngModel)]="draft.accountsReceivableUnpaidAccountId">
                  <option value="">-</option>
                  @for (a of receivableAccounts; track a.id) { <option [value]="a.id">{{ formatAccount(a) }}</option> }
                </select>
              </div>
            </div>

            <div class="d-flex flex-wrap justify-content-between align-items-end gap-2 mb-2">
              <h6 class="mb-0">{{ '::EligibleInvoices' | abpLocalization }}</h6>
              <div class="d-flex flex-wrap gap-2 align-items-end">
                <div>
                  <label class="form-label small mb-0">{{ '::FromDate' | abpLocalization }}</label>
                  <input type="date" class="form-control form-control-sm" [(ngModel)]="eligibleFilters.fromDate" />
                </div>
                <div>
                  <label class="form-label small mb-0">{{ '::ToDate' | abpLocalization }}</label>
                  <input type="date" class="form-control form-control-sm" [(ngModel)]="eligibleFilters.toDate" />
                </div>
                <div>
                  <label class="form-label small mb-0">{{ '::MinAmount' | abpLocalization }}</label>
                  <input type="number" class="form-control form-control-sm" style="width:110px" [(ngModel)]="eligibleFilters.minAmount" min="0" />
                </div>
                <div>
                  <label class="form-label small mb-0">{{ '::MaxAmount' | abpLocalization }}</label>
                  <input type="number" class="form-control form-control-sm" style="width:110px" [(ngModel)]="eligibleFilters.maxAmount" min="0" />
                </div>
                <button type="button" class="btn btn-sm btn-outline-secondary" (click)="loadEligibleInvoices()">
                  <i class="fa fa-filter me-1"></i>{{ '::Search' | abpLocalization }}
                </button>
              </div>
            </div>
            @if (loadingEligible) {
              <app-loading-overlay />
            } @else if (eligibleInvoices.length === 0) {
              <p class="text-muted">{{ '::NoEligibleInvoices' | abpLocalization }}</p>
            } @else {
              <table class="table table-sm table-hover mb-2">
                <thead>
                  <tr>
                    <th style="width:40px"></th>
                    <th>{{ '::InvoiceNumber' | abpLocalization }}</th>
                    <th>{{ '::Customer' | abpLocalization }}</th>
                    <th>{{ '::Date' | abpLocalization }}</th>
                    <th class="text-end">{{ '::OutstandingAmount' | abpLocalization }}</th>
                    <th class="text-end">{{ '::PledgeAmount' | abpLocalization }}</th>
                  </tr>
                </thead>
                <tbody>
                  @for (row of eligibleInvoices; track row.invoiceId) {
                    <tr>
                      <td><input type="checkbox" class="form-check-input" [(ngModel)]="row.selected" /></td>
                      <td>{{ row.invoiceNumber }}</td>
                      <td>{{ row.customerName }}</td>
                      <td>{{ row.issueDate | date:'dd/MM/yyyy' }}</td>
                      <td class="text-end">{{ row.outstandingAmount | number:'1.2-2' }}</td>
                      <td class="text-end" style="width:140px">
                        <input type="number" class="form-control form-control-sm text-end"
                          [(ngModel)]="row.pledgeAmount" [disabled]="!row.selected" [max]="row.outstandingAmount" min="0" />
                      </td>
                    </tr>
                  }
                </tbody>
              </table>
              <p class="text-end fw-bold mb-3">{{ '::Total' | abpLocalization }}: {{ selectedTotal() | number:'1.2-2' }}</p>
            }

            <div class="d-flex gap-2">
              <button class="btn btn-primary" [disabled]="creating || selectedTotal() <= 0" (click)="saveDraft()">
                @if (creating) { <span class="spinner-border spinner-border-sm me-1"></span> }
                <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
              </button>
              <button class="btn btn-secondary" (click)="closeForm()">{{ '::Cancel' | abpLocalization }}</button>
            </div>
          </div>
        </div>
      }

      <!-- History -->
      @if (isLoading) { <app-loading-overlay /> }
      @if (!isLoading && items.length === 0 && !showCreateForm) {
        <div class="text-center py-5">
          <i class="fa fa-percent fa-3x text-muted mb-3 d-block"></i>
          <p class="text-muted">{{ '::NoInvoiceDiscountingYet' | abpLocalization }}</p>
        </div>
      } @else if (!isLoading && items.length > 0) {
        <div class="card"><div class="card-body p-0">
          <table class="table table-hover mb-0">
            <thead><tr>
              <th></th>
              <th>{{ '::PostingDate' | abpLocalization }}</th>
              <th class="text-end">{{ '::Amount' | abpLocalization }}</th>
              <th class="text-end">{{ '::BankCharges' | abpLocalization }}</th>
              <th>{{ '::LoanPeriod' | abpLocalization }}</th>
              <th>{{ '::Status' | abpLocalization }}</th>
              <th></th>
            </tr></thead>
            <tbody>
              @for (item of items; track item.id) {
                <tr style="cursor:pointer" (click)="toggleExpand(item)">
                  <td><i class="fa" [ngClass]="expandedId === item.id ? 'fa-chevron-down' : 'fa-chevron-right'"></i></td>
                  <td>{{ item.postingDate | date:'dd/MM/yyyy' }}</td>
                  <td class="text-end">{{ item.totalAmount | number:'1.2-2' }}</td>
                  <td class="text-end">{{ item.bankCharges ? (item.bankCharges | number:'1.2-2') : '—' }}</td>
                  <td>{{ item.loanStartDate ? (item.loanStartDate | date:'dd/MM/yyyy') + ' - ' + (item.loanEndDate | date:'dd/MM/yyyy') : '-' }}</td>
                  <td><span class="badge" [ngClass]="statusClass(item.status)">{{ '::' + STATUS[item.status ?? 0] | abpLocalization }}</span></td>
                  <td (click)="$event.stopPropagation()">
                    <div class="btn-group btn-group-sm">
                      @if (item.status === 0) {
                        <button class="btn btn-outline-secondary" (click)="openEditForm(item)" [title]="'::Edit' | abpLocalization"><i class="fa fa-edit"></i></button>
                        <button class="btn btn-outline-success" (click)="openSubmit(item)" [title]="'::Submit' | abpLocalization"><i class="fa fa-check"></i></button>
                        <button class="btn btn-outline-danger" (click)="deleteDraft(item)" [title]="'::Delete' | abpLocalization"><i class="fa fa-trash"></i></button>
                      }
                      @if (item.status === 1) {
                        <button class="btn btn-outline-primary" (click)="openDisburse(item)" [title]="'::Disburse' | abpLocalization"><i class="fa fa-money-bill-wave"></i></button>
                      }
                      @if (item.status === 2) {
                        <button class="btn btn-outline-info" (click)="openSettle(item)" [title]="'::Settle' | abpLocalization"><i class="fa fa-handshake"></i></button>
                      }
                      @if (item.status === 1 || item.status === 2) {
                        <button class="btn btn-outline-danger" (click)="cancelDoc(item)" [title]="'::Cancel' | abpLocalization"><i class="fa fa-ban"></i></button>
                      }
                    </div>
                  </td>
                </tr>
                @if (expandedId === item.id) {
                  <tr>
                    <td colspan="7" class="bg-light">
                      <div class="p-3">
                        <div class="row g-2 small mb-3">
                          <div class="col-md-4"><span class="text-muted">{{ '::ShortTermLoanAccount' | abpLocalization }}:</span> {{ item.shortTermLoanAccountName || item.shortTermLoanAccountId }}</div>
                          <div class="col-md-4"><span class="text-muted">{{ '::BankAccount' | abpLocalization }}:</span> {{ item.bankAccountName || item.bankAccountId }}</div>
                          <div class="col-md-4"><span class="text-muted">{{ '::BankChargesAccount' | abpLocalization }}:</span> {{ item.bankChargesAccountName || item.bankChargesAccountId }}</div>
                          <div class="col-md-4"><span class="text-muted">{{ '::AccountsReceivableCreditAccount' | abpLocalization }}:</span> {{ item.accountsReceivableCreditAccountName || item.accountsReceivableCreditAccountId }}</div>
                          <div class="col-md-4"><span class="text-muted">{{ '::AccountsReceivableDiscountedAccount' | abpLocalization }}:</span> {{ item.accountsReceivableDiscountedAccountName || item.accountsReceivableDiscountedAccountId }}</div>
                          <div class="col-md-4"><span class="text-muted">{{ '::AccountsReceivableUnpaidAccount' | abpLocalization }}:</span> {{ item.accountsReceivableUnpaidAccountName || item.accountsReceivableUnpaidAccountId }}</div>
                        </div>

                        @if (item.sanctionJournalEntryId || item.disbursementJournalEntryId || item.settlementJournalEntryId) {
                          <div class="d-flex flex-wrap gap-2 mb-3">
                            @if (item.sanctionJournalEntryId) {
                              <a class="btn btn-sm btn-outline-secondary" [routerLink]="['/accounting/journal-entries', item.sanctionJournalEntryId]">
                                <i class="fa fa-book me-1"></i>{{ '::SanctionEntry' | abpLocalization }}
                              </a>
                            }
                            @if (item.disbursementJournalEntryId) {
                              <a class="btn btn-sm btn-outline-primary" [routerLink]="['/accounting/journal-entries', item.disbursementJournalEntryId]">
                                <i class="fa fa-book me-1"></i>{{ '::DisbursementEntry' | abpLocalization }}
                              </a>
                            }
                            @if (item.settlementJournalEntryId) {
                              <a class="btn btn-sm btn-outline-success" [routerLink]="['/accounting/journal-entries', item.settlementJournalEntryId]">
                                <i class="fa fa-book me-1"></i>{{ '::SettlementEntry' | abpLocalization }}
                              </a>
                            }
                          </div>
                        }

                        @if (item.invoices?.length) {
                          <table class="table table-sm mb-3">
                            <thead><tr><th>{{ '::InvoiceNumber' | abpLocalization }}</th><th>{{ '::Customer' | abpLocalization }}</th><th class="text-end">{{ '::PledgedAmount' | abpLocalization }}</th></tr></thead>
                            <tbody>
                              @for (inv of item.invoices; track inv.salesInvoiceId) {
                                <tr>
                                  <td><a [routerLink]="['/sales/invoices', inv.salesInvoiceId]">{{ inv.invoiceNumber }}</a></td>
                                  <td>{{ inv.customerName }}</td>
                                  <td class="text-end">{{ inv.outstandingAmount | number:'1.2-2' }}</td>
                                </tr>
                              }
                            </tbody>
                          </table>
                        }

                        @if (submitTargetId === item.id) {
                          <div class="row g-2 align-items-end">
                            <div class="col-auto">
                              <label class="form-label">{{ '::LoanStartDate' | abpLocalization }}</label>
                              <input type="date" class="form-control form-control-sm" [(ngModel)]="submitForm.loanStartDate" />
                            </div>
                            <div class="col-auto">
                              <label class="form-label">{{ '::LoanPeriodDays' | abpLocalization }}</label>
                              <input type="number" class="form-control form-control-sm" [(ngModel)]="submitForm.loanPeriodDays" min="1" />
                            </div>
                            <div class="col-auto">
                              <button class="btn btn-sm btn-success" (click)="submit(item)">{{ '::Confirm' | abpLocalization }}</button>
                              <button class="btn btn-sm btn-secondary ms-1" (click)="submitTargetId = null">{{ '::Cancel' | abpLocalization }}</button>
                            </div>
                          </div>
                        }

                        @if (disburseTargetId === item.id) {
                          <div class="row g-2 align-items-end">
                            <div class="col-auto">
                              <label class="form-label">{{ '::DisbursementDate' | abpLocalization }}</label>
                              <input type="date" class="form-control form-control-sm" [(ngModel)]="disburseForm.disbursementDate" />
                            </div>
                            <div class="col-auto">
                              <label class="form-label">{{ '::AnnualDiscountRate' | abpLocalization }}</label>
                              <div class="input-group input-group-sm">
                                <input type="number" class="form-control" style="width:90px" [(ngModel)]="annualRateInput" min="0" step="0.1" />
                                <button type="button" class="btn btn-outline-secondary" (click)="calculateCharges(item)">{{ '::CalculateCharges' | abpLocalization }}</button>
                              </div>
                            </div>
                            <div class="col-auto">
                              <label class="form-label">{{ '::BankCharges' | abpLocalization }}</label>
                              <input type="number" class="form-control form-control-sm" [(ngModel)]="disburseForm.bankCharges" min="0" [max]="item.totalAmount ?? null" />
                            </div>
                            <div class="col-auto small text-muted pb-1">
                              {{ '::NetDisbursement' | abpLocalization }}: <strong>{{ ((item.totalAmount ?? 0) - (disburseForm.bankCharges || 0)) | number:'1.2-2' }}</strong>
                            </div>
                            <div class="col-auto">
                              <button class="btn btn-sm btn-success" (click)="disburse(item)">{{ '::Confirm' | abpLocalization }}</button>
                              <button class="btn btn-sm btn-secondary ms-1" (click)="disburseTargetId = null">{{ '::Cancel' | abpLocalization }}</button>
                            </div>
                          </div>
                        }

                        @if (settleTargetId === item.id) {
                          <div class="row g-2 align-items-end">
                            <div class="col-auto">
                              <label class="form-label">{{ '::SettlementDate' | abpLocalization }}</label>
                              <input type="date" class="form-control form-control-sm" [(ngModel)]="settleForm.settlementDate" />
                            </div>
                            <div class="col-auto">
                              <button class="btn btn-sm btn-info text-white" (click)="settle(item)">{{ '::Confirm' | abpLocalization }}</button>
                              <button class="btn btn-sm btn-secondary ms-1" (click)="settleTargetId = null">{{ '::Cancel' | abpLocalization }}</button>
                            </div>
                          </div>
                        }
                      </div>
                    </td>
                  </tr>
                }
              }
            </tbody>
          </table>
        </div></div>
      }
    </div>
  `
})
export class InvoiceDiscountingComponent implements OnInit {
  private invoiceDiscountingService = inject(InvoiceDiscountingService);
  private accountService = inject(AccountService);
  private toaster = inject(ToasterService);
  private confirmation = inject(ConfirmationService);
  private companyContext = inject(CompanyContextService);
  private route = inject(ActivatedRoute, { optional: true });

  items: InvoiceDiscountingDto[] = [];
  accounts: AccountDto[] = [];
  loanAccounts: AccountDto[] = [];
  bankAccounts: AccountDto[] = [];
  expenseAccounts: AccountDto[] = [];
  receivableAccounts: AccountDto[] = [];
  eligibleInvoices: PledgeRow[] = [];
  isLoading = false;
  loadingEligible = false;
  creating = false;
  showCreateForm = false;
  editingId: string | null = null;
  expandedId: string | null = null;
  submitTargetId: string | null = null;
  disburseTargetId: string | null = null;
  settleTargetId: string | null = null;
  preselectInvoiceId: string | null = null;
  STATUS = STATUS;

  draft = {
    postingDate: todayLocalDate(),
    shortTermLoanAccountId: '',
    bankAccountId: '',
    bankChargesAccountId: '',
    accountsReceivableCreditAccountId: '',
    accountsReceivableDiscountedAccountId: '',
    accountsReceivableUnpaidAccountId: '',
  };

  eligibleFilters: { fromDate: string; toDate: string; minAmount: number | null; maxAmount: number | null } = {
    fromDate: '',
    toDate: '',
    minAmount: null,
    maxAmount: null,
  };

  submitForm = { loanStartDate: todayLocalDate(), loanPeriodDays: 90 };
  disburseForm: { bankCharges: number; disbursementDate: string } = { bankCharges: 0, disbursementDate: todayLocalDate() };
  settleForm = { settlementDate: todayLocalDate() };
  annualRateInput = 0;

  ngOnInit() {
    this.loadData();
    const cid = this.companyContext.currentCompanyId() || '';
    this.accountService.getList({ companyId: cid || undefined, skipCount: 0, maxResultCount: 500, sorting: 'accountCode asc' } as any).subscribe({
      next: res => {
        this.accounts = (res.items ?? []).filter(
          (a: any) => !a.isGroup && (!cid || !a.companyId || a.companyId === cid)
        );
        // Same account filters as ERPNext invoice_discounting.js
        this.loanAccounts = this.accounts.filter(a => a.accountType === AccountType.Liability);
        this.bankAccounts = this.accounts.filter(a => a.accountSubType === AccountSubType.BankAccount);
        this.expenseAccounts = this.accounts.filter(a => a.accountType === AccountType.Expense);
        this.receivableAccounts = this.accounts.filter(a => a.accountSubType === AccountSubType.AccountsReceivable);
      },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });

    const qpInvoiceId = this.route?.snapshot?.queryParamMap?.get('salesInvoiceId');
    if (qpInvoiceId) {
      this.preselectInvoiceId = qpInvoiceId;
      this.openCreateForm();
    }
  }

  formatAccount(a: AccountDto): string {
    return a.accountCode ? `${a.accountCode} - ${a.accountName}` : (a.accountName ?? '');
  }

  loadData() {
    this.isLoading = true;
    const cid = this.companyContext.currentCompanyId();
    this.invoiceDiscountingService.getList({ maxResultCount: 50 } as any, cid || undefined).subscribe({
      next: res => { this.items = res.items ?? []; this.isLoading = false; },
      error: (err: any) => {
        this.isLoading = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      }
    });
  }

  openCreateForm() {
    this.editingId = null;
    this.draft = {
      postingDate: todayLocalDate(),
      shortTermLoanAccountId: '',
      bankAccountId: '',
      bankChargesAccountId: '',
      accountsReceivableCreditAccountId: '',
      accountsReceivableDiscountedAccountId: '',
      accountsReceivableUnpaidAccountId: '',
    };
    this.showCreateForm = true;
    this.expandedId = null;
    this.loadEligibleInvoices();
  }

  openEditForm(item: InvoiceDiscountingDto) {
    this.editingId = item.id ?? null;
    this.draft = {
      postingDate: item.postingDate ? item.postingDate.split('T')[0] : todayLocalDate(),
      shortTermLoanAccountId: item.shortTermLoanAccountId ?? '',
      bankAccountId: item.bankAccountId ?? '',
      bankChargesAccountId: item.bankChargesAccountId ?? '',
      accountsReceivableCreditAccountId: item.accountsReceivableCreditAccountId ?? '',
      accountsReceivableDiscountedAccountId: item.accountsReceivableDiscountedAccountId ?? '',
      accountsReceivableUnpaidAccountId: item.accountsReceivableUnpaidAccountId ?? '',
    };
    this.showCreateForm = true;
    this.expandedId = null;
    this.loadEligibleInvoices(item.invoices ?? []);
  }

  closeForm() {
    this.showCreateForm = false;
    this.editingId = null;
    this.preselectInvoiceId = null;
  }

  loadEligibleInvoices(existingPledged: Array<{ salesInvoiceId?: string; invoiceNumber?: string | null; customerId?: string; customerName?: string | null; outstandingAmount?: number }> = []) {
    const cid = this.companyContext.currentCompanyId();
    if (!cid) {
      this.toaster.warn('::SelectCompanyFirst');
      return;
    }
    this.loadingEligible = true;
    this.invoiceDiscountingService.getEligibleInvoices(
      cid,
      undefined,
      this.eligibleFilters.fromDate || undefined,
      this.eligibleFilters.toDate || undefined,
      this.eligibleFilters.minAmount ?? undefined,
      this.eligibleFilters.maxAmount ?? undefined,
    ).subscribe({
      next: res => {
        const rows: PledgeRow[] = (res ?? []).map(r => ({
          ...r,
          selected: !!this.preselectInvoiceId && r.invoiceId === this.preselectInvoiceId,
          pledgeAmount: r.outstandingAmount ?? 0,
        }));
        const existingMap = new Map(rows.map(r => [r.invoiceId, r]));
        for (const pledged of existingPledged) {
          if (!pledged.salesInvoiceId) continue;
          const match = existingMap.get(pledged.salesInvoiceId);
          if (match) {
            match.selected = true;
            match.pledgeAmount = pledged.outstandingAmount ?? match.pledgeAmount;
          } else {
            rows.unshift({
              invoiceId: pledged.salesInvoiceId,
              invoiceNumber: pledged.invoiceNumber ?? '',
              customerId: pledged.customerId ?? '',
              customerName: pledged.customerName ?? '',
              outstandingAmount: pledged.outstandingAmount ?? 0,
              selected: true,
              pledgeAmount: pledged.outstandingAmount ?? 0,
            });
          }
        }
        this.eligibleInvoices = rows;
        this.loadingEligible = false;
      },
      error: (err: any) => {
        this.loadingEligible = false;
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
      },
    });
  }

  selectedTotal(): number {
    return this.eligibleInvoices.filter(r => r.selected).reduce((sum, r) => sum + (r.pledgeAmount || 0), 0);
  }

  createDraft() {
    this.saveDraft();
  }

  saveDraft() {
    const cid = this.companyContext.currentCompanyId();
    const selected = this.eligibleInvoices.filter(r => r.selected && r.pledgeAmount > 0);
    if (selected.length === 0) return;

    const payload = {
      companyId: cid,
      postingDate: this.draft.postingDate,
      shortTermLoanAccountId: this.draft.shortTermLoanAccountId,
      bankAccountId: this.draft.bankAccountId,
      bankChargesAccountId: this.draft.bankChargesAccountId,
      accountsReceivableCreditAccountId: this.draft.accountsReceivableCreditAccountId,
      accountsReceivableDiscountedAccountId: this.draft.accountsReceivableDiscountedAccountId,
      accountsReceivableUnpaidAccountId: this.draft.accountsReceivableUnpaidAccountId,
      invoices: selected.map(r => ({ salesInvoiceId: r.invoiceId!, outstandingAmount: r.pledgeAmount })),
    };

    this.creating = true;
    const req$ = this.editingId
      ? this.invoiceDiscountingService.update(this.editingId, payload)
      : this.invoiceDiscountingService.create(payload);

    req$.subscribe({
      next: () => {
        this.toaster.success(this.editingId ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.creating = false;
        this.closeForm();
        this.loadData();
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed'));
        this.creating = false;
      },
    });
  }

  deleteDraft(item: InvoiceDiscountingDto) {
    this.confirmation.warn('::DeleteConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.invoiceDiscountingService.delete(item.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyDeleted'); this.loadData(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  toggleExpand(item: InvoiceDiscountingDto) {
    this.expandedId = this.expandedId === item.id ? null : (item.id ?? null);
    this.submitTargetId = null;
    this.disburseTargetId = null;
    this.settleTargetId = null;
  }

  openSubmit(item: InvoiceDiscountingDto) {
    this.expandedId = item.id ?? null;
    this.submitTargetId = item.id ?? null;
    this.disburseTargetId = null;
    this.settleTargetId = null;
  }

  submit(item: InvoiceDiscountingDto) {
    this.invoiceDiscountingService.submit(item.id!, this.submitForm).subscribe({
      next: () => { this.toaster.success('::SuccessfullySubmitted'); this.submitTargetId = null; this.loadData(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  openDisburse(item: InvoiceDiscountingDto) {
    this.expandedId = item.id ?? null;
    this.disburseTargetId = item.id ?? null;
    this.submitTargetId = null;
    this.settleTargetId = null;
    this.annualRateInput = 0;
    this.disburseForm = {
      bankCharges: 0,
      disbursementDate: item.loanStartDate ? item.loanStartDate.split('T')[0] : todayLocalDate(),
    };
  }

  calculateCharges(item: InvoiceDiscountingDto) {
    if (!item.totalAmount || !this.annualRateInput || !item.loanPeriodDays) return;
    this.invoiceDiscountingService.calculate({
      totalOutstanding: item.totalAmount,
      annualDiscountRate: this.annualRateInput,
      daysToMaturity: item.loanPeriodDays,
    }).subscribe({
      next: res => { this.disburseForm.bankCharges = res.discountCharge ?? 0; },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  disburse(item: InvoiceDiscountingDto) {
    this.invoiceDiscountingService.disburse(item.id!, {
      bankCharges: this.disburseForm.bankCharges,
      disbursementDate: this.disburseForm.disbursementDate || null,
    }).subscribe({
      next: () => { this.toaster.success('::SuccessfullyDisbursed'); this.disburseTargetId = null; this.loadData(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  openSettle(item: InvoiceDiscountingDto) {
    this.expandedId = item.id ?? null;
    this.settleTargetId = item.id ?? null;
    this.submitTargetId = null;
    this.disburseTargetId = null;
    this.settleForm = { settlementDate: todayLocalDate() };
  }

  settle(item: InvoiceDiscountingDto) {
    this.invoiceDiscountingService.settle(item.id!, this.settleForm.settlementDate || undefined).subscribe({
      next: () => { this.toaster.success('::SuccessfullyClosed'); this.settleTargetId = null; this.loadData(); },
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  cancelDoc(item: InvoiceDiscountingDto) {
    this.confirmation.warn('::CancelConfirmation', '::AreYouSure').subscribe(status => {
      if (status !== Confirmation.Status.confirm) return;
      this.invoiceDiscountingService.cancel(item.id!).subscribe({
        next: () => { this.toaster.success('::SuccessfullyCancelled'); this.loadData(); },
        error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
      });
    });
  }

  statusClass(status?: number): string {
    return ['bg-warning text-dark', 'bg-info', 'bg-primary', 'bg-success', 'bg-secondary'][status ?? 0];
  }
}
