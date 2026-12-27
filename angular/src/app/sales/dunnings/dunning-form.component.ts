import { Component, inject, OnInit, signal, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormArray, FormsModule, ReactiveFormsModule, Validators } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { PageModule } from '@abp/ng.components/page';
import { LocalizationPipe } from '@abp/ng.core';
import { ToasterService } from '@abp/ng.theme.shared';
import { DunningService } from '../../proxy/sales/dunning.service';
import { DunningTypeService } from '../../proxy/sales/dunning-type.service';
import { CustomerService } from '../../proxy/sales/customer.service';
import { PaymentReconciliationService } from '../../proxy/accounting/payment-reconciliation.service';
import { CompanyContextService } from '../../shared/services/company-context.service';
import { SaveShortcutDirective } from '../../shared/directives/save-shortcut.directive';
import { AutoValidationDirective } from '../../shared/directives/auto-validation.directive';
import { extractAbpErrorMessage } from '../../shared/utils/abp-error.util';
import { todayLocalDate } from '../../shared/utils/date-defaults.util';

interface OverdueInvoice {
  id: string;
  invoiceNumber: string;
  dueDate: string;
  interestFrom?: string | null;
  grandTotal: number;
  outstandingAmount: number;
  overdueDays: number;
  selected: boolean;
}

@Component({
  selector: 'app-dunning-form', standalone: true,
  imports: [CommonModule, FormsModule, ReactiveFormsModule, RouterModule, PageModule, LocalizationPipe, SaveShortcutDirective, AutoValidationDirective],
  changeDetection: ChangeDetectionStrategy.Eager,
  template: `
    <abp-page [title]="'::NewDunning' | abpLocalization">
      <form [formGroup]="form" (appSaveShortcut)="save()">
      <div class="card mb-3"><div class="card-body">
        <div class="row mb-3">
          <div class="col-md-4">
            <label class="form-label">{{ '::Customer' | abpLocalization }} *</label>
            <select class="form-select" formControlName="customerId" (change)="onCustomerChanged()">
              <option value="">{{ '::Select' | abpLocalization }}...</option>
              @for (c of customers(); track c.id) {
                <option [value]="c.id">{{ c.name }}</option>
              }
            </select>
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::Date' | abpLocalization }}</label>
            <input type="date" class="form-control" formControlName="postingDate" (change)="onPostingDateChanged()" />
          </div>
          <div class="col-md-2">
            <label class="form-label">{{ '::Level' | abpLocalization }}</label>
            <input type="number" class="form-control" formControlName="dunningLevel" min="1" />
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::DunningType' | abpLocalization }}</label>
            <select class="form-select" formControlName="dunningTypeId" (change)="onDunningTypeChanged()">
              <option value="">{{ '::None' | abpLocalization }}</option>
              @for (dt of dunningTypes(); track dt.id) {
                <option [value]="dt.id">{{ dt.dunningTypeName }}</option>
              }
            </select>
          </div>
        </div>

        <div class="row mb-3">
          <div class="col-md-3">
            <label class="form-label">{{ '::Fee' | abpLocalization }}</label>
            <input type="number" class="form-control" formControlName="dunningFee" step="0.01" (input)="recalculate()" (change)="recalculate()" />
          </div>
          <div class="col-md-3">
            <label class="form-label">{{ '::InterestRate' | abpLocalization }} (%)</label>
            <input type="number" class="form-control" formControlName="interestRate" step="0.01" (input)="recalculate()" (change)="recalculate()" />
          </div>
        </div>
      </div></div>

      <div class="card mb-3"><div class="card-body">
        <div class="d-flex justify-content-between align-items-center mb-2">
          <h6 class="mb-0">{{ '::OverdueInvoices' | abpLocalization }}</h6>
          @if (form.get('customerId')?.value) {
            <button type="button" class="btn btn-sm btn-outline-primary" (click)="fetchOverdueInvoices()" [disabled]="fetchingInvoices()">
              <i class="fa fa-download me-1"></i>{{ '::GetOutstanding' | abpLocalization }}
            </button>
          }
        </div>

        @if (overdueInvoices().length > 0) {
          <table class="table table-sm table-hover">
            <thead><tr>
              <th><input type="checkbox" (change)="toggleAll($event)" /></th>
              <th>{{ '::Invoice' | abpLocalization }}</th>
              <th>{{ '::DueDate' | abpLocalization }}</th>
              <th class="text-end">{{ '::Outstanding' | abpLocalization }}</th>
              <th class="text-end">{{ '::DaysOverdue' | abpLocalization }}</th>
              <th class="text-end">{{ '::Interest' | abpLocalization }}</th>
            </tr></thead>
            <tbody>
              @for (inv of overdueInvoices(); track inv.id) {
                <tr [class.table-active]="inv.selected">
                  <td><input type="checkbox" [(ngModel)]="inv.selected" [ngModelOptions]="{standalone: true}" (change)="recalculate()" /></td>
                  <td>{{ inv.invoiceNumber }}</td>
                  <td>{{ inv.dueDate | date:'dd/MM/yyyy' }}</td>
                  <td class="text-end text-danger fw-bold">{{ inv.outstandingAmount | number:'1.2-2' }}</td>
                  <td class="text-end">{{ inv.overdueDays }}</td>
                  <td class="text-end">{{ calculateInterest(inv) | number:'1.2-2' }}</td>
                </tr>
              }
            </tbody>
            <tfoot><tr class="fw-bold">
              <td colspan="3">{{ '::Total' | abpLocalization }}</td>
              <td class="text-end text-danger">{{ totalOutstanding() | number:'1.2-2' }}</td>
              <td></td>
              <td class="text-end">{{ totalInterest() | number:'1.2-2' }}</td>
            </tr></tfoot>
          </table>
        } @else if (form.get('customerId')?.value) {
          <p class="text-muted">{{ '::NoOutstandingInvoices' | abpLocalization }}</p>
        } @else {
          <p class="text-muted">{{ '::SelectCustomerToViewOutstanding' | abpLocalization }}</p>
        }
      </div></div>

      <div class="card"><div class="card-body">
        <div class="row align-items-center">
          <div class="col-md-4">
            <span class="fs-5 fw-bold text-danger">{{ '::GrandTotal' | abpLocalization }}: {{ grandTotal() | number:'1.2-2' }}</span>
            <small class="d-block text-muted">{{ '::Outstanding' | abpLocalization }} + {{ '::Interest' | abpLocalization }} + {{ '::Fee' | abpLocalization }}</small>
          </div>
          <div class="col-md-8 text-end">
            <a class="btn btn-secondary me-2" routerLink="/sales/dunnings">{{ '::Cancel' | abpLocalization }}</a>
            <button type="submit" class="btn btn-primary" (click)="save()" [disabled]="saving || !hasSelectedInvoices()">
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
  private paymentReconciliationService = inject(PaymentReconciliationService);
  private router = inject(Router);
  private route = inject(ActivatedRoute, { optional: true });
  private toaster = inject(ToasterService);
  private companyContext = inject(CompanyContextService);

  saving = false;
  customers = signal<{ id: string; name: string }[]>([]);
  dunningTypes = signal<{ id: string; dunningTypeName: string; dunningFee: number; rateOfInterest: number }[]>([]);
  overdueInvoices = signal<OverdueInvoice[]>([]);
  fetchingInvoices = signal(false);
  totalOutstanding = signal(0);
  totalInterest = signal(0);

  form = this.fb.group({
    customerId: ['', Validators.required],
    postingDate: [todayLocalDate(), Validators.required],
    dunningLevel: [1, [Validators.required, Validators.min(1)]],
    dunningTypeId: [''],
    dunningFee: [50, [Validators.min(0)]],
    interestRate: [1.5, [Validators.min(0)]],
  });

  ngOnInit() {
    const queryParams = this.route?.snapshot?.queryParams ?? {};
    const companyId = queryParams['companyId'] || this.companyContext.currentCompanyId() || undefined;
    this.customerService.getList({ maxResultCount: 200 } as any).subscribe(res => {
      this.customers.set((res.items ?? []).map((c: any) => ({ id: c.id, name: c.customerName || c.name || c.id })));
    });
    this.dunningTypeService.getList({ companyId, maxResultCount: 200 } as any).subscribe(res => {
      const types = (res.items ?? []) as any[];
      this.dunningTypes.set(types);
      const def = types.find(t => t.isDefault);
      if (def) this.applyDunningType(def.id);
    });
    if (queryParams['customerId']) {
      this.form.patchValue({ customerId: queryParams['customerId'] });
      this.onCustomerChanged();
    }
  }

  onDunningTypeChanged(): void {
    this.applyDunningType(this.form.value.dunningTypeId || '');
  }

  private applyDunningType(id: string): void {
    const dt = this.dunningTypes().find(t => t.id === id);
    if (!dt) return;
    this.form.patchValue({ dunningTypeId: id, dunningFee: dt.dunningFee, interestRate: dt.rateOfInterest });
    this.recalculate();
  }

  onCustomerChanged() {
    this.overdueInvoices.set([]);
    this.recalculate();
    if (this.form.value.customerId) {
      this.fetchOverdueInvoices();
    }
  }

  private rawOutstandingInvoices: any[] = [];

  private getPostingDate(): Date {
    const raw = this.form.value.postingDate;
    if (raw) {
      const parsed = new Date(raw);
      if (!Number.isNaN(parsed.getTime())) {
        return parsed;
      }
    }
    return new Date();
  }

  onPostingDateChanged() {
    if (this.rawOutstandingInvoices.length > 0) {
      const prevSelection = new Map(this.overdueInvoices().map(inv => [inv.id, inv.selected]));
      this.overdueInvoices.set(this.mapOverdueInvoices(this.rawOutstandingInvoices, prevSelection));
    }
    this.recalculate();
  }

  private mapOverdueInvoices(raw: any[], prevSelection?: Map<string, boolean>): OverdueInvoice[] {
    const postingDate = this.getPostingDate();
    return raw
      .map((inv: any) => {
        const id = inv.invoiceId || inv.voucherId || inv.id;
        const rawDate = inv.dueDate || inv.issueDate || inv.postingDate;
        const dueDate = new Date(rawDate);
        const overdueDays = Math.max(0, Math.floor((postingDate.getTime() - dueDate.getTime()) / 86400000));
        const outstandingAmount = inv.outstandingAmount ?? inv.outstanding ?? 0;
        const grandTotal = inv.grandTotal ?? inv.invoicedAmount ?? outstandingAmount;
        return {
          id,
          invoiceNumber: inv.invoiceNumber || inv.voucherNumber || '—',
          dueDate: rawDate,
          interestFrom: inv.interestFrom ?? null,
          grandTotal,
          outstandingAmount,
          overdueDays,
          selected: prevSelection?.has(id) ? prevSelection.get(id)! : overdueDays > 0,
        };
      })
      .filter((inv: OverdueInvoice) => inv.overdueDays > 0);
  }

  fetchOverdueInvoices() {
    const customerId = this.form.value.customerId;
    if (!customerId) return;
    this.fetchingInvoices.set(true);
    const companyId = this.companyContext.currentCompanyId();
    this.paymentReconciliationService.getOutstandingInvoices('Customer', customerId)
      .subscribe({
        next: (res) => {
          this.rawOutstandingInvoices = (res ?? []).filter((inv: any) => (inv.outstandingAmount ?? inv.outstanding ?? 0) > 0);
          this.overdueInvoices.set(this.mapOverdueInvoices(this.rawOutstandingInvoices));
          this.recalculate();
          this.fetchingInvoices.set(false);
        },
        error: (err: any) => {
          this.fetchingInvoices.set(false);
          this.toaster.error(extractAbpErrorMessage(err, '::FailedToLoad'));
        },
      });
  }

  calculateInterest(inv: OverdueInvoice): number {
    const rate = this.form.value.interestRate ?? 1.5;
    let interestDays = inv.overdueDays;
    // Per ERPNext PR #71704 (dunning.js): charge interest only from the latest paid dunning date when present
    if (inv.interestFrom) {
      const postingDate = this.getPostingDate();
      const fromDate = new Date(inv.interestFrom);
      if (!Number.isNaN(fromDate.getTime())) {
        interestDays = Math.max(0, Math.floor((postingDate.getTime() - fromDate.getTime()) / 86400000));
      }
    }
    return (rate / 100 / 365) * interestDays * inv.outstandingAmount;
  }

  recalculate() {
    const selected = this.overdueInvoices().filter(i => i.selected);
    this.totalOutstanding.set(selected.reduce((s, i) => s + i.outstandingAmount, 0));
    this.totalInterest.set(selected.reduce((s, i) => s + this.calculateInterest(i), 0));
  }

  grandTotal(): number {
    return this.totalOutstanding() + this.totalInterest() + (this.form.value.dunningFee ?? 0);
  }

  toggleAll(event: Event) {
    const checked = (event.target as HTMLInputElement).checked;
    this.overdueInvoices.update(list => list.map(i => ({ ...i, selected: checked })));
    this.recalculate();
  }

  hasSelectedInvoices(): boolean {
    return this.overdueInvoices().some(i => i.selected);
  }

  save() {
    if (this.form.invalid || !this.hasSelectedInvoices()) return;
    this.saving = true;
    const v = this.form.value;
    const selected = this.overdueInvoices().filter(i => i.selected);
    const dto = {
      companyId: this.companyContext.currentCompanyId() || undefined,
      customerId: v.customerId || undefined,
      postingDate: v.postingDate ?? undefined,
      dunningLevel: v.dunningLevel ?? 1,
      dunningTypeId: v.dunningTypeId || undefined,
      dunningFee: v.dunningFee ?? 0,
      interestAmount: this.totalInterest(),
      interestRatePerAnnum: v.interestRate ?? 0,
      overduePayments: selected.map(inv => ({
        salesInvoiceId: inv.id,
        outstandingAmount: inv.outstandingAmount,
        dueDate: inv.dueDate,
        overdueDays: inv.overdueDays,
      })),
    };
    this.service.create(dto).subscribe({
      next: () => { this.form.markAsPristine(); this.toaster.success('::SuccessfullyCreated'); this.router.navigate(['/sales/dunnings']); },
      error: (err) => { this.saving = false; this.toaster.error(extractAbpErrorMessage(err, '::FailedToSaveDunning')); },
    });
  }

  hasUnsavedChanges(): boolean { return this.form.dirty && !this.saving; }
}
