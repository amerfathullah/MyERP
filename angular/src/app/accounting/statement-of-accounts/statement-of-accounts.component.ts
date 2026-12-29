import { Component, inject, signal, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { LocalizationPipe, LocalizationService } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { StatementOfAccountsService } from '../../proxy/accounting/statement-of-accounts.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { CompanyCurrencyPipe } from '../../shared/pipes/company-currency.pipe';
import { CustomerService } from '../../proxy/sales/customer.service';
import { SupplierService } from '../../proxy/purchasing/supplier.service';
import { DocumentEmailService } from '../../proxy/sales/document-email.service';
import { exportToCsv } from '../../shared/utils/csv-export';
import { firstDayOfYearLocalDate, todayLocalDate } from '../../shared/utils/date-defaults.util';
import type {
  BatchStatementOfAccountsResultDto,
  PartyStatementSummaryDto,
  StatementOfAccountsDto,
  SupplierStatementDto,
} from '../../proxy/accounting/models';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';

export function buildBatchStatementCsvRows(
  statements: PartyStatementSummaryDto[] | undefined,
): Record<string, string | number>[] {
  return (statements ?? []).map(s => ({
    Party: s.partyName ?? '',
    'Party Type': s.partyType ?? '',
    Opening: (s.openingBalance ?? 0).toFixed(2),
    Invoiced: (s.invoicedAmount ?? 0).toFixed(2),
    Paid: (s.paidAmount ?? 0).toFixed(2),
    Closing: (s.closingBalance ?? 0).toFixed(2),
    '0-30': (s.aging?.current_0_30 ?? 0).toFixed(2),
    '31-60': (s.aging?.age_31_60 ?? 0).toFixed(2),
    '61-90': (s.aging?.age_61_90 ?? 0).toFixed(2),
    '91-120': (s.aging?.age_91_120 ?? 0).toFixed(2),
    '120+': (s.aging?.age_120_Plus ?? 0).toFixed(2),
  }));
}

@Component({
  standalone: true,
  imports: [CommonModule, FormsModule, LocalizationPipe, CompanyCurrencyPipe],
  selector: 'app-statement-of-accounts',
  template: `
    <div class="card">
      <div class="card-header d-flex justify-content-between align-items-center">
        <h5 class="mb-0"><i class="fa fa-file-contract me-2"></i>{{ '::StatementOfAccounts' | abpLocalization }}</h5>
        @if ((viewMode === 'single' && (customerResult() || supplierResult())) || (viewMode === 'batch' && batchResult())) {
          <div class="btn-group btn-group-sm">
            <button class="btn btn-outline-secondary" (click)="viewMode === 'batch' ? exportBatchCsv() : exportCsv()">
              <i class="fa fa-download me-1"></i>{{ '::ExportCSV' | abpLocalization }}
            </button>
            @if (viewMode === 'single') {
              @if (canEmailStatement()) {
                <button class="btn btn-outline-success" (click)="openEmailDialog()">
                  <i class="fa fa-envelope me-1"></i>{{ '::SendEmail' | abpLocalization }}
                </button>
              }
              <button class="btn btn-outline-primary" (click)="printStatement()">
                <i class="fa fa-print me-1"></i>{{ '::Print' | abpLocalization }}
              </button>
            }
          </div>
        }
      </div>
      <div class="card-body">
        <!-- View Mode & Party Type Tabs -->
        <div class="d-flex flex-wrap justify-content-between align-items-center gap-2 mb-3">
          <ul class="nav nav-tabs mb-0">
            <li class="nav-item">
              <a class="nav-link" [class.active]="partyType === 'Customer'" (click)="switchPartyType('Customer')" role="button">
                <i class="fa fa-users me-1"></i>{{ '::Receivables' | abpLocalization }}
              </a>
            </li>
            <li class="nav-item">
              <a class="nav-link" [class.active]="partyType === 'Supplier'" (click)="switchPartyType('Supplier')" role="button">
                <i class="fa fa-building me-1"></i>{{ '::Payables' | abpLocalization }}
              </a>
            </li>
          </ul>
          <div class="btn-group btn-group-sm">
            <button type="button" class="btn"
                    [class.btn-primary]="viewMode === 'single'"
                    [class.btn-outline-primary]="viewMode !== 'single'"
                    (click)="viewMode = 'single'">
              {{ '::Party' | abpLocalization }}
            </button>
            <button type="button" class="btn"
                    [class.btn-primary]="viewMode === 'batch'"
                    [class.btn-outline-primary]="viewMode !== 'batch'"
                    (click)="viewMode = 'batch'">
              {{ '::BatchStatements' | abpLocalization }}
            </button>
          </div>
        </div>

        <!-- Filters -->
        <div class="row g-2 mb-3 align-items-end">
          @if (viewMode === 'single') {
            <div class="col-md-4">
              <label class="form-label">{{ partyType === 'Customer' ? ('::Customer' | abpLocalization) : ('::Supplier' | abpLocalization) }}</label>
              <select class="form-select form-select-sm" [(ngModel)]="partyId" (ngModelChange)="onPartyChanged()">
                <option value="">-- {{ '::Select' | abpLocalization }} --</option>
                @if (partyType === 'Customer') {
                  @for (c of customers(); track c.id) {
                    <option [value]="c.id">{{ c.name }}</option>
                  }
                } @else {
                  @for (s of suppliers(); track s.id) {
                    <option [value]="s.id">{{ s.name }}</option>
                  }
                }
              </select>
            </div>
          } @else {
            <div class="col-md-4 d-flex gap-3 align-items-center pb-1">
              <div class="form-check mb-0">
                <input class="form-check-input" type="checkbox" id="includeZeroBal" [(ngModel)]="includeZeroBalance" />
                <label class="form-check-label small" for="includeZeroBal">{{ '::IncludeZeroBalance' | abpLocalization }}</label>
              </div>
              <div class="form-check mb-0">
                <input class="form-check-input" type="checkbox" id="includeAgingCheck" [(ngModel)]="includeAging" />
                <label class="form-check-label small" for="includeAgingCheck">{{ '::IncludeAging' | abpLocalization }}</label>
              </div>
            </div>
          }
          <div class="col-md-3">
            <label class="form-label">{{ '::From' | abpLocalization }}</label>
            <input type="date" class="form-control form-control-sm" [(ngModel)]="fromDate">
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::To' | abpLocalization }}</label>
            <input type="date" class="form-control form-control-sm" [(ngModel)]="toDate">
          </div>
          <div class="col-md-2 d-flex align-items-end">
            @if (viewMode === 'single') {
              <button class="btn btn-primary btn-sm w-100" (click)="generate()" [disabled]="!partyId || isLoading()">
                @if (isLoading()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::GenerateReport' | abpLocalization }}
              </button>
            } @else {
              <button class="btn btn-primary btn-sm w-100" (click)="generateBatch()" [disabled]="isLoading()">
                @if (isLoading()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                {{ '::GenerateReport' | abpLocalization }}
              </button>
            }
          </div>
        </div>

        @if (viewMode === 'single') {
          <!-- Customer Statement -->
          @if (partyType === 'Customer' && customerResult(); as r) {
            <ng-container *ngTemplateOutlet="statementView; context: { $implicit: r }"></ng-container>
          }

          <!-- Supplier Statement -->
          @if (partyType === 'Supplier' && supplierResult(); as r) {
            <ng-container *ngTemplateOutlet="statementView; context: { $implicit: r }"></ng-container>
          }

          @if (!customerResult() && !supplierResult()) {
            <div class="text-center text-muted py-5">
              <i class="fa fa-file-contract fa-3x mb-3 opacity-25"></i>
              <p>{{ '::SelectCustomerToGenerateStatement' | abpLocalization }}</p>
            </div>
          }
        } @else {
          @if (batchResult(); as batch) {
            <div class="row g-2 mb-3">
              <div class="col-md-2">
                <div class="border rounded p-2 text-center">
                  <small class="text-muted">{{ '::Parties' | abpLocalization }}</small>
                  <div class="fw-bold">{{ batch.statements?.length ?? 0 }}</div>
                </div>
              </div>
              <div class="col-md-2">
                <div class="border rounded p-2 text-center">
                  <small class="text-muted">{{ '::OpeningBalance' | abpLocalization }}</small>
                  <div class="fw-bold">{{ (batch.totalOpeningBalance ?? 0) | number:'1.2-2' }}</div>
                </div>
              </div>
              <div class="col-md-3">
                <div class="border rounded p-2 text-center">
                  <small class="text-muted">{{ '::TotalInvoiced' | abpLocalization }}</small>
                  <div class="fw-bold text-primary">{{ (batch.totalInvoiced ?? 0) | number:'1.2-2' }}</div>
                </div>
              </div>
              <div class="col-md-2">
                <div class="border rounded p-2 text-center">
                  <small class="text-muted">{{ '::TotalPaid' | abpLocalization }}</small>
                  <div class="fw-bold text-success">{{ (batch.totalPaid ?? 0) | number:'1.2-2' }}</div>
                </div>
              </div>
              <div class="col-md-3">
                <div class="border rounded p-2 text-center bg-light">
                  <small class="text-muted">{{ '::ClosingBalance' | abpLocalization }}</small>
                  <div class="fw-bold" [class.text-danger]="(batch.totalClosingBalance ?? 0) > 0">
                    {{ (batch.totalClosingBalance ?? 0) | number:'1.2-2' }}
                  </div>
                </div>
              </div>
            </div>

            <div class="table-responsive">
              <table class="table table-sm table-hover mb-0">
                <thead class="table-light">
                  <tr>
                    <th>{{ '::Party' | abpLocalization }}</th>
                    <th class="text-end">{{ '::OpeningBalance' | abpLocalization }}</th>
                    <th class="text-end">{{ '::InvoicedAmount' | abpLocalization }}</th>
                    <th class="text-end">{{ '::PaidAmount' | abpLocalization }}</th>
                    <th class="text-end">{{ '::ClosingBalance' | abpLocalization }}</th>
                    @if (includeAging) {
                      <th class="text-end">0-30</th>
                      <th class="text-end">31-60</th>
                      <th class="text-end">61-90</th>
                      <th class="text-end">91-120</th>
                      <th class="text-end">120+</th>
                    }
                  </tr>
                </thead>
                <tbody>
                  @for (s of batch.statements ?? []; track s.partyId ?? $index) {
                    <tr style="cursor: pointer;" (click)="openPartyFromBatch(s)">
                      <td class="fw-medium">{{ s.partyName }}</td>
                      <td class="text-end font-monospace">{{ (s.openingBalance ?? 0) | number:'1.2-2' }}</td>
                      <td class="text-end font-monospace">{{ (s.invoicedAmount ?? 0) | number:'1.2-2' }}</td>
                      <td class="text-end font-monospace text-success">{{ (s.paidAmount ?? 0) | number:'1.2-2' }}</td>
                      <td class="text-end font-monospace fw-bold" [class.text-danger]="(s.closingBalance ?? 0) > 0">
                        {{ (s.closingBalance ?? 0) | number:'1.2-2' }}
                      </td>
                      @if (includeAging) {
                        <td class="text-end font-monospace">{{ (s.aging?.current_0_30 ?? 0) | number:'1.2-2' }}</td>
                        <td class="text-end font-monospace">{{ (s.aging?.age_31_60 ?? 0) | number:'1.2-2' }}</td>
                        <td class="text-end font-monospace">{{ (s.aging?.age_61_90 ?? 0) | number:'1.2-2' }}</td>
                        <td class="text-end font-monospace">{{ (s.aging?.age_91_120 ?? 0) | number:'1.2-2' }}</td>
                        <td class="text-end font-monospace">{{ (s.aging?.age_120_Plus ?? 0) | number:'1.2-2' }}</td>
                      }
                    </tr>
                  }
                </tbody>
              </table>
            </div>
          } @else {
            <div class="text-center text-muted py-5">
              <i class="fa fa-layer-group fa-3x mb-3 opacity-25"></i>
              <p>{{ '::GenerateReport' | abpLocalization }}</p>
            </div>
          }
        }
      </div>
    </div>

    <!-- Reusable statement template -->
    <ng-template #statementView let-r>
      <!-- KPI Cards -->
      <div class="row g-2 mb-3">
        <div class="col-md-3">
          <div class="border rounded p-2 text-center">
            <small class="text-muted">{{ '::OpeningBalance' | abpLocalization }}</small>
            <div class="fw-bold">{{ r.openingBalance | number:'1.2-2' }}</div>
          </div>
        </div>
        <div class="col-md-3">
          <div class="border rounded p-2 text-center">
            <small class="text-muted">{{ '::TotalDebit' | abpLocalization }}</small>
            <div class="fw-bold text-primary">{{ (r.totalDebit ?? r.totalPaid) | number:'1.2-2' }}</div>
          </div>
        </div>
        <div class="col-md-3">
          <div class="border rounded p-2 text-center">
            <small class="text-muted">{{ '::TotalCredit' | abpLocalization }}</small>
            <div class="fw-bold text-success">{{ (r.totalCredit ?? r.totalInvoiced) | number:'1.2-2' }}</div>
          </div>
        </div>
        <div class="col-md-3">
          <div class="border rounded p-2 text-center bg-light">
            <small class="text-muted">{{ '::ClosingBalance' | abpLocalization }}</small>
            <div class="fw-bold" [class.text-danger]="(r.closingBalance ?? 0) > 0">
              {{ r.closingBalance | number:'1.2-2' }}
            </div>
          </div>
        </div>
      </div>

      <!-- Aging Summary (quick view within statement) -->
      @if (getOverdueEntries(r).length > 0) {
        <div class="alert alert-warning d-flex align-items-center mb-3">
          <i class="fa fa-exclamation-triangle me-2"></i>
          <span>
            <strong>{{ getOverdueEntries(r).length }}</strong> {{ '::OverdueInvoices' | abpLocalization }}
            — {{ '::TotalOutstanding' | abpLocalization }}: <strong>{{ '' | companyCurrency }} {{ getOverdueTotal(r) | number:'1.2-2' }}</strong>
          </span>
        </div>
      }

      <!-- Statement Table -->
      <div class="table-responsive">
        <table class="table table-sm table-hover">
          <thead class="table-light">
            <tr>
              <th>{{ '::Date' | abpLocalization }}</th>
              <th>{{ '::VoucherType' | abpLocalization }}</th>
              <th>{{ '::VoucherNumber' | abpLocalization }}</th>
              <th class="text-end">{{ '::Debit' | abpLocalization }}</th>
              <th class="text-end">{{ '::Credit' | abpLocalization }}</th>
              <th class="text-end">{{ '::Balance' | abpLocalization }}</th>
            </tr>
          </thead>
          <tbody>
            <tr class="table-secondary">
              <td colspan="3"><strong>{{ '::OpeningBalance' | abpLocalization }}</strong></td>
              <td></td><td></td>
              <td class="text-end"><strong>{{ r.openingBalance | number:'1.2-2' }}</strong></td>
            </tr>
            @if ((r.entries?.length ?? 0) === 0) {
              <tr>
                <td colspan="6" class="text-center text-muted py-3">
                  <i class="fa fa-info-circle me-1"></i>{{ '::NoRecordsFound' | abpLocalization }}
                </td>
              </tr>
            }
            @for (entry of r.entries; track $index) {
              <tr [class.table-danger]="isEntryOverdue(entry)">
                <td>{{ entry.date | date:'dd/MM/yyyy' }}</td>
                <td>
                  <span class="badge" [class]="getEntryBadgeClass(entry)">
                    {{ entry.documentType }}
                  </span>
                </td>
                <td>{{ entry.documentNumber }}</td>
                <td class="text-end">{{ entry.debitAmount ? (entry.debitAmount | number:'1.2-2') : '' }}</td>
                <td class="text-end text-success">{{ entry.creditAmount ? (entry.creditAmount | number:'1.2-2') : '' }}</td>
                <td class="text-end fw-bold" [class.text-danger]="(entry.runningBalance ?? 0) > 0">
                  {{ entry.runningBalance | number:'1.2-2' }}
                </td>
              </tr>
            }
            <tr class="table-dark">
              <td colspan="3"><strong>{{ '::ClosingBalance' | abpLocalization }}</strong></td>
              <td class="text-end"><strong>{{ ((r.totalDebit ?? r.totalPaid) ?? 0) | number:'1.2-2' }}</strong></td>
              <td class="text-end"><strong>{{ ((r.totalCredit ?? r.totalInvoiced) ?? 0) | number:'1.2-2' }}</strong></td>
              <td class="text-end"><strong>{{ r.closingBalance | number:'1.2-2' }}</strong></td>
            </tr>
          </tbody>
        </table>
      </div>

      <!-- Transaction Count Summary -->
      <div class="text-muted small mt-2">
        {{ r.entries?.length ?? 0 }} {{ '::Entries' | abpLocalization }} |
        {{ '::From' | abpLocalization }}: {{ fromDate | date:'dd/MM/yyyy' }}
        {{ '::To' | abpLocalization }}: {{ toDate | date:'dd/MM/yyyy' }}
      </div>
    </ng-template>

    <!-- Email Dialog -->
    @if (showEmailDialog()) {
      <div class="modal show d-block" tabindex="-1" style="background: rgba(0,0,0,0.5)">
        <div class="modal-dialog">
          <div class="modal-content">
            <div class="modal-header">
              <h6 class="modal-title"><i class="fa fa-envelope me-2"></i>{{ '::SendStatement' | abpLocalization }}</h6>
              <button type="button" class="btn-close" (click)="showEmailDialog.set(false)"></button>
            </div>
            <div class="modal-body">
              <div class="mb-3">
                <label class="form-label">{{ '::RecipientEmail' | abpLocalization }}</label>
                <input type="email" class="form-control" [(ngModel)]="emailRecipient"
                  [placeholder]="'::Placeholder:Email' | abpLocalization">
              </div>
              <div class="mb-3">
                <label class="form-label">{{ '::CcEmails' | abpLocalization }}</label>
                <input type="text" class="form-control" [(ngModel)]="emailCc"
                  [placeholder]="'::Placeholder:CommaSeparatedEmails' | abpLocalization">
              </div>
              <div class="form-check mb-3">
                <input type="checkbox" class="form-check-input" id="attachPdf" [(ngModel)]="attachPdf">
                <label class="form-check-label" for="attachPdf">{{ '::AttachPdf' | abpLocalization }}</label>
              </div>
            </div>
            <div class="modal-footer">
              <button class="btn btn-secondary btn-sm" (click)="showEmailDialog.set(false)">{{ '::Cancel' | abpLocalization }}</button>
              <button class="btn btn-success btn-sm" (click)="sendEmail()" [disabled]="!emailRecipient || isSendingEmail()">
                @if (isSendingEmail()) { <i class="fa fa-spinner fa-spin me-1"></i> }
                <i class="fa fa-paper-plane me-1"></i>{{ '::Send' | abpLocalization }}
              </button>
            </div>
          </div>
        </div>
      </div>
    }

    <!-- Print Layout (hidden on screen, visible only in print) -->
    @if (customerResult() || supplierResult()) {
      <div class="d-none d-print-block soa-print-layout">
        <div class="text-center mb-4">
          <h4>{{ '::StatementOfAccount' | abpLocalization }}</h4>
          <p class="mb-0">{{ getPartyName() }}</p>
          <small>{{ '::From' | abpLocalization }}: {{ fromDate }} — {{ '::To' | abpLocalization }}: {{ toDate }}</small>
        </div>
        <table class="table table-bordered table-sm" style="font-size: 11px;">
          <thead>
            <tr class="table-dark">
              <th>{{ '::Date' | abpLocalization }}</th><th>{{ '::Type' | abpLocalization }}</th><th>{{ '::Number' | abpLocalization }}</th>
              <th class="text-end">{{ '::Debit' | abpLocalization }}</th><th class="text-end">{{ '::Credit' | abpLocalization }}</th><th class="text-end">{{ '::Balance' | abpLocalization }}</th>
            </tr>
          </thead>
          <tbody>
            @for (entry of getActiveResult()?.entries ?? []; track $index) {
              <tr>
                <td>{{ entry.date | date:'dd/MM/yyyy' }}</td>
                <td>{{ entry.documentType }}</td>
                <td>{{ entry.documentNumber }}</td>
                <td class="text-end">{{ entry.debitAmount ? (entry.debitAmount | number:'1.2-2') : '' }}</td>
                <td class="text-end">{{ entry.creditAmount ? (entry.creditAmount | number:'1.2-2') : '' }}</td>
                <td class="text-end">{{ entry.runningBalance | number:'1.2-2' }}</td>
              </tr>
            }
          </tbody>
          <tfoot>
            <tr class="fw-bold">
              <td colspan="3">{{ '::ClosingBalance' | abpLocalization }}</td>
              <td class="text-end">{{ $safeNavigationMigration(getActiveResult()?.totalDebit) | number:'1.2-2' }}</td>
              <td class="text-end">{{ $safeNavigationMigration(getActiveResult()?.totalCredit) | number:'1.2-2' }}</td>
              <td class="text-end">{{ $safeNavigationMigration(getActiveResult()?.closingBalance) | number:'1.2-2' }}</td>
            </tr>
          </tfoot>
        </table>
        <p class="small text-muted mt-4">{{ '::GeneratedOn' | abpLocalization }} {{ today | date:'dd/MM/yyyy HH:mm' }}</p>
      </div>
    }
  `,
  changeDetection: ChangeDetectionStrategy.Eager,
  styles: [`
    @media print {
      :host ::ng-deep .card { display: none !important; }
      .soa-print-layout { display: block !important; }
    }
    .nav-link { cursor: pointer; }
  `]
})
export class StatementOfAccountsComponent implements OnInit {
  private statementService = inject(StatementOfAccountsService);
  private route = inject(ActivatedRoute, { optional: true });
  private companyContext = inject(CompanyContextService);
  private customerService = inject(CustomerService);
  private supplierService = inject(SupplierService);
  private emailService = inject(DocumentEmailService);
  private toaster = inject(ToasterService);
  private l = inject(LocalizationService);

  customers = signal<any[]>([]);
  suppliers = signal<any[]>([]);
  customerResult = signal<StatementOfAccountsDto | null>(null);
  supplierResult = signal<SupplierStatementDto | null>(null);
  batchResult = signal<BatchStatementOfAccountsResultDto | null>(null);
  isLoading = signal(false);

  viewMode: 'single' | 'batch' = 'single';
  partyType: 'Customer' | 'Supplier' = 'Customer';
  partyId = '';
  includeZeroBalance = false;
  includeAging = true;
  fromDate = firstDayOfYearLocalDate();
  toDate = todayLocalDate();
  today = new Date();

  showEmailDialog = signal(false);
  emailRecipient = '';
  emailCc = '';
  attachPdf = true;
  isSendingEmail = signal(false);

  ngOnInit() {
    const params = this.route?.snapshot?.queryParams ?? {};
    const paramPartyType = params['partyType'];
    if (paramPartyType === 'Customer' || paramPartyType === 'Supplier') {
      this.partyType = paramPartyType;
    } else if (params['supplierId']) {
      this.partyType = 'Supplier';
    } else if (params['customerId']) {
      this.partyType = 'Customer';
    }
    const resolvedPartyId = params['partyId'] || params['customerId'] || params['supplierId'] || '';
    if (resolvedPartyId) {
      this.partyId = resolvedPartyId;
      this.viewMode = 'single';
    }
    if (params['fromDate']) this.fromDate = params['fromDate'];
    if (params['toDate']) this.toDate = params['toDate'];

    this.loadCustomers();
    this.loadSuppliers();

    if (this.partyId) {
      this.generate();
    }
  }

  private loadCustomers(): void {
    this.customerService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: r => this.customers.set(r.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  private loadSuppliers(): void {
    this.supplierService.getList({ skipCount: 0, maxResultCount: 200, sorting: '' }).subscribe({
      next: (r: any) => this.suppliers.set(r.items ?? []),
      error: (err: any) => this.toaster.error(extractAbpErrorMessage(err, '::OperationFailed')),
    });
  }

  switchPartyType(type: 'Customer' | 'Supplier'): void {
    this.partyType = type;
    this.partyId = '';
    this.customerResult.set(null);
    this.supplierResult.set(null);
    this.batchResult.set(null);
  }

  onPartyChanged(): void {
    this.customerResult.set(null);
    this.supplierResult.set(null);
  }

  generateBatch(): void {
    const companyId = this.companyContext.currentCompanyId();
    if (!companyId) return;
    this.isLoading.set(true);
    this.statementService.processBatchStatement({
      companyId,
      partyType: this.partyType,
      fromDate: this.fromDate,
      toDate: this.toDate,
      includeZeroBalance: this.includeZeroBalance,
      includeAging: this.includeAging,
    }).subscribe({
      next: res => {
        this.batchResult.set(res);
        this.isLoading.set(false);
      },
      error: (err: any) => {
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
        this.isLoading.set(false);
      },
    });
  }

  openPartyFromBatch(summary: PartyStatementSummaryDto): void {
    if (!summary.partyId) return;
    this.viewMode = 'single';
    this.partyId = summary.partyId;
    this.generate();
  }

  exportBatchCsv(): void {
    const batch = this.batchResult();
    if (!batch?.statements?.length) return;
    const rows = buildBatchStatementCsvRows(batch.statements);
    exportToCsv(`batch-statements-${this.partyType.toLowerCase()}-${this.fromDate}-to-${this.toDate}.csv`, rows, [
      'Party', 'Party Type', 'Opening', 'Invoiced', 'Paid', 'Closing', '0-30', '31-60', '61-90', '91-120', '120+',
    ]);
  }

  generate(): void {
    if (!this.partyId) return;
    const companyId = this.companyContext.currentCompanyId() || '';
    this.isLoading.set(true);

    if (this.partyType === 'Customer') {
      this.statementService.getCustomerStatement(this.partyId, companyId, this.fromDate, this.toDate).subscribe({
        next: data => { this.customerResult.set(data); this.isLoading.set(false); },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
          this.isLoading.set(false);
        }
      });
    } else {
      this.statementService.getSupplierStatement(this.partyId, companyId, this.fromDate, this.toDate).subscribe({
        next: data => { this.supplierResult.set(data); this.isLoading.set(false); },
        error: (err: any) => {
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
          this.isLoading.set(false);
        }
      });
    }
  }

  getActiveResult(): any {
    return this.partyType === 'Customer' ? this.customerResult() : this.supplierResult();
  }

  getPartyName(): string {
    if (this.partyType === 'Customer') {
      return this.customers().find(c => c.id === this.partyId)?.name ?? '';
    }
    return this.suppliers().find(s => s.id === this.partyId)?.name ?? '';
  }

  getEntryBadgeClass(entry: any): string {
    const t = entry.documentType?.toLowerCase() ?? '';
    if (t.includes('invoice')) return 'bg-primary';
    if (t.includes('payment')) return 'bg-success';
    if (t.includes('credit') || t.includes('debit')) return 'bg-warning text-dark';
    return 'bg-secondary';
  }

  isEntryOverdue(entry: any): boolean {
    if (!entry.dueDate || entry.creditAmount) return false;
    return new Date(entry.dueDate) < new Date() && (entry.debitAmount ?? 0) > 0;
  }

  getOverdueEntries(r: any): any[] {
    return (r.entries ?? []).filter((e: any) => this.isEntryOverdue(e));
  }

  getOverdueTotal(r: any): number {
    return this.getOverdueEntries(r).reduce((sum: number, e: any) => sum + (e.debitAmount ?? 0), 0);
  }

  exportCsv(): void {
    const r = this.getActiveResult();
    if (!r) return;
    const partyName = this.getPartyName().replace(/\s+/g, '_');
    const rows = r.entries.map((e: any) => ({
      Date: e.date, Type: e.documentType, Number: e.documentNumber,
      Debit: e.debitAmount, Credit: e.creditAmount, Balance: e.runningBalance
    }));
    exportToCsv(`statement-${partyName}-${this.fromDate}-to-${this.toDate}.csv`,
      rows, ['Date', 'Type', 'Number', 'Debit', 'Credit', 'Balance']);
  }

  /** Statements are emailed to customers only, as in ERPNext. */
  canEmailStatement(): boolean {
    return this.partyType === 'Customer' && !!this.customerResult();
  }

  openEmailDialog(): void {
    const customerId = this.customerResult()?.customerId;
    this.emailRecipient = this.customers().find(c => c.id === customerId)?.email ?? '';
    this.emailCc = '';
    this.attachPdf = true;
    this.showEmailDialog.set(true);
  }

  sendEmail(): void {
    // The statement on screen, not the filters: those may have changed since it was generated
    const statement = this.customerResult();
    if (!this.emailRecipient || !statement) return;
    this.isSendingEmail.set(true);
    this.emailService.sendStatementEmail({
      companyId: statement.companyId,
      customerId: statement.customerId,
      fromDate: statement.fromDate,
      toDate: statement.toDate,
      recipientEmail: this.emailRecipient,
      ccEmails: this.emailCc.split(',').map(e => e.trim()).filter(e => e),
      attachPdf: this.attachPdf,
    }).subscribe({
      next: () => {
        this.isSendingEmail.set(false);
        this.showEmailDialog.set(false);
        this.toaster.success(this.l.instant('::SuccessfullySent'));
      },
      error: (err: any) => {
        this.isSendingEmail.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSendEmail'));
      }
    });
  }

  printStatement(): void {
    window.print();
  }
}
