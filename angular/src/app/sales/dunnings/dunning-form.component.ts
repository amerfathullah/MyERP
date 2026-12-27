import { Component, computed, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormsModule, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { DunningService } from '../../proxy/sales/dunning.service';
import { DunningTypeService } from '../../proxy/sales/dunning-type.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { AccountService } from '../../proxy/accounting/account.service';
import { CostCenterService } from '../../proxy/accounting/cost-center.service';
import { AccountType } from '../../proxy/accounting/account-type.enum';
import type { DunningDto, DunningTypeDto, OverduePaymentLookupDto, UpdateDunningDto } from '../../proxy/sales/models';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

interface OverdueRow extends OverduePaymentLookupDto {
  key: string;
  selected: boolean;
}

const DAY = 86400000;
const round2 = (value: number) => Math.round((value + Number.EPSILON) * 100) / 100;
const dateOnly = (value: string) => Date.parse(value.substring(0, 10));

@Component({
  selector: 'app-dunning-form', standalone: true,
  imports: [CommonModule, FormsModule, ReactiveFormsModule, RouterModule, PageModule, LocalizationPipe, SaveShortcutDirective, AutoValidationDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="(dunningId ? '::EditDunning' : '::NewDunning') | abpLocalization">
      <form [formGroup]="form" (appSaveShortcut)="save()">
      <div class="card mb-3"><div class="card-body">
        <div class="row g-3">
          <div class="col-md-4">
            <label class="form-label" for="dunningCustomer">{{ '::Customer' | abpLocalization }} *</label>
            <select id="dunningCustomer" class="form-select" formControlName="customerId" (change)="onCustomerChanged()">
              <option value="">{{ '::Select' | abpLocalization }}...</option>
              @for (c of customers(); track c.id) {
                <option [value]="c.id">{{ c.name }}</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label" for="dunningDate">{{ '::Date' | abpLocalization }} *</label>
            <input id="dunningDate" type="date" class="form-control" formControlName="postingDate" (change)="fetchOverduePayments()" />
          </div>
          <div class="col-md-5">
            <label class="form-label" for="dunningType">{{ '::DunningType' | abpLocalization }}</label>
            <select id="dunningType" class="form-select" formControlName="dunningTypeId" (change)="onDunningTypeChanged()">
              <option value="">{{ '::None' | abpLocalization }}</option>
              @for (dt of dunningTypes(); track dt.id) {
                <option [value]="dt.id">{{ dt.dunningTypeName }}</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label" for="dunningFee">{{ '::Fee' | abpLocalization }} @if (currency()) { ({{ currency() }}) }</label>
            <input id="dunningFee" type="number" class="form-control" formControlName="dunningFee" min="0" step="0.01"
              [placeholder]="typeFee() | number:'1.2-2'" />
          </div>
          <div class="col-md-3">
            <label class="form-label" for="dunningRate">{{ '::InterestRatePA' | abpLocalization }} (%)</label>
            <input id="dunningRate" type="number" class="form-control" formControlName="interestRate" min="0" step="0.01"
              [placeholder]="(selectedType()?.rateOfInterest ?? 0) | number:'1.2-2'" />
          </div>
          <div class="col-md-3">
            <label class="form-label" for="dunningIncome">{{ '::IncomeAccount' | abpLocalization }}</label>
            <select id="dunningIncome" class="form-select" formControlName="incomeAccountId">
              <option value="">{{ '::FromDunningType' | abpLocalization }}</option>
              @for (acc of incomeAccounts(); track acc.id) {
                <option [value]="acc.id">{{ acc.accountCode }} - {{ acc.accountName }}</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label" for="dunningCostCenter">{{ '::CostCenter' | abpLocalization }}</label>
            <select id="dunningCostCenter" class="form-select" formControlName="costCenterId">
              <option value="">{{ '::FromDunningType' | abpLocalization }}</option>
              @for (cc of costCenters(); track cc.id) {
                <option [value]="cc.id">{{ cc.name }}</option>
              }
            </select>
          </div>
        </div>
        <small class="text-muted d-block mt-2">{{ '::DunningBlankUsesType' | abpLocalization }}</small>
      </div></div>

      <div class="card mb-3"><div class="card-body">
        <div class="d-flex justify-content-between align-items-center mb-2">
          <h6 class="mb-0">{{ '::OverduePayments' | abpLocalization }}</h6>
          @if (form.get('customerId')?.value) {
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="fetchOverduePayments()" [disabled]="fetching()">
              <i class="fa fa-refresh me-1"></i>{{ '::Refresh' | abpLocalization }}
            </button>
          }
        </div>

        @if (rows().length > 0) {
          @if (hasSeveralCurrencies()) {
            <small class="text-muted d-block mb-2">{{ '::DunningOneCurrency' | abpLocalization }}</small>
          }
          <div class="table-responsive">
          <table class="table table-sm table-hover">
            <thead><tr>
              <th><input type="checkbox" class="form-check-input" [checked]="allSelected()" (change)="toggleAll($event)" [attr.aria-label]="'::SelectAll' | abpLocalization" /></th>
              <th>{{ '::Invoice' | abpLocalization }}</th>
              <th>{{ '::PaymentTerm' | abpLocalization }}</th>
              <th>{{ '::DueDate' | abpLocalization }}</th>
              <th class="text-end">{{ '::DaysOverdue' | abpLocalization }}</th>
              <th>{{ '::InterestFrom' | abpLocalization }}</th>
              <th class="text-end">{{ '::Level' | abpLocalization }}</th>
              <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
              <th class="text-end">{{ '::Interest' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (row of rows(); track row.key) {
                <tr [class.table-active]="row.selected">
                  <td><input type="checkbox" class="form-check-input" [checked]="row.selected" [disabled]="!canSelect(row)"
                    (change)="toggle(row.key)" [attr.aria-label]="row.invoiceNumber" /></td>
                  <td>{{ row.invoiceNumber }}</td>
                  <td>{{ row.paymentTerm || '—' }}</td>
                  <td>{{ row.dueDate | date:'dd/MM/yyyy' }}</td>
                  <td class="text-end">{{ row.overdueDays }}</td>
                  <td>{{ (row.interestFrom || row.dueDate) | date:'dd/MM/yyyy' }}</td>
                  <td class="text-end">{{ row.dunningLevel }}</td>
                  <td class="text-end text-danger fw-bold">{{ row.currency }} {{ row.outstandingAmount | number:'1.2-2' }}</td>
                  <td class="text-end">{{ calculateInterest(row) | number:'1.2-2' }}</td>
                </tr>
              }
            </tbody>
            <tfoot><tr class="fw-bold">
              <td colspan="7">{{ '::Total' | abpLocalization }}</td>
              <td class="text-end text-danger">{{ currency() }} {{ totalOutstanding() | number:'1.2-2' }}</td>
              <td class="text-end">{{ totalInterest() | number:'1.2-2' }}</td>
            </tr></tfoot>
          </table>
          </div>
        } @else if (fetching()) {
          <div class="text-center py-3"><span class="spinner-border spinner-border-sm"></span></div>
        } @else if (form.get('customerId')?.value) {
          <p class="text-muted mb-0">{{ '::NoOverduePayments' | abpLocalization }}</p>
        } @else {
          <p class="text-muted mb-0">{{ '::SelectCustomerToViewOutstanding' | abpLocalization }}</p>
        }
      </div></div>

      <div class="card mb-3"><div class="card-body">
        <div class="d-flex justify-content-between align-items-center mb-2">
          <h6 class="mb-0">{{ '::DunningLetterText' | abpLocalization }}</h6>
          @if (languages().length > 0) {
            <div class="d-flex align-items-center gap-2">
              <label class="form-label mb-0" for="dunningLanguage">{{ '::Language' | abpLocalization }}</label>
              <select id="dunningLanguage" class="form-select form-select-sm w-auto" formControlName="language">
                <option value="">{{ '::Default' | abpLocalization }}</option>
                @for (language of languages(); track language) {
                  <option [value]="language">{{ language }}</option>
                }
              </select>
            </div>
          }
        </div>
        <div class="row g-3">
          <div class="col-md-6">
            <label class="form-label" for="dunningBody">{{ '::BodyText' | abpLocalization }}</label>
            <textarea id="dunningBody" class="form-control" rows="5" formControlName="bodyText"></textarea>
          </div>
          <div class="col-md-6">
            <label class="form-label" for="dunningClosing">{{ '::ClosingText' | abpLocalization }}</label>
            <textarea id="dunningClosing" class="form-control" rows="5" formControlName="closingText"></textarea>
          </div>
        </div>
        <small class="text-muted">{{ '::DunningLetterBlankHint' | abpLocalization }}</small>
      </div></div>

      <div class="card"><div class="card-body">
        <div class="row align-items-center">
          <div class="col-md-6">
            <span class="fs-5 fw-bold text-danger">{{ '::GrandTotal' | abpLocalization }}: {{ currency() }} {{ grandTotal() | number:'1.2-2' }}</span>
            <small class="d-block text-muted">{{ '::Outstanding' | abpLocalization }} + {{ '::Interest' | abpLocalization }} + {{ '::Fee' | abpLocalization }}</small>
          </div>
          <div class="col-md-6 text-end">
            <a class="btn btn-secondary me-2" [routerLink]="dunningId ? ['/sales/dunnings', dunningId] : ['/sales/dunnings']">{{ '::Cancel' | abpLocalization }}</a>
            <button type="submit" class="btn btn-primary" (click)="save()" [disabled]="saving || selectedRows().length === 0">
              <i class="fa fa-save me-1"></i>{{ '::Save' | abpLocalization }}
            </button>
          </div>
        </div>
      </div></div>
      </form>
    </abp-page>
  `,
})
export class DunningFormComponent implements OnInit {
  private fb = inject(FormBuilder);
  private service = inject(DunningService);
  private dunningTypeService = inject(DunningTypeService);
  private customerService = inject(CustomerService);
  private accountService = inject(AccountService);
  private costCenterService = inject(CostCenterService);
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  dunningId: string | null = null;
  private companyId = '';
  saving = false;
  customers = signal<{ id: string; name: string }[]>([]);
  dunningTypes = signal<DunningTypeDto[]>([]);
  incomeAccounts = signal<{ id?: string; accountCode?: string; accountName?: string }[]>([]);
  costCenters = signal<{ id?: string; name?: string }[]>([]);
  rows = signal<OverdueRow[]>([]);
  fetching = signal(false);
  private typeId = signal('');

  selectedRows = computed(() => this.rows().filter(r => r.selected));
  currency = computed(() => (this.selectedRows()[0] ?? this.rows()[0])?.currency ?? '');
  hasSeveralCurrencies = computed(() => new Set(this.rows().map(r => r.currency)).size > 1);
  allSelected = computed(() => {
    const selectable = this.rows().filter(r => r.currency === this.currency());
    return selectable.length > 0 && selectable.every(r => r.selected);
  });
  selectedType = computed(() => this.dunningTypes().find(t => t.id === this.typeId()));
  languages = computed(() => (this.selectedType()?.letterText ?? []).map(l => l.language).filter((l): l is string => !!l));
  /** Fee of the type, which is kept in company currency, in the currency of the notice. */
  typeFee = computed(() => {
    const rate = (this.selectedRows()[0] ?? this.rows()[0])?.exchangeRate || 1;
    return round2((this.selectedType()?.dunningFee ?? 0) / rate);
  });

  form = this.fb.group({
    customerId: ['', Validators.required],
    postingDate: [todayLocalDate(), Validators.required],
    dunningTypeId: [''],
    dunningFee: [null as number | null, Validators.min(0)],
    interestRate: [null as number | null, Validators.min(0)],
    incomeAccountId: [''],
    costCenterId: [''],
    language: [''],
    bodyText: [''],
    closingText: [''],
  });

  ngOnInit() {
    const queryParams = this.route.snapshot.queryParams ?? {};
    this.dunningId = this.route.snapshot.paramMap?.get('id') ?? null;
    this.companyId = queryParams['companyId'] || this.companyContext.currentCompanyId() || '';

    if (this.dunningId) {
      this.service.get(this.dunningId).subscribe({
        next: dunning => {
          this.companyId = dunning.companyId ?? this.companyId;
          this.loadLookups();
          this.fillForm(dunning);
        },
        error: err => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData')),
      });
      return;
    }

    this.loadLookups();
    if (queryParams['customerId']) {
      this.form.patchValue({ customerId: queryParams['customerId'] });
      this.fetchOverduePayments();
    }
  }

  private loadLookups(): void {
    const companyId = this.companyId || undefined;
    const onError = (err: unknown) => this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
    this.customerService.getList({ maxResultCount: 200 } as any).subscribe({
      next: res => this.customers.set((res.items ?? []).map((c: any) => ({ id: c.id, name: c.customerName || c.name || c.id }))),
      error: onError,
    });
    this.dunningTypeService.getList({ companyId, maxResultCount: 200 } as any).subscribe({
      next: res => {
        this.dunningTypes.set(res.items ?? []);
        const defaultType = this.dunningTypes().find(t => t.isDefault);
        if (!this.dunningId && defaultType?.id) {
          this.form.patchValue({ dunningTypeId: defaultType.id });
          this.typeId.set(defaultType.id);
        }
      },
      error: onError,
    });
    this.accountService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
      next: res => this.incomeAccounts.set((res.items ?? []).filter(a =>
        !a.isGroup && a.accountType === AccountType.Revenue && (!companyId || a.companyId === companyId))),
      error: onError,
    });
    this.costCenterService.getList({ companyId, maxResultCount: 500 } as any).subscribe({
      next: res => this.costCenters.set((res.items ?? []).filter((c: any) =>
        !c.isGroup && (!companyId || c.companyId === companyId))),
      error: onError,
    });
  }

  private fillForm(dunning: DunningDto): void {
    this.form.patchValue({
      customerId: dunning.customerId ?? '',
      postingDate: dunning.postingDate?.substring(0, 10) ?? todayLocalDate(),
      dunningTypeId: dunning.dunningTypeId ?? '',
      dunningFee: dunning.dunningFee ?? 0,
      interestRate: dunning.rateOfInterest ?? 0,
      incomeAccountId: dunning.incomeAccountId ?? '',
      costCenterId: dunning.costCenterId ?? '',
      language: dunning.language ?? '',
      bodyText: dunning.bodyText ?? '',
      closingText: dunning.closingText ?? '',
    });
    this.typeId.set(dunning.dunningTypeId ?? '');
    this.fetchOverduePayments(new Set((dunning.overduePayments ?? []).map(p => this.keyOf(p))));
  }

  /** Values typed for the old type make way for those of the new one. */
  onDunningTypeChanged(): void {
    this.typeId.set(this.form.value.dunningTypeId ?? '');
    this.form.patchValue({ dunningFee: null, interestRate: null, incomeAccountId: '', costCenterId: '', language: '' });
  }

  onCustomerChanged(): void {
    this.rows.set([]);
    this.fetchOverduePayments();
  }

  private keyOf(row: { salesInvoiceId?: string; paymentScheduleId?: string | null }): string {
    return row.paymentScheduleId || row.salesInvoiceId || '';
  }

  fetchOverduePayments(selectedKeys?: Set<string>): void {
    const { customerId, postingDate } = this.form.value;
    if (!customerId || !postingDate) return;
    const known = new Set(this.rows().map(r => r.key));
    const selected = selectedKeys ?? new Set(this.selectedRows().map(r => r.key));

    this.fetching.set(true);
    this.service.getOverduePayments({
      companyId: this.companyId, customerId, postingDate, dunningId: this.dunningId ?? undefined,
    }).subscribe({
      next: res => {
        this.fetching.set(false);
        // The customer or date may have been changed again while this was loading.
        if (customerId !== this.form.value.customerId || postingDate !== this.form.value.postingDate) return;
        const list = res ?? [];
        const currency = (list.find(r => selected.has(this.keyOf(r))) ?? list[0])?.currency;
        this.rows.set(list.map(r => {
          const key = this.keyOf(r);
          const wanted = selected.has(key) || (!selectedKeys && !known.has(key));
          return { ...r, key, selected: wanted && r.currency === currency };
        }));
      },
      error: err => {
        this.fetching.set(false);
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoadData'));
      },
    });
  }

  canSelect(row: OverdueRow): boolean {
    const selected = this.selectedRows()[0];
    return !selected || selected.currency === row.currency;
  }

  toggle(key: string): void {
    this.rows.update(list => list.map(r => r.key === key ? { ...r, selected: !r.selected } : r));
    this.form.markAsDirty();
  }

  toggleAll(event: Event): void {
    const checked = (event.target as HTMLInputElement).checked;
    const currency = this.currency();
    this.rows.update(list => list.map(r => ({ ...r, selected: checked && r.currency === currency })));
    this.form.markAsDirty();
  }

  /** Preview only: the server works out what is stored. */
  calculateInterest(row: OverduePaymentLookupDto): number {
    const rate = this.form.value.interestRate ?? this.selectedType()?.rateOfInterest ?? 0;
    const from = [row.dueDate, row.interestFrom].filter((d): d is string => !!d).map(dateOnly);
    const postingDate = this.form.value.postingDate;
    if (!postingDate || from.length === 0) return 0;
    const days = Math.max(0, Math.round((dateOnly(postingDate) - Math.max(...from)) / DAY));
    return round2((row.outstandingAmount ?? 0) * rate / 100 / 365 * days);
  }

  totalOutstanding(): number {
    return this.selectedRows().reduce((sum, r) => sum + (r.outstandingAmount ?? 0), 0);
  }

  totalInterest(): number {
    return this.selectedRows().reduce((sum, r) => sum + this.calculateInterest(r), 0);
  }

  grandTotal(): number {
    return this.totalOutstanding() + this.totalInterest() + (this.form.value.dunningFee ?? this.typeFee());
  }

  save(): void {
    if (this.form.invalid || this.saving || this.selectedRows().length === 0) return;
    this.saving = true;
    const v = this.form.value;
    const dto = {
      companyId: this.companyId || undefined,
      customerId: v.customerId || undefined,
      postingDate: v.postingDate ?? undefined,
      dunningTypeId: v.dunningTypeId || undefined,
      currency: this.currency() || undefined,
      dunningFee: v.dunningFee,
      interestRatePerAnnum: v.interestRate,
      incomeAccountId: v.incomeAccountId || undefined,
      costCenterId: v.costCenterId || undefined,
      language: v.language || undefined,
      bodyText: v.bodyText || undefined,
      closingText: v.closingText || undefined,
      overduePayments: this.selectedRows().map(r => ({
        salesInvoiceId: r.salesInvoiceId,
        paymentScheduleId: r.paymentScheduleId,
        outstandingAmount: r.outstandingAmount,
        dueDate: r.dueDate,
        overdueDays: r.overdueDays,
      })),
    } as UpdateDunningDto;

    const request$ = this.dunningId ? this.service.update(this.dunningId, dto) : this.service.create(dto);
    request$.subscribe({
      next: saved => {
        this.form.markAsPristine();
        this.toaster.success(this.dunningId ? '::SuccessfullyUpdated' : '::SuccessfullyCreated');
        this.router.navigate(['/sales/dunnings', saved.id]);
      },
      error: err => {
        this.saving = false;
        this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveDunning'));
      },
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty && !this.saving; }
}
